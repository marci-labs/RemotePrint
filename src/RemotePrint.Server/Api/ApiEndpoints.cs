using System.Diagnostics;
using RemotePrint.Contracts;
using RemotePrint.Server.Devices;
using RemotePrint.Server.Jobs;
using RemotePrint.Server.Storage;

namespace RemotePrint.Server.Api;

/// <summary>服务端的全部接口。</summary>
public static class ApiEndpoints
{
    public static void MapRemotePrintApi(this WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            var start = Stopwatch.GetTimestamp();
            await next(context);
            var log = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("RemotePrint.Server.Http");
            log.LogInformation("{Method} {Path}{Query} -> {Status}，{Elapsed:0} ms",
                context.Request.Method, context.Request.Path, context.Request.QueryString, context.Response.StatusCode,
                Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        });

        app.MapGet(Routes.Devices, (DeviceDirectory devices) =>
            Results.Json(new DeviceListResponse(devices.OnlineSessions().Select(s => new DeviceInfo(s.DeviceId, s.DisplayName)).ToList()), Api.Json));

        app.MapPost(Routes.Jobs, async (HttpContext context, SubmitHandler handler, CancellationToken ct) => await handler.HandleAsync(context, ct));

        app.MapGet(Routes.Job("{jobId}"), async (string jobId, JobCoordinator jobs, CancellationToken ct) =>
        {
            var info = await jobs.GetAsync(jobId, ct);
            return info is null ? Api.Missing("没有这个作业。") : Results.Json(info, Api.Json);
        });

        app.MapGet(Routes.JobCallback("{jobId}"), async (string jobId, Store store, CancellationToken ct) =>
        {
            var row = await store.FindCallbackAsync(jobId, ct);
            return row is null ? Api.Missing("这个作业没有回调，或者没有这个作业。") : Results.Json(row.ToInfo(), Api.Json);
        });

        app.MapGet(Routes.Callbacks, async (HttpRequest request, Store store, CancellationToken ct) =>
        {
            string? problem = null;
            var stateText = Api.Single(request.Query, "state", ref problem);
            if (problem is not null) return Api.Bad(problem);
            if (stateText is null) return Api.Bad("缺少状态（state）：Dead 或 Pending。");
            // 已投的不在这里列：那是绝大多数，要查按作业查
            if (!Enum.TryParse<CallbackState>(stateText, ignoreCase: true, out var state) || state == CallbackState.Delivered)
                return Api.Bad("状态（state）只能是 Dead 或 Pending。");
            var rows = await store.ListCallbacksAsync(state, 100, ct);
            return Results.Json(new CallbackListResponse(rows.Select(row => row.ToInfo()).ToList()), Api.Json);
        });

        app.MapPost(Routes.ClientRegister, async (HttpContext context, DeviceDirectory devices, Store store, TimeProvider time, CancellationToken ct) =>
        {
            var request = await Api.ReadJsonAsync<RegisterRequest>(context, ct);
            if (request is null) return Api.Bad("请求体不是合法的 JSON。");
            var deviceId = request.DeviceId?.Trim();
            if (deviceId is null || deviceId.Length == 0) return Api.Bad("缺少设备 ID（deviceId）。");
            if (deviceId.Length > 200) return Api.Bad("设备 ID（deviceId）太长。");
            var name = string.IsNullOrWhiteSpace(request.DisplayName) ? deviceId : request.DisplayName.Trim();
            if (name.Length > 200) return Api.Bad("显示名称（displayName）最多 200 个字符。");

            devices.Register(deviceId, name);
            await store.UpsertDeviceAsync(deviceId, name, time.GetUtcNow(), ct);
            return Results.NoContent();
        });

        app.MapPost(Routes.ClientPoll, async (HttpContext context, PollHandler handler, CancellationToken ct) => await handler.HandleAsync(context, ct));

        app.MapPost(Routes.Report("{jobId}"), async (string jobId, HttpContext context, JobCoordinator jobs, CancellationToken ct) =>
        {
            var request = await Api.ReadJsonAsync<ReportRequest>(context, ct);
            if (request is null) return Api.Bad("请求体不是合法的 JSON。");
            if (request.State is not (JobState.Completed or JobState.Failed or JobState.Expired))
                return Api.Bad("回报的状态只能是 Completed、Failed 或 Expired。");

            var error = string.IsNullOrWhiteSpace(request.Error) ? null : request.Error.Trim();
            var verdict = await jobs.ReportAsync(jobId, request.State, error, ct);
            // 作业已经结束（比如回报重复了，或者先到了期）时回报不生效，但对设备来说这次调用是成功的
            if (verdict == ReportVerdict.NotOpen && await jobs.GetAsync(jobId, ct) is null) return Api.Missing("没有这个作业。");
            return Results.Json(new ReportResponse(verdict == ReportVerdict.Accepted), Api.Json);
        });
    }
}
