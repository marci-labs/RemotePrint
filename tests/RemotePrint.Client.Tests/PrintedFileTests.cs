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
        Assert.Contains("文件不存在", error.Message);
    }

    [Fact]
    public void An_empty_file_times_out_and_says_the_file_exists()
    {
        File.WriteAllBytes(_file, []);

        var error = Assert.Throws<TimeoutException>(() => PrintedFile.WaitUntilComplete(_file, TimeSpan.FromMilliseconds(300)));

        Assert.Contains("文件已经建好，0 字节", error.Message);
    }

    [Fact]
    public void The_print_gate_lets_one_test_print_at_a_time()
    {
        // 用自己的一份锁文件：真打印的用例此刻可能正占着正式的那份
        var gate = Path.Combine(_directory, "gate.lock");
        var test = typeof(PrintedFileTests).GetMethod(nameof(The_print_gate_lets_one_test_print_at_a_time))!;
        // 从外面独占打开锁文件，就像另一个进程里的用例正占着它
        FileStream Hold() => new(gate, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        using (Hold())
        {
            var error = Assert.Throws<TimeoutException>(() => FilePrinterGate.Enter(test, TimeSpan.FromMilliseconds(300), gate));
            Assert.Contains("没轮到打印", error.Message);
        }

        FilePrinterGate.Enter(test, FilePrinterGate.WaitLimit, gate);
        // 自己占着的时候，谁也不能再独占打开这个文件
        Assert.ThrowsAny<IOException>(() => Hold().Dispose());
        FilePrinterGate.Leave(test);

        // 释放之后，下一个用例才拿得到
        using var next = Hold();
    }

    [Fact]
    public void A_test_that_never_entered_can_still_leave()
    {
        var test = typeof(PrintedFileTests).GetMethod(nameof(A_test_that_never_entered_can_still_leave))!;

        FilePrinterGate.Leave(test);
    }
}
