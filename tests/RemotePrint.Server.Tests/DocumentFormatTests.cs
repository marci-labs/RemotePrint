using RemotePrint.Server.Conversion;
using RemotePrint.Testing;

namespace RemotePrint.Server.Tests;

/// <summary>按文件内容识别格式：提交接口受理哪些文档全看它。</summary>
public sealed class DocumentFormatTests
{
    [Fact]
    public void Pdf_word_and_excel_are_recognised_by_their_content()
    {
        Assert.Equal(DocumentFormat.Pdf, DocumentFormatDetector.Detect(SamplePdf.Create()));
        Assert.Equal(DocumentFormat.Word, DocumentFormatDetector.Detect(SampleDocuments.Word()));
        Assert.Equal(DocumentFormat.Excel, DocumentFormatDetector.Detect(SampleDocuments.Excel()));
    }

    [Fact]
    public void A_word_document_with_a_broken_body_is_still_recognised_as_word()
    {
        // 认得出是 Word 才会去转换，转换失败才是 422；认不出的格式是 400
        Assert.Equal(DocumentFormat.Word, DocumentFormatDetector.Detect(SampleDocuments.DamagedWord()));
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("text")]
    [InlineData("legacy-office")]
    [InlineData("other-package")]
    [InlineData("truncated-word")]
    [InlineData("random")]
    public void Anything_else_is_not_recognised(string kind)
    {
        Assert.Equal(DocumentFormat.Unknown, DocumentFormatDetector.Detect(Document(kind)));
    }

    [Fact]
    public void The_input_extension_follows_the_format()
    {
        Assert.Equal(".docx", DocumentFormatDetector.InputExtension(DocumentFormat.Word));
        Assert.Equal(".xlsx", DocumentFormatDetector.InputExtension(DocumentFormat.Excel));
        Assert.Equal(".pdf", DocumentFormatDetector.InputExtension(DocumentFormat.Pdf));
        Assert.Throws<ArgumentOutOfRangeException>(() => DocumentFormatDetector.InputExtension(DocumentFormat.Unknown));
    }

    static byte[] Document(string kind) => kind switch
    {
        "empty" => [],
        "text" => "hello"u8.ToArray(),
        "legacy-office" => SampleDocuments.LegacyOffice(),
        "other-package" => SampleDocuments.OtherPackage(),
        "truncated-word" => SampleDocuments.TruncatedWord(),
        _ => Enumerable.Range(0, 4096).Select(i => (byte)(i * 31 % 251)).ToArray(),
    };
}
