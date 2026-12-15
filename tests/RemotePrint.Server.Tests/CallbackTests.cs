using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RemotePrint.Contracts;
using RemotePrint.Server.Callbacks;
using RemotePrint.Server.Conversion;
using RemotePrint.Server.Maintenance;
using RemotePrint.Server.Storage;
using RemotePrint.Testing;

namespace RemotePrint.Server.Tests;

/// <summary>作业进入终态之后的回调：发什么、没发成怎么办、重启之后怎么样、怎么查。</summary>
public sealed class CallbackTests
{
    // 回调在后台投递，留出首次投递加上几次重试的余量
    static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    static readonly TimeSpan Quick = TimeSpan.FromMilliseconds(300);

    /// <summary>把重试的间隔改短：参数是第 1 到第 4 次投递失败之后各隔多久。</summary>
    static Action<IServiceCollection> Retries(params TimeSpan[] delays) => services =>
        services.PostConfigure<ServerOptions>(o => o.Callback.RetryDelays = delays);

    static Task<HttpResponseMessage> SubmitAsync(ServerHarness server, string requestId, string? callbackUrl = null, string extraQuery = "")
    {
        var query = "?deviceId=PC1&requestId=" + requestId + extraQuery;
        if (callbackUrl is not null) query += "&callbackUrl=" + Uri.EscapeDataString(callbackUrl);
        return server.Http.PostAsync(Routes.Jobs + query, new ByteArrayContent(SamplePdf.Create()));
    }

    /// <summary>设备在线时提交，返回作业 ID。作业已经交给了设备。</summary>
    static async Task<string> SubmitToPollingDeviceAsync(ServerHarness server, string requestId, string? callbackUrl = null, string extraQuery = "")
    {
        using var response = await SubmitAsync(server, requestId, callbackUrl, extraQuery);
        response.EnsureSuccessStatusCode();
        var info = await response.Content.ReadFromJsonAsync(Json.Context.JobInfo);
        return info!.JobId;
    }

    /// <summary>提交一个作业，让设备回报，作业就此结束。</summary>
    static async Task<string> EndJobAsync(ServerHarness server, string requestId, string? callbackUrl, JobState state, string? error = null)
    {
        await using var polling = await PollingSession.StartAsync(new FakeDevice(server, "PC1"));
        var jobId = await SubmitToPollingDeviceAsync(server, requestId, callbackUrl);
        await polling.NextJob;
        Assert.Equal(HttpStatusCode.OK, await new FakeDevice(server, "PC1").ReportAsync(jobId, state, error));
        return jobId;
    }

    static async Task<CallbackInfo?> CallbackAsync(ServerHarness server, string jobId)
    {
        using var response = await server.Http.GetAsync(Routes.JobCallback(jobId));
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync(Json.Context.CallbackInfo);
    }

