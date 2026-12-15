using System.Diagnostics;
using System.Drawing.Printing;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using RemotePrint.Client;
using RemotePrint.Contracts;
using RemotePrint.Server.Conversion;
using RemotePrint.Testing;
using Xunit;

namespace RemotePrint.EndToEnd.Tests;

/// <summary>服务端和设备端的主循环接在一起跑：提交一份 PDF，看它是不是从「打印机」出来了。</summary>
[PrintOneAtATime]
public sealed class EndToEndTests
{
    public const string FilePrinter = "Microsoft Print to PDF";

    // 端到端要等渲染和打印驱动，有效期给得宽一些
    static readonly string[] Windows =
    [
        "--device-wait", "00:00:02",
        "--validity", "00:00:30",
        "--grace", "00:00:05",
        "--poll-timeout", "00:00:02",
        "--online-window", "00:00:03",
    ];

    [SkippableFact]
    public async Task A_submitted_pdf_prints_on_the_device_and_the_job_completes()
    {
        Skip.IfNot(PrinterSettings.InstalledPrinters.Contains(FilePrinter), "这台电脑上没有 Microsoft Print to PDF。");
        await using var server = await ServerHarness.StartAsync(extraArgs: Windows);
        var outputDirectory = Path.Combine(Path.GetTempPath(), "remoteprint-tests", Guid.NewGuid().ToString("N"));
        var output = Path.Combine(outputDirectory, "printed.pdf");
        try
        {
            Directory.CreateDirectory(outputDirectory);
            var config = NewConfig("E2E-DEVICE", server.BaseUrl);
            await using var worker = new DeviceWorker(() => config, outputFile: output);
            worker.Start();
            await Wait.UntilAsync(() => worker.Status.State == DeviceState.Online, TimeSpan.FromSeconds(10), "客户端没有连上服务端。");

            // 登记过的设备带着显示名称出现在设备列表里
            using var devices = await server.Http.GetAsync(Routes.Devices);
            var list = await devices.Content.ReadFromJsonAsync(Json.Context.DeviceListResponse);
            Assert.Equal("端到端测试", list!.Devices.Single(d => d.DeviceId == "E2E-DEVICE").DisplayName);

            using var response = await server.Http.PostAsync(Routes.Jobs + "?deviceId=E2E-DEVICE&requestId=e2e-1&copies=2",
                new ByteArrayContent(SamplePdf.Create(2)));
            var info = await response.Content.ReadFromJsonAsync(Json.Context.JobInfo);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

            var final = await WaitForEndAsync(server, info!.JobId);
            Assert.True(final!.State == JobState.Completed, $"作业应该成功，实际是 {final.State}：{final.Error}");

            await PrintedFile.WaitUntilCompleteAsync(output);
            using var printed = PdfPages.Open(File.ReadAllBytes(output), 96);
            Assert.Equal(4u, printed.Count);
            // 输出目录里只有打印驱动写的那个文件：客户端没有留下临时文件
            Assert.Equal("printed.pdf", Path.GetFileName(Directory.GetFiles(outputDirectory).Single()));
            Assert.Equal(DeviceState.Online, worker.Status.State);
            Assert.NotNull(worker.Status.LastJobAt);
        }
        finally
        {
            if (Directory.Exists(outputDirectory)) Directory.Delete(outputDirectory, recursive: true);
        }
    }

