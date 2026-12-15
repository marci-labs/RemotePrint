using System.Drawing;
using System.Drawing.Imaging;
using System.Drawing.Printing;
using System.Runtime.InteropServices;
using RemotePrint.Client;
using RemotePrint.Testing;
using Xunit;

namespace RemotePrint.Client.Tests;

/// <summary>配置文件：设备 ID 第一次运行时定下来就不再变。</summary>
public sealed class ClientConfigTests : IDisposable
{
    readonly string _directory = NewDirectory();

    public void Dispose() => Delete(_directory);

    string NewPath()
    {
        var directory = Path.Combine(_directory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, "client.json");
    }

    internal static string NewDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "remoteprint-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    internal static void Delete(string directory)
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }

    [Fact]
    public void First_run_takes_the_device_id_from_the_computer_name_and_saves_it()
    {
        var path = NewPath();

        var config = ClientConfigStore.Load(path);

        Assert.Equal(Environment.MachineName, config.DeviceId);
        Assert.True(File.Exists(path), "设备 ID 第一次运行就应该写进配置文件。");
        Assert.False(config.IsComplete, "还没有填服务端地址和打印机。");
    }

    [Fact]
    public void The_device_id_stays_what_it_was_on_the_first_run()
    {
        var path = NewPath();
        File.WriteAllText(path, """{"deviceId":"SHOP-01","serverUrl":"192.168.1.10:53980/","displayName":"","printerName":"  Microsoft Print to PDF  ","dpi":5000}""");

        var config = ClientConfigStore.Load(path);

        Assert.Equal("SHOP-01", config.DeviceId);
        Assert.Equal("http://192.168.1.10:53980", config.ServerUrl);
        Assert.Equal("SHOP-01", config.DisplayName);
        Assert.Equal("Microsoft Print to PDF", config.PrinterName);
        Assert.Equal(300, config.Dpi);
        Assert.True(config.IsComplete);
    }

    [Fact]
    public void Saving_and_loading_round_trips()
    {
        var path = NewPath();
        var config = new ClientConfig { DeviceId = "SHOP-02", ServerUrl = "https://printer.example/", DisplayName = "仓库前台", PrinterName = "打印机 A", Dpi = 600 };
        config.Normalize();

        ClientConfigStore.Save(path, config);
        var loaded = ClientConfigStore.Load(path);

        Assert.Equal("仓库前台", loaded.DisplayName);
        Assert.Equal("打印机 A", loaded.PrinterName);
        Assert.Equal("https://printer.example", loaded.ServerUrl);
        Assert.Equal(600, loaded.Dpi);
        Assert.Equal("SHOP-02", ClientConfigStore.Load(path).DeviceId);
    }

    [Fact]
    public void A_broken_file_is_treated_as_empty()
    {
        var path = NewPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{ this is not json");

        var config = ClientConfigStore.Load(path);

        Assert.Equal(Environment.MachineName, config.DeviceId);
        Assert.Equal("", config.PrinterName);
    }

    [Theory]
    [InlineData("http://192.168.1.10:53980", true)]
    [InlineData("https://print.example/", true)]
    [InlineData("http://printserver", true)]
    [InlineData("", false)]
    [InlineData("http://", false)]
    [InlineData("ftp://192.168.1.10", false)]
    [InlineData("192.168.1.10:53980", false)]
    public void Only_usable_http_addresses_count(string url, bool expected)
    {
        Assert.Equal(expected, ClientConfig.IsHttpUrl(url));
    }

    [Fact]
    public void An_address_without_a_scheme_is_completed_before_it_is_checked()
    {
        var config = new ClientConfig { ServerUrl = "192.168.1.10:53980" };

        config.Normalize();

        Assert.True(ClientConfig.IsHttpUrl(config.ServerUrl));
    }
}

/// <summary>渲染和打印：PDF 到纸张这一段在本机就能验证的部分。</summary>
[PrintOneAtATime]
public sealed class PrintingTests : IDisposable
{
    public const string FilePrinter = "Microsoft Print to PDF";

    readonly string _directory = ClientConfigTests.NewDirectory();

    public void Dispose() => ClientConfigTests.Delete(_directory);

    static bool HasFilePrinter => PrinterSettings.InstalledPrinters.Contains(FilePrinter);

