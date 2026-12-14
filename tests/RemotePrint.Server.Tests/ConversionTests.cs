using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RemotePrint.Contracts;
using RemotePrint.Server.Conversion;
using RemotePrint.Server.Storage;
using RemotePrint.Testing;

namespace RemotePrint.Server.Tests;

/// <summary>提交 Word、Excel 文档时接口的对外行为。LibreOffice 换成不启动进程的假实现，所以这些用例在哪台机器上都真实执行。</summary>
[Collection("conversion")]
public sealed class ConversionTests
{
    static Action<IServiceCollection> ReplacedBy(FakeLibreOffice fake) => services => services.AddSingleton<ILibreOffice>(fake);

    static bool IsWarmUp(ConversionPaths paths) => Path.GetFileName(paths.InputPath) == "warmup.txt";

    /// <summary>预热的工作目录也在 work 下面：断言 work 是空的之前，先等预热跑完。</summary>
    static async Task WarmUpFinishedAsync(ServerHarness server) =>
        await server.Service<DocumentConverter>().WarmUp.WaitAsync(TimeSpan.FromSeconds(60));

    static Task<HttpResponseMessage> SubmitAsync(ServerHarness server, string query, byte[] document, string? contentType = null)
    {
        var content = new ByteArrayContent(document);
        if (contentType is not null) content.Headers.ContentType = new(contentType);
        return server.Http.PostAsync(Routes.Jobs + query, content);
    }