    [SkippableFact]
    public async Task A_submitted_word_document_is_converted_prints_on_the_device_and_the_job_completes()
    {
        Skip.IfNot(PrinterSettings.InstalledPrinters.Contains(FilePrinter), "这台电脑上没有 Microsoft Print to PDF。");
        LibreOfficeSetup.SkipIfMissing();
        await using var server = await ServerHarness.StartAsync(extraArgs: Windows);
        var outputDirectory = Path.Combine(Path.GetTempPath(), "remoteprint-tests", Guid.NewGuid().ToString("N"));
        var output = Path.Combine(outputDirectory, "printed.pdf");
        try
        {
            Directory.CreateDirectory(outputDirectory);
            var config = NewConfig("E2E-DOC", server.BaseUrl);
            await using var worker = new DeviceWorker(() => config, outputFile: output);
            worker.Start();
            await Wait.UntilAsync(() => worker.Status.State == DeviceState.Online, TimeSpan.FromSeconds(10), "客户端没有连上服务端。");

            // 两页的 docx 打两份：服务端先转成 PDF，设备端渲染后交给打印驱动
            using var response = await server.Http.PostAsync(Routes.Jobs + "?deviceId=E2E-DOC&requestId=e2e-doc&copies=2",
                new ByteArrayContent(SampleDocuments.Word(2)));
            var info = await response.Content.ReadFromJsonAsync(Json.Context.JobInfo);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

            var final = await WaitForEndAsync(server, info!.JobId);
            Assert.True(final!.State == JobState.Completed, $"作业应该成功，实际是 {final.State}：{final.Error}");

            await PrintedFile.WaitUntilCompleteAsync(output);
            using var printed = PdfPages.Open(File.ReadAllBytes(output), 96);
            Assert.Equal(4u, printed.Count);
            Assert.Equal("printed.pdf", Path.GetFileName(Directory.GetFiles(outputDirectory).Single()));

            // 转换的输入、输出用完就删：数据目录里没有留下文档。预热的目录也在 work 下面，等它跑完再看
            await server.Service<DocumentConverter>().WarmUp.WaitAsync(TimeSpan.FromSeconds(120));
            Assert.Empty(Directory.GetDirectories(Path.Combine(server.DataDir, "libreoffice", "work")));
            var left = Directory.EnumerateFiles(server.DataDir, "*", SearchOption.AllDirectories)
                .Where(file => Path.GetExtension(file).ToLowerInvariant() is ".docx" or ".xlsx" or ".pdf");
            Assert.Empty(left);
        }
        finally
        {
            if (Directory.Exists(outputDirectory)) Directory.Delete(outputDirectory, recursive: true);
        }
    }

    [SkippableFact]
    public async Task A_finished_job_calls_back_the_business_system_with_the_result()
    {
        Skip.IfNot(PrinterSettings.InstalledPrinters.Contains(FilePrinter), "这台电脑上没有 Microsoft Print to PDF。");

        await AssertCallbackRoundTripAsync("E2E-CALLBACK", "e2e-callback", SamplePdf.Create(1));
    }

    [SkippableFact]
    public async Task A_converted_word_job_calls_back_the_business_system_with_the_result()
    {
        Skip.IfNot(PrinterSettings.InstalledPrinters.Contains(FilePrinter), "这台电脑上没有 Microsoft Print to PDF。");
        LibreOfficeSetup.SkipIfMissing();

        // 一页的 docx：服务端先转成 PDF，设备端打完，结果回到业务系统
        await AssertCallbackRoundTripAsync("E2E-DOC-CALLBACK", "e2e-doc-callback", SampleDocuments.Word(1));
    }