    [Fact]
    public void Test_page_is_A4_at_the_requested_resolution()
    {
        using var page = TestPage.Render(300, new ClientConfig { DeviceId = "PC1", DisplayName = "车间电脑", PrinterName = "X" });

        Assert.Equal(PixelFormat.Format24bppRgb, page.PixelFormat);
        Assert.InRange(page.Width, 2478, 2482);
        Assert.InRange(page.Height, 3506, 3510);

        // 标题那一带应该有字
        var ink = 0;
        for (var y = 180; y < 400; y += 8)
            for (var x = 170; x < 1700; x += 8)
                if (page.GetPixel(x, y).R < 128) ink++;
        Assert.True(ink > 30, $"标题区域应该有字，采样到的墨点只有 {ink} 个。");

        // 右下角是空的：灰度条之后只有一行说明
        Assert.True(page.GetPixel(page.Width - 200, page.Height - 60).R > 240);
    }

    [Fact]
    public void Test_page_text_has_the_same_size_whatever_the_resolution()
    {
        // 标题是 26 磅（约 9 毫米）：按多少 dpi 渲染，纸上的字高都应该一样，不能跟着系统缩放变
        var at150 = TitleHeightInMillimetres(150);
        var at300 = TitleHeightInMillimetres(300);

        Assert.True(at300 is >= 7 and <= 9.5, $"300 dpi 下标题高 {at300:0.0} 毫米，26 磅的字应该在 7 到 9.5 毫米之间。");
        Assert.True(Math.Abs(at150 - at300) < 0.6, $"150 dpi 下标题高 {at150:0.0} 毫米，300 dpi 下 {at300:0.0} 毫米。");
    }

    /// <summary>测试页标题的墨迹高度。标题从 15 毫米处开始，占 40 磅，副标题在它下面。</summary>
    static double TitleHeightInMillimetres(int dpi)
    {
        using var page = TestPage.Render(dpi, new ClientConfig { DeviceId = "PC1", DisplayName = "车间电脑", PrinterName = "X" });
        var left = 15 / 25.4 * dpi;
        var top = (int)Math.Round(15 / 25.4 * dpi);
        var bottom = (int)Math.Round((15 / 25.4 + 40.0 / 72) * dpi) - 1;
        var first = int.MaxValue;
        var last = -1;
        for (var y = top; y <= bottom; y++)
        {
            for (var x = (int)left; x < page.Width - left; x += 2)
            {
                if (page.GetPixel(x, y).R >= 128) continue;
                first = Math.Min(first, y);
                last = Math.Max(last, y);
                break;
            }
        }
        Assert.True(last >= first, "标题那一带应该有字。");
        return (last - first + 1) / (double)dpi * 25.4;
    }

    [Fact]
    public void Pdf_pages_render_at_the_requested_resolution()
    {
        using var pages = PdfPages.Open(SamplePdf.Create(3), 300);

        Assert.Equal(3u, pages.Count);
        Assert.False(pages.FirstPageIsLandscape);
        for (uint i = 0; i < pages.Count; i++)
        {
            using var bitmap = pages.Render(i);
            Assert.InRange(bitmap.Width, 2477, 2481);
            Assert.InRange(bitmap.Height, 3505, 3511);
            Assert.Equal(PixelFormat.Format24bppRgb, bitmap.PixelFormat);
            // 蓝色方块横向 50 到 250 磅；它离页面顶上最近的是第 3 页（62 磅），离页面底最近的是第 1 页（182 磅）
            var inside = bitmap.GetPixel(625, 500);
            Assert.True(inside.B > 200 && inside.R < 60 && inside.G < 60, $"第 {i + 1} 页的这个位置应该是蓝色，实际是 {inside}。");
        }

        // 方块逐页下移 40 磅：页面最顶上（80 像素，约 19 磅）只有第 1 页有；1000 像素（约 240 磅）处只有第 3 页还有
        using (var first = pages.Render(0)) Assert.True(first.GetPixel(625, 80).B > 200, "第一页的这个位置应该是蓝色。");
        using (var second = pages.Render(1)) Assert.True(second.GetPixel(625, 80).R > 200, "第二页的这个位置应该是白色。");
        using (var first = pages.Render(0)) Assert.True(first.GetPixel(625, 1000).R > 200, "第一页的这个位置应该是白色。");
        using (var third = pages.Render(2)) Assert.True(third.GetPixel(625, 1000).B > 200, "第三页的这个位置应该是蓝色。");
    }

    [Fact]
    public void Landscape_pages_are_recognised()
    {
        using var pages = PdfPages.Open(SamplePdf.Create(1, landscape: true), 96);
        Assert.True(pages.FirstPageIsLandscape);
        using var bitmap = pages.Render(0);
        Assert.True(bitmap.Width > bitmap.Height);
    }

