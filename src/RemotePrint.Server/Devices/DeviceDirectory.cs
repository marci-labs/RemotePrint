using System.Collections.Concurrent;
using RemotePrint.Server.Jobs;

namespace RemotePrint.Server.Devices;

/// <summary>设备挂着的一条领作业请求。作业来了通过它交给 HTTP 响应。</summary>
public sealed class PendingPoll
{
    readonly TaskCompletionSource<Job> _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>这条领作业请求还在不在。请求超时或断开之后为 false，不能再往里交作业。</summary>
    public volatile bool Active = true;

    public Task<Job> Task => _signal.Task;

    public bool TryDeliver(Job job)
    {
        lock (_signal)
        {
            if (!Active) return false;
            return _signal.TrySetResult(job);
        }
    }

    public void Close()
    {
        lock (_signal) Active = false;
    }
}

/// <summary>一台设备在服务端里的样子：最后一次来领作业的时间，挂着的领作业请求，以及等它来领的作业。</summary>
public sealed class DeviceSession
{
    public required string DeviceId { get; init; }
    public string DisplayName = string.Empty;
    public DateTimeOffset LastSeen;
    public DateTimeOffset LastSeenSaved = DateTimeOffset.MinValue;
    public bool Registered;
    public PendingPoll? Poll;
    public readonly Queue<Job> Backlog = new();
    public readonly object Gate = new();
}

/// <summary>设备目录：哪些设备在线，以及把作业交到设备挂着的领作业请求上。</summary>
public sealed class DeviceDirectory(ServerOptions options, TimeProvider time)
{
    // 设备 ID 来自电脑名，Windows 上电脑名不区分大小写
    readonly ConcurrentDictionary<string, DeviceSession> _sessions = new(StringComparer.OrdinalIgnoreCase);

    public DeviceSession Touch(string deviceId, string? displayName = null)
    {
        var now = time.GetUtcNow();
        var session = _sessions.GetOrAdd(deviceId, id => new DeviceSession
        {
            DeviceId = id,
            DisplayName = id,
            LastSeen = now,
        });
        lock (session.Gate)
        {
            session.LastSeen = now;
            if (!string.IsNullOrWhiteSpace(displayName)) session.DisplayName = displayName.Trim();
        }
        return session;
    }

    public bool IsKnown(string deviceId) => _sessions.ContainsKey(deviceId);

    /// <summary>设备登记：记下显示名称。登记过的设备，最近在线时间才会写库。</summary>
    public DeviceSession Register(string deviceId, string displayName)
    {
        var session = Touch(deviceId, displayName);
        lock (session.Gate)
        {
            session.DisplayName = displayName;
            session.Registered = true;
        }
        return session;
    }

    /// <summary>等设备的领作业请求出现，最多等 timeout。返回 null 表示这段时间里设备没有来领。</summary>
    public async Task<PendingPoll?> WaitForPollAsync(string deviceId, TimeSpan timeout, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(timeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        while (true)
        {
            if (_sessions.TryGetValue(deviceId, out var session))
            {
                lock (session.Gate)
                {
                    if (session.Poll is { Active: true } poll) return poll;
                }
            }
            // 请求方可能取消等待
            try { await Task.Delay(TimeSpan.FromMilliseconds(20), time, linked.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return null; }
        }
    }

    /// <summary>把作业交给一条领作业请求。请求已经不在了返回 false，调用方要把作业放进设备的积压队列。</summary>
    public bool TryDeliver(PendingPoll poll, Job job) => poll.TryDeliver(job);

    public void Enqueue(string deviceId, Job job)
    {
        var session = Touch(deviceId);
        lock (session.Gate) session.Backlog.Enqueue(job);
    }

    /// <summary>设备来领作业：先取积压的，没有就挂起等待，直到有作业、超时或请求断开。</summary>
    public async Task<Job?> NextJobAsync(DeviceSession session, CancellationToken requestAborted)
    {
        lock (session.Gate)
        {
            // 积压里等得太久的作业已经到期，不能再交给设备
            while (session.Backlog.TryDequeue(out var waiting))
            {
                if (waiting.IsPending) return waiting;
            }
        }

        var poll = new PendingPoll();
        lock (session.Gate)
        {
            // 同一台设备同一时间只挂一条领作业请求
            session.Poll?.Close();
            session.Poll = poll;
        }
        try
        {
            using var timeout = new CancellationTokenSource(options.Windows.PollTimeout, time);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(requestAborted, timeout.Token);
            using var close = linked.Token.Register(poll.Close);
            return await poll.Task.WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 取消和交作业可能同时发生：交上了就不能丢
            return poll.Task.IsCompletedSuccessfully ? await poll.Task.ConfigureAwait(false) : null;
        }
        finally
        {
            poll.Close();
            lock (session.Gate)
            {
                if (ReferenceEquals(session.Poll, poll)) session.Poll = null;
            }
        }
    }

    /// <summary>当前在线的设备：挂着领作业请求，或者刚来领过。</summary>
    public IReadOnlyList<DeviceSession> OnlineSessions()
    {
        var now = time.GetUtcNow();
        return _sessions.Values
            .Where(s =>
            {
                lock (s.Gate)
                {
                    return (s.Poll is { Active: true }) || now - s.LastSeen <= options.Windows.OnlineWindow;
                }
            })
            .OrderBy(s => s.DisplayName, StringComparer.CurrentCulture)
            .ToList();
    }

    /// <summary>最近在线时间变了、但还没有写库的设备。</summary>
    public List<DeviceSession> SessionsToPersist()
    {
        return _sessions.Values.Where(s =>
        {
            lock (s.Gate)
            {
                return s.Registered && s.LastSeen - s.LastSeenSaved >= TimeSpan.FromMinutes(1);
            }
        }).ToList();
    }

    public void MarkPersisted(DeviceSession session)
    {
        lock (session.Gate) session.LastSeenSaved = session.LastSeen;
    }
}
