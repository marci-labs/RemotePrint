using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using RemotePrint.Contracts;
using RemotePrint.Server.Conversion;
using RemotePrint.Testing;

namespace RemotePrint.Server.Tests;

/// <summary>真跑 LibreOffice 的用例。这台电脑上找不到 LibreOffice 时如实报告为跳过。</summary>
[Collection("libreoffice")]
public sealed class LibreOfficeConversionTests
{
    // 真转换要几秒，有效期给得比 QuickWindows 宽
    static readonly string[] Windows =
    [
        "--device-wait", "00:00:03",
        "--validity", "00:00:30",
        "--grace", "00:00:05",
        "--poll-timeout", "00:00:02",
        "--online-window", "00:00:03",
    ];

    // 超时要比任何一次转换都短：Linux 运行器上一页的 docx 不到半秒就转完了，所以给得很小
    static readonly string[] OneSlotWithATinyTimeout = [.. Windows, "--max-conversions", "1", "--conversion-timeout", "00:00:00.1"];
    static readonly string[] OneSlot = [.. Windows, "--max-conversions", "1"];

    static Action<IServiceCollection> RecordedBy(RecordingLibreOffice libreoffice) => services => services.AddSingleton<ILibreOffice>(libreoffice);

    static async Task<HttpResponseMessage> SubmitAsync(ServerHarness server, string query, byte[] document)
    {
        using var content = new ByteArrayContent(document);
        return await server.Http.PostAsync(Routes.Jobs + query, content);
    }

