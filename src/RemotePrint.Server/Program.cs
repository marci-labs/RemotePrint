using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RemotePrint.Server;

using var app = RemotePrintHost.Build(args);
try
{
    // 先单独校验参数：写错时只给一句看得懂的提示，不留一屏堆栈
    _ = app.Services.GetRequiredService<IOptions<ServerOptions>>().Value;
    app.Run();
}
catch (OptionsValidationException ex)
{
    // 这条日志同时进控制台和文件：以服务运行时控制台看不见，靠文件排障
    app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("RemotePrint.Server")
        .LogError("服务端没有启动，检查启动参数：{Message}", ex.Message);
    Environment.ExitCode = 1;
}
