using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using RemotePrint.Contracts;
using RemotePrint.Server.Storage;

namespace RemotePrint.Server.Callbacks;

/// <summary>
/// 把进入终态的作业投递到业务系统给的回调地址。投递记录在库里：这里只负责取出到期的、发出去、记下结果。
/// 没投成的按间隔重试，重试完仍没投成记为死信。服务重启后接着按库里记的计划投。
/// </summary>
public sealed class CallbackDispatcher(
    IHttpClientFactory http,
    Store store,
    ServerOptions options,
    TimeProvider time,
    ILogger<CallbackDispatcher> logger) : BackgroundService
{
    // 每隔这么久看一次有没有到期的重试；作业刚进入终态时会被叫醒，第一次投递不用等到下一次
    static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    const int BatchSize = 32;

    readonly SemaphoreSlim _wake = new(0, 1);
    readonly SemaphoreSlim _slots = new(options.Callback.Concurrency);
    readonly ConcurrentDictionary<string, byte> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    int _signalled;

    /// <summary>有作业刚进入终态时调用：后台循环马上去看一次。</summary>
    public void Wake()
    {
        // 多次叫醒合成一次：已经在等着的那一次还没被取走时就不再放信号
        if (Interlocked.Exchange(ref _signalled, 1) == 1) return;
        _wake.Release();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // 先清掉叫醒标记再去看：看的过程中来的叫醒会留下信号，下一轮立刻开始，刚到的记录不会被漏掉
                Interlocked.Exchange(ref _signalled, 0);
                await PumpAsync(stoppingToken).ConfigureAwait(false);
                await _wake.WaitAsync(PollInterval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "回调投递出错。");
                try { await _wake.WaitAsync(PollInterval, stoppingToken).ConfigureAwait(false); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            }
        }
    }

    async Task PumpAsync(CancellationToken ct)
    {
        var due = await store.DueCallbacksAsync(time.GetUtcNow(), BatchSize, ct).ConfigureAwait(false);
        foreach (var row in due)
        {
            // 上一次还没投完（比如正卡在超时上）的记录不重复投
            if (!_inFlight.TryAdd(row.JobId, 0)) continue;
            _ = DeliverAsync(row, ct);
        }
    }

    /// <summary>投一条记录。传进来的可能是排队之前的旧快照，所以真正发之前会重新读库。</summary>
    internal async Task DeliverAsync(CallbackRow stale, CancellationToken ct)
    {
        try
        {
            await _slots.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // 防回归警示：传进来的可能是等名额之前的旧快照，这会儿它可能已经投成、或者已经排到了下一次；不重读就会重复投或者提前投
                var row = await store.FindCallbackAsync(stale.JobId, ct).ConfigureAwait(false);
                if (row is null || row.State != CallbackState.Pending || row.NextAttemptAt > time.GetUtcNow()) return;
                var watch = Stopwatch.StartNew();
                var failure = await SendAsync(row, ct).ConfigureAwait(false);
                var now = time.GetUtcNow();
                var attempts = row.Attempts + 1;
                CallbackRow updated;
                if (failure is null)
                {
                    updated = row with
                    {
                        State = CallbackState.Delivered, Attempts = attempts, NextAttemptAt = null, LastError = null, DeliveredAt = now, UpdatedAt = now,
                    };
                    logger.LogInformation("回调 {JobId} 已投递：第 {Attempts} 次，{Elapsed} ms。", row.JobId, attempts, watch.ElapsedMilliseconds);
                }
                else if (attempts >= options.Callback.MaxAttempts)
                {
                    updated = row with { State = CallbackState.Dead, Attempts = attempts, NextAttemptAt = null, LastError = failure, UpdatedAt = now };
                    logger.LogError("回调 {JobId} 投了 {Attempts} 次都没有成功，不再重试：{Reason}", row.JobId, attempts, failure);
                }
                else
                {
                    var delay = options.Callback.DelayAfter(attempts);
                    updated = row with { Attempts = attempts, NextAttemptAt = now + delay, LastError = failure, UpdatedAt = now };
                    logger.LogWarning("回调 {JobId} 第 {Attempts} 次投递没有成功：{Reason}；{Delay:0.#} 秒后重试。",
                        row.JobId, attempts, failure, delay.TotalSeconds);
                }
                await store.RecordCallbackAttemptAsync(updated, ct).ConfigureAwait(false);
            }
            finally
            {
                _slots.Release();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 服务正在停止：这一次不算，记录还是待投，重启后接着投
        }
        catch (Exception ex)
        {
            // 结果没有写回库里：记录还是待投，下一轮会再投一次
            logger.LogError(ex, "回调 {JobId} 的投递结果没有写进数据库。", stale.JobId);
        }
        finally
        {
            _inFlight.TryRemove(stale.JobId, out _);
        }
    }

    /// <summary>发一次。返回 null 表示成功，否则是没投成的原因。</summary>
    async Task<string?> SendAsync(CallbackRow row, CancellationToken ct)
    {
        var timeout = options.Callback.Timeout;
        using var abort = CancellationTokenSource.CreateLinkedTokenSource(ct);
        abort.CancelAfter(timeout);
        try
        {
            var client = http.CreateClient(CallbackOptions.HttpClientName);
            using var content = new StringContent(row.Payload, Encoding.UTF8, "application/json");
            using var response = await client.PostAsync(row.Url, content, abort.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode ? null : $"接收方返回 HTTP {(int)response.StatusCode}";
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 服务停止引起的中断不在这里处理，让它往上走；留在这里的只有超时
            return $"接收方在 {timeout.TotalSeconds:0.#} 秒内没有响应";
        }
        catch (HttpRequestException ex)
        {
            return "连不上接收方：" + ex.Message;
        }
        catch (Exception ex)
        {
            // 地址虽然能解析成 http 或 https，请求时仍可能被拒绝，比如主机名不合法
            return "回调地址无法请求：" + ex.Message;
        }
    }
}
