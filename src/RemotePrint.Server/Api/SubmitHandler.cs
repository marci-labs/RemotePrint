using System.Globalization;
using System.Text.Json;
using RemotePrint.Contracts;
using RemotePrint.Server.Conversion;
using RemotePrint.Server.Devices;
using RemotePrint.Server.Jobs;
using RemotePrint.Server.Storage;

namespace RemotePrint.Server.Api;

/// <summary>提交作业：校验参数、查重放、识别文档格式、转换、交给作业协调。</summary>
public sealed class SubmitHandler(
    JobCoordinator jobs, DeviceDirectory devices, DocumentConverter converter, ServerOptions options, TimeProvider time)
{
    const int ChunkSize = 64 * 1024;

    public async Task<IResult> HandleAsync(HttpContext context, CancellationToken ct)
    {
        var (draft, problem) = BuildDraft(context.Request.Query);
        if (draft is null) return Api.Bad(problem!);

        // 重放不再读请求体，直接把第一次的响应还回去
        var existing = await jobs.FindByRequestIdAsync(draft.RequestId, ct);
        if (existing is not null) return Results.Text(existing.Response, "application/json", statusCode: StatusCodes.Status200OK);

        var document = await ReadBodyAsync(context, ct);
        if (document is null) return Api.Error(StatusCodes.Status413PayloadTooLarge, ErrorCodes.BodyTooLarge, $"请求体超过 {options.MaxBodyBytes / (1024 * 1024)} MB 的上限。");
        if (document.Length == 0) return Api.Bad("请求体是空的：文档要放在请求体里。");
        var format = DocumentFormatDetector.Detect(document);
        if (format == DocumentFormat.Unknown) return Api.Bad("请求体不是 PDF、Word（docx）或 Excel（xlsx）文件。");

        var pdf = document;
        if (format != DocumentFormat.Pdf)
        {
            // 先确认设备在线，再转换：没有人领的作业不值得为它转换
            if (await devices.WaitForPollAsync(draft.DeviceId, options.Windows.DeviceWait, ct) is null) return DeviceOffline();

            var conversion = await converter.ConvertAsync(draft.JobId, document, format, ct);
            if (conversion.Pdf is null)
            {
                // 等待和转换期间，同一个请求 ID 可能已经被并发的另一个请求受理
                var racing = await jobs.FailConversionAsync(draft, conversion.Reason!, ct);
                if (racing is not null) return Results.Text(racing, "application/json", statusCode: StatusCodes.Status200OK);
                return Api.Error(StatusCodes.Status422UnprocessableEntity, ErrorCodes.ConversionFailed, conversion.Reason!, draft.JobId);
            }
            pdf = conversion.Pdf;
        }

        draft = draft with { PdfSize = pdf.Length };
        var result = await jobs.SubmitAsync(draft, pdf, ct);
        switch (result.Outcome)
        {
            case SubmitOutcome.Accepted:
                return Results.Text(result.Job!.Row.Response, "application/json", statusCode: StatusCodes.Status202Accepted);
            case SubmitOutcome.Replay:
                return Results.Text(result.Existing!.Response, "application/json", statusCode: StatusCodes.Status200OK);
            case SubmitOutcome.Offline:
                return DeviceOffline();
            default:
                await jobs.FailDeliveryAsync(result.Job!, ct);
                return Api.Error(StatusCodes.Status502BadGateway, ErrorCodes.DeliveryFailed, "PDF 没有送完，作业已失败。", result.Job!.JobId);
        }

        IResult DeviceOffline() =>
            Api.Error(StatusCodes.Status503ServiceUnavailable, ErrorCodes.DeviceOffline, $"{(int)options.Windows.DeviceWait.TotalSeconds} 秒内没有设备来领作业。");
    }

    /// <summary>按查询参数拼出作业在数据库里的那一行。参数有问题时 Draft 为 null。</summary>
    (JobRow? Draft, string? Problem) BuildDraft(IQueryCollection query)
    {
        string? problem = null;
        var deviceId = Api.Single(query, "deviceId", ref problem);
        var requestId = Api.Single(query, "requestId", ref problem);
        var copiesText = Api.Single(query, "copies", ref problem);
        var expiresText = Api.Single(query, "expiresInSeconds", ref problem);
        var callback = Api.Single(query, "callbackUrl", ref problem);
        if (problem is not null) return (null, problem);
        if (deviceId is null) return (null, "缺少设备 ID（deviceId）。");
        if (requestId is null) return (null, "缺少请求 ID（requestId）。");
        if (deviceId.Length > 200) return (null, "设备 ID（deviceId）太长。");
        if (requestId.Length > 200) return (null, "请求 ID（requestId）太长。");

        var copies = 1;
        if (copiesText is not null && (!int.TryParse(copiesText, NumberStyles.None, CultureInfo.InvariantCulture, out copies) || copies < 1 || copies > options.MaxCopies))
            return (null, $"份数（copies）需在 1 到 {options.MaxCopies} 之间。");

        var maxSeconds = (int)options.Windows.MaxValidity.TotalSeconds;
        var validity = options.Windows.DefaultValidity;
        if (expiresText is not null)
        {
            if (!int.TryParse(expiresText, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) || seconds < 1 || seconds > maxSeconds)
                return (null, $"有效期（expiresInSeconds）需在 1 到 {maxSeconds} 秒之间。");
            validity = TimeSpan.FromSeconds(seconds);
        }

        if (callback is not null && (!Uri.TryCreate(callback, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")))
            return (null, "回调地址（callbackUrl）必须是 http 或 https 的完整地址。");

        var now = time.GetUtcNow();
        var info = new JobInfo(Guid.NewGuid().ToString("N"), requestId, deviceId, JobState.Pending, copies, now, now + validity, null, null);
        var row = new JobRow(info.JobId, info.RequestId, info.DeviceId, JobState.Pending, copies, 0, callback, now, info.ExpiresAt, null, null, null,
            JsonSerializer.Serialize(info, Contracts.Json.Context.JobInfo));
        return (row, null);
    }

    /// <summary>把请求体读进内存。超过上限返回 null。</summary>
    async Task<byte[]?> ReadBodyAsync(HttpContext context, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[ChunkSize];
        int read;
        while ((read = await context.Request.Body.ReadAsync(chunk, ct)) > 0)
        {
            buffer.Write(chunk, 0, read);
            if (buffer.Length > options.MaxBodyBytes) return null;
        }
        return buffer.ToArray();
    }
}
