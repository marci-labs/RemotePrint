using RemotePrint.Contracts;
using RemotePrint.Server.Storage;

namespace RemotePrint.Server.Jobs;

/// <summary>一个进行中的作业：内存里的 PDF，加上只在结束之前才有意义的状态。</summary>
public sealed class Job
{
    readonly object _gate = new();
    JobState _state = JobState.Pending;
    string? _error;
    DateTimeOffset? _finishedAt;
    bool _delivered;

    public string JobId => Row.JobId;
    public string DeviceId => Row.DeviceId;
    public required byte[] Pdf { get; init; }

    /// <summary>受理时写进数据库的那一行。之后的状态用 <see cref="Snapshot"/> 取。</summary>
    public required JobRow Row { get; init; }

    /// <summary>PDF 交给设备的结果：true 表示整个响应已经写完，false 表示没有送完。</summary>
    public TaskCompletionSource<bool> Delivery { get; } = NewSignal<bool>();

    /// <summary>作业进入终态。</summary>
    public TaskCompletionSource<JobInfo> Finished { get; } = NewSignal<JobInfo>();

    public bool IsPending
    {
        get { lock (_gate) return _state == JobState.Pending; }
    }

    public bool IsDelivered
    {
        get { lock (_gate) return _delivered; }
    }

    public string RequestId => Row.RequestId;

    public JobInfo Snapshot()
    {
        lock (_gate) return Row.ToInfo() with { State = _state, Error = _error, FinishedAt = _finishedAt };
    }

    /// <summary>把作业从 Pending 切换成终态。只有第一个调用生效；返回 false 说明作业已经结束。</summary>
    public bool TryFinish(JobState state, string? error, DateTimeOffset at)
    {
        lock (_gate)
        {
            if (_state != JobState.Pending) return false;
            _state = state;
            _error = error;
            _finishedAt = at;
        }
        Finished.TrySetResult(Snapshot());
        // 作业结束了就不再等送达结果，提交方要靠它返回
        Delivery.TrySetResult(false);
        return true;
    }

    public void SetDelivered(bool delivered)
    {
        lock (_gate) _delivered = delivered;
        Delivery.TrySetResult(delivered);
    }

    static TaskCompletionSource<T> NewSignal<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
