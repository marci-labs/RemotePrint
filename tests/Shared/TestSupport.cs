using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using RemotePrint.Contracts;
using RemotePrint.Server;
using RemotePrint.Server.Conversion;
using RemotePrint.Server.Storage;
using Xunit;

namespace RemotePrint.Testing;

/// <summary>测试参数：把时间窗口调短，让到期相关的用例在一两秒内跑完。</summary>
public static class QuickWindows
{
    public const string DeviceWait = "00:00:01";
    public const string Validity = "00:00:04";
    public const string Grace = "00:00:01";
    public const string PollTimeout = "00:00:02";
    public const string OnlineWindow = "00:00:03";

    public static string[] Args { get; } =
    [
        "--device-wait", DeviceWait,
        "--validity", Validity,
        "--grace", Grace,
        "--poll-timeout", PollTimeout,
        "--online-window", OnlineWindow,
    ];
}

/// <summary>在测试里起一个真实的服务端：Kestrel 监听随机端口，数据放在临时目录里。</summary>
public sealed class ServerHarness : IAsyncDisposable
{
    public WebApplication App { get; }
    public string BaseUrl { get; }
    public string DataDir { get; }
    public HttpClient Http { get; } = new() { Timeout = TimeSpan.FromSeconds(60) };

    readonly bool _ownsDirectory;

    ServerHarness(WebApplication app, string baseUrl, string dataDir, bool ownsDirectory)
    {
        App = app;
        BaseUrl = baseUrl;
        DataDir = dataDir;
        _ownsDirectory = ownsDirectory;
        Http.BaseAddress = new Uri(baseUrl + "/");
    }

    public T Service<T>() where T : notnull => App.Services.GetRequiredService<T>();

    public static Task<ServerHarness> StartAsync(params string[] extraArgs) => StartAsync(null, null, extraArgs);

    public static Task<ServerHarness> StartAsync(string? dataDir, params string[] extraArgs) => StartAsync(dataDir, null, extraArgs);

    /// <summary>起服务端之前先改容器里的注册，比如把 LibreOffice 换成不启动进程的假实现。</summary>
    public static Task<ServerHarness> StartAsync(Action<IServiceCollection> configure, params string[] extraArgs) => StartAsync(null, configure, extraArgs);

    public static async Task<ServerHarness> StartAsync(string? dataDir, Action<IServiceCollection>? configure, params string[] extraArgs)
    {
        var dir = dataDir ?? Path.Combine(Path.GetTempPath(), "remoteprint-tests", Guid.NewGuid().ToString("N"));
        var args = new List<string> { "--urls", "http://127.0.0.1:0", "--data-dir", dir };
        args.AddRange(extraArgs);
        var app = RemotePrintHost.Build(args.ToArray(), configure);
        await app.StartAsync();
        var url = app.Urls.Single().TrimEnd('/');
        return new ServerHarness(app, url, dir, ownsDirectory: dataDir is null);
    }

    public async ValueTask DisposeAsync()
    {
        await App.StopAsync();
        await App.DisposeAsync();
        Http.Dispose();
        // SQLite 的日志文件要等句柄全部释放才能删，所以重试几次
        // 调用方指定的数据目录由调用方清理（比如要用它模拟重启）
        for (var attempt = 0; _ownsDirectory && attempt < 10 && Directory.Exists(DataDir); attempt++)
        {
            try { Directory.Delete(DataDir, recursive: true); }
            catch (IOException) when (attempt < 9) { await Task.Delay(200); }
            catch (UnauthorizedAccessException) when (attempt < 9) { await Task.Delay(200); }
        }
    }
}

public sealed record PollResult(HttpStatusCode Status, string? JobId, int Copies, int ExpiresInSeconds, byte[] Pdf)
{
    public bool HasJob => JobId is not null;
}

/// <summary>在测试里扮演一台设备：登记、领作业、回报。</summary>
public sealed class FakeDevice(ServerHarness server, string deviceId)
{
    public string DeviceId { get; } = deviceId;

    public ServerHarness Server => server;

