using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using RemotePrint.Contracts;
using RemotePrint.Server;
using RemotePrint.Server.Storage;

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

    public static async Task<ServerHarness> StartAsync(string? dataDir = null, params string[] extraArgs)
    {
        var dir = dataDir ?? Path.Combine(Path.GetTempPath(), "remoteprint-tests", Guid.NewGuid().ToString("N"));
        var args = new List<string> { "--urls", "http://127.0.0.1:0", "--data-dir", dir };
        args.AddRange(extraArgs);
        var app = RemotePrintHost.Build(args.ToArray());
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

    public async Task RegisterAsync(string displayName = "车间电脑")
    {
        using var response = await server.Http.PostAsJsonAsync(Routes.ClientRegister, new RegisterRequest(DeviceId, displayName), Json.Options);
        response.EnsureSuccessStatusCode();
    }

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
