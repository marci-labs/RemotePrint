using RemotePrint.Server;
using RemotePrint.Server.Callbacks;
using RemotePrint.Server.Devices;
using RemotePrint.Server.Jobs;
using RemotePrint.Server.Storage;

namespace RemotePrint.Server.Maintenance;

/// <summary>后台巡检：按时间窗口结束作业，把设备的最近在线时间落库，清理过了保留期的作业记录。</summary>
public sealed class MaintenanceService(IServiceProvider services, ILogger<MaintenanceService> logger) : BackgroundService
{
    const string RestartReason = "服务重启时作业没有完成。";
    static readonly TimeSpan CleanupInterval = TimeSpan.FromDays(1);

    // 启动后先等一会儿再清理：让刚起来的服务和头几个作业站稳
    static readonly TimeSpan FirstCleanupDelay = TimeSpan.FromMinutes(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var store = services.GetRequiredService<Store>();
        var coordinator = services.GetRequiredService<JobCoordinator>();
        var devices = services.GetRequiredService<DeviceDirectory>();
        var time = services.GetRequiredService<TimeProvider>();
        var callbacks = services.GetRequiredService<CallbackDispatcher>();

        // PDF 没有保存，上次运行没做完的作业补不了，只能作废。带了回调地址的，回调记录和终态一起写下
        var now = time.GetUtcNow();
        var expired = await store.ExpirePendingAsync(RestartReason, now, stoppingToken);
        if (expired > 0)
        {
            logger.LogInformation("上次运行留下 {Count} 个未完成的作业，已置为 Expired。", expired);
            callbacks.Wake();
        }
        var nextCleanup = now + FirstCleanupDelay;

        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250), time);
        while (true)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken)) break;
                now = time.GetUtcNow();
                await coordinator.SweepAsync(stoppingToken);
                foreach (var session in devices.SessionsToPersist())
                {
                    await store.TouchDeviceAsync(session.DeviceId, session.LastSeen, stoppingToken);
                    devices.MarkPersisted(session);
                }
                if (now >= nextCleanup)
                {
                    await CleanupAsync(now, stoppingToken);
                    nextCleanup = now + CleanupInterval;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "后台巡检出错。");
            }
        }
    }

    /// <summary>清掉建立时间早于「现在减去保留期」的作业记录和它们的回调记录，返回清掉的作业数。</summary>
    public async Task<int> CleanupAsync(DateTimeOffset now, CancellationToken ct)
    {
        var store = services.GetRequiredService<Store>();
        var retention = services.GetRequiredService<ServerOptions>().JobRetention;
        var count = await store.DeleteJobsCreatedBeforeAsync(now - retention, ct);
        if (count > 0) logger.LogInformation("清理了 {Count} 条建立时间超过 {Days:0.#} 天的作业记录。", count, retention.TotalDays);
        return count;
    }
}
