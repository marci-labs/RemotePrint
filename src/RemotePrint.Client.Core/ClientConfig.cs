using System.Text.Json;
using System.Text.Json.Serialization;
using RemotePrint.Contracts;

namespace RemotePrint.Client;

/// <summary>客户端的本机配置，保存在配置文件里。</summary>
public sealed class ClientConfig
{
    public string DeviceId { get; set; } = "";
    public string ServerUrl { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string PrinterName { get; set; } = "";
    public int Dpi { get; set; } = 300;

    [JsonIgnore]
    public bool HasPrinter => !string.IsNullOrWhiteSpace(PrinterName);

    [JsonIgnore]
    public bool IsComplete => HasPrinter && !string.IsNullOrWhiteSpace(ServerUrl);

    /// <summary>服务端地址能不能当作 http 或 https 地址使用。</summary>
    public static bool IsHttpUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";

    /// <summary>去掉首尾空白；服务端地址没写协议时按 http 处理，并去掉末尾的斜杠。</summary>
    public void Normalize()
    {
        DeviceId = DeviceId.Trim();
        DisplayName = DisplayName.Trim();
        PrinterName = PrinterName.Trim();
        var url = ServerUrl.Trim();
        if (url.Length > 0 && !url.Contains("://", StringComparison.Ordinal)) url = "http://" + url;
        ServerUrl = url.TrimEnd('/');
        if (DisplayName.Length == 0) DisplayName = DeviceId;
        if (Dpi is < 72 or > 1200) Dpi = 300;
    }
}

/// <summary>读写客户端的配置文件。</summary>
public static class ClientConfigStore
{
    public static string DefaultDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RemotePrint");

    public static string DefaultPath => Path.Combine(DefaultDirectory, "client.json");

    /// <summary>读配置。文件不存在或者已经损坏时按空白配置处理；设备 ID 第一次运行时取电脑名并立刻保存。</summary>
    public static ClientConfig Load(string path)
    {
        ClientConfig config;
        try
        {
            config = File.Exists(path)
                ? JsonSerializer.Deserialize(File.ReadAllText(path), ClientJsonContext.Default.ClientConfig) ?? new ClientConfig()
                : new ClientConfig();
        }
        catch (JsonException)
        {
            config = new ClientConfig();
        }

        // 设备 ID 一旦定下来就不再变，所以有了电脑名就马上落盘
        var firstRun = config.DeviceId.Trim().Length == 0;
        if (firstRun) config.DeviceId = Environment.MachineName;
        config.Normalize();
        if (firstRun) Save(path, config);
        return config;
    }

    public static void Save(string path, ClientConfig config)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, JsonSerializer.Serialize(config, ClientJsonContext.Default.ClientConfig));
    }
}

// 配置文件和发给服务端的请求都从这里取序列化信息：裁剪发布后没有反射序列化可用
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true, WriteIndented = true)]
[JsonSerializable(typeof(ClientConfig))]
[JsonSerializable(typeof(RegisterRequest))]
[JsonSerializable(typeof(PollRequest))]
[JsonSerializable(typeof(ReportRequest))]
public sealed partial class ClientJsonContext : JsonSerializerContext;
