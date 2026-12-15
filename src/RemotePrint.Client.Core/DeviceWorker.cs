using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using RemotePrint.Contracts;

namespace RemotePrint.Client;

public enum DeviceState
{
    NotConfigured,
    Connecting,
    Online,
    Printing,
    Offline,
}

/// <summary>客户端当前的情况，给界面显示用。</summary>
public sealed record DeviceStatus(DeviceState State, string Message, DateTimeOffset? LastJobAt);

/// <summary>设备端的主循环：向服务端登记，长轮询领作业，打印并回报。</summary>
public sealed class DeviceWorker : IAsyncDisposable
{
    // 单次领作业在服务端最多挂 30 秒，超时要留出余量
    static readonly TimeSpan PollTimeout = TimeSpan.FromSeconds(45);
    static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(2);

    readonly Func<ClientConfig> _current;
    readonly string? _outputFile;
    readonly HttpClient _http;
    readonly ILogger _log;
    readonly CancellationTokenSource _stop = new();
    int _disposed;
    // 每换一次配置就取消一次，把挂在旧服务端上的长轮询叫回来；正在打印的作业不受影响
    CancellationTokenSource _epoch = new();
    Task? _loop;
    DeviceStatus _status = new(DeviceState.NotConfigured, "还没有配置。", null);

    /// <param name="current">取最新配置。配置变了要调用 <see cref="ConfigChanged"/>。</param>
    /// <param name="outputFile">自动化测试用：不交给打印机，静默写到这个文件。</param>
    public DeviceWorker(Func<ClientConfig> current, ILoggerFactory? logging = null, string? outputFile = null)
    {
        _current = current;
        _outputFile = outputFile;
        _log = (logging ?? NullLoggerFactory.Instance).CreateLogger<DeviceWorker>();
        _http = new HttpClient { Timeout = PollTimeout };
    }

    public DeviceStatus Status => Volatile.Read(ref _status);

    public event Action? StatusChanged;

    public void Start() => _loop = Task.Run(RunAsync);

    /// <summary>配置换了：中断对旧服务端的等待，马上按新配置重新登记。</summary>
    public void ConfigChanged() => Interlocked.Exchange(ref _epoch, new CancellationTokenSource()).Cancel();

    /// <summary>在本机打一张测试页，不经过服务端。config 为 null 时用当前保存的配置。</summary>
    public async Task PrintTestPageAsync(ClientConfig? config = null, CancellationToken ct = default)
    {
        var before = Status;
        Set(DeviceState.Printing, "正在打印测试页…");
        var during = Status;
        var printed = false;
        try
        {
            await Task.Run(() => PrintService.PrintTestPage(config ?? _current(), _outputFile), ct);
            printed = true;
        }
        finally
        {
            // 打印期间主循环可能已经改了状态（比如服务端掉线），那就不动它
            if (ReferenceEquals(Status, during)) Set(before.State, before.Message, printed ? DateTimeOffset.Now : null);
        }
    }