    public async Task RegisterAsync(string displayName = "车间电脑")
    {
        using var response = await server.Http.PostAsJsonAsync(Routes.ClientRegister, new RegisterRequest(DeviceId, displayName), Json.Options);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>登记并领一次作业，等到的返回值是这次领作业的结果：在轮询到期之前提交的作业会从这里交出来。</summary>
    public async Task<Task<PollResult>> GoOnlineAsync()
    {
        await RegisterAsync();
        var polling = PollAsync();
        await WaitOnlineAsync();
        return polling;
    }

    /// <summary>等到服务端把这台设备算作在线。</summary>
    public async Task WaitOnlineAsync() => await Wait.UntilAsync(
        () => server.DevicesAsync().GetAwaiter().GetResult().Any(d => d.DeviceId == DeviceId),
        TimeSpan.FromSeconds(5), $"设备 {DeviceId} 没有变成在线。");

    /// <summary>领一次作业。服务端在轮询窗口里没有作业时返回 NoContent。</summary>
    public async Task<PollResult> PollAsync(CancellationToken ct = default)
    {
        using var response = await server.Http.PostAsJsonAsync(Routes.ClientPoll, new PollRequest(DeviceId), Json.Options, ct);
        if (response.StatusCode == HttpStatusCode.NoContent) return new PollResult(response.StatusCode, null, 0, 0, []);
        response.EnsureSuccessStatusCode();
        var pdf = await response.Content.ReadAsByteArrayAsync(ct);
        return new PollResult(response.StatusCode, Header(response, Headers.JobId),
            int.Parse(Header(response, Headers.Copies)!, System.Globalization.CultureInfo.InvariantCulture),
            int.Parse(Header(response, Headers.ExpiresIn)!, System.Globalization.CultureInfo.InvariantCulture), pdf);
    }

    public async Task<HttpStatusCode> ReportAsync(string jobId, JobState state, string? error = null)
    {
        using var response = await server.Http.PostAsJsonAsync(Routes.Report(jobId), new ReportRequest(DeviceId, state, error), Json.Options);
        return response.StatusCode;
    }

    public async Task<JobInfo?> GetJobAsync(string jobId)
    {
        using var response = await server.Http.GetAsync(Routes.Job(jobId));
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync(Json.Context.JobInfo);
    }

    static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
}

/// <summary>像真客户端那样一直领作业：一轮轮询结束就接着领，直到被释放，或者领到一个作业。</summary>
public sealed class PollingSession : IAsyncDisposable
{
    readonly FakeDevice _device;
    readonly CancellationTokenSource _stop = new();
    readonly TaskCompletionSource<PollResult> _job = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Task _loop;

    PollingSession(FakeDevice device)
    {
        _device = device;
        _loop = Task.Run(PollUntilAJobArrivesAsync);
    }

    /// <summary>领到的那个作业。</summary>
    public Task<PollResult> NextJob => _job.Task;

    public static async Task<PollingSession> StartAsync(FakeDevice device)
    {
        await device.RegisterAsync();
        var session = new PollingSession(device);
        await device.WaitOnlineAsync();
        return session;
    }

    async Task PollUntilAJobArrivesAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                var result = await _device.PollAsync(_stop.Token);
                if (result.HasJob)
                {
                    // 领到作业之后不再领：真设备打印期间不领作业
                    _job.TrySetResult(result);
                    return;
                }
            }
            catch (Exception ex) when ((ex is OperationCanceledException or HttpRequestException) && _stop.IsCancellationRequested)
            {
                return;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        try { await _loop; }
        catch (OperationCanceledException) { }
        _stop.Dispose();
    }
}

public static class ServerHarnessExtensions
{
    /// <summary>设备列表里现在在线的设备。</summary>
    public static async Task<List<DeviceInfo>> DevicesAsync(this ServerHarness server)
    {
        using var response = await server.Http.GetAsync(Routes.Devices);
        var list = await response.Content.ReadFromJsonAsync(Json.Context.DeviceListResponse);
        return list!.Devices.ToList();
    }