    [Fact]
    public void A_pdf_without_pages_fails_clearly()
    {
        var error = Assert.Throws<InvalidOperationException>(() => PdfPages.Open(SamplePdf.Create(0), 96));
        Assert.Contains("PDF 打不开", error.Message);
    }

    [Fact]
    public void A_missing_printer_is_reported_by_name()
    {
        var error = Assert.Throws<InvalidOperationException>(() => PrintService.PrintPdf(SamplePdf.Create(1), "没有这台打印机", copies: 1, dpi: 150));
        Assert.Contains("找不到打印机", error.Message);
        Assert.Contains("没有这台打印机", error.Message);
    }

    [SkippableFact]
    public void Printing_to_a_file_multiplies_pages_by_copies()
    {
        Skip.IfNot(HasFilePrinter, "这台电脑上没有 Microsoft Print to PDF。");
        var output = Path.Combine(_directory, "printed.pdf");

        PrintService.PrintPdf(SamplePdf.Create(2), FilePrinter, copies: 2, dpi: 150, outputFile: output);
        PrintedFile.WaitUntilComplete(output);

        using var printed = PdfPages.Open(File.ReadAllBytes(output), 96);
        Assert.Equal(4u, printed.Count);
        Assert.Equal("printed.pdf", Path.GetFileName(Directory.GetFiles(_directory).Single()));
    }

    [SkippableFact]
    public void A_single_copy_prints_the_same_number_of_pages()
    {
        Skip.IfNot(HasFilePrinter, "这台电脑上没有 Microsoft Print to PDF。");
        var output = Path.Combine(_directory, "printed.pdf");

        PrintService.PrintPdf(SamplePdf.Create(3), FilePrinter, copies: 1, dpi: 150, outputFile: output);
        PrintedFile.WaitUntilComplete(output);

        using var printed = PdfPages.Open(File.ReadAllBytes(output), 96);
        Assert.Equal(3u, printed.Count);
    }

    [SkippableFact]
    public void The_test_page_prints_one_page()
    {
        Skip.IfNot(HasFilePrinter, "这台电脑上没有 Microsoft Print to PDF。");
        var output = Path.Combine(_directory, "test-page.pdf");

        PrintService.PrintTestPage(new ClientConfig { DeviceId = "PC1", DisplayName = "车间电脑", PrinterName = FilePrinter, Dpi = 150 }, output);
        PrintedFile.WaitUntilComplete(output);

        using var printed = PdfPages.Open(File.ReadAllBytes(output), 96);
        Assert.Equal(1u, printed.Count);
        using var page = printed.Render(0);
        Assert.True(DarkShare(page) > 0.01, $"打印出来的测试页应该有内容，深色像素只占 {DarkShare(page):P2}。");
    }

    [SkippableFact]
    public void A_small_pdf_is_printed_at_its_actual_size_in_the_middle_of_the_paper()
    {
        Skip.IfNot(HasFilePrinter, "这台电脑上没有 Microsoft Print to PDF。");
        var output = Path.Combine(_directory, "printed.pdf");
        // 100 × 180 毫米的小页面（标签大小）；第 2 页的蓝方块完整地落在页面里，离页面顶边 22 磅
        PrintService.PrintPdf(SamplePdf.Create(2, width: 283, height: 510), FilePrinter, copies: 1, dpi: 150, outputFile: output);
        PrintedFile.WaitUntilComplete(output);

        using var printed = PdfPages.Open(File.ReadAllBytes(output), 300);
        Assert.Equal(2u, printed.Count);
        using var paper = printed.Render(1);
        var blue = BlueBounds(paper);
        const double mm = 25.4 / 300;
        var pageWidth = 283 * 25.4 / 72;
        var pageHeight = 510 * 25.4 / 72;
        // 小页面在纸上居中：左右各留 (纸宽 − 页面宽) / 2；蓝方块离页面左边 50 磅
        var left = ((paper.Width * mm - pageWidth) / 2 + 50 * 25.4 / 72) / mm;
        var top = ((paper.Height * mm - pageHeight) / 2 + 22 * 25.4 / 72) / mm;
        // 蓝方块是 200 磅见方，约 70.6 毫米：既没有被放大到铺满纸，也没有被缩小
        var side = 200 * 25.4 / 72 / mm;
        var tolerance = 1.5 / mm;
        string Describe() =>
            $"纸是 {paper.Width * mm:0.0}×{paper.Height * mm:0.0} 毫米；蓝方块左边 {blue.Left * mm:0.0} 毫米（应为 {left * mm:0.0}），" +
            $"上边 {blue.Top * mm:0.0} 毫米（应为 {top * mm:0.0}），边长 {(blue.Right - blue.Left) * mm:0.0}×{(blue.Bottom - blue.Top) * mm:0.0} 毫米（应为 {side * mm:0.0}）。";
        Assert.True(Math.Abs(blue.Left - left) < tolerance, Describe());
        Assert.True(Math.Abs(blue.Top - top) < tolerance, Describe());
        Assert.True(Math.Abs(blue.Right - blue.Left - side) < tolerance, Describe());
        Assert.True(Math.Abs(blue.Bottom - blue.Top - side) < tolerance, Describe());
    }

