using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace RemotePrint.Server.Conversion;

/// <summary>一次转换用到的路径：配置目录归并发槽位所有，其余的在一次转换的工作目录里。</summary>
public sealed record ConversionPaths(string ProfileDirectory, string InputPath, string OutputDirectory, string TempDirectory);

/// <summary>LibreOffice 一次运行的结果。没有产出 PDF 时 <see cref="Pdf"/> 是 null；<see cref="ExitCode"/> 也是 null 表示进程根本没有运行起来。</summary>
public sealed record LibreOfficeResult(byte[]? Pdf, int? ExitCode, bool TimedOut, string? Detail);

/// <summary>跑一次转换：新起一个 LibreOffice 进程，等到它结束或者超时。测试可以换成不启动进程的实现。</summary>
public interface ILibreOffice
{
    /// <summary>程序的位置，写日志和错误原因用。</summary>
    string Location { get; }

    /// <summary>在 <see cref="Location"/> 上找不找得到程序。每次用之前都重新看，装好之后不用重启服务。</summary>
    bool Exists { get; }

    /// <summary>把 <see cref="ConversionPaths.InputPath"/> 转成 PDF。超过 timeout 结束整个进程树并返回 TimedOut。</summary>
    Task<LibreOfficeResult> RunAsync(ConversionPaths paths, TimeSpan timeout, CancellationToken ct);
}

/// <summary>LibreOffice 主程序的位置：参数给定的，或者标准安装位置。找不到时返回找过的第一个位置。</summary>
public static class LibreOfficeLocator
{
    static readonly string[] WindowsLocations =
    [
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "LibreOffice", "program", "soffice.com"),
        Path.Combine(Environment.GetEnvironmentVariable("ProgramFiles(x86)") ?? "", "LibreOffice", "program", "soffice.com"),
    ];

    static readonly string[] UnixLocations =
    [
        "/usr/bin/soffice",
        "/usr/lib/libreoffice/program/soffice",
        "/usr/lib64/libreoffice/program/soffice",
    ];

    public static string Resolve(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var path = Path.GetFullPath(configured.Trim());
            // 平台坑：soffice.exe 是窗口程序，转换还没结束它就可能返回；同目录下的 soffice.com 才会等到结束
            if (OperatingSystem.IsWindows() && string.Equals(Path.GetFileName(path), "soffice.exe", StringComparison.OrdinalIgnoreCase))
            {
                var console = Path.Combine(Path.GetDirectoryName(path)!, "soffice.com");
                if (File.Exists(console)) return console;
            }
            return path;
        }
        var candidates = OperatingSystem.IsWindows() ? WindowsLocations : UnixLocations;
        return candidates.FirstOrDefault(File.Exists) ?? candidates[0];
    }
}

/// <summary>用 LibreOffice 的命令行做一次转换。</summary>
public sealed class LibreOfficeProcess(string program) : ILibreOffice
{
    const int DetailLimit = 2048;

    public string Location => program;
    public bool Exists => File.Exists(program);

    public async Task<LibreOfficeResult> RunAsync(ConversionPaths paths, TimeSpan timeout, CancellationToken ct)
    {
        var start = new ProcessStartInfo
        {
            FileName = program,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = paths.OutputDirectory,
        };
        foreach (var argument in Arguments(paths)) start.ArgumentList.Add(argument);
        // 防回归警示：LibreOffice 自己的临时文件要跟着这次转换的工作目录一起删，所以把它的临时目录也指进去
        var tempVariable = OperatingSystem.IsWindows() ? "TMP" : "TMPDIR";
        start.Environment[tempVariable] = paths.TempDirectory;
        if (OperatingSystem.IsWindows()) start.Environment["TEMP"] = paths.TempDirectory;

        // 平台坑：不读走输出的话，管道写满之后子进程就停住了
        var detail = new StringBuilder();
        using var process = new Process { StartInfo = start };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) Append(detail, e.Data); };
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) Append(detail, e.Data); };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            return new LibreOfficeResult(null, null, false, "LibreOffice 没有运行起来：" + ex.Message);
        }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var exited = process.WaitForExitAsync();
        if (await Task.WhenAny(exited, Task.Delay(timeout, ct)).ConfigureAwait(false) == exited)
        {
            return await ReadOutputAsync(paths, process.ExitCode, detail, ct).ConfigureAwait(false);
        }

        // 平台坑：soffice.com 退出不会带走 soffice.bin，必须把整棵进程树一起结束
        KillTree(process);
        try { await exited.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None).ConfigureAwait(false); }
        catch (TimeoutException) { }
        // 服务在停止：这次转换不会再有结果
        ct.ThrowIfCancellationRequested();
        return new LibreOfficeResult(null, null, true, Detail(detail, "LibreOffice 被结束前的输出："));
    }

    /// <summary>产出文件和输入同名，只是换成 .pdf 扩展名；空的产出文件按没有产出算。</summary>
    static async Task<LibreOfficeResult> ReadOutputAsync(ConversionPaths paths, int exitCode, StringBuilder detail, CancellationToken ct)
    {
        var pdfPath = Path.Combine(paths.OutputDirectory, Path.ChangeExtension(Path.GetFileName(paths.InputPath), ".pdf"));
        var pdf = File.Exists(pdfPath) && new FileInfo(pdfPath).Length > 0
            ? await File.ReadAllBytesAsync(pdfPath, ct).ConfigureAwait(false)
            : null;
        return new LibreOfficeResult(pdf, exitCode, false, pdf is null ? Detail(detail, "LibreOffice 的输出：") : null);
    }

    static IEnumerable<string> Arguments(ConversionPaths paths)
    {
        yield return "--headless";
        yield return "--norestore";
        yield return "--nologo";
        yield return "-env:UserInstallation=" + new Uri(paths.ProfileDirectory).AbsoluteUri;
        yield return "--convert-to";
        yield return "pdf";
        yield return "--outdir";
        yield return paths.OutputDirectory;
        yield return paths.InputPath;
    }

    static void KillTree(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        // 到这里进程刚好自己退出了
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
        }
    }

    static string? Detail(StringBuilder builder, string prefix)
    {
        lock (builder) return builder.Length == 0 ? null : prefix + builder;
    }

    static void Append(StringBuilder builder, string line)
    {
        lock (builder)
        {
            if (builder.Length >= DetailLimit) return;
            builder.Append(line, 0, Math.Min(line.Length, DetailLimit - builder.Length)).Append(' ');
        }
    }
}
