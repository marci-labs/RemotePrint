using System.IO.Compression;

namespace RemotePrint.Server.Conversion;

/// <summary>提交上来的文档是哪一种。只有 PDF、Word、Excel 会被受理。</summary>
public enum DocumentFormat
{
    Unknown,
    Pdf,
    Word,
    Excel,
}

/// <summary>按文件内容识别文档格式：PDF 看文件头，docx、xlsx 看压缩包里的部件。不看文件名和请求头。</summary>
public static class DocumentFormatDetector
{
    static readonly byte[] PdfSignature = "%PDF-"u8.ToArray();
    static readonly byte[] ZipSignature = [0x50, 0x4B, 0x03, 0x04];

    public static DocumentFormat Detect(byte[] document)
    {
        if (document.AsSpan().StartsWith(PdfSignature)) return DocumentFormat.Pdf;
        if (!document.AsSpan().StartsWith(ZipSignature)) return DocumentFormat.Unknown;
        try
        {
            using var archive = new ZipArchive(new MemoryStream(document, writable: false), ZipArchiveMode.Read);
            if (archive.GetEntry("word/document.xml") is not null) return DocumentFormat.Word;
            if (archive.GetEntry("xl/workbook.xml") is not null) return DocumentFormat.Excel;
        }
        // 压缩包本身残缺：认不出格式，按不支持的格式处理
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
        }
        return DocumentFormat.Unknown;
    }

    /// <summary>转换时输入文件的扩展名。LibreOffice 靠它决定怎么读文件。</summary>
    public static string InputExtension(DocumentFormat format) => format switch
    {
        DocumentFormat.Word => ".docx",
        DocumentFormat.Excel => ".xlsx",
        DocumentFormat.Pdf => ".pdf",
        _ => throw new ArgumentOutOfRangeException(nameof(format)),
    };
}
