using System.Diagnostics;
using RemotePrint.Testing;
using Xunit;

namespace RemotePrint.Client.Tests;

/// <summary>等打印输出文件的规则：还没有出现的文件和 0 字节的文件都不算写完。</summary>
public sealed class PrintedFileTests : IDisposable
{
    readonly string _directory = ClientConfigTests.NewDirectory();
    readonly string _file;

    public PrintedFileTests()
    {
        _file = Path.Combine(_directory, "printed.pdf");
    }

    public void Dispose() => ClientConfigTests.Delete(_directory);

    [Fact]
    public async Task A_file_with_content_passes_after_half_a_second()
    {
        File.WriteAllText(_file, "%PDF-1.4");
        var watch = Stopwatch.StartNew();

        await PrintedFile.WaitUntilCompleteAsync(_file);

        // 半秒钟是下限：文件从第一次看到起大小没变过，也至少要等满这么久
        Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(450), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void A_file_with_content_passes_in_the_synchronous_wait_too()
    {
        File.WriteAllText(_file, "%PDF-1.4");

        PrintedFile.WaitUntilComplete(_file);
    }

    [Fact]
    public void An_empty_file_is_not_treated_as_written()
    {
        // CI 运行器上出现过：文件已经建好，内容还没写进去
        File.WriteAllBytes(_file, []);

        Assert.Throws<TimeoutException>(() => PrintedFile.WaitUntilComplete(_file, TimeSpan.FromMilliseconds(300)));
    }

    [Fact]
    public void A_missing_file_times_out_and_names_the_file()
    {
        var error = Assert.Throws<TimeoutException>(() => PrintedFile.WaitUntilComplete(_file, TimeSpan.FromMilliseconds(300)));

        Assert.Contains("打印驱动", error.Message);
        Assert.Contains(_file, error.Message);
    }
}
