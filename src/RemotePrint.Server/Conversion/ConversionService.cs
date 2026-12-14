using Microsoft.Extensions.Hosting;

namespace RemotePrint.Server.Conversion;

/// <summary>服务启动时准备文档转换（清理、补建配置目录），启动完成之后在后台预热，停止时等转换收场。</summary>
public sealed class ConversionService(DocumentConverter converter, IHostApplicationLifetime lifetime) : IHostedService
{
    static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(15);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        converter.Prepare();
        // 预热要等启动完成：它占 CPU，不能拖慢服务起来
        lifetime.ApplicationStarted.Register(() => converter.StartWarmUp(lifetime.ApplicationStopping));
        return Task.CompletedTask;
    }

    // 宿主先发出 ApplicationStopping（还在跑的 LibreOffice 进程随即被结束），再逐个停止托管服务
    public Task StopAsync(CancellationToken cancellationToken) => converter.StopAsync(StopTimeout);
}
