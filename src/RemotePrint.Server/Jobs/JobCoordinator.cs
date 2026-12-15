using System.Collections.Concurrent;
using System.Text.Json;
using RemotePrint.Contracts;
using RemotePrint.Server.Callbacks;
using RemotePrint.Server.Devices;
using RemotePrint.Server.Storage;

namespace RemotePrint.Server.Jobs;
public enum SubmitOutcome
{
    Accepted,
    Replay,
    Offline,
    DeliveryFailed,
}

public sealed record SubmitResult(SubmitOutcome Outcome, Job? Job = null, JobRow? Existing = null);

/// <summary>受理提交、接收回报、按时间窗口结束作业。作业从受理到结束的规则都在这里。</summary>
public sealed class JobCoordinator(
    Store store,
    DeviceDirectory devices,
    ServerOptions options,
    TimeProvider time,
    CallbackDispatcher callbacks,
    ILogger<JobCoordinator> logger)
{
    readonly ConcurrentDictionary<string, Job> _active = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>按请求 ID 找作业，进行中的和已经结束的都算。</summary>
    public async Task<JobRow?> FindByRequestIdAsync(string requestId, CancellationToken ct)
    {
        foreach (var job in _active.Values)
        {
            if (string.Equals(job.RequestId, requestId, StringComparison.Ordinal)) return job.Row;
        }
        return await store.FindJobByRequestIdAsync(requestId, ct).ConfigureAwait(false);
    }

    public async Task<JobInfo?> GetAsync(string jobId, CancellationToken ct)
    {
        if (_active.TryGetValue(jobId, out var job)) return job.Snapshot();
        var row = await store.FindJobAsync(jobId, ct).ConfigureAwait(false);
        return row?.ToInfo();
    }

    /// <summary>受理一次提交。调用方已经校验过参数、读完了请求体，也查过重放。</summary>
    public async Task<SubmitResult> SubmitAsync(JobRow draft, byte[] pdf, CancellationToken ct)
    {
        // 设备不在线就不建作业：建了也没人领，还要让业务系统以为已经受理
        var poll = await devices.WaitForPollAsync(draft.DeviceId, options.Windows.DeviceWait, ct).ConfigureAwait(false);
        if (poll is null)
        {
            // 等待期间，同一个请求 ID 可能已经被并发的另一个请求受理并交给了设备
            var racing = await store.FindJobByRequestIdAsync(draft.RequestId, ct).ConfigureAwait(false);
            return racing is null ? new SubmitResult(SubmitOutcome.Offline) : new SubmitResult(SubmitOutcome.Replay, Existing: racing);
        }

        var job = new Job { Row = draft, Pdf = pdf };
        if (!await store.TryInsertJobAsync(draft, ct).ConfigureAwait(false))
        {
            // 同一个请求 ID 并发提交时只有一条插得进去，其余按重放处理
            var existing = await store.FindJobByRequestIdAsync(draft.RequestId, ct).ConfigureAwait(false);
            return new SubmitResult(SubmitOutcome.Replay, Existing: existing);
        }
        Track(job);
        logger.LogInformation("作业 {JobId} 受理：设备 {DeviceId}，{Copies} 份，{Bytes} 字节。", job.JobId, job.DeviceId, draft.Copies, pdf.Length);

        // 领作业请求可能刚好在等待期间结束了：交不上就放进设备的积压队列，等它下一次来领
        if (!devices.TryDeliver(poll, job)) devices.Enqueue(job.DeviceId, job);

        if (await job.Delivery.Task.ConfigureAwait(false)) return new SubmitResult(SubmitOutcome.Accepted, job);
        return new SubmitResult(SubmitOutcome.DeliveryFailed, job);
    }

    /// <summary>把作业交给巡检：之后到期的作业会被置为 Expired。</summary>
    internal void Track(Job job) => _active[job.JobId] = job;

    /// <summary>PDF 没有送完：作业明确失败，设备手里没有完整的 PDF，不会打印。</summary>
    public Task FailDeliveryAsync(Job job, CancellationToken ct) =>
        FinishAsync(job, JobState.Failed, "PDF 没有送完。", ct);

    /// <summary>
    /// 文档转换失败：作业没有交给设备，一建立就是终态，之后可以按 jobId 查询，重放时返回它的信息。
    /// 返回 null；同一个请求 ID 在等待和转换期间已经被别的请求受理时，返回那个作业存的响应，调用方按重放处理。
    /// </summary>
    public async Task<string?> FailConversionAsync(JobRow draft, string reason, CancellationToken ct)
    {
        var at = time.GetUtcNow();
        var info = draft.ToInfo() with { State = JobState.Failed, FinishedAt = at, Error = reason };
        var row = draft with
        {
            State = JobState.Failed,
            PdfSize = 0,
            FinishedAt = at,
            Error = reason,
            Response = JsonSerializer.Serialize(info, Contracts.Json.Context.JobInfo),
        };
        // 作业一建立就是终态，回调记录和它在同一个事务里写入。回调可能赶在提交接口返回之前就发出去
        if (!await store.TryInsertJobAsync(row, CallbackRow.For(row, JobState.Failed, reason, at), ct).ConfigureAwait(false))
        {
            return (await store.FindJobByRequestIdAsync(draft.RequestId, ct).ConfigureAwait(false))?.Response;
        }
        callbacks.Wake();
        return null;
    }

    public async Task<ReportVerdict> ReportAsync(string jobId, JobState state, string? error, CancellationToken ct)
    {
        if (!_active.TryGetValue(jobId, out var job)) return ReportVerdict.NotOpen;
        return await FinishAsync(job, state, error, ct).ConfigureAwait(false) ? ReportVerdict.Accepted : ReportVerdict.NotOpen;
    }

    /// <summary>结束还在进行的作业：到期的置为 Expired。</summary>
    public async Task SweepAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        foreach (var job in _active.Values)
        {
            if (!job.IsPending) continue;
            var deadline = job.Row.ExpiresAt + (job.IsDelivered ? options.Windows.Grace : TimeSpan.Zero);
            if (now < deadline) continue;
            await FinishAsync(job, JobState.Expired, job.IsDelivered ? "到期没有收到设备的结果。" : "到期前没有送到设备。", ct).ConfigureAwait(false);
        }
    }

    async Task<bool> FinishAsync(Job job, JobState state, string? error, CancellationToken ct)
    {
        var at = time.GetUtcNow();
        if (!job.TryFinish(state, error, at)) return false;
        try
        {
            // 终态和它的回调记录在同一个事务里写入，不会出现作业结束了却没有回调记录的情况
            await store.TryFinishAsync(job.JobId, state, error, at, CallbackRow.For(job.Row, state, error, at), ct).ConfigureAwait(false);
            callbacks.Wake();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 内存里的状态已经结束；库里那一行等下次写入或重启时的恢复处理
            logger.LogError(ex, "作业 {JobId} 的终态没有写进数据库。", job.JobId);
        }
        _active.TryRemove(job.JobId, out _);
        logger.LogInformation("作业 {JobId} 结束：{State}{Detail}", job.JobId, state, string.IsNullOrEmpty(error) ? "" : "，原因：" + error);
        return true;
    }
}

public enum ReportVerdict
{
    Accepted,
    NotOpen,
}
