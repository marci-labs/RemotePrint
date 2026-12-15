using System.Collections.Concurrent;
using RemotePrint.Server.Conversion;
using RemotePrint.Testing;

namespace RemotePrint.Server.Tests;

/// <summary>不启动进程的 LibreOffice：按脚本返回结果，并记下每一次调用。</summary>
public sealed class FakeLibreOffice : ILibreOffice
{
    public string Location { get; set; } = "<测试用的假 LibreOffice>";

    public bool Exists { get; set; } = true;

    /// <summary>每一次转换怎么收场。参数是路径、单次转换的超时、服务停止时取消的令牌。</summary>
    public Func<ConversionPaths, TimeSpan, CancellationToken, Task<LibreOfficeResult>> OnRun { get; set; } = (_, _, _) => Task.FromResult(Success());

    public ConcurrentQueue<ConversionPaths> Calls { get; } = new();

    /// <summary>作业的转换，不含服务启动时的预热。</summary>
    public IReadOnlyList<ConversionPaths> Jobs => [.. Calls.Where(call => Path.GetFileName(call.InputPath) != "warmup.txt")];

    /// <summary>服务启动时的空转换。</summary>
    public IReadOnlyList<ConversionPaths> WarmUps => [.. Calls.Where(call => Path.GetFileName(call.InputPath) == "warmup.txt")];

    public Task<LibreOfficeResult> RunAsync(ConversionPaths paths, TimeSpan timeout, CancellationToken ct)
    {
        Calls.Enqueue(paths);
        return OnRun(paths, timeout, ct);
    }

    public static LibreOfficeResult Success() => new(SamplePdf.Create(1), 0, false, null);

    public static LibreOfficeResult Failure(int exitCode = 1) => new(null, exitCode, false, null);

    public static LibreOfficeResult TimedOut() => new(null, null, true, null);
}

/// <summary>真跑 LibreOffice 进程，同时记下每次转换用的是哪个配置目录。</summary>
public sealed class RecordingLibreOffice(string program) : ILibreOffice
{
    readonly LibreOfficeProcess _inner = new(program);

    public ConcurrentQueue<ConversionPaths> Calls { get; } = new();

    /// <summary>每次真转换开始之前先等它完成。参数是这次的路径，预热也会经过这里；不给就不等。</summary>
    public Func<ConversionPaths, Task>? BeforeRun { get; set; }

    public string Location => _inner.Location;
    public bool Exists => _inner.Exists;

    public async Task<LibreOfficeResult> RunAsync(ConversionPaths paths, TimeSpan timeout, CancellationToken ct)
    {
        Calls.Enqueue(paths);
        if (BeforeRun is not null) await BeforeRun(paths).ConfigureAwait(false);
        return await _inner.RunAsync(paths, timeout, ct).ConfigureAwait(false);
    }
}
