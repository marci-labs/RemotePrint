using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RemotePrint.Contracts;

/// <summary>作业的状态。Completed、Failed、Expired 是终态。</summary>
public enum JobState
{
    Pending,
    Completed,
    Failed,
    Expired,
}

/// <summary>接口路径。服务端的路由和客户端的请求都从这里取。</summary>
public static class Routes
{
    public const string Devices = "/api/devices";
    public const string Jobs = "/api/jobs";
    public const string Callbacks = "/api/callbacks";

    public const string ClientRegister = "/api/client/register";
    public const string ClientPoll = "/api/client/poll";
    public const string ClientJobs = "/api/client/jobs";

    public static string Job(string jobId) => $"{Jobs}/{jobId}";
    public static string JobCallback(string jobId) => $"{Jobs}/{jobId}/callback";
    public static string Report(string jobId) => $"{ClientJobs}/{jobId}/report";
}

/// <summary>领作业响应里的请求头。</summary>
public static class Headers
{
    public const string JobId = "X-RemotePrint-Job-Id";
    public const string Copies = "X-RemotePrint-Copies";
    public const string ExpiresIn = "X-RemotePrint-Expires-In";
}

/// <summary>错误响应里的错误码。</summary>
public static class ErrorCodes
{
    public const string Validation = "VALIDATION";
    public const string BodyTooLarge = "BODY_TOO_LARGE";
    public const string DeviceOffline = "DEVICE_OFFLINE";
    public const string DeliveryFailed = "DELIVERY_FAILED";
    public const string ConversionFailed = "CONVERSION_FAILED";
    public const string NotFound = "NOT_FOUND";
}

public sealed record DeviceInfo(string DeviceId, string DisplayName);

public sealed record DeviceListResponse(IReadOnlyList<DeviceInfo> Devices);

/// <summary>作业的当前情况。提交、重放、查询返回的都是它；回调的请求体也是它。</summary>
public sealed record JobInfo(
    string JobId,
    string RequestId,
    string DeviceId,
    JobState State,
    int Copies,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? FinishedAt,
    string? Error);

/// <summary>回调的投递状态。待投的还会按间隔重试；死信不再重试。</summary>
public enum CallbackState
{
    Pending,
    Delivered,
    Dead,
}

/// <summary>一个作业的回调投递情况。</summary>
public sealed record CallbackInfo(
    string JobId,
    string RequestId,
    string Url,
    CallbackState State,
    int Attempts,
    DateTimeOffset? NextAttemptAt,
    string? LastError,
    DateTimeOffset? DeliveredAt);

public sealed record CallbackListResponse(IReadOnlyList<CallbackInfo> Callbacks);

public sealed record RegisterRequest(string DeviceId, string DisplayName);

public sealed record PollRequest(string DeviceId);

public sealed record ReportRequest(string DeviceId, JobState State, string? Error);

/// <summary>回报的受理情况。作业已经结束或不存在时 Accepted 为 false。</summary>
public sealed record ReportResponse(bool Accepted);

/// <summary>错误响应。失败的是某个作业时带上 JobId，业务系统可以拿它查询。</summary>
public sealed record ErrorResponse(string Error, string Message, string? JobId = null);

/// <summary>服务端和客户端共用的 JSON 设置：字段名小驼峰，枚举写成字符串，中文原样输出不转义。</summary>
public static class Json
{
    public static readonly RemotePrintJsonContext Context = new(CreateOptions());

    public static JsonSerializerOptions Options => Context.Options;

    static JsonSerializerOptions CreateOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            // 默认的编码器会把非 ASCII 字符转成 \uXXXX，接口消息里的中文就没人看得懂了
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(JobInfo))]
[JsonSerializable(typeof(DeviceListResponse))]
[JsonSerializable(typeof(RegisterRequest))]
[JsonSerializable(typeof(PollRequest))]
[JsonSerializable(typeof(ReportRequest))]
[JsonSerializable(typeof(ReportResponse))]
[JsonSerializable(typeof(ErrorResponse))]
[JsonSerializable(typeof(CallbackInfo))]
[JsonSerializable(typeof(CallbackListResponse))]
public sealed partial class RemotePrintJsonContext : JsonSerializerContext;
