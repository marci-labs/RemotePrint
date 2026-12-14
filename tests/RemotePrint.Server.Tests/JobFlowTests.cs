using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using RemotePrint.Contracts;
using RemotePrint.Server.Devices;
using RemotePrint.Server.Jobs;
using RemotePrint.Server.Storage;
using RemotePrint.Testing;

namespace RemotePrint.Server.Tests;

/// <summary>从接口层面看一个作业的完整经过：受理、送达、回报、到期。</summary>
public sealed class JobFlowTests
{
    /// <summary>登记设备、让它开始领作业，然后提交一份两页的 PDF。</summary>
    static async Task<(FakeDevice Device, string JobId, byte[] Pdf)> SubmitToPollingDeviceAsync(ServerHarness server, string query)
    {
        var device = new FakeDevice(server, "PC1");
        await device.RegisterAsync();
        var polling = device.PollAsync();
        await Wait.UntilAsync(() => IsOnline(server, "PC1"), TimeSpan.FromSeconds(5), "设备没有变成在线。");

        var pdf = SamplePdf.Create();
        using var response = await server.Http.PostAsync(Routes.Jobs + query, new ByteArrayContent(pdf));
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var info = await response.Content.ReadFromJsonAsync(Json.Context.JobInfo);
        var received = await polling;
        Assert.True(received.HasJob, "设备应该从这次领作业里拿到作业。");
        Assert.Equal(info!.JobId, received.JobId);
        return (device, info.JobId, pdf);
    }

    static async Task<bool> IsOnlineAsync(ServerHarness server, string deviceId)
    {
        using var response = await server.Http.GetAsync(Routes.Devices);
        var list = await response.Content.ReadFromJsonAsync(Json.Context.DeviceListResponse);
        return list!.Devices.Any(d => d.DeviceId == deviceId);
    }

    static bool IsOnline(ServerHarness server, string deviceId) => IsOnlineAsync(server, deviceId).GetAwaiter().GetResult();

