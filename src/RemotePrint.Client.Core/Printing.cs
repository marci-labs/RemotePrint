using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Printing;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace RemotePrint.Client;

/// <summary>一份打开的 PDF：留在内存里，按需把每一页渲染成位图。</summary>
public sealed class PdfPages : IDisposable
{
    // 渲染选项里的宽高以 DIP 计，输出像素是 DIP 乘一个比例。这个比例没有文档说明来源，只能量；同一进程里不变
    static double? s_pixelsPerDip;

    readonly PdfDocument _document;
    readonly MemoryStream _stream;
    readonly double _pixelsPerDip;
    readonly int _dpi;

    PdfPages(PdfDocument document, MemoryStream stream, double pixelsPerDip, int dpi)
    {
        _document = document;
        _stream = stream;
        _pixelsPerDip = pixelsPerDip;
        _dpi = dpi;
    }

    public uint Count => _document.PageCount;

    /// <summary>第一页是不是横向的。打印方向按它定。</summary>
    public bool FirstPageIsLandscape
    {
        get
        {
            using var page = _document.GetPage(0);
            var box = page.Dimensions.MediaBox;
            return box.Width > box.Height;
        }
    }

    public static PdfPages Open(byte[] pdf, int dpi)
    {
        // Windows 的 PDF 接口要求流在文档打开期间一直存在
        var stream = new MemoryStream(pdf, writable: false);
        PdfDocument document;
        try
        {
            document = PdfDocument.LoadFromStreamAsync(stream.AsRandomAccessStream()).AsTask().GetAwaiter().GetResult();
        }
        catch (COMException ex)
        {
            stream.Dispose();
            // 系统接口对打不开的 PDF 只抛一个没有说明的异常，换成看得懂的说法
            throw new InvalidOperationException($"PDF 打不开，可能不是有效的 PDF 文件（系统返回 0x{ex.HResult:X8}）。", ex);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
        if (document.PageCount == 0)
        {
            stream.Dispose();
            throw new InvalidOperationException("PDF 里没有页面。");
        }
        var pixelsPerDip = s_pixelsPerDip ?? Measure(document);
        s_pixelsPerDip = pixelsPerDip;
        return new PdfPages(document, stream, pixelsPerDip, dpi);
    }

    /// <summary>渲染一页，铺上白底。返回的位图由调用方释放。</summary>
    public Bitmap Render(uint index)
    {
        using var page = _document.GetPage(index);
        // MediaBox 的单位是 DIP（1/96 英寸），A4 是 793.7×1122.5
        var box = page.Dimensions.MediaBox;
        var width = Math.Max(1u, (uint)Math.Round(box.Width / 96 * _dpi / _pixelsPerDip));
        var height = Math.Max(1u, (uint)Math.Round(box.Height / 96 * _dpi / _pixelsPerDip));
        return FlattenOnWhite(Encode(page, width, height));
    }

    public void Dispose()
    {
        _stream.Dispose();
    }

    static double Measure(PdfDocument document)
    {
        using var page = document.GetPage(0);
        var box = page.Dimensions.MediaBox;
        const uint probeWidth = 1000;
        using var probe = Encode(page, probeWidth, Math.Max(1u, (uint)Math.Round(probeWidth * box.Height / box.Width)));
        return probe.Width / (double)probeWidth;
    }

    static Bitmap Encode(PdfPage page, uint width, uint height)
    {
        using var buffer = new InMemoryRandomAccessStream();
        page.RenderToStreamAsync(buffer, new PdfPageRenderOptions
        {
            DestinationWidth = width,
            DestinationHeight = height,
            BitmapEncoderId = BitmapEncoder.BmpEncoderId,
        }).AsTask().GetAwaiter().GetResult();

        buffer.Seek(0);
        using var stream = buffer.AsStreamForRead();
        using var image = Image.FromStream(stream, useEmbeddedColorManagement: false, validateImageData: false);
        return new Bitmap(image);
    }

    // 渲染结果带透明通道；换成白底 24 位，否则有些打印驱动会把透明区域打成黑色
    static Bitmap FlattenOnWhite(Bitmap rendered)
    {
        var bitmap = new Bitmap(rendered.Width, rendered.Height, PixelFormat.Format24bppRgb);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.Clear(Color.White);
        graphics.DrawImage(rendered, 0, 0, rendered.Width, rendered.Height);
        return bitmap;
    }
}

/// <summary>打印：把页面交给 Windows 打印驱动。调用返回时作业已经在打印队列里。</summary>
public static class PrintService
{
    public static void PrintPdf(byte[] pdf, string printer, int copies, int dpi, string? outputFile = null)
    {
        using var pages = PdfPages.Open(pdf, dpi);
        Print(printer, copies, outputFile, pages.FirstPageIsLandscape, pages.Render, pages.Count, dpi);
    }