    /// <summary>等这个作业的回调情况满足条件。超时算失败，报出当时的状态和次数。</summary>
    static async Task<CallbackInfo> UntilAsync(ServerHarness server, string jobId, Func<CallbackInfo?, bool> done)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (true)
        {
            var info = await CallbackAsync(server, jobId);
            if (done(info)) return info!;
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"作业 {jobId} 的回调没有等到要的状态：现在是 {info?.State}，投了 {info?.Attempts} 次，上次的原因是「{info?.LastError}」。");
            await Task.Delay(100);
        }
    }

    static JobRow NewJob(string requestId, DateTimeOffset createdAt, JobState state, string? callbackUrl = null)
    {
        DateTimeOffset? finished = state == JobState.Pending ? null : createdAt.AddSeconds(1);
        var info = new JobInfo(Guid.NewGuid().ToString("N"), requestId, "PC1", state, 1, createdAt, createdAt.AddMinutes(1), finished, null);
        return new JobRow(info.JobId, info.RequestId, info.DeviceId, state, 1, 100, callbackUrl, createdAt, info.ExpiresAt, null, finished, null,
            JsonSerializer.Serialize(info, Json.Context.JobInfo));
    }

    static CallbackRow Delivered(JobRow job, DateTimeOffset at) =>
        CallbackRow.For(job, job.State, null, at)! with { State = CallbackState.Delivered, Attempts = 1, DeliveredAt = at };

    [Fact]
    public async Task A_completed_job_is_delivered_once_with_the_same_information_as_the_query()
    {
        var sink = await CallbackSink.StartAsync();
        await using var receiver = sink;
        await using var server = await ServerHarness.StartAsync(extraArgs: QuickWindows.Args);
        var jobId = await EndJobAsync(server, "cb1", sink.Url, JobState.Completed);

        var callback = await sink.NextAsync(0, Wait);

        Assert.Equal(jobId, callback.JobId);
        Assert.Equal(await new FakeDevice(server, "PC1").GetJobAsync(jobId), callback.Info);
        // 投成了就不再发
        Assert.Equal(0, await sink.CountAfterAsync(TimeSpan.FromSeconds(1.5)));
        var status = await CallbackAsync(server, jobId);
        Assert.Equal(CallbackState.Delivered, status!.State);
        Assert.Equal(1, status.Attempts);
        Assert.Equal(sink.Url, status.Url);
        Assert.Null(status.NextAttemptAt);
        Assert.Null(status.LastError);
        Assert.NotNull(status.DeliveredAt);
    }

    [Fact]
    public async Task A_failed_job_is_delivered_with_the_reason()
    {
        var sink = await CallbackSink.StartAsync();
        await using var receiver = sink;
        await using var server = await ServerHarness.StartAsync(extraArgs: QuickWindows.Args);
        var jobId = await EndJobAsync(server, "cb2", sink.Url, JobState.Failed, "找不到打印机「标签机」。");

        var callback = await sink.NextAsync(0, Wait);

        Assert.Equal(jobId, callback.JobId);
        Assert.Equal(JobState.Failed, callback.Info.State);
        Assert.Equal("找不到打印机「标签机」。", callback.Info.Error);
    }

    [Fact]
    public async Task An_expired_job_is_delivered()
    {
        var sink = await CallbackSink.StartAsync();
        await using var receiver = sink;
        await using var server = await ServerHarness.StartAsync(extraArgs: QuickWindows.Args);
        await using var polling = await PollingSession.StartAsync(new FakeDevice(server, "PC1"));
        // 设备领了作业却一直不回报：有效期 1 秒，宽限期 1 秒
        var jobId = await SubmitToPollingDeviceAsync(server, "cb3", sink.Url, "&expiresInSeconds=1");
        await polling.NextJob;

        var callback = await sink.NextAsync(0, Wait);

        Assert.Equal(jobId, callback.JobId);
        Assert.Equal(JobState.Expired, callback.Info.State);
        Assert.Equal("到期没有收到设备的结果。", callback.Info.Error);
    }

    [Fact]
    public async Task A_conversion_failure_is_delivered_too()
    {
        var sink = await CallbackSink.StartAsync();
        await using var receiver = sink;
        var fake = new FakeLibreOffice { OnRun = (_, _, _) => Task.FromResult(FakeLibreOffice.Failure(1)) };
        await using var server = await ServerHarness.StartAsync(services => services.AddSingleton<ILibreOffice>(fake), QuickWindows.Args);
        await using var polling = await PollingSession.StartAsync(new FakeDevice(server, "PC1"));
        using var response = await server.Http.PostAsync(
            Routes.Jobs + "?deviceId=PC1&requestId=cb4&callbackUrl=" + Uri.EscapeDataString(sink.Url), new ByteArrayContent(SampleDocuments.Word()));
        var error = await response.Content.ReadFromJsonAsync(Json.Context.ErrorResponse);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        // 作业一建立就是终态，回调可能赶在提交接口返回之前发出去：这里只看它到了没有
        var callback = await sink.NextAsync(0, Wait);
        Assert.Equal(error!.JobId, callback.JobId);
        Assert.Equal(JobState.Failed, callback.Info.State);
        Assert.Equal(error.Message, callback.Info.Error);
        Assert.Equal(1, (await UntilAsync(server, error.JobId!, s => s?.State == CallbackState.Delivered)).Attempts);
    }

    [Fact]
    public async Task Jobs_interrupted_by_a_restart_are_delivered_as_expired_after_the_restart()
    {
        var sink = await CallbackSink.StartAsync();
        await using var receiver = sink;
        var dataDir = Path.Combine(Path.GetTempPath(), "remoteprint-tests", Guid.NewGuid().ToString("N"));
        try
        {
            string jobId;
            await using (var first = await ServerHarness.StartAsync(dataDir, QuickWindows.Args))
            {
                await using var polling = await PollingSession.StartAsync(new FakeDevice(first, "PC1"));
                // 设备领了作业，还没回报服务端就停了
                jobId = await SubmitToPollingDeviceAsync(first, "cb5", sink.Url);
                await polling.NextJob;
            }

            await using var second = await ServerHarness.StartAsync(dataDir, QuickWindows.Args);
            var callback = await sink.NextAsync(0, Wait);

            Assert.Equal(jobId, callback.JobId);
            Assert.Equal(JobState.Expired, callback.Info.State);
            Assert.Equal("服务重启时作业没有完成。", callback.Info.Error);
            Assert.Equal(JobState.Expired, (await new FakeDevice(second, "PC1").GetJobAsync(jobId))!.State);
            Assert.Equal(1, (await UntilAsync(second, jobId, s => s?.State == CallbackState.Delivered)).Attempts);
        }
        finally
        {
            if (Directory.Exists(dataDir)) Directory.Delete(dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task A_job_without_a_callback_url_is_never_delivered()
    {
        var sink = await CallbackSink.StartAsync();
        await using var receiver = sink;
        await using var server = await ServerHarness.StartAsync(extraArgs: QuickWindows.Args);
        var jobId = await EndJobAsync(server, "cb6", null, JobState.Completed);
        await Task.Delay(TimeSpan.FromSeconds(1.5));

        Assert.Equal(0, sink.Count);
        Assert.Null(await CallbackAsync(server, jobId));
    }

    [Fact]
    public async Task A_receiver_that_fails_at_first_is_retried_after_the_configured_delays()
    {
        var sink = await CallbackSink.StartAsync();
        await using var receiver = sink;
        // 前两次返回 500，第三次成功
        sink.Respond = (context, attempt) =>
        {
            context.Response.StatusCode = attempt <= 2 ? StatusCodes.Status500InternalServerError : StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        };
        await using var server = await ServerHarness.StartAsync(
            Retries(TimeSpan.FromSeconds(0.5), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)), QuickWindows.Args);
        var jobId = await EndJobAsync(server, "cb7", sink.Url, JobState.Completed);

        await sink.NextAsync(0, Wait);
        // 第一次失败之后、第二次之前：待投，写着下次尝试的时间和这次失败的原因
        var pending = await UntilAsync(server, jobId, s => s?.Attempts == 1);
        Assert.Equal(CallbackState.Pending, pending.State);
        Assert.NotNull(pending.NextAttemptAt);
        Assert.Contains("HTTP 500", pending.LastError);

        var third = await sink.NextAsync(2, Wait);
        var (first, second) = (sink.All[0], sink.All[1]);
        Assert.Equal(jobId, third.JobId);
        Assert.InRange(second.At - first.At, TimeSpan.FromMilliseconds(350), TimeSpan.FromSeconds(3));
        Assert.InRange(third.At - second.At, TimeSpan.FromMilliseconds(850), TimeSpan.FromSeconds(3));

        var delivered = await UntilAsync(server, jobId, s => s?.State == CallbackState.Delivered);
        Assert.Equal(3, delivered.Attempts);
        Assert.Null(delivered.NextAttemptAt);
        Assert.Null(delivered.LastError);
        // 投成了就不再发
        Assert.Equal(0, await sink.CountAfterAsync(TimeSpan.FromSeconds(1.5)));
        Assert.Contains("第 1 次投递没有成功", server.LogText());
    }

    [Fact]
    public async Task A_receiver_that_keeps_failing_is_attempted_five_times_and_then_goes_dead()
    {
        var sink = await CallbackSink.StartAsync();
        await using var receiver = sink;
        sink.Respond = (context, _) =>
        {
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            return Task.CompletedTask;
        };
        await using var server = await ServerHarness.StartAsync(Retries(Quick, Quick, Quick, Quick), QuickWindows.Args);
        var jobId = await EndJobAsync(server, "cb8", sink.Url, JobState.Completed);

        var dead = await UntilAsync(server, jobId, s => s?.State == CallbackState.Dead);

        Assert.Equal(5, dead.Attempts);
        Assert.Null(dead.NextAttemptAt);
        Assert.Contains("HTTP 500", dead.LastError);
        // 进了死信就不再发
        Assert.Equal(0, await sink.CountAfterAsync(TimeSpan.FromSeconds(1.5)));
        Assert.Equal(5, sink.Count);
        Assert.Contains($"回调 {jobId} 投了 5 次都没有成功，不再重试", server.LogText());
    }

    [Fact]
    public async Task A_receiver_that_does_not_answer_in_time_counts_as_a_failed_attempt()
    {
        var sink = await CallbackSink.StartAsync();
        await using var receiver = sink;
        sink.Respond = async (context, _) =>
        {
            try { await Task.Delay(TimeSpan.FromSeconds(30), context.RequestAborted); }
            catch (OperationCanceledException) { }
        };
        await using var server = await ServerHarness.StartAsync(Retries(Quick, Quick, Quick, Quick), [.. QuickWindows.Args, "--callback-timeout", "00:00:00.5"]);
        var jobId = await EndJobAsync(server, "cb9", sink.Url, JobState.Completed);

        var dead = await UntilAsync(server, jobId, s => s?.State == CallbackState.Dead);

        Assert.Equal(5, dead.Attempts);
        Assert.Contains("0.5 秒内没有响应", dead.LastError);
    }

    [Fact]
    public async Task A_receiver_that_cannot_be_reached_is_a_failed_attempt_and_says_so()
    {
        // 1 号端口上没有人听。Windows 要过两秒左右才报告连不上，所以用的是默认的超时和重试间隔
        await using var server = await ServerHarness.StartAsync(extraArgs: QuickWindows.Args);
        var jobId = await EndJobAsync(server, "cb16", "http://127.0.0.1:1/print/done", JobState.Completed);

        var pending = await UntilAsync(server, jobId, s => s?.Attempts == 1);

        Assert.Equal(CallbackState.Pending, pending.State);
        Assert.Contains("连不上接收方", pending.LastError);
        Assert.True(pending.NextAttemptAt >= DateTimeOffset.UtcNow.AddSeconds(20), "默认的下一次重试在 30 秒之后。");
    }

    [Fact]
    public async Task Retries_continue_after_a_restart_with_the_attempts_counted_so_far()
    {
        var sink = await CallbackSink.StartAsync();
        await using var receiver = sink;
        // 第一次失败，第二次排在 3 秒之后
        sink.Respond = (context, attempt) =>
        {
            context.Response.StatusCode = attempt == 1 ? StatusCodes.Status500InternalServerError : StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        };
        var retries = Retries(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        var dataDir = Path.Combine(Path.GetTempPath(), "remoteprint-tests", Guid.NewGuid().ToString("N"));
        try
        {
            string jobId;
            await using (var first = await ServerHarness.StartAsync(dataDir, retries, QuickWindows.Args))
            {
                jobId = await EndJobAsync(first, "cb10", sink.Url, JobState.Completed);
                // 赶在第二次之前把服务端停掉
                await UntilAsync(first, jobId, s => s?.Attempts == 1);
            }

            await using var second = await ServerHarness.StartAsync(dataDir, retries, QuickWindows.Args);
            var callback = await sink.NextAsync(1, Wait);

            Assert.Equal(jobId, callback.JobId);
            // 次数接着算，没有从头来
            Assert.Equal(2, (await UntilAsync(second, jobId, s => s?.State == CallbackState.Delivered)).Attempts);
        }
        finally
        {
            if (Directory.Exists(dataDir)) Directory.Delete(dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task Callbacks_due_at_the_same_time_are_delivered_side_by_side()
    {
        var sink = await CallbackSink.StartAsync();
        await using var receiver = sink;
        // 接收方每个回调都故意慢 2 秒。6 个回调同时到期，同一时间最多投 4 个：分两轮，大约 4 秒；一个挨一个投要 12 秒
        sink.Respond = async (context, _) =>
        {
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            await Task.Delay(TimeSpan.FromSeconds(2));
        };
        await using var server = await ServerHarness.StartAsync(extraArgs: QuickWindows.Args);
        var now = DateTimeOffset.UtcNow;
        var jobs = Enumerable.Range(0, 6).Select(i => NewJob("cb15-" + i, now, JobState.Completed, sink.Url)).ToList();
        foreach (var job in jobs)
        {
            Assert.True(await server.Service<Store>().TryInsertJobAsync(job, CallbackRow.For(job, JobState.Completed, null, now), CancellationToken.None));
        }

        await sink.NextAsync(5, TimeSpan.FromSeconds(20));

        Assert.Equal(6, sink.Count);
        // 投递器发现它们要一点时间，之后第一轮 2 秒、第二轮再 2 秒
        Assert.True(sink.All[5].At - sink.All[0].At < TimeSpan.FromSeconds(8), "6 个回调应该并排投，在 8 秒内都投到。");
        Assert.Equal(jobs.Select(job => job.JobId).Order(), sink.All.Select(c => c.JobId).Order());
    }

    [Fact]
    public async Task A_snapshot_taken_before_the_callback_was_delivered_does_not_send_it_again()
    {
        var sink = await CallbackSink.StartAsync();
        await using var receiver = sink;
        await using var server = await ServerHarness.StartAsync(extraArgs: QuickWindows.Args);
        var now = DateTimeOffset.UtcNow;
        var job = NewJob("cb17", now, JobState.Completed, sink.Url);
        var ct = CancellationToken.None;
        var store = server.Service<Store>();
        // 库里这条已经投成了。手上的快照是它还没投的时候读出来的，比如拿着它在排队等名额的这会儿，另一路把它投完了
        Assert.True(await store.TryInsertJobAsync(job, Delivered(job, now), ct));

        await server.Service<CallbackDispatcher>().DeliverAsync(CallbackRow.For(job, JobState.Completed, null, now)!, ct);

        Assert.Equal(0, sink.Count);
        var current = await store.FindCallbackAsync(job.JobId, ct);
        Assert.Equal(CallbackState.Delivered, current!.State);
        Assert.Equal(1, current.Attempts);
    }

    [Fact]
    public async Task A_snapshot_taken_before_the_callback_was_rescheduled_waits_for_the_new_time()
    {
        var sink = await CallbackSink.StartAsync();
        await using var receiver = sink;
        await using var server = await ServerHarness.StartAsync(extraArgs: QuickWindows.Args);
        var now = DateTimeOffset.UtcNow;
        var job = NewJob("cb18", now, JobState.Completed, sink.Url);
        var ct = CancellationToken.None;
        var store = server.Service<Store>();
        // 库里这条投过一次没投成，排到了一小时以后。手上的快照还是它第一次投之前的样子
        var waiting = CallbackRow.For(job, JobState.Completed, null, now)! with { Attempts = 1, NextAttemptAt = now.AddHours(1), LastError = "接收方返回 HTTP 500" };
        Assert.True(await store.TryInsertJobAsync(job, waiting, ct));

        await server.Service<CallbackDispatcher>().DeliverAsync(CallbackRow.For(job, JobState.Completed, null, now)!, ct);

        Assert.Equal(0, sink.Count);
        var current = await store.FindCallbackAsync(job.JobId, ct);
        Assert.Equal(CallbackState.Pending, current!.State);
        Assert.Equal(1, current.Attempts);
        Assert.Equal(now.AddHours(1), current.NextAttemptAt);
    }

    [Fact]
    public async Task Dead_and_pending_callbacks_can_be_listed_and_other_states_are_rejected()
    {
        var sink = await CallbackSink.StartAsync();
        await using var receiver = sink;
        sink.Respond = (context, _) =>
        {
            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            return Task.CompletedTask;
        };
        await using var server = await ServerHarness.StartAsync(Retries(Quick, Quick, Quick, Quick), [.. QuickWindows.Args, "--callback-timeout", "00:00:00.5"]);
        var first = await EndJobAsync(server, "cb11", sink.Url, JobState.Completed);
        // 等第一个进了死信再提交第二个：列表按最后更新的时间从新到旧，这样先后是确定的
        await UntilAsync(server, first, s => s?.State == CallbackState.Dead);
        var second = await EndJobAsync(server, "cb12", sink.Url, JobState.Completed);
        var plain = await EndJobAsync(server, "cb14", null, JobState.Completed);
        // 一条还在待投的：下一次尝试排在很久之后，投递器不会去碰它
        var waiting = NewJob("cb13", DateTimeOffset.UtcNow, JobState.Completed, "http://127.0.0.1/done");
        Assert.True(await server.Service<Store>().TryInsertJobAsync(waiting,
            CallbackRow.For(waiting, JobState.Completed, null, waiting.CreatedAt)! with { NextAttemptAt = DateTimeOffset.UtcNow.AddHours(1) },
            CancellationToken.None));

        var dead = await UntilAsync(server, second, s => s?.State == CallbackState.Dead);
        Assert.Equal(CallbackState.Dead, (await CallbackAsync(server, first))!.State);

        // 按作业查：没有回调的作业和不存在的作业都是 404
        Assert.Equal(HttpStatusCode.NotFound, (await server.Http.GetAsync(Routes.JobCallback(plain))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await server.Http.GetAsync(Routes.JobCallback("no-such-job"))).StatusCode);

        // 列死信和待投，最近更新过的在前面
        using var deadList = await server.Http.GetAsync(Routes.Callbacks + "?state=Dead");
        var deadInfos = (await deadList.Content.ReadFromJsonAsync(Json.Context.CallbackListResponse))!.Callbacks;
        using var pendingList = await server.Http.GetAsync(Routes.Callbacks + "?state=pending");
        var pendingInfos = (await pendingList.Content.ReadFromJsonAsync(Json.Context.CallbackListResponse))!.Callbacks;
        Assert.Equal(new[] { second, first }, deadInfos.Select(c => c.JobId).ToArray());
        Assert.Equal(new[] { waiting.JobId }, pendingInfos.Select(c => c.JobId).ToArray());
        Assert.Equal(dead.Attempts, deadInfos[0].Attempts);

        // 已投的不在这里列；其它取值和缺省都是 400
        foreach (var query in new[] { "?state=Delivered", "?state=Everything", "", "?state=Dead&state=Pending" })
        {
            using var bad = await server.Http.GetAsync(Routes.Callbacks + query);
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        }
    }

    [Fact]
    public async Task Job_records_older_than_the_retention_are_removed_unless_their_callback_is_still_pending()
    {
        await using var server = await ServerHarness.StartAsync(extraArgs: QuickWindows.Args);
        var store = server.Service<Store>();
        var ct = CancellationToken.None;
        var now = DateTimeOffset.UtcNow;
        var old = now.AddDays(-8);

        // 建立时间在 8 天前的三种作业，和一个新作业
        var plain = NewJob("old-plain", old, JobState.Completed);
        var delivered = NewJob("old-delivered", old, JobState.Completed, "http://127.0.0.1/done");
        var waiting = NewJob("old-waiting", old, JobState.Completed, "http://127.0.0.1/done");
        var fresh = NewJob("new-delivered", now, JobState.Completed, "http://127.0.0.1/done");
        Assert.True(await store.TryInsertJobAsync(plain, ct));
        Assert.True(await store.TryInsertJobAsync(delivered, Delivered(delivered, old), ct));
        Assert.True(await store.TryInsertJobAsync(waiting, CallbackRow.For(waiting, JobState.Completed, null, old), ct));
        Assert.True(await store.TryInsertJobAsync(fresh, Delivered(fresh, now), ct));

        var removed = await server.Service<MaintenanceService>().CleanupAsync(now, ct);

        Assert.Equal(2, removed);
        Assert.Null(await store.FindJobByRequestIdAsync("old-plain", ct));
        Assert.Null(await store.FindJobByRequestIdAsync("old-delivered", ct));
        Assert.Null(await store.FindCallbackAsync(delivered.JobId, ct));
        // 回调还在待投的作业记录不清；新作业不动
        Assert.NotNull(await store.FindJobByRequestIdAsync("old-waiting", ct));
        Assert.NotNull(await store.FindCallbackAsync(waiting.JobId, ct));
        Assert.NotNull(await store.FindJobByRequestIdAsync("new-delivered", ct));
        Assert.NotNull(await store.FindCallbackAsync(fresh.JobId, ct));
        Assert.Contains("清理了 2 条建立时间超过 7 天的作业记录", server.LogText());

        // 清掉之后旧作业查不到，同一个请求 ID 再提交就是一个新作业
        Assert.Equal(HttpStatusCode.NotFound, (await server.Http.GetAsync(Routes.Job(plain.JobId))).StatusCode);
        await using var polling = await PollingSession.StartAsync(new FakeDevice(server, "PC1"));
        var again = await SubmitToPollingDeviceAsync(server, "old-plain");
        await polling.NextJob;

        Assert.NotEqual(plain.JobId, again);
    }

    [Fact]
    public void The_defaults_are_the_documented_schedule()
    {
        // 这些默认值写在设计文档、部署文档和 CHANGELOG 里，要改就一起改
        var callback = new CallbackOptions();

        Assert.Equal(new[] { TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(4) }, callback.RetryDelays);
        Assert.Equal(5, callback.MaxAttempts);
        Assert.Equal(TimeSpan.FromSeconds(10), callback.Timeout);
        Assert.Equal(4, callback.Concurrency);
        Assert.Equal(TimeSpan.FromDays(7), new ServerOptions().JobRetention);
    }

    [Fact]
    public async Task The_callback_timeout_and_the_retention_can_be_set_on_the_command_line()
    {
        await using var server = await ServerHarness.StartAsync(
            extraArgs: [.. QuickWindows.Args, "--callback-timeout", "00:00:03", "--job-retention", "2.00:00:00"]);
        var options = server.Service<ServerOptions>();

        Assert.Equal(TimeSpan.FromSeconds(3), options.Callback.Timeout);
        Assert.Equal(TimeSpan.FromDays(2), options.JobRetention);
    }

    [Fact]
    public async Task Invalid_callback_and_retention_settings_stop_the_server_from_starting()
    {
        string[][] cases =
        [
            ["--callback-timeout", "00:00:00"],
            ["--job-retention", "0.12:00:00"],
            ["--job-retention", "3661.00:00:00"],
        ];
        foreach (var settings in cases)
        {
            var directory = Path.Combine(Path.GetTempPath(), "remoteprint-tests", Guid.NewGuid().ToString("N"));
            var app = RemotePrintHost.Build(["--urls", "http://127.0.0.1:0", "--data-dir", directory, .. settings]);
            try
            {
                await Assert.ThrowsAsync<OptionsValidationException>(() => app.StartAsync());
            }
            finally
            {
                await app.DisposeAsync();
                if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
            }
        }
    }
}
