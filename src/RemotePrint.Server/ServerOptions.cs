namespace RemotePrint.Server;

/// <summary>服务端的运行参数。</summary>
public sealed class ServerOptions
{
    public const int DefaultPort = 53980;

    public string DataDir { get; set; } = DefaultDataDir();
    public int MaxCopies { get; set; } = 100;
    public long MaxBodyBytes { get; set; } = 20L * 1024 * 1024;
    public JobWindows Windows { get; set; } = new();

    /// <summary>服务端自带的 Windows 服务没有自己的工作目录，数据必须放在应用目录之外。</summary>
    public static string DefaultDataDir() =>
        OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "RemotePrint")
            : Path.Combine(AppContext.BaseDirectory, "data");
}

/// <summary>作业的各个时间窗口。</summary>
public sealed class JobWindows
{
    public TimeSpan DeviceWait { get; set; } = TimeSpan.FromSeconds(5);
    public TimeSpan TransferIdle { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan DefaultValidity { get; set; } = TimeSpan.FromSeconds(60);
    public TimeSpan MaxValidity { get; set; } = TimeSpan.FromSeconds(300);
    public TimeSpan Grace { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan PollTimeout { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan OnlineWindow { get; set; } = TimeSpan.FromSeconds(35);
}