    /// <summary>到目前为止的服务端日志。</summary>
    public static string LogText(this ServerHarness server)
    {
        var directory = Path.Combine(server.DataDir, "logs");
        if (!Directory.Exists(directory)) return "";
        var text = new StringBuilder();
        // 服务端还开着这个文件在写：读的时候要允许它继续写
        foreach (var file in Directory.GetFiles(directory, "server-*.log").Order())
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            text.AppendLine(reader.ReadToEnd());
        }
        return text.ToString();
    }
}

/// <summary>这台电脑上的 LibreOffice。找不到时，真转换的用例如实报告为跳过。</summary>
public static class LibreOfficeSetup
{
    public static string Location { get; } = RemotePrint.Server.Conversion.LibreOfficeLocator.Resolve(null);

    public static bool Available => File.Exists(Location);

    public static void SkipIfMissing()
    {
        Skip.IfNot(Available, $"这台电脑上找不到 LibreOffice（找的是 {Location}），真转换的用例跳过。");
    }
}

/// <summary>生成只有色块的 PDF，不需要字体。</summary>
public static class SamplePdf
{
    /// <summary>width 和 height 是页面大小，单位磅；默认是 A4。</summary>
    public static byte[] Create(int pages = 2, bool landscape = false, double width = 595, double height = 842)
    {
        if (landscape) (width, height) = (842, 595);
        var body = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        var kids = string.Join(" ", Enumerable.Range(1, pages).Select(i => $"{2 + i} 0 R"));
        Add(1, "<< /Type /Catalog /Pages 2 0 R >>");
        Add(2, $"<< /Type /Pages /Kids [{kids}] /Count {pages} >>");
        for (var i = 1; i <= pages; i++)
        {
            // 第 i 页在靠上的位置画一个蓝色方块，横向 50 到 250 磅，底边离页面底边 142 + 40 × i 磅；位置随页码变化，方便分辨页序
            var stream = $"q 0 0 1 rg 50 {height - 142 - i * 40} 200 200 re f Q";
            Add(2 + i, $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {width} {height}] /Resources << >> /Contents {2 + pages + i} 0 R >>");
            Add(2 + pages + i, $"<< /Length {stream.Length} >>\nstream\n{stream}\nendstream");
        }
        var xref = Encoding.ASCII.GetByteCount(body.ToString());
        body.Append("xref\n0 ").Append(offsets.Count + 1).Append("\n0000000000 65535 f \n");
        foreach (var offset in offsets) body.Append(offset.ToString("D10")).Append(" 00000 n \n");
        body.Append("trailer\n<< /Size ").Append(offsets.Count + 1).Append(" /Root 1 0 R >>\nstartxref\n").Append(xref).Append("\n%%EOF\n");
        return Encoding.ASCII.GetBytes(body.ToString());

        void Add(int number, string content)
        {
            offsets.Add(Encoding.ASCII.GetByteCount(body.ToString()));
            body.Append(number).Append(" 0 obj\n").Append(content).Append("\nendobj\n");
        }
    }
}

/// <summary>等一个条件成立，超时算失败。</summary>
public static class Wait
{
    public static async Task UntilAsync(Func<bool> condition, TimeSpan timeout, string because)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException(because);
            await Task.Delay(50);
        }
    }

    public static async Task<T> ForAsync<T>(Func<Task<T?>> attempt, TimeSpan timeout, string because) where T : class
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            var value = await attempt();
            if (value is not null) return value;
            if (DateTime.UtcNow > deadline) throw new TimeoutException(because);
            await Task.Delay(50);
        }
    }
}

/// <summary>等打印驱动把输出文件写完：文件存在、有内容，并且大小半秒钟没有变。超时抛 TimeoutException。</summary>
public static class PrintedFile
{
    static readonly TimeSpan StableFor = TimeSpan.FromMilliseconds(500);
    static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(20);

    public static void WaitUntilComplete(string path, TimeSpan? timeout = null) =>
        WaitUntilCompleteAsync(path, timeout).GetAwaiter().GetResult();