    async Task RunAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            var config = _current();
            if (!config.IsComplete)
            {
                Set(DeviceState.NotConfigured, "请填写服务端地址并选择打印机，然后点保存。");
                if (!await PauseAsync(TimeSpan.FromSeconds(1))) break;
                continue;
            }
            var epoch = _epoch;
            try
            {
                Set(DeviceState.Connecting, $"正在连接 {config.ServerUrl}…");
                await RegisterAsync(config, epoch.Token);
                Set(DeviceState.Online, $"已连接 {config.ServerUrl}");
                await PollAsync(config, epoch.Token);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException) when (epoch.IsCancellationRequested)
            {
                continue;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "与服务端的通信中断。");
                Set(DeviceState.Offline, $"连不上服务端：{Describe(ex)}");
                if (!await PauseAsync(RetryDelay)) break;
            }
        }
    }

    async Task RegisterAsync(ClientConfig config, CancellationToken ct)
    {
        using var response = await _http.PostAsJsonAsync(config.ServerUrl + Routes.ClientRegister,
            new RegisterRequest(config.DeviceId, config.DisplayName), ClientJsonContext.Default.RegisterRequest, ct);
        response.EnsureSuccessStatusCode();
    }

    async Task PollAsync(ClientConfig config, CancellationToken ct)
    {
        // 配置在等待期间被改过就回到外层，用新配置重新登记
        while (!ct.IsCancellationRequested && ReferenceEquals(config, _current()))
        {
            using var response = await _http.PostAsJsonAsync(config.ServerUrl + Routes.ClientPoll,
                new PollRequest(config.DeviceId), ClientJsonContext.Default.PollRequest, ct);
            if (response.StatusCode == HttpStatusCode.NoContent) continue;
            response.EnsureSuccessStatusCode();
            await PrintAsync(config, response);
        }
    }

    async Task PrintAsync(ClientConfig config, HttpResponseMessage response)
    {
        var jobId = Header(response, Headers.JobId);
        var remaining = int.TryParse(Header(response, Headers.ExpiresIn), out var seconds) ? seconds : 0;
        var copies = int.TryParse(Header(response, Headers.Copies), out var count) && count >= 1 ? count : 1;
        if (jobId is null) throw new InvalidOperationException("领到的作业没有带作业 ID。");

        // 过了有效期的作业不再打印：使用者早就不在打印机前了
        if (remaining <= 0)
        {
            _log.LogInformation("作业 {JobId} 送到时已经过期，不打印。", jobId);
            await ReportAsync(config, jobId, JobState.Expired, "设备收到时作业已经过了有效期。");
            return;
        }

        var watch = Stopwatch.StartNew();
        Set(DeviceState.Printing, $"正在打印 {Short(jobId)}，{copies} 份…");
        try
        {
            var pdf = await response.Content.ReadAsByteArrayAsync(_stop.Token);
            await Task.Run(() => PrintService.PrintPdf(pdf, config.PrinterName, copies, config.Dpi, _outputFile), _stop.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "作业 {JobId} 打印失败。", jobId);
            await ReportAsync(config, jobId, JobState.Failed, ex.Message);
            Set(DeviceState.Online, $"上一个作业没有打印成功：{ex.Message}", DateTimeOffset.Now);
            return;
        }

        await ReportAsync(config, jobId, JobState.Completed, null);
        _log.LogInformation("作业 {JobId} 已送入打印队列：{Copies} 份，{Elapsed} ms。", jobId, copies, watch.ElapsedMilliseconds);
        Set(DeviceState.Online, $"已连接 {config.ServerUrl}", DateTimeOffset.Now);
    }

    // 回报失败时服务端在宽限期之后会把作业记为过期，所以这里只做有限的几次重试
    async Task ReportAsync(ClientConfig config, string jobId, JobState state, string? error)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var response = await _http.PostAsJsonAsync(config.ServerUrl + Routes.Report(jobId),
                    new ReportRequest(config.DeviceId, state, error), ClientJsonContext.Default.ReportRequest, _stop.Token);
                // 作业已经不在了（比如服务端重启过）：重试也不会有结果
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    _log.LogInformation("回报作业 {JobId} 的结果时，服务端已经没有这个作业，不再重试。", jobId);
                    return;
                }
                response.EnsureSuccessStatusCode();
                return;
            }
            catch (Exception ex) when (attempt < 5 && (ex is HttpRequestException or TaskCanceledException))
            {
                if (!await PauseAsync(TimeSpan.FromSeconds(1))) return;
            }
        }
    }

    async Task<bool> PauseAsync(TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay, _stop.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    void Set(DeviceState state, string message, DateTimeOffset? lastJobAt = null)
    {
        var status = new DeviceStatus(state, message, lastJobAt ?? _status.LastJobAt);
        Volatile.Write(ref _status, status);
        StatusChanged?.Invoke();
    }

    static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    static string Short(string jobId) => jobId.Length <= 8 ? jobId : jobId[..8];

    static string Describe(Exception ex) => ex switch
    {
        HttpRequestException failure => failure.StatusCode is null ? "服务端没有响应。" : $"服务端返回了 {(int)failure.StatusCode}。",
        TaskCanceledException => "等待服务端响应超时。",
        _ => ex.Message,
    };

    /// <summary>停止主循环并释放资源。可以重复调用：无界面客户端按 --exit-after 退出时，主程序释放一次，进程退出事件里又释放一次。</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _stop.Cancel();
        Volatile.Read(ref _epoch).Cancel();
        if (_loop is not null)
        {
            try { await _loop.ConfigureAwait(false); }
            catch (Exception ex) { _log.LogError(ex, "主循环异常退出。"); }
        }
        _http.Dispose();
        _stop.Dispose();
    }
}
