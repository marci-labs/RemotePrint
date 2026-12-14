using System.Globalization;
using Microsoft.Extensions.Logging;

namespace RemotePrint.Logging;

/// <summary>把日志追加到指定目录：按本机时间一天一个文件，只保留最近两周。服务端和客户端共用。</summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    readonly object _gate = new();
    readonly string _prefix;
    readonly string _directory;
    readonly TimeProvider _time;
    StreamWriter? _writer;
    string? _date;

    public FileLoggerProvider(string directory, string filePrefix, TimeProvider time)
    {
        _directory = directory;
        _prefix = filePrefix + "-";
        _time = time;
        Directory.CreateDirectory(directory);

        var cutoff = LocalNow().Date - TimeSpan.FromDays(14);
        foreach (var path in Directory.EnumerateFiles(directory, $"{_prefix}*.log"))
        {
            var name = Path.GetFileName(path);
            if (name.Length != _prefix.Length + 12) continue;
            if (!DateTime.TryParseExact(name.Substring(_prefix.Length, 8), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) continue;
            if (date >= cutoff) continue;
            try { File.Delete(path); }
            catch (IOException) { }
        }
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    internal void Write(string line)
    {
        lock (_gate)
        {
            var now = LocalNow();
            var date = now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            if (_date != date)
            {
                _writer?.Dispose();
                _date = date;
                var stream = new FileStream(Path.Combine(_directory, $"{_prefix}{date}.log"), FileMode.Append, FileAccess.Write, FileShare.Read);
                _writer = new StreamWriter(stream);
            }
            var writer = _writer ?? throw new InvalidOperationException("日志文件还没有打开。");
            writer.WriteLine(now.ToString("HH:mm:ss.fff ", CultureInfo.InvariantCulture) + line);
            writer.Flush();
        }
    }

    // 日志用本机时间：现场排障时要拿它和「几点几分提交的」对
    DateTimeOffset LocalNow() => TimeZoneInfo.ConvertTime(_time.GetUtcNow(), TimeZoneInfo.Local);

    public void Dispose()
    {
        lock (_gate) _writer?.Dispose();
    }
}

sealed class FileLogger(FileLoggerProvider provider, string category) : ILogger
{
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;
        // 自己的类名都带 RemotePrint 前缀，写进日志时去掉
        var dot = category.IndexOf('.');
        var name = dot < 0 || !category.StartsWith("RemotePrint.", StringComparison.Ordinal) ? category : category["RemotePrint.".Length..];
        var line = $"{Level(logLevel)} {name}: {formatter(state, exception).ReplaceLineEndings(" ")}";
        if (exception is not null) line += " | " + exception.Message;
        provider.Write(line);
    }

    static string Level(LogLevel level) => level switch
    {
        LogLevel.Information => "INF",
        LogLevel.Warning => "WRN",
        LogLevel.Error => "ERR",
        LogLevel.Critical => "CRT",
        _ => "DBG",
    };
}