    public static void PrintTestPage(ClientConfig config, string? outputFile = null)
    {
        if (!config.HasPrinter) throw new InvalidOperationException("还没有选择打印机。");
        using var page = TestPage.Render(config.Dpi, config);
        Print(config.PrinterName, 1, outputFile, landscape: false, _ => (Bitmap)page.Clone(), 1, config.Dpi);
    }

    /// <summary>renderPage 在打印过程中逐页调用，返回按 imageDpi 渲染的位图，用完即释放。</summary>
    static void Print(string printer, int copies, string? outputFile, bool landscape, Func<uint, Bitmap> renderPage, uint pageCount, int imageDpi)
    {
        // StandardPrintController 不显示进度窗口
        using var document = new PrintDocument { PrintController = new StandardPrintController() };
        var settings = document.PrinterSettings;
        settings.PrinterName = printer;
        if (!settings.IsValid) throw new InvalidOperationException($"找不到打印机「{printer}」，它可能被改名或删除了。");
        // 份数直接交给驱动，不按 MaximumCopies 夹取：那个值由驱动上报，虚拟打印机常报 1，夹取会把多份悄悄改成一份
        settings.Copies = (short)Math.Clamp(copies, 1, short.MaxValue);
        if (outputFile is not null)
        {
            settings.PrintToFile = true;
            settings.PrintFileName = Path.GetFullPath(outputFile);
        }

        // 不留额外边距：页边距由 PDF 自己带，页面放在可打印区域的正中
        var setup = document.DefaultPageSettings;
        setup.Margins = new Margins(0, 0, 0, 0);
        setup.Landscape = landscape != (setup.PaperSize.Width > setup.PaperSize.Height);

        uint next = 0;
        document.PrintPage += (_, e) =>
        {
            using var image = renderPage(next);
            // Graphics 的原点在纸张左上角，可打印区域从硬边距之后开始，单位是 1/100 英寸
            var box = new RectangleF(e.PageSettings.HardMarginX, e.PageSettings.HardMarginY,
                e.PageSettings.PrintableArea.Width, e.PageSettings.PrintableArea.Height);
            // 位图在纸上的真实尺寸是像素数除以渲染分辨率。GDI+ 不做这个换算：直接拿像素数当 1/100 英寸用，300 dpi 的页面会被放大三倍
            var naturalWidth = image.Width * 100f / imageDpi;
            var naturalHeight = image.Height * 100f / imageDpi;
            // 放不进可打印区域时等比缩小并居中；放得下就按原尺寸，不把小页面（比如标签）放大到铺满纸
            var scale = Math.Min(1, Math.Min(box.Width / naturalWidth, box.Height / naturalHeight));
            var size = new SizeF(naturalWidth * scale, naturalHeight * scale);
            var location = new PointF(box.Left + (box.Width - size.Width) / 2, box.Top + (box.Height - size.Height) / 2);
            e.Graphics!.DrawImage(image, new RectangleF(location, size));

            next++;
            e.HasMorePages = next < pageCount;
        };
        document.Print();
    }
}

/// <summary>客户端的测试页：确认打印机接对了、中文能打、灰度正常。</summary>
public static class TestPage
{
    public static Bitmap Render(int dpi, ClientConfig config)
    {
        var width = (int)Math.Round(210 / 25.4 * dpi);
        var height = (int)Math.Round(297 / 25.4 * dpi);
        var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        // GDI+ 按「磅」给字排版时用的是位图自己的分辨率，不设的话它跟着系统缩放走，字会比预期大 33% 到一倍
        bitmap.SetResolution(dpi, dpi);
        using var g = Graphics.FromImage(bitmap);
        g.Clear(Color.White);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

        // 版面按磅排，位置换算成像素；字号直接给磅，由 GDI+ 按位图分辨率换算
        float Px(double points) => (float)(points * dpi / 72);
        var margin = (int)Math.Round(15 / 25.4 * dpi);
        var x = (float)margin;
        var y = (float)margin;
        var right = width - margin;

        using (var title = new Font("Microsoft YaHei", 26, FontStyle.Bold))
        using (var sub = new Font("Microsoft YaHei", 11))
        {
            g.DrawString("RemotePrint 测试页", title, Brushes.Black, x, y);
            y += Px(40);
            g.DrawString("这一页从客户端直接发给打印机，不经过服务端。", sub, Brushes.DimGray, x, y);
            y += Px(26);
        }

        using var body = new Font("Microsoft YaHei", 11);
        using var pen = new Pen(Color.Black, Math.Max(1f, dpi / 96f));
        var lines = new[]
        {
            ("设备 ID", config.DeviceId),
            ("显示名称", config.DisplayName),
            ("打印机", config.PrinterName),
            ("打印分辨率", $"{dpi} dpi"),
            ("打印时间", DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss")),
        };
        var rowHeight = Px(22);
        var boxHeight = rowHeight * lines.Length + Px(10);
        g.DrawRectangle(pen, x, y, right - x, boxHeight);
        y += Px(5);
        foreach (var (label, value) in lines)
        {
            g.DrawString(label, body, Brushes.DimGray, x + Px(10), y);
            g.DrawString(value, body, Brushes.Black, x + Px(90), y);
            y += rowHeight;
        }
        y += Px(20);

        using (var heading = new Font("Microsoft YaHei", 13, FontStyle.Bold))
        {
            g.DrawString("中文与英文", heading, Brushes.Black, x, y);
            y += Px(24);
        }
        g.DrawString("入库单：物料编码 M00001，数量 100.00，批次 20261214。The quick brown fox jumps over the lazy dog. 0123456789",
            body, Brushes.Black, new RectangleF(x, y, right - x, Px(40)));
        y += Px(48);

        using (var heading = new Font("Microsoft YaHei", 13, FontStyle.Bold))
        {
            g.DrawString("灰度（从黑到白，十级）", heading, Brushes.Black, x, y);
            y += Px(24);
        }
        var barWidth = (right - x) / 10f;
        var barHeight = Px(28);
        for (var i = 0; i < 10; i++)
        {
            var level = (int)(255 * i / 9.0);
            using var brush = new SolidBrush(Color.FromArgb(level, level, level));
            g.FillRectangle(brush, x + i * barWidth, y, barWidth, barHeight);
        }
        g.DrawRectangle(pen, x, y, right - x, barHeight);
        y += barHeight + Px(14);
        g.DrawString("这一行是深灰，能看清说明对比度正常。", body, Brushes.DimGray, x, y);

        // 边框离纸边 10 mm：四边都打得完整，说明可打印区域没有被裁掉
        var frame = (int)Math.Round(10 / 25.4 * dpi);
        g.DrawRectangle(pen, frame, frame, width - 2 * frame - 1, height - 2 * frame - 1);
        return bitmap;
    }
}