    public static async Task WaitUntilCompleteAsync(string path, TimeSpan? timeout = null)
    {
        // 平台坑：打印到文件的调用返回时不保证文件已经写完，出现过文件已经存在、还是 0 字节的情况，所以 0 字节不算写完
        var limit = timeout ?? DefaultTimeout;
        var deadline = DateTime.UtcNow + limit;
        long size = -1;
        var since = DateTime.UtcNow;
        while (true)
        {
            var current = File.Exists(path) ? new FileInfo(path).Length : -1;
            if (current != size)
            {
                size = current;
                since = DateTime.UtcNow;
            }
            if (size > 0 && DateTime.UtcNow - since >= StableFor) return;
            if (DateTime.UtcNow >= deadline)
            {
                // 文件建没建过要分开说：没有文件是作业没轮到，有文件没内容是作业卡在一半
                var state = File.Exists(path) ? $"文件已经建好，{new FileInfo(path).Length} 字节" : "文件不存在";
                throw new TimeoutException($"打印驱动在 {limit.TotalSeconds:0.#} 秒内没有写出文件「{path}」：{state}。");
            }
            await Task.Delay(50).ConfigureAwait(false);
        }
    }
}

/// <summary>标在会打印到文件的测试类上：每个用例前后占用、释放「打印到文件」。</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class PrintOneAtATimeAttribute : Xunit.Sdk.BeforeAfterTestAttribute
{
    public override void Before(MethodInfo methodUnderTest) => FilePrinterGate.Enter(methodUnderTest, FilePrinterGate.WaitLimit);

    public override void After(MethodInfo methodUnderTest) => FilePrinterGate.Leave(methodUnderTest);
}

/// <summary>
/// 「打印到文件」的占用，跨进程有效：几个测试工程并行跑时，任何一个进程里的用例都在这里排队，同一时间全机只有一个在打印。
/// 平台坑：两个进程的打印同时到达 Microsoft Print to PDF，CI 上出现过作业迟迟不写出文件，所以串行。
/// 防回归警示：用文件而不是 Mutex，是因为 Mutex 认线程，异步用例里占用和释放不一定落在同一个线程上；
/// 文件的句柄谁来关都行，持有者异常退出时系统也会代为释放。
/// </summary>
public static class FilePrinterGate
{
    /// <summary>最多等多久。一个打印用例平常几秒就结束。</summary>
    public static readonly TimeSpan WaitLimit = TimeSpan.FromMinutes(2);

    static readonly string LockFile = Path.Combine(Path.GetTempPath(), "remoteprint-tests", "print-to-file.lock");

    // 同一个类里的用例挨个跑，按用例方法记住是谁占着；用例跳过或者失败之后 After 照样会调用
    static readonly ConcurrentDictionary<MethodInfo, FileStream> Held = new();

    public static void Enter(MethodInfo test, TimeSpan wait) => Enter(test, wait, LockFile);

    internal static void Enter(MethodInfo test, TimeSpan wait, string lockFile)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(lockFile)!);
        var deadline = DateTime.UtcNow + wait;
        while (true)
        {
            try
            {
                Held[test] = new FileStream(lockFile, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                return;
            }
            catch (IOException ex) when (IsTaken(ex))
            {
                if (DateTime.UtcNow >= deadline)
                {
                    throw new TimeoutException($"等了 {wait.TotalSeconds:0.#} 秒也没轮到打印：「{lockFile}」一直被别的测试占着，多半是另一个进程里的打印用例卡住了。", ex);
                }
                Thread.Sleep(50);
            }
        }
    }

    public static void Leave(MethodInfo test)
    {
        if (Held.TryRemove(test, out var held)) held.Dispose();
    }

    // 低 16 位是 Win32 错误码：32（共享冲突）和 33（锁冲突）都表示文件正被别人独占着；别的错误照原样抛出
    static bool IsTaken(IOException ex) => (ex.HResult & 0xFFFF) is 0x20 or 0x21;
}
