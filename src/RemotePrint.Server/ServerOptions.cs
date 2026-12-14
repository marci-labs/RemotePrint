namespace RemotePrint.Server;

/// <summary>服务端的运行参数。</summary>
public sealed class ServerOptions
{
    public const int DefaultPort = 53980;

    public string DataDir { get; set; } = DefaultDataDir();
    public int MaxCopies { get; set; } = 100;
    public long MaxBodyBytes { get; set; } = 20L * 1024 * 1024;
    public JobWindows Windows { get; set; } = new();
    public ConversionOptions Conversion { get; set; } = new();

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

/// <summary>文档转换的参数。</summary>
public sealed class ConversionOptions
{
    public const int MaxConversionsLimit = 32;

    /// <summary>LibreOffice 主程序的位置。不给就取标准安装位置。</summary>
    public string? LibreOfficePath { get; set; }

    /// <summary>同时进行的转换数，也就是配置目录的个数。0 表示取默认值（见 <see cref="DefaultConcurrency"/>）。</summary>
    public int MaxConversions { get; set; }

    public TimeSpan QueueTimeout { get; set; } = TimeSpan.FromSeconds(30);
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>不指定并发个数时，取 CPU 逻辑核心数的一半，最少 2、最多 5。</summary>
    public static int DefaultConcurrency(int logicalCores) => Math.Clamp(logicalCores / 2, 2, 5);

    public int Concurrency => MaxConversions > 0 ? MaxConversions : DefaultConcurrency(Environment.ProcessorCount);
}