    [SkippableFact]
    public void An_A4_pdf_keeps_its_size_on_A4_paper_and_is_shrunk_and_centred_on_smaller_paper()
    {
        Skip.IfNot(HasFilePrinter, "这台电脑上没有 Microsoft Print to PDF。");
        var output = Path.Combine(_directory, "printed.pdf");
        PrintService.PrintPdf(SamplePdf.Create(2), FilePrinter, copies: 1, dpi: 300, outputFile: output);
        PrintedFile.WaitUntilComplete(output);

        // Microsoft Print to PDF 的可打印区域就是整张纸；纸是 A4 还是 Letter 取决于系统区域，所以按实际的纸推算
        using var printed = PdfPages.Open(File.ReadAllBytes(output), 300);
        using var paper = printed.Render(1);
        var blue = BlueBounds(paper);
        const double mm = 25.4 / 300;
        const double pt = 25.4 / 72;
        var pageWidth = 595 * pt;
        var pageHeight = 842 * pt;
        var scale = Math.Min(1, Math.Min(paper.Width * mm / pageWidth, paper.Height * mm / pageHeight));
        var tolerance = 1.5 / mm;
        // 页面在纸上居中；第 2 页的蓝方块离页面左边 50 磅、顶边 22 磅，200 磅见方，都跟着缩放
        var left = ((paper.Width * mm - pageWidth * scale) / 2 + 50 * pt * scale) / mm;
        var top = ((paper.Height * mm - pageHeight * scale) / 2 + 22 * pt * scale) / mm;
        var side = 200 * pt * scale / mm;
        var describe = $"纸是 {paper.Width * mm:0.0}×{paper.Height * mm:0.0} 毫米，缩放 {scale:0.000}；蓝方块左边 {blue.Left * mm:0.0} 毫米（应为 {left * mm:0.0}），" +
                       $"上边 {blue.Top * mm:0.0} 毫米（应为 {top * mm:0.0}），边长 {(blue.Right - blue.Left) * mm:0.0}×{(blue.Bottom - blue.Top) * mm:0.0} 毫米（应为 {side * mm:0.0}）。";
        Assert.True(Math.Abs(blue.Left - left) < tolerance, describe);
        Assert.True(Math.Abs(blue.Top - top) < tolerance, describe);
        Assert.True(Math.Abs(blue.Right - blue.Left - side) < tolerance, describe);
    }

    /// <summary>蓝色像素的外接矩形，单位像素。每 3 个像素采样一次。</summary>
    static Rectangle BlueBounds(Bitmap bitmap)
    {
        var data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            var bytes = new byte[data.Stride * data.Height];
            Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
            var left = bitmap.Width;
            var right = -1;
            var top = bitmap.Height;
            var bottom = -1;
            for (var y = 0; y < data.Height; y += 3)
                for (var x = 0; x < data.Width; x += 3)
                {
                    var i = y * data.Stride + x * 3;
                    if (bytes[i] < 200 || bytes[i + 1] > 60 || bytes[i + 2] > 60) continue;
                    left = Math.Min(left, x);
                    right = Math.Max(right, x);
                    top = Math.Min(top, y);
                    bottom = Math.Max(bottom, y);
                }
            Assert.True(right >= left, "打印出来的这一页上应该有蓝色方块。");
            return Rectangle.FromLTRB(left, top, right + 1, bottom + 1);
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }

    /// <summary>深色像素占的比例。直接读位图的内存，比逐点 GetPixel 快得多。</summary>
    static double DarkShare(Bitmap bitmap)
    {
        var data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            var bytes = new byte[data.Stride * data.Height];
            Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
            long dark = 0, total = 0;
            for (var y = 0; y < data.Height; y++)
                for (var x = 0; x < data.Width; x += 2)
                {
                    total++;
                    if (bytes[y * data.Stride + x * 3] < 128) dark++;
                }
            return (double)dark / total;
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }
}