    /// <summary>业务系统提交时给出回调地址，之后不再查询：设备打完，回调的内容要和作业查询的结果一致。</summary>
    static async Task AssertCallbackRoundTripAsync(string deviceId, string requestId, byte[] document)
    {
        var sink = await CallbackSink.StartAsync();
        await using var receiver = sink;
        await using var server = await ServerHarness.StartAsync(extraArgs: Windows);
        var outputDirectory = Path.Combine(Path.GetTempPath(), "remoteprint-tests", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(outputDirectory);
            var config = NewConfig(deviceId, server.BaseUrl);
            await using var worker = new DeviceWorker(() => config, outputFile: Path.Combine(outputDirectory, "printed.pdf"));
            worker.Start();
            await Wait.UntilAsync(() => worker.Status.State == DeviceState.Online, TimeSpan.FromSeconds(10), "客户端没有连上服务端。");

            using var response = await server.Http.PostAsync(
                Routes.Jobs + $"?deviceId={deviceId}&requestId={requestId}&callbackUrl=" + Uri.EscapeDataString(sink.Url),
                new ByteArrayContent(document));
            var submitted = await response.Content.ReadFromJsonAsync(Json.Context.JobInfo);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

            var callback = await sink.NextAsync(0, TimeSpan.FromSeconds(30));

            Assert.Equal(submitted!.JobId, callback.JobId);
            Assert.Equal(JobState.Completed, callback.Info.State);
            Assert.Equal(await new FakeDevice(server, "caller").GetJobAsync(submitted.JobId), callback.Info);
            using var status = await server.Http.GetAsync(Routes.JobCallback(submitted.JobId));
            var delivery = await status.Content.ReadFromJsonAsync(Json.Context.CallbackInfo);
            Assert.Equal(CallbackState.Delivered, delivery!.State);
        }
        finally
        {
            if (Directory.Exists(outputDirectory)) Directory.Delete(outputDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task A_report_for_a_job_the_server_no_longer_knows_is_not_retried()
    {
        // 假的服务端交出一个作业，回报时却说没有这个作业：就像服务端在设备打印的时候重启过
        await using var stub = new OneJobServer(_ => Results.NotFound());
        await stub.StartAsync();
        var outputDirectory = Path.Combine(Path.GetTempPath(), "remoteprint-tests", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(outputDirectory);
            var config = NewConfig("E2E-GONE", stub.Url);
            await using var worker = new DeviceWorker(() => config, outputFile: Path.Combine(outputDirectory, "printed.pdf"));
            worker.Start();

            // 先等到客户端回报，再看它是不是直接回到了在线状态。
            // 原来要重试 5 次、每次隔 1 秒，才会回到在线
            await Wait.UntilAsync(() => stub.Reports >= 1, TimeSpan.FromSeconds(15), "客户端没有回报作业的结果。");
            await Wait.UntilAsync(() => worker.Status.State == DeviceState.Online, TimeSpan.FromSeconds(10), "回报 404 之后客户端应该直接回到在线状态。");
            await Task.Delay(TimeSpan.FromSeconds(3));
            Assert.Equal(1, stub.Reports);
        }
        finally
        {
            if (Directory.Exists(outputDirectory)) Directory.Delete(outputDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task A_report_that_fails_for_other_reasons_is_still_retried()
    {
        // 回报的前两次服务端出错（500），第三次成功：作业其实还在，重试是有意义的
        await using var stub = new OneJobServer(attempt => attempt <= 2 ? Results.StatusCode(StatusCodes.Status500InternalServerError) : Results.NoContent());
        await stub.StartAsync();
        var outputDirectory = Path.Combine(Path.GetTempPath(), "remoteprint-tests", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(outputDirectory);
            var config = NewConfig("E2E-RETRY", stub.Url);
            await using var worker = new DeviceWorker(() => config, outputFile: Path.Combine(outputDirectory, "printed.pdf"));
            worker.Start();

            await Wait.UntilAsync(() => stub.Reports >= 3, TimeSpan.FromSeconds(15), "客户端没有把回报重试到成功。");
            await Wait.UntilAsync(() => worker.Status.State == DeviceState.Online, TimeSpan.FromSeconds(10), "回报成功之后客户端应该回到在线状态。");
            await Task.Delay(TimeSpan.FromSeconds(3));
            Assert.Equal(3, stub.Reports);
        }
        finally
        {
            if (Directory.Exists(outputDirectory)) Directory.Delete(outputDirectory, recursive: true);
        }
    }

    /// <summary>假的服务端：登记和轮询都照常，只交出一个作业。回报的结果由构造时给的函数决定，参数是这是第几次回报。</summary>
    sealed class OneJobServer : IAsyncDisposable
    {
        readonly WebApplication _app;
        int _reports;

        public OneJobServer(Func<int, IResult> onReport)
        {
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            _app = builder.Build();
            var handedOut = 0;
            _app.MapPost(Routes.ClientRegister, () => Results.NoContent());
            _app.MapPost(Routes.ClientPoll, async (HttpContext context) =>
            {
                if (Interlocked.Exchange(ref handedOut, 1) == 1)
                {
                    context.Response.StatusCode = StatusCodes.Status204NoContent;
                    return;
                }
                context.Response.ContentType = "application/pdf";
                context.Response.Headers[Headers.JobId] = "one-1";
                context.Response.Headers[Headers.Copies] = "1";
                context.Response.Headers[Headers.ExpiresIn] = "60";
                await context.Response.Body.WriteAsync(SamplePdf.Create(1), context.RequestAborted);
            });
            _app.MapPost(Routes.Report("{jobId}"), (string jobId) => onReport(Interlocked.Increment(ref _reports)));
        }

        public async ValueTask DisposeAsync() => await _app.DisposeAsync();

        public string Url => _app.Urls.Single().TrimEnd('/');

        public int Reports => Volatile.Read(ref _reports);

        public Task StartAsync() => _app.StartAsync();
    }

    [Fact]
    public async Task A_missing_printer_makes_the_job_fail_with_the_reason()
    {
        await using var server = await ServerHarness.StartAsync(extraArgs: Windows);
        var config = NewConfig("E2E-NOPRINTER", server.BaseUrl);
        config.PrinterName = "没有这台打印机";
        await using var worker = new DeviceWorker(() => config);
        worker.Start();
        await Wait.UntilAsync(() => worker.Status.State == DeviceState.Online, TimeSpan.FromSeconds(10), "客户端没有连上服务端。");

        using var response = await server.Http.PostAsync(Routes.Jobs + "?deviceId=E2E-NOPRINTER&requestId=e2e-2",
            new ByteArrayContent(SamplePdf.Create(1)));
        var info = await response.Content.ReadFromJsonAsync(Json.Context.JobInfo);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);

        var final = await WaitForEndAsync(server, info!.JobId);
        Assert.Equal(JobState.Failed, final!.State);
        Assert.Contains("找不到打印机", final.Error);

        // 打印失败不影响继续领作业
        await Wait.UntilAsync(() => worker.Status.State == DeviceState.Online, TimeSpan.FromSeconds(5), "打印失败之后客户端应该回到在线状态。");
    }

    [Fact]
    public async Task A_job_that_arrives_expired_is_not_printed()
    {
        // 用一个假的服务端交出一份「已经过期」的作业：服务端在响应头里告诉设备剩余有效秒数
        var pdf = SamplePdf.Create(1);
        var reported = new TaskCompletionSource<(string JobId, ReportRequest Request)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var stub = builder.Build();
        var handedOut = 0;
        stub.MapPost(Routes.ClientRegister, () => Results.NoContent());
        stub.MapPost(Routes.ClientPoll, async (HttpContext context) =>
        {
            if (Interlocked.Exchange(ref handedOut, 1) == 1)
            {
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            }
            context.Response.ContentType = "application/pdf";
            context.Response.Headers[Headers.JobId] = "expired-1";
            context.Response.Headers[Headers.Copies] = "1";
            context.Response.Headers[Headers.ExpiresIn] = "0";
            await context.Response.Body.WriteAsync(pdf, context.RequestAborted);
        });
        stub.MapPost(Routes.Report("{jobId}"), async (string jobId, HttpContext context) =>
        {
            var request = await context.Request.ReadFromJsonAsync(Json.Context.ReportRequest);
            reported.TrySetResult((jobId, request!));
            return Results.Json(new ReportResponse(true), Json.Options);
        });
        await stub.StartAsync();

        var outputDirectory = Path.Combine(Path.GetTempPath(), "remoteprint-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var config = NewConfig("E2E-EXPIRED", stub.Urls.Single().TrimEnd('/'));
            await using var worker = new DeviceWorker(() => config, outputFile: Path.Combine(outputDirectory, "printed.pdf"));
            worker.Start();

            var report = await reported.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal("expired-1", report.JobId);
            Assert.Equal("E2E-EXPIRED", report.Request.DeviceId);
            Assert.Equal(JobState.Expired, report.Request.State);
            Assert.Contains("有效期", report.Request.Error);
            Assert.Empty(Directory.Exists(outputDirectory) ? Directory.GetFiles(outputDirectory) : []);
        }
        finally
        {
            if (Directory.Exists(outputDirectory)) Directory.Delete(outputDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task Changing_the_server_moves_the_worker_without_waiting_for_the_old_poll()
    {
        // 第一个服务端用默认的长轮询窗口（30 秒）：客户端正挂在上面等作业
        await using var first = await ServerHarness.StartAsync();
        await using var second = await ServerHarness.StartAsync(extraArgs: Windows);
        var current = NewConfig("E2E-SWITCH", first.BaseUrl);
        await using var worker = new DeviceWorker(() => current);
        worker.Start();
        await Wait.UntilAsync(() => worker.Status.State == DeviceState.Online, TimeSpan.FromSeconds(10), "客户端没有连上第一个服务端。");

        current = NewConfig("E2E-SWITCH", second.BaseUrl);
        worker.ConfigChanged();

        var watch = Stopwatch.StartNew();
        var registered = await Wait.ForAsync(async () =>
        {
            using var response = await second.Http.GetAsync(Routes.Devices);
            var list = await response.Content.ReadFromJsonAsync(Json.Context.DeviceListResponse);
            return list!.Devices.FirstOrDefault(d => d.DeviceId == "E2E-SWITCH");
        }, TimeSpan.FromSeconds(5), "换服务端之后客户端没有马上到新的服务端登记。");
        Assert.Equal("端到端测试", registered.DisplayName);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"换服务端用了 {watch.Elapsed.TotalSeconds:0.0} 秒。");
    }

    [Fact]
    public async Task The_worker_reports_offline_when_the_server_is_unreachable()
    {
        var config = NewConfig("E2E-OFFLINE", "http://127.0.0.1:1");
        await using var worker = new DeviceWorker(() => config);
        worker.Start();

        await Wait.UntilAsync(() => worker.Status.State == DeviceState.Offline, TimeSpan.FromSeconds(10), "连不上服务端时应该显示离线。");
        Assert.Contains("连不上服务端", worker.Status.Message);
    }

    [Fact]
    public async Task Disposing_the_worker_twice_does_not_throw()
    {
        // 无界面客户端按 --exit-after 退出时，主程序释放一次，进程退出事件里又释放一次
        var worker = new DeviceWorker(() => NewConfig("E2E-DISPOSE", "http://127.0.0.1:1"));
        worker.Start();
        await Wait.UntilAsync(() => worker.Status.State == DeviceState.Offline, TimeSpan.FromSeconds(10), "连不上服务端时应该显示离线。");

        await worker.DisposeAsync();
        await worker.DisposeAsync();
    }

    static ClientConfig NewConfig(string deviceId, string serverUrl) =>
        new() { DeviceId = deviceId, DisplayName = "端到端测试", ServerUrl = serverUrl, PrinterName = FilePrinter, Dpi = 150 };

    static async Task<JobInfo> WaitForEndAsync(ServerHarness server, string jobId) =>
        await Wait.ForAsync(async () =>
        {
            var current = await new FakeDevice(server, "caller").GetJobAsync(jobId);
            return current?.State == JobState.Pending ? null : current;
        }, TimeSpan.FromSeconds(30), "作业没有结束。") ?? throw new InvalidOperationException();
}
