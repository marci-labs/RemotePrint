using Microsoft.Extensions.Options;
using RemotePrint.Server.Api;
using RemotePrint.Server.Conversion;
using RemotePrint.Server.Devices;
using RemotePrint.Server.Jobs;
using RemotePrint.Logging;
using RemotePrint.Server.Maintenance;
using RemotePrint.Server.Storage;

namespace RemotePrint.Server;

/// <summary>组装服务端：配置、存储、设备目录、作业协调和接口。测试也用它起一个真实的服务端。</summary>
public static class RemotePrintHost
{
    static readonly Dictionary<string, string> Switches = new(StringComparer.OrdinalIgnoreCase)
    {
        ["--data-dir"] = "Server:DataDir",
        ["--max-copies"] = "Server:MaxCopies",
        ["--device-wait"] = "Server:Windows:DeviceWait",
        ["--transfer-idle"] = "Server:Windows:TransferIdle",
        ["--validity"] = "Server:Windows:DefaultValidity",
        ["--grace"] = "Server:Windows:Grace",
        ["--poll-timeout"] = "Server:Windows:PollTimeout",
        ["--online-window"] = "Server:Windows:OnlineWindow",
        ["--max-body-bytes"] = "Server:MaxBodyBytes",
        ["--libreoffice"] = "Server:Conversion:LibreOfficePath",
        ["--max-conversions"] = "Server:Conversion:MaxConversions",
        ["--conversion-queue"] = "Server:Conversion:QueueTimeout",
        ["--conversion-timeout"] = "Server:Conversion:Timeout",
    };

    /// <param name="configureServices">追加或者替换容器里的注册，在默认注册之后调用。测试用它换掉 LibreOffice。</param>
    public static WebApplication Build(string[] args, Action<IServiceCollection>? configureServices = null)
    {
        // 以 Windows 服务运行时工作目录是系统目录，内容根要指到应用所在目录；这一项只能在创建构造器时给
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });

        builder.Host.UseWindowsService();
        builder.Configuration.AddInMemoryCollection(ReadSwitches(args));
        // 默认监听所有网卡上的固定端口：客户端在别的机器上。命令行的 --urls 和环境变量 ASPNETCORE_URLS 都能覆盖
        if (string.IsNullOrWhiteSpace(builder.Configuration["urls"]))
        {
            builder.WebHost.UseUrls($"http://0.0.0.0:{ServerOptions.DefaultPort}");
        }

        var section = builder.Configuration.GetSection("Server");
        builder.Services.AddOptions<ServerOptions>()
            .Bind(section)
            .Validate(o => o.MaxCopies >= 1, "MaxCopies 至少是 1。")
            .Validate(o => o.MaxBodyBytes >= 1024 * 1024, "MaxBodyBytes 至少是 1 MB。")
            .Validate(o => o.Windows.DeviceWait > TimeSpan.Zero && o.Windows.TransferIdle > TimeSpan.Zero
                && o.Windows.DefaultValidity > TimeSpan.Zero && o.Windows.MaxValidity >= o.Windows.DefaultValidity
                && o.Windows.Grace >= TimeSpan.Zero && o.Windows.PollTimeout > TimeSpan.Zero && o.Windows.OnlineWindow >= o.Windows.PollTimeout,
                "时间窗口必须是正数；最长有效期不小于默认有效期；在线判定窗口不小于轮询窗口。")
            .Validate(o => o.Conversion.MaxConversions is >= 0 and <= ConversionOptions.MaxConversionsLimit,
                $"MaxConversions 取 0（默认）或者 1 到 {ConversionOptions.MaxConversionsLimit}。")
            .Validate(o => o.Conversion.QueueTimeout > TimeSpan.Zero && o.Conversion.Timeout > TimeSpan.Zero,
                "转换的排队时间和单次转换时间必须是正数。")
            .ValidateOnStart();
        builder.Services.AddSingleton(sp => sp.GetRequiredService<IOptions<ServerOptions>>().Value);

        var dataDir = Path.GetFullPath(section["DataDir"] ?? ServerOptions.DefaultDataDir());
        Directory.CreateDirectory(dataDir);

        // 应用自己按 MaxBodyBytes 判断并给出带说明的 413；这里放宽一层，免得请求还没进应用就被掐断
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            var maxBody = section.GetValue("MaxBodyBytes", new ServerOptions().MaxBodyBytes);
            kestrel.Limits.MaxRequestBodySize = maxBody + 1024 * 1024;
        });

        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(_ => new Store(Path.Combine(dataDir, "remoteprint.db")));
        builder.Services.AddSingleton<DeviceDirectory>();
        builder.Services.AddSingleton<JobCoordinator>();
        builder.Services.AddSingleton<SubmitHandler>();
        builder.Services.AddSingleton<PollHandler>();
        builder.Services.AddHostedService<MaintenanceService>();
        builder.Services.AddSingleton<ILibreOffice>(sp => new LibreOfficeProcess(LibreOfficeLocator.Resolve(
            sp.GetRequiredService<IOptions<ServerOptions>>().Value.Conversion.LibreOfficePath)));
        builder.Services.AddSingleton<DocumentConverter>();
        builder.Services.AddHostedService<ConversionService>();
        configureServices?.Invoke(builder.Services);
        // 框架每个请求会写四五条日志，长轮询下太吵；接口层自己每个请求记一行
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        // 由容器创建的日志提供程序，容器停掉时才会释放它手里的日志文件句柄
        builder.Logging.Services.AddSingleton<ILoggerProvider>(_ => new FileLoggerProvider(Path.Combine(dataDir, "logs"), "server", TimeProvider.System));

        var app = builder.Build();
        app.MapRemotePrintApi();
        app.Lifetime.ApplicationStarted.Register(() =>
        {
            var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("RemotePrint.Server");
            log.LogInformation("RemotePrint 服务端已启动：监听 {Urls}，数据目录 {DataDir}。", string.Join(", ", app.Urls), dataDir);
        });
        return app;
    }

    static IEnumerable<KeyValuePair<string, string?>> ReadSwitches(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (Switches.TryGetValue(args[i], out var key)) yield return new KeyValuePair<string, string?>(key, args[++i]);
        }
    }
}
