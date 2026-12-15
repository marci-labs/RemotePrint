using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using RemotePrint.Contracts;

namespace RemotePrint.Testing;

/// <summary>收到的一次回调：哪个作业、内容是什么、什么时候收到的。</summary>
public sealed record ReceivedCallback(string JobId, JobInfo Info, DateTimeOffset At);

/// <summary>在测试里扮演业务系统的回调接收方：记下收到的每个回调，按脚本决定怎么响应。</summary>
public sealed class CallbackSink : IAsyncDisposable
{
    readonly WebApplication _app;
    readonly object _gate = new();
    readonly List<ReceivedCallback> _received = [];
    readonly ConcurrentDictionary<string, int> _attempts = new(StringComparer.OrdinalIgnoreCase);
    TaskCompletionSource _signal = NewSignal();

    CallbackSink(WebApplication app) => _app = app;

    /// <summary>给提交接口用的回调地址。</summary>
    public string Url { get; private set; } = "";

    /// <summary>第 n 次收到某个作业的回调时怎么响应（n 从 1 起）。不给就返回 204。</summary>
    public Func<HttpContext, int, Task>? Respond { get; set; }

    /// <summary>到目前为止一共收到的回调数。</summary>
    public int Count
    {
        get { lock (_gate) return _received.Count; }
    }

    public ReceivedCallback[] All
    {
        get { lock (_gate) return _received.ToArray(); }
    }

    /// <summary>某个作业的回调收到了几次。</summary>
    public int Attempts(string jobId) => _attempts.TryGetValue(jobId, out var count) ? count : 0;

    public static async Task<CallbackSink> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var sink = new CallbackSink(app);
        app.MapPost("/{**path}", sink.ReceiveAsync);
        await app.StartAsync();
        sink.Url = app.Urls.Single().TrimEnd('/') + "/print/done";
        return sink;
    }

    /// <summary>等第 index 个回调（从 0 起）。等不到抛 TimeoutException。</summary>
    public async Task<ReceivedCallback> NextAsync(int index, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            Task wait;
            lock (_gate)
            {
                if (_received.Count > index) return _received[index];
                wait = _signal.Task;
            }
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) throw new TimeoutException($"第 {index + 1} 个回调在 {timeout.TotalSeconds:0.#} 秒内没有到，一共收到 {_received.Count} 个。");
            try { await wait.WaitAsync(left); }
            catch (TimeoutException) { }
            lock (_gate)
            {
                // 别的等待者可能已经把信号换成了新的，只换自己等过的那一个
                if (ReferenceEquals(_signal.Task, wait)) _signal = NewSignal();
            }
        }
    }

    /// <summary>等一段时间，确认回调数没有再增加，返回这段时间里的数量。</summary>
    public async Task<int> CountAfterAsync(TimeSpan quiet)
    {
        var before = Count;
        await Task.Delay(quiet);
        return Count - before;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    async Task ReceiveAsync(HttpContext context)
    {
        var info = await context.Request.ReadFromJsonAsync(Json.Context.JobInfo, context.RequestAborted);
        Assert.NotNull(info);
        Assert.Equal("application/json", context.Request.ContentType?.Split(';')[0]);
        var attempt = _attempts.AddOrUpdate(info!.JobId, 1, (_, count) => count + 1);
        lock (_gate) _received.Add(new ReceivedCallback(info.JobId, info, DateTimeOffset.UtcNow));
        _signal.TrySetResult();
        if (Respond is not null) await Respond(context, attempt);
        else context.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