    static async Task<ErrorResponse> ErrorOfAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadFromJsonAsync(Json.Context.ErrorResponse);
        Assert.NotNull(body);
        return body!;
    }

    [Fact]
    public async Task A_word_document_is_converted_and_the_device_gets_the_pdf_not_the_original()
    {
        var fake = new FakeLibreOffice();
        await using var server = await ServerHarness.StartAsync(ReplacedBy(fake), QuickWindows.Args);
        var device = new FakeDevice(server, "PC1");
        await using var polling = await PollingSession.StartAsync(device);
        var word = SampleDocuments.Word();
        var pdf = FakeLibreOffice.Success().Pdf!;

        using var response = await SubmitAsync(server, "?deviceId=PC1&requestId=c1&copies=2", word);
        var info = await response.Content.ReadFromJsonAsync(Json.Context.JobInfo);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(JobState.Pending, info!.State);
        var received = await polling.NextJob;
        Assert.Equal(info.JobId, received.JobId);
        Assert.Equal(pdf, received.Pdf);
        Assert.Equal(2, received.Copies);
        Assert.NotEqual(word, received.Pdf);

        // 输入按识别出的格式落在这个作业的工作目录里；转换完，PDF 的大小记在作业上，工作目录已经删掉
        var converter = server.Service<DocumentConverter>();
        var work = Path.Combine(converter.WorkDirectory, info.JobId);
        var call = Assert.Single(fake.Jobs);
        Assert.Equal(Path.Combine(work, "input.docx"), call.InputPath);
        Assert.Equal(Path.Combine(work, "out"), call.OutputDirectory);
        Assert.Equal(Path.Combine(work, "tmp"), call.TempDirectory);
        await WarmUpFinishedAsync(server);
        Assert.Empty(Directory.GetDirectories(converter.WorkDirectory));
        Assert.Equal(pdf.Length, (await server.Service<Store>().FindJobAsync(info.JobId, CancellationToken.None))!.PdfSize);

        Assert.Equal(HttpStatusCode.OK, await device.ReportAsync(info.JobId, JobState.Completed));
        Assert.Equal(JobState.Completed, (await device.GetJobAsync(info.JobId))!.State);
    }

    [Fact]
    public async Task An_excel_document_is_converted_as_excel()
    {
        var fake = new FakeLibreOffice();
        await using var server = await ServerHarness.StartAsync(ReplacedBy(fake), QuickWindows.Args);
        await using var polling = await PollingSession.StartAsync(new FakeDevice(server, "PC1"));

        using var response = await SubmitAsync(server, "?deviceId=PC1&requestId=c1x", SampleDocuments.Excel());

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("input.xlsx", Path.GetFileName(Assert.Single(fake.Jobs).InputPath));
        Assert.Equal(FakeLibreOffice.Success().Pdf, (await polling.NextJob).Pdf);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("text/plain")]
    [InlineData("application/octet-stream")]
    [InlineData("application/vnd.ms-excel")]
    [InlineData("application/pdf")]
    public async Task The_request_header_does_not_decide_the_format(string? contentType)
    {
        // 提交接口不接收文件名，请求头说什么都不算：内容是 Word 就按 Word 处理
        var fake = new FakeLibreOffice();
        await using var server = await ServerHarness.StartAsync(ReplacedBy(fake), QuickWindows.Args);
        await using var polling = await PollingSession.StartAsync(new FakeDevice(server, "PC1"));

        using var response = await SubmitAsync(server, "?deviceId=PC1&requestId=c1h", SampleDocuments.Word(), contentType);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("input.docx", Path.GetFileName(Assert.Single(fake.Jobs).InputPath));
        Assert.Equal(FakeLibreOffice.Success().Pdf, (await polling.NextJob).Pdf);
    }

    [Theory]
    [InlineData("legacy")]
    [InlineData("presentation")]
    [InlineData("text")]
    [InlineData("truncated")]
    public async Task Unsupported_documents_are_rejected_before_anything_else(string kind)
    {
        var fake = new FakeLibreOffice();
        await using var server = await ServerHarness.StartAsync(ReplacedBy(fake), QuickWindows.Args);

        // 没有设备在线：格式不对的 400 排在「等设备」前面
        using var response = await SubmitAsync(server, "?deviceId=PC1&requestId=c2", Unsupported(kind));
        var body = await ErrorOfAsync(response);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(ErrorCodes.Validation, body.Error);
        Assert.Null(body.JobId);
        Assert.Empty(fake.Jobs);
        Assert.Null(await server.Service<Store>().FindJobByRequestIdAsync("c2", CancellationToken.None));
    }

    [Fact]
    public async Task A_failed_conversion_fails_the_job_and_a_replay_does_not_convert_again()
    {
        var fake = new FakeLibreOffice { OnRun = (_, _, _) => Task.FromResult(FakeLibreOffice.Failure(1)) };
        await using var server = await ServerHarness.StartAsync(ReplacedBy(fake), QuickWindows.Args);
        var device = new FakeDevice(server, "PC1");
        string jobId;
        string message;

        await using (var polling = await PollingSession.StartAsync(device))
        {
            using var response = await SubmitAsync(server, "?deviceId=PC1&requestId=c3", SampleDocuments.DamagedWord());
            var body = await ErrorOfAsync(response);

            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            Assert.Equal(ErrorCodes.ConversionFailed, body.Error);
            Assert.False(string.IsNullOrWhiteSpace(body.Message));
            Assert.NotNull(body.JobId);
            jobId = body.JobId!;
            message = body.Message;
            Assert.False(polling.NextJob.IsCompleted, "转换失败的作业不能交给设备。");
        }

        // 设备刚才还在领作业，但积压里没有它
        Assert.False((await device.PollAsync()).HasJob);
        var job = await device.GetJobAsync(jobId);
        Assert.Equal(JobState.Failed, job!.State);
        Assert.Equal(message, job.Error);
        Assert.NotNull(job.FinishedAt);

        // 重放：不管文档换没换，都返回第一次那个作业的信息，不再转换
        using var replay = await SubmitAsync(server, "?deviceId=PC1&requestId=c3", SampleDocuments.Excel());
        var replayed = await replay.Content.ReadFromJsonAsync(Json.Context.JobInfo);

        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(jobId, replayed!.JobId);
        Assert.Equal(JobState.Failed, replayed.State);
        Assert.Equal(message, replayed.Error);
        Assert.Single(fake.Jobs);
    }

    [Fact]
    public async Task An_offline_device_rejects_word_documents_without_converting()
    {
        var fake = new FakeLibreOffice();
        await using var server = await ServerHarness.StartAsync(ReplacedBy(fake), QuickWindows.Args);

        var watch = Stopwatch.StartNew();
        using var response = await SubmitAsync(server, "?deviceId=PC1&requestId=c4", SampleDocuments.Word());
        var body = await ErrorOfAsync(response);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(ErrorCodes.DeviceOffline, body.Error);
        Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3));
        Assert.Empty(fake.Jobs);
        Assert.Null(await server.Service<Store>().FindJobByRequestIdAsync("c4", CancellationToken.None));
    }

    [Fact]
    public async Task A_device_that_disappears_during_the_conversion_does_not_get_the_job()
    {
        var gate = new TaskCompletionSource<LibreOfficeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeLibreOffice
        {
            OnRun = (paths, _, ct) => IsWarmUp(paths) ? Task.FromResult(FakeLibreOffice.Success()) : gate.Task.WaitAsync(ct),
        };
        await using var server = await ServerHarness.StartAsync(ReplacedBy(fake), QuickWindows.Args);
        var device = new FakeDevice(server, "PC1");
        // 只领一次：这一轮到期之后设备不再来领，相当于设备在转换期间掉线
        var polling = await device.GoOnlineAsync();

        var submission = SubmitAsync(server, "?deviceId=PC1&requestId=c4d", SampleDocuments.Word());
        await Wait.UntilAsync(() => fake.Jobs.Count == 1, TimeSpan.FromSeconds(5), "提交没有开始转换。");
        Assert.Equal(HttpStatusCode.NoContent, (await polling).Status);

        gate.SetResult(FakeLibreOffice.Success());
        using var response = await submission;
        var body = await ErrorOfAsync(response);

        // 转换的结果没有人领：丢弃，不建作业
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(ErrorCodes.DeviceOffline, body.Error);
        Assert.Null(body.JobId);
        Assert.Null(await server.Service<Store>().FindJobByRequestIdAsync("c4d", CancellationToken.None));
        Assert.False((await device.PollAsync()).HasJob);
    }

    [Fact]
    public async Task Two_conversions_at_the_same_time_each_get_their_own_profile()
    {
        // 共用一个配置目录时第二个转换必定失败，所以两个都成功本身就说明没有共用；这里再直接看一遍
        var fake = new FakeLibreOffice
        {
            OnRun = async (paths, _, _) => { if (!IsWarmUp(paths)) await Task.Delay(300); return FakeLibreOffice.Success(); },
        };
        await using var server = await ServerHarness.StartAsync(ReplacedBy(fake), [.. QuickWindows.Args, "--max-conversions", "2"]);
        await using var first = await PollingSession.StartAsync(new FakeDevice(server, "PC1"));
        await using var second = await PollingSession.StartAsync(new FakeDevice(server, "PC2"));

        var responses = await Task.WhenAll(
            SubmitAsync(server, "?deviceId=PC1&requestId=c5a", SampleDocuments.Word()),
            SubmitAsync(server, "?deviceId=PC2&requestId=c5b", SampleDocuments.Excel()));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Accepted, r.StatusCode));
        Assert.True((await first.NextJob).HasJob);
        Assert.True((await second.NextJob).HasJob);
        var converter = server.Service<DocumentConverter>();
        var profiles = fake.Jobs.Select(call => call.ProfileDirectory).ToList();
        Assert.Equal(2, profiles.Count);
        Assert.Equal(2, profiles.Distinct().Count());
        Assert.All(profiles, profile => Assert.StartsWith(Path.Combine(converter.RootDirectory, "profile-"), profile));
    }

    [Fact]
    public async Task When_every_slot_is_busy_the_submission_queues_and_then_fails_with_the_reason()
    {
        var gate = new TaskCompletionSource<LibreOfficeResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeLibreOffice
        {
            OnRun = (paths, _, ct) => IsWarmUp(paths) ? Task.FromResult(FakeLibreOffice.Success()) : gate.Task.WaitAsync(ct),
        };
        await using var server = await ServerHarness.StartAsync(ReplacedBy(fake),
            [.. QuickWindows.Args, "--max-conversions", "1", "--conversion-queue", "00:00:01"]);
        await using var firstDevice = await PollingSession.StartAsync(new FakeDevice(server, "PC1"));
        await using var secondDevice = await PollingSession.StartAsync(new FakeDevice(server, "PC2"));

        var first = SubmitAsync(server, "?deviceId=PC1&requestId=c6a", SampleDocuments.Word());
        await Wait.UntilAsync(() => fake.Jobs.Count == 1, TimeSpan.FromSeconds(5), "第一个提交没有开始转换。");

        var watch = Stopwatch.StartNew();
        using var queued = await SubmitAsync(server, "?deviceId=PC2&requestId=c6b", SampleDocuments.Excel());
        var body = await ErrorOfAsync(queued);

        // 唯一的槽位被第一个转换占着，第二个排了 1 秒没排上
        Assert.Equal(HttpStatusCode.UnprocessableEntity, queued.StatusCode);
        Assert.Equal(ErrorCodes.ConversionFailed, body.Error);
        Assert.Contains("排队", body.Message);
        Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(4));
        Assert.Equal(JobState.Failed, (await new FakeDevice(server, "PC2").GetJobAsync(body.JobId!))!.State);

        gate.SetResult(FakeLibreOffice.Success());
        using var accepted = await first;
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        Assert.True((await firstDevice.NextJob).HasJob);
        Assert.False(secondDevice.NextJob.IsCompleted);
        Assert.Single(fake.Jobs);
    }

    [Fact]
    public async Task A_conversion_that_exceeds_the_timeout_fails_and_the_next_one_still_works()
    {
        var jobs = 0;
        var fake = new FakeLibreOffice
        {
            // 假实现到了超时才收场：真实现要等到这时候结束进程树才返回
            OnRun = async (paths, timeout, ct) =>
            {
                if (IsWarmUp(paths) || Interlocked.Increment(ref jobs) > 1) return FakeLibreOffice.Success();
                await Task.Delay(timeout, ct);
                return FakeLibreOffice.TimedOut();
            },
        };
        await using var server = await ServerHarness.StartAsync(ReplacedBy(fake), [.. QuickWindows.Args, "--conversion-timeout", "00:00:01"]);
        var device = new FakeDevice(server, "PC1");
        var converter = server.Service<DocumentConverter>();
        string jobId;

        await using (var polling = await PollingSession.StartAsync(device))
        {
            var watch = Stopwatch.StartNew();
            using var response = await SubmitAsync(server, "?deviceId=PC1&requestId=c7a", SampleDocuments.Word());
            var body = await ErrorOfAsync(response);

            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            Assert.Equal(ErrorCodes.ConversionFailed, body.Error);
            Assert.Contains("强制结束", body.Message);
            Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(4));
            jobId = body.JobId!;
            Assert.Equal(JobState.Failed, (await device.GetJobAsync(jobId))!.State);
            Assert.False(polling.NextJob.IsCompleted);
        }

        // 超时那次的临时文件也清掉了
        await WarmUpFinishedAsync(server);
        Assert.Empty(Directory.GetDirectories(converter.WorkDirectory));

        await using (var again = await PollingSession.StartAsync(device))
        {
            using var next = await SubmitAsync(server, "?deviceId=PC1&requestId=c7b", SampleDocuments.Excel());
            Assert.Equal(HttpStatusCode.Accepted, next.StatusCode);
            Assert.Equal(FakeLibreOffice.Success().Pdf, (await again.NextJob).Pdf);
        }
    }

    [Fact]
    public async Task Without_libreoffice_the_server_starts_pdf_jobs_work_and_conversions_say_why()
    {
        var missing = Path.Combine(Path.GetTempPath(), "remoteprint-tests", Guid.NewGuid().ToString("N"), "no-such", "soffice.com");
        await using var server = await ServerHarness.StartAsync(extraArgs: [.. QuickWindows.Args, "--libreoffice", missing]);
        var device = new FakeDevice(server, "PC1");

        await using (var polling = await PollingSession.StartAsync(device))
        {
            using var pdf = await SubmitAsync(server, "?deviceId=PC1&requestId=c8a", SamplePdf.Create());
            Assert.Equal(HttpStatusCode.Accepted, pdf.StatusCode);
            Assert.Equal(SamplePdf.Create(), (await polling.NextJob).Pdf);
        }

        string jobId;
        await using (var polling = await PollingSession.StartAsync(device))
        {
            using var word = await SubmitAsync(server, "?deviceId=PC1&requestId=c8b", SampleDocuments.Word());
            var body = await ErrorOfAsync(word);

            Assert.Equal(HttpStatusCode.UnprocessableEntity, word.StatusCode);
            Assert.Equal(ErrorCodes.ConversionFailed, body.Error);
            Assert.Contains(missing, body.Message);
            Assert.Contains("LibreOffice", body.Message);
            jobId = body.JobId!;
            Assert.False(polling.NextJob.IsCompleted);
        }

        Assert.Equal(JobState.Failed, (await device.GetJobAsync(jobId))!.State);
        var log = server.LogText();
        Assert.Contains("ERR Server.Conversion.DocumentConverter: 找不到 LibreOffice", log);
        Assert.Contains($"ERR Server.Conversion.DocumentConverter: 作业 {jobId} 文档转换失败", log);
        Assert.Contains(missing, log);
    }

    [Fact]
    public async Task The_default_conversion_count_is_half_the_logical_cores_between_two_and_five()
    {
        var expected = Math.Clamp(Environment.ProcessorCount / 2, 2, 5);
        var fake = new FakeLibreOffice();

        await using var server = await ServerHarness.StartAsync(ReplacedBy(fake), QuickWindows.Args);

        var converter = server.Service<DocumentConverter>();
        Assert.Equal(expected, converter.SlotCount);
        Assert.Equal(Enumerable.Range(1, expected).Select(i => Path.Combine(converter.RootDirectory, $"profile-{i}")), converter.ProfileDirectories());
        Assert.All(converter.ProfileDirectories(), profile => Assert.True(Directory.Exists(profile), profile));
        Assert.Contains($"并发 {expected} 个（CPU 逻辑核心 {Environment.ProcessorCount} 个）", server.LogText());
        await converter.WarmUp.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(expected, fake.WarmUps.Count);
    }

    [Fact]
    public async Task The_conversion_count_can_be_set_explicitly()
    {
        await using var server = await ServerHarness.StartAsync(ReplacedBy(new FakeLibreOffice()), [.. QuickWindows.Args, "--max-conversions", "3"]);

        var converter = server.Service<DocumentConverter>();
        Assert.Equal(3, converter.SlotCount);
        Assert.Contains("并发 3 个", server.LogText());
    }

    [Fact]
    public async Task Invalid_conversion_settings_stop_the_server_from_starting()
    {
        string[][] cases =
        [
            ["--conversion-timeout", "00:00:00"],
            ["--conversion-queue", "-00:00:05"],
            ["--max-conversions", "99"],
            ["--max-conversions", "-5"],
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
                for (var attempt = 0; attempt < 10 && Directory.Exists(directory); attempt++)
                {
                    try { Directory.Delete(directory, recursive: true); }
                    catch (IOException) when (attempt < 9) { await Task.Delay(200); }
                }
            }
        }
    }

    [Fact]
    public async Task Warm_up_runs_one_empty_conversion_per_profile_in_the_background()
    {
        var fake = new FakeLibreOffice
        {
            // 空转换慢一些，好在它还在跑的时候提交作业
            OnRun = async (paths, _, ct) =>
            {
                if (IsWarmUp(paths)) await Task.Delay(1500, ct);
                return FakeLibreOffice.Success();
            },
        };
        await using var server = await ServerHarness.StartAsync(ReplacedBy(fake), QuickWindows.Args);
        var converter = server.Service<DocumentConverter>();
        var started = DateTimeOffset.UtcNow;
        var device = new FakeDevice(server, "PC1");

        // 预热期间：PDF 和 docx 都照常受理
        await using (var polling = await PollingSession.StartAsync(device))
        {
            using var pdf = await SubmitAsync(server, "?deviceId=PC1&requestId=c9a", SamplePdf.Create());
            Assert.Equal(HttpStatusCode.Accepted, pdf.StatusCode);
            Assert.Equal(SamplePdf.Create(), (await polling.NextJob).Pdf);
        }

        await using (var polling = await PollingSession.StartAsync(device))
        {
            using var word = await SubmitAsync(server, "?deviceId=PC1&requestId=c9b", SampleDocuments.Word());
            Assert.Equal(HttpStatusCode.Accepted, word.StatusCode);
            Assert.Equal(FakeLibreOffice.Success().Pdf, (await polling.NextJob).Pdf);
        }
        Assert.False(converter.WarmUp.IsCompleted, "两个作业都受理完了，预热应该还在后台跑。");

        await converter.WarmUp.WaitAsync(TimeSpan.FromSeconds(60));

        var records = converter.WarmUps;
        Assert.Equal(Enumerable.Range(1, converter.SlotCount), records.Select(r => r.Slot));
        Assert.All(records, r => Assert.True(r.Success, r.Reason));
        Assert.All(records, r => Assert.True(r.FinishedAt >= started));
        Assert.Equal(converter.SlotCount, fake.WarmUps.Count);
        Assert.Equal(fake.WarmUps.Count, fake.WarmUps.Select(call => call.ProfileDirectory).Distinct().Count());
        Assert.Single(fake.Jobs);
        Assert.Contains($"预热完成：{converter.SlotCount} 个配置目录", server.LogText());
        Assert.Empty(Directory.GetDirectories(converter.WorkDirectory));
    }

    [Fact]
    public async Task Files_left_by_the_previous_run_are_removed_and_profiles_are_kept()
    {
        var dataDir = Path.Combine(Path.GetTempPath(), "remoteprint-tests", Guid.NewGuid().ToString("N"));
        try
        {
            string profile;
            DateTime created;
            await using (var first = await ServerHarness.StartAsync(dataDir, ReplacedBy(new FakeLibreOffice()), QuickWindows.Args))
            {
                var device = new FakeDevice(first, "PC1");
                await using (var polling = await PollingSession.StartAsync(device))
                {
                    using var response = await SubmitAsync(first, "?deviceId=PC1&requestId=c10", SampleDocuments.Word());
                    Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
                    Assert.Equal(FakeLibreOffice.Success().Pdf, (await polling.NextJob).Pdf);
                }
                await WarmUpFinishedAsync(first);
                var converter = first.Service<DocumentConverter>();
                Assert.Empty(Directory.GetDirectories(converter.WorkDirectory));

                // 模拟上次运行被强行打断：工作目录里留下输入、输出和临时文件
                var left = Path.Combine(converter.WorkDirectory, "left-behind");
                Directory.CreateDirectory(Path.Combine(left, "out"));
                Directory.CreateDirectory(Path.Combine(left, "tmp"));
                File.WriteAllBytes(Path.Combine(left, "input.docx"), SampleDocuments.Word());
                File.WriteAllBytes(Path.Combine(left, "out", "input.pdf"), SamplePdf.Create());
                profile = converter.ProfileDirectories()[0];
                created = Directory.GetCreationTimeUtc(profile);
            }

            // 同一个数据目录再起一次，相当于服务重启
            await using var second = await ServerHarness.StartAsync(dataDir, ReplacedBy(new FakeLibreOffice()), QuickWindows.Args);
            var again = second.Service<DocumentConverter>();

            await WarmUpFinishedAsync(second);
            Assert.Empty(Directory.GetDirectories(again.WorkDirectory));
            Assert.Equal(created, Directory.GetCreationTimeUtc(again.ProfileDirectories()[0]));
            var documents = Directory.EnumerateFiles(dataDir, "*", SearchOption.AllDirectories)
                .Where(file => Path.GetExtension(file).ToLowerInvariant() is ".docx" or ".xlsx" or ".pdf");
            Assert.Empty(documents);
        }
        finally
        {
            if (Directory.Exists(dataDir)) Directory.Delete(dataDir, recursive: true);
        }
    }

    [Fact]
    public async Task Stopping_the_server_ends_running_conversions_before_it_is_stopped()
    {
        // 像真实现一样：到服务停止的时候才收场
        var fake = new FakeLibreOffice
        {
            OnRun = (paths, _, ct) => IsWarmUp(paths)
                ? Task.FromResult(FakeLibreOffice.Success())
                : NeverFinishesAsync(ct),
        };
        var dataDir = Path.Combine(Path.GetTempPath(), "remoteprint-tests", Guid.NewGuid().ToString("N"));
        var server = await ServerHarness.StartAsync(dataDir, ReplacedBy(fake), QuickWindows.Args);
        var disposed = false;
        try
        {
            var work = server.Service<DocumentConverter>().WorkDirectory;
            var device = new FakeDevice(server, "PC1");
            var polling = await device.GoOnlineAsync();
            var submission = SubmitAsync(server, "?deviceId=PC1&requestId=c11", SampleDocuments.Word());
            await Wait.UntilAsync(() => JobDirectories(work).Length == 1, TimeSpan.FromSeconds(5), "转换的工作目录没有建出来。");

            var watch = Stopwatch.StartNew();
            await server.DisposeAsync();
            disposed = true;

            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"停止服务等了 {watch.Elapsed.TotalSeconds:0.0} 秒。");
            // 停完之后：在跑的转换被收掉，它的工作目录也删了
            Assert.Empty(JobDirectories(work));
            // 服务停了，提交和领作业的请求都半路断开；把它们的结局看一眼，免得留成没人观察的异常
            try { using var response = await submission; }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or ObjectDisposedException) { }
            try { await polling; }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or ObjectDisposedException) { }
        }
        finally
        {
            if (!disposed) await server.DisposeAsync();
            if (Directory.Exists(dataDir)) Directory.Delete(dataDir, recursive: true);
        }
    }

    static async Task<LibreOfficeResult> NeverFinishesAsync(CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        return FakeLibreOffice.Failure();
    }

    /// <summary>work 下面属于作业的目录，不含预热的。</summary>
    static string[] JobDirectories(string work) => Directory.Exists(work)
        ? Directory.GetDirectories(work).Where(path => !Path.GetFileName(path).StartsWith("warmup-", StringComparison.Ordinal)).ToArray()
        : [];

    static byte[] Unsupported(string kind) => kind switch
    {
        "legacy" => SampleDocuments.LegacyOffice(),
        "presentation" => SampleDocuments.OtherPackage(),
        "text" => "hello"u8.ToArray(),
        _ => SampleDocuments.TruncatedWord(),
    };
}
