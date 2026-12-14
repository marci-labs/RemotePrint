using System.Globalization;
using Microsoft.AspNetCore.Http;
using RemotePrint.Contracts;
using RemotePrint.Server.Devices;
using RemotePrint.Server.Jobs;
using RemotePrint.Server.Storage;

namespace RemotePrint.Server.Api;

/// <summary>设备来领作业：把作业的 PDF 写进这条请求的响应。</summary>
public sealed class PollHandler(DeviceDirectory devices, Store store, ServerOptions options, TimeProvider time, ILogger<PollHandler> logger)
{
    const int ChunkSize = 64 * 1024;

    public async Task<IResult> HandleAsync(HttpContext context, CancellationToken ct)
    {
        var request = await Api.ReadJsonAsync<PollRequest>(context, ct);
        var deviceId = request?.DeviceId?.Trim();
        if (deviceId is null || deviceId.Length == 0) return Api.Bad("缺少设备 ID（deviceId）。");

        var session = devices.Touch(deviceId);
        var job = await devices.NextJobAsync(session, ct);
        if (job is null) return Results.NoContent();

        await store.MarkDeliveryStartedAsync(job.JobId, time.GetUtcNow(), ct);
        await WritePdfAsync(context, job, ct);
        return Results.Empty;
    }

    // 分块写并逐块看门：对端不读的时候，写满系统缓冲之后就不再有进展
    async Task WritePdfAsync(HttpContext context, Job job, CancellationToken ct)
    {
        var remaining = Math.Max(0, Math.Ceiling((job.Row.ExpiresAt - time.GetUtcNow()).TotalSeconds));
        var response = context.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = "application/pdf";
        response.ContentLength = job.Pdf.Length;
        response.Headers[Headers.JobId] = job.JobId;
        response.Headers[Headers.Copies] = job.Row.Copies.ToString(CultureInfo.InvariantCulture);
        response.Headers[Headers.ExpiresIn] = ((int)remaining).ToString(CultureInfo.InvariantCulture);
        response.Headers.CacheControl = "no-store";

        try
        {
            using var idle = new CancellationTokenSource(options.Windows.TransferIdle, time);
            using var abort = CancellationTokenSource.CreateLinkedTokenSource(ct, idle.Token);
            for (var offset = 0; offset < job.Pdf.Length; offset += ChunkSize)
            {
                await response.Body.WriteAsync(job.Pdf.AsMemory(offset, Math.Min(ChunkSize, job.Pdf.Length - offset)), abort.Token);
                idle.CancelAfter(options.Windows.TransferIdle);
            }
            await response.CompleteAsync();
            job.SetDelivered(true);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            job.SetDelivered(false);
            logger.LogInformation("作业 {JobId} 的 PDF 没有送完：{Reason}", job.JobId, ex.Message);
            context.Abort();
        }
    }
}