    static async Task<ErrorResponse> ErrorOfAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadFromJsonAsync(Json.Context.ErrorResponse);
        Assert.NotNull(body);
        return body!;
    }

    /// <summary>照着设计文档里的命令行手工转换一次：全新的配置目录，不经过服务端。</summary>
    static async Task<byte[]> ConvertByHandAsync(byte[] document, string extension)
    {
        var root = Path.Combine(Path.GetTempPath(), "remoteprint-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "out"));
        var input = Path.Combine(root, "input" + extension);
        await File.WriteAllBytesAsync(input, document);
        try
        {
            var start = new ProcessStartInfo(LibreOfficeSetup.Location)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var argument in new[]
                     {
                         "--headless", "--norestore", "--nologo",
                         "-env:UserInstallation=" + new Uri(Path.Combine(root, "profile")).AbsoluteUri,
                         "--convert-to", "pdf", "--outdir", Path.Combine(root, "out"), input,
                     })
            {
                start.ArgumentList.Add(argument);
            }
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(120));
            Assert.True(process.ExitCode == 0, $"手工转换没有成功（退出码 {process.ExitCode}）：{await error}");
            return await File.ReadAllBytesAsync(Path.Combine(root, "out", "input.pdf"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>转换完之后，工作目录是空的，数据目录里不该出现任何文档。预热的工作目录也在 work 下面，所以先等预热跑完。</summary>
    static async Task AssertNothingLeftAsync(ServerHarness server)
    {
        var converter = server.Service<DocumentConverter>();
        await converter.WarmUp.WaitAsync(TimeSpan.FromSeconds(120));
        Assert.Empty(Directory.GetDirectories(converter.WorkDirectory));
        var documents = Directory.EnumerateFiles(server.DataDir, "*", SearchOption.AllDirectories)
            .Where(file => Path.GetExtension(file).ToLowerInvariant() is ".docx" or ".xlsx" or ".pdf");
        Assert.Empty(documents);
    }

    static bool IsWarmUp(ConversionPaths call) => Path.GetFileName(call.InputPath) == "warmup.txt";

    [SkippableFact]
    public async Task A_word_document_reaches_the_device_as_the_same_pdf_a_manual_conversion_produces()
    {
        LibreOfficeSetup.SkipIfMissing();
        await using var server = await ServerHarness.StartAsync(RecordedBy(new RecordingLibreOffice(LibreOfficeSetup.Location)), Windows);
        var device = new FakeDevice(server, "PC1");
        await using var polling = await PollingSession.StartAsync(device);
        var word = SampleDocuments.Word(2);

        using var response = await SubmitAsync(server, "?deviceId=PC1&requestId=l1&copies=2", word);
        var info = await response.Content.ReadFromJsonAsync(Json.Context.JobInfo);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var received = await polling.NextJob;
        Assert.Equal(info!.JobId, received.JobId);
        Assert.Equal(2, received.Copies);
        Assert.NotEqual(word, received.Pdf);
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(received.Pdf, 0, 5));

        // 与手工转换的结果对照：页数、每页的纸张、页面内容。文件字节不能比，里面有创建时间
        var manual = await ConvertByHandAsync(word, ".docx");
        Assert.Equal(2, PdfOutline.PageCount(received.Pdf));
        Assert.Equal(PdfOutline.PageCount(manual), PdfOutline.PageCount(received.Pdf));
        Assert.Equal(PdfOutline.MediaBoxes(manual), PdfOutline.MediaBoxes(received.Pdf));
        Assert.Equal(PdfOutline.PageContents(manual), PdfOutline.PageContents(received.Pdf));

        Assert.Equal(HttpStatusCode.OK, await device.ReportAsync(info.JobId, JobState.Completed));
        Assert.Equal(JobState.Completed, (await device.GetJobAsync(info.JobId))!.State);

        var log = server.LogText();
        Assert.Contains($"作业 {info.JobId} 转换完成", log);
        Assert.Contains("配置目录 ", log);
        await AssertNothingLeftAsync(server);
    }

    [SkippableFact]
    public async Task An_excel_document_reaches_the_device_as_the_same_pdf_a_manual_conversion_produces()
    {
        LibreOfficeSetup.SkipIfMissing();
        var libreoffice = new RecordingLibreOffice(LibreOfficeSetup.Location);
        await using var server = await ServerHarness.StartAsync(RecordedBy(libreoffice), Windows);
        await using var polling = await PollingSession.StartAsync(new FakeDevice(server, "PC1"));
        var excel = SampleDocuments.Excel();

        using var response = await SubmitAsync(server, "?deviceId=PC1&requestId=l2", excel);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var received = await polling.NextJob;
        var manual = await ConvertByHandAsync(excel, ".xlsx");
        Assert.Equal(1, PdfOutline.PageCount(received.Pdf));
        Assert.Equal(PdfOutline.MediaBoxes(manual), PdfOutline.MediaBoxes(received.Pdf));
        Assert.Equal(PdfOutline.PageContents(manual), PdfOutline.PageContents(received.Pdf));
        Assert.Equal("input.xlsx", Path.GetFileName(Assert.Single(libreoffice.Calls, call => !IsWarmUp(call)).InputPath));
    }

    [SkippableFact]
    public async Task A_damaged_word_document_fails_conversion_and_says_so()
    {
        LibreOfficeSetup.SkipIfMissing();
        await using var server = await ServerHarness.StartAsync(Windows);
        var device = new FakeDevice(server, "PC1");
        string jobId;
        string message;

        await using (var polling = await PollingSession.StartAsync(device))
        {
            using var response = await SubmitAsync(server, "?deviceId=PC1&requestId=l3", SampleDocuments.DamagedWord());
            var body = await ErrorOfAsync(response);

            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
            Assert.Equal(ErrorCodes.ConversionFailed, body.Error);
            Assert.Contains("没有生成 PDF", body.Message);
            jobId = body.JobId!;
            message = body.Message;
            Assert.False(polling.NextJob.IsCompleted, "转换失败的作业不能交给设备。");
        }

        Assert.False((await device.PollAsync()).HasJob);
        Assert.Equal(JobState.Failed, (await device.GetJobAsync(jobId))!.State);
        Assert.Contains($"ERR Server.Conversion.DocumentConverter: 作业 {jobId} 文档转换失败：{message}", server.LogText());
        await AssertNothingLeftAsync(server);

        using var replay = await SubmitAsync(server, "?deviceId=PC1&requestId=l3", SampleDocuments.DamagedWord());
        var replayed = await replay.Content.ReadFromJsonAsync(Json.Context.JobInfo);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(JobState.Failed, replayed!.State);
    }

    [SkippableFact]
    public async Task Two_documents_submitted_together_are_both_converted_each_in_its_own_profile()
    {
        LibreOfficeSetup.SkipIfMissing();
        // 先到的作业停在真转换门口，第二个作业也进了转换器再一起放行：两个转换一定同时在跑，不靠到达的先后
        var arrived = 0;
        var both = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var libreoffice = new RecordingLibreOffice(LibreOfficeSetup.Location)
        {
            BeforeRun = async call =>
            {
                if (IsWarmUp(call)) return;
                if (Interlocked.Increment(ref arrived) == 2) both.TrySetResult();
                try { await both.Task.WaitAsync(TimeSpan.FromSeconds(30)); }
                catch (TimeoutException) { throw new TimeoutException("30 秒内第二个作业没有进入转换器：两个作业没有各拿到一个配置目录。"); }
            },
        };
        await using var server = await ServerHarness.StartAsync(RecordedBy(libreoffice), [.. Windows, "--max-conversions", "2"]);
        // 预热一次只占一个名额。等它跑完，两个名额才都空着，两个作业才能同时进转换器
        await server.Service<DocumentConverter>().WarmUp.WaitAsync(TimeSpan.FromSeconds(120));
        await using var first = await PollingSession.StartAsync(new FakeDevice(server, "PC1"));
        await using var second = await PollingSession.StartAsync(new FakeDevice(server, "PC2"));

        var responses = await Task.WhenAll(
            SubmitAsync(server, "?deviceId=PC1&requestId=l3a", SampleDocuments.Word()),
            SubmitAsync(server, "?deviceId=PC2&requestId=l3b", SampleDocuments.Excel()));

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.Accepted, r.StatusCode));
        Assert.Equal(1, PdfOutline.PageCount((await first.NextJob).Pdf));
        Assert.Equal(1, PdfOutline.PageCount((await second.NextJob).Pdf));
        // 预热也在记录里：每个配置目录一次，加上这两个作业
        var jobs = libreoffice.Calls.Where(call => !IsWarmUp(call)).ToList();
        Assert.Equal(2, jobs.Count);
        Assert.Equal(2, jobs.Select(call => call.ProfileDirectory).Distinct().Count());
        await AssertNothingLeftAsync(server);
    }

    [SkippableFact]
    public async Task A_conversion_that_exceeds_the_timeout_is_killed_and_the_same_profile_still_works()
    {
        LibreOfficeSetup.SkipIfMissing();
        var dataDir = Path.Combine(Path.GetTempPath(), "remoteprint-tests", Guid.NewGuid().ToString("N"));
        try
        {
            string profile;
            await using (var server = await ServerHarness.StartAsync(dataDir, OneSlotWithATinyTimeout))
            {
                var device = new FakeDevice(server, "PC1");
                string jobId;

                await using (var polling = await PollingSession.StartAsync(device))
                {
                    var watch = Stopwatch.StartNew();
                    using var response = await SubmitAsync(server, "?deviceId=PC1&requestId=l4", SampleDocuments.Word());
                    var body = await ErrorOfAsync(response);

                    Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
                    Assert.Equal(ErrorCodes.ConversionFailed, body.Error);
                    Assert.Contains("强制结束", body.Message);
                    Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(30));
                    jobId = body.JobId!;
                    Assert.Equal(JobState.Failed, (await device.GetJobAsync(jobId))!.State);
                    Assert.False(polling.NextJob.IsCompleted);
                }
                // 被结束的转换，工作目录照样删掉
                await AssertNothingLeftAsync(server);
                profile = server.Service<DocumentConverter>().ProfileDirectories()[0];
            }

            // 同一个数据目录、同一个配置目录再起一次，超时恢复默认。共用配置目录的第二个转换必定失败，
            // 所以这一次成功也说明超时那次留下的进程确实已经不在了。
            await using var second = await ServerHarness.StartAsync(dataDir, OneSlot);
            var again = new FakeDevice(second, "PC1");
            await using var nextPolling = await PollingSession.StartAsync(again);

            using var ok = await SubmitAsync(second, "?deviceId=PC1&requestId=l4b", SampleDocuments.Excel());

            Assert.Equal(HttpStatusCode.Accepted, ok.StatusCode);
            Assert.Equal(1, PdfOutline.PageCount((await nextPolling.NextJob).Pdf));
            Assert.Equal(profile, second.Service<DocumentConverter>().ProfileDirectories()[0]);
        }
        finally
        {
            if (Directory.Exists(dataDir)) Directory.Delete(dataDir, recursive: true);
        }
    }

    [SkippableFact]
    public async Task Startup_warms_every_profile_in_the_background_without_holding_up_jobs()
    {
        LibreOfficeSetup.SkipIfMissing();
        await using var server = await ServerHarness.StartAsync(Windows);
        var converter = server.Service<DocumentConverter>();
        var device = new FakeDevice(server, "PC1");

        // 服务已经能受理作业了，预热还在后台跑：PDF 和 docx 都照常
        await using (var polling = await PollingSession.StartAsync(device))
        {
            Assert.False(converter.WarmUp.IsCompleted, "设备都上线了，预热不应该已经结束。");
            using var pdf = await SubmitAsync(server, "?deviceId=PC1&requestId=l5a", SamplePdf.Create());
            Assert.Equal(HttpStatusCode.Accepted, pdf.StatusCode);
            Assert.Equal(SamplePdf.Create(), (await polling.NextJob).Pdf);
        }

        await using (var polling = await PollingSession.StartAsync(device))
        {
            using var word = await SubmitAsync(server, "?deviceId=PC1&requestId=l5b", SampleDocuments.Word());
            Assert.Equal(HttpStatusCode.Accepted, word.StatusCode);
            Assert.Equal(1, PdfOutline.PageCount((await polling.NextJob).Pdf));
        }

        await converter.WarmUp.WaitAsync(TimeSpan.FromSeconds(120));

        var records = converter.WarmUps;
        Assert.Equal(Enumerable.Range(1, converter.SlotCount), records.Select(r => r.Slot));
        Assert.All(records, r => Assert.True(r.Success, r.Reason));
        var log = server.LogText();
        Assert.Contains($"预热完成：{converter.SlotCount} 个配置目录", log);
        Assert.Contains("空转换完成", log);
        await AssertNothingLeftAsync(server);
    }
}
