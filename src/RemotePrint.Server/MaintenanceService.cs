using RemotePrint.Server;
using RemotePrint.Server.Devices;
using RemotePrint.Server.Jobs;
using RemotePrint.Server.Storage;

namespace RemotePrint.Server.Maintenance;

/// <summary>后台巡检：按时间窗口结束作业，把设备的最近在线时间落库。</summary>
public sealed class MaintenanceService(IServiceProvider services, ILogger<MaintenanceService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var store = services.GetRequiredService<Store>();
        var coordinator = services.GetRequiredService<JobCoordinator>();
        var devices = services.GetRequiredService<DeviceDirectory>();
        var time = services.GetRequiredService<TimeProvider>();

        // PDF 没有保存，上次运行没做完的作业补不了，只能作废
        var expired = await store.ExpirePendingAsync("服务重启时作业没有完成。", time.GetUtcNow(), stoppingToken);
        if (expired > 0) logger.LogInformation("上次运行留下 {Count} 个未完成的作业，已置为 Expired。", expired);

        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250), time);
        while (true)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken)) break;
                await coordinator.SweepAsync(stoppingToken);
                foreach (var session in devices.SessionsToPersist())
                {
                    await store.TouchDeviceAsync(session.DeviceId, session.LastSeen, stoppingToken);
                    devices.MarkPersisted(session);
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
}
