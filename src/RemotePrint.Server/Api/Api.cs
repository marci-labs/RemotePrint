using System.Text.Json;
using RemotePrint.Contracts;

namespace RemotePrint.Server.Api;

/// <summary>接口共用的响应和读取方法。</summary>
static class Api
{
    /// <summary>所有接口共用的 JSON 设置：字段名小驼峰，枚举写成字符串。</summary>
    public static readonly JsonSerializerOptions Json = Contracts.Json.Options;

    public static IResult Bad(string message) => Error(StatusCodes.Status400BadRequest, ErrorCodes.Validation, message);

    public static IResult Missing(string message) => Error(StatusCodes.Status404NotFound, ErrorCodes.NotFound, message);

    public static IResult Error(int status, string code, string message, string? jobId = null) =>
        Results.Json(new ErrorResponse(code, message, jobId), Json, statusCode: status);

    public static async Task<T?> ReadJsonAsync<T>(HttpContext context, CancellationToken ct) where T : class
    {
        try
        {
            return await context.Request.ReadFromJsonAsync<T>(Json, ct);
        }
        // 内容不是合法的 JSON，或者请求头的媒体类型不是 JSON
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>取查询参数。没给返回 null；给了多次或者只给了空白也返回 null，并记下原因。</summary>
    public static string? Single(IQueryCollection query, string key, ref string? problem)
    {
        var values = query[key];
        if (values.Count == 0) return null;
        if (values.Count > 1)
        {
            problem ??= $"参数 {key} 只能出现一次。";
            return null;
        }
        var text = values[0];
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }
}