    [Fact]
    public async Task Submit_without_a_device_is_rejected_after_the_wait_and_leaves_no_job()
    {
        await using var server = await ServerHarness.StartAsync(extraArgs: QuickWindows.Args);

        var watch = Stopwatch.StartNew();
        using var response = await server.Http.PostAsync(Routes.Jobs + "?deviceId=PC1&requestId=r1", new ByteArrayContent(SamplePdf.Create()));
        var body = await response.Content.ReadFromJsonAsync(Json.Context.ErrorResponse);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(ErrorCodes.DeviceOffline, body!.Error);
        Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3));
        Assert.Null(await server.Service<Store>().FindJobByRequestIdAsync("r1", CancellationToken.None));
    }

    [Fact]
    public async Task Submit_hands_the_same_pdf_to_the_polling_device()
    {
        await using var server = await ServerHarness.StartAsync(extraArgs: QuickWindows.Args);
        var device = new FakeDevice(server, "PC1");
        await device.RegisterAsync();
        var polling = device.PollAsync();
        await Wait.UntilAsync(() => IsOnline(server, "PC1"), TimeSpan.FromSeconds(5), "设备没有变成在线。");

        var pdf = SamplePdf.Create();
        using var response = await server.Http.PostAsync(Routes.Jobs + "?deviceId=PC1&requestId=r2&copies=2&callbackUrl=http://127.0.0.1/callback",
            new ByteArrayContent(pdf));
        var info = await response.Content.ReadFromJsonAsync(Json.Context.JobInfo);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(JobState.Pending, info!.State);
        Assert.Equal(2, info.Copies);
        Assert.Equal("PC1", info.DeviceId);
        Assert.Equal("r2", info.RequestId);

        var received = await polling;
        Assert.True(received.HasJob);
        Assert.Equal(info.JobId, received.JobId);
        Assert.Equal(pdf, received.Pdf);
        Assert.Equal(2, received.Copies);
        Assert.InRange(received.ExpiresInSeconds, 3, 4);
    }

    [Fact]
    public async Task Resubmitting_the_same_request_id_returns_the_first_response_and_prints_nothing()
    {
        await using var server = await ServerHarness.StartAsync(extraArgs: QuickWindows.Args);
        var (device, jobId, pdf) = await SubmitToPollingDeviceAsync(server, "?deviceId=PC1&requestId=r3");

        // 设备此刻没有在领作业：重放不需要等设备
        var watch = Stopwatch.StartNew();
        using var replay = await server.Http.PostAsync(Routes.Jobs + "?deviceId=PC1&requestId=r3", new ByteArrayContent(pdf));
        var replayed = await replay.Content.ReadFromJsonAsync(Json.Context.JobInfo);

        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(jobId, replayed!.JobId);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), "重放不应该等设备。");

        Assert.False((await device.PollAsync()).HasJob, "同一个请求 ID 不应该再打一次。");
    }

    [Fact]
    public async Task Concurrent_submits_with_one_request_id_are_accepted_once()
    {
        await using var server = await ServerHarness.StartAsync(extraArgs: QuickWindows.Args);
        var device = new FakeDevice(server, "PC1");
        await device.RegisterAsync();
        var polling = device.PollAsync();
        await Wait.UntilAsync(() => IsOnline(server, "PC1"), TimeSpan.FromSeconds(5), "设备没有变成在线。");

        var pdf = SamplePdf.Create();
        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ =>
            server.Http.PostAsync(Routes.Jobs + "?deviceId=PC1&requestId=r4", new ByteArrayContent(pdf))));
        var statuses = responses.Select(r => r.StatusCode).ToList();

        Assert.Single(statuses, s => s == HttpStatusCode.Accepted);
        Assert.Equal(5, statuses.Count(s => s == HttpStatusCode.OK));
        Assert.True((await polling).HasJob);
        var row = await server.Service<Store>().FindJobByRequestIdAsync("r4", CancellationToken.None);
        Assert.Equal(JobState.Pending, row!.State);
        Assert.False((await device.PollAsync()).HasJob);
    }

    [Theory]
    [InlineData(JobState.Completed, null)]
    [InlineData(JobState.Failed, "打印机脱纸")]
    public async Task A_device_report_finishes_the_job(JobState reported, string? error)
    {
        await using var server = await ServerHarness.StartAsync(extraArgs: QuickWindows.Args);
        var (device, jobId, _) = await SubmitToPollingDeviceAsync(server, "?deviceId=PC1&requestId=r5");

        Assert.Equal(HttpStatusCode.OK, await device.ReportAsync(jobId, reported, error));

        var info = await device.GetJobAsync(jobId);
        Assert.Equal(reported, info!.State);
        Assert.Equal(error, info.Error);
        Assert.NotNull(info.FinishedAt);

        // 重复回报不生效，也不报错
        Assert.Equal(HttpStatusCode.OK, await device.ReportAsync(jobId, JobState.Failed, "迟到的回报"));
        Assert.Equal(reported, (await device.GetJobAsync(jobId))!.State);
        Assert.Equal(HttpStatusCode.NotFound, await device.ReportAsync("no-such-job", JobState.Completed));
    }

    [Fact]
    public async Task A_report_can_end_the_job_as_expired()
    {
        await using var server = await ServerHarness.StartAsync(extraArgs: QuickWindows.Args);
        var (device, jobId, _) = await SubmitToPollingDeviceAsync(server, "?deviceId=PC1&requestId=r6");

        await device.ReportAsync(jobId, JobState.Expired, "设备收到时作业已经过了有效期。");

        var info = await device.GetJobAsync(jobId);
        Assert.Equal(JobState.Expired, info!.State);
        Assert.Equal("设备收到时作业已经过了有效期。", info.Error);
    }

    [Fact]
    public async Task A_job_without_a_report_expires_after_validity_plus_grace()
    {
        await using var server = await ServerHarness.StartAsync(extraArgs: QuickWindows.Args);
        var (device, jobId, _) = await SubmitToPollingDeviceAsync(server, "?deviceId=PC1&requestId=r7");

        var info = await Wait.ForAsync(async () =>
        {
            var current = await device.GetJobAsync(jobId);
            return current?.State == JobState.Pending ? null : current;
        }, TimeSpan.FromSeconds(10), "作业没有到期。");

        Assert.Equal(JobState.Expired, info!.State);
        Assert.Equal("到期没有收到设备的结果。", info.Error);
    }

    [Fact]
    public async Task A_job_that_never_reached_the_device_expires_when_validity_ends()
    {
        await using var server = await ServerHarness.StartAsync(extraArgs: QuickWindows.Args);
        var devices = server.Service<DeviceDirectory>();
        var coordinator = server.Service<JobCoordinator>();

        var now = DateTimeOffset.UtcNow;
        var row = new JobRow("stuck", "r8", "PC1", JobState.Pending, 1, 10, null, now, now + TimeSpan.FromSeconds(1), null, null, null, "{}");
        Assert.True(await server.Service<Store>().TryInsertJobAsync(row, CancellationToken.None));
        var job = new Job { Row = row, Pdf = SamplePdf.Create(1) };
        coordinator.Track(job);
        devices.Enqueue("PC1", job);
        await Task.Delay(1500);

        await coordinator.SweepAsync(CancellationToken.None);

        Assert.Equal(JobState.Expired, job.Snapshot().State);
        Assert.Equal("到期前没有送到设备。", job.Snapshot().Error);
        Assert.Equal(JobState.Expired, (await server.Service<Store>().FindJobAsync("stuck", CancellationToken.None))!.State);
    }

    [Fact]
    public async Task Jobs_left_unfinished_by_a_restart_are_expired_on_startup()
    {
        var dataDir = Path.Combine(Path.GetTempPath(), "remoteprint-tests", Guid.NewGuid().ToString("N"));
        try
        {
            string jobId;
            await using (var first = await ServerHarness.StartAsync(dataDir, QuickWindows.Args))
            {
                var (device, id, _) = await SubmitToPollingDeviceAsync(first, "?deviceId=PC1&requestId=r9");
                jobId = id;
                Assert.Equal(JobState.Pending, (await device.GetJobAsync(jobId))!.State);
            }

            // 同一个数据目录再起一次，相当于服务重启
            await using var second = await ServerHarness.StartAsync(dataDir, QuickWindows.Args);
            var info = await new FakeDevice(second, "PC1").GetJobAsync(jobId);

            Assert.Equal(JobState.Expired, info!.State);
            Assert.Equal("服务重启时作业没有完成。", info.Error);
        }
        finally
        {
            if (Directory.Exists(dataDir)) Directory.Delete(dataDir, recursive: true);
        }
    }
}
