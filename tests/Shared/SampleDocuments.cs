using System.IO.Compression;
using System.Text;

namespace RemotePrint.Testing;

/// <summary>测试用的 Word、Excel 文档：拼出最小的 docx 和 xlsx，内容是一张通用的示例入库单，不含任何业务数据。</summary>
public static class SampleDocuments
{
    const string ContentTypesCommon =
        """<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/>""";

    const string PackageRels =
        """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="{0}"/></Relationships>""";

    /// <summary>A4 的 Word 单据：标题、一行说明、一张三行的表。pages 大于 1 时，后面每页只有一行字。</summary>
    public static byte[] Word(int pages = 1)
    {
        var body = new StringBuilder();
        body.Append("""<w:p><w:pPr><w:jc w:val="center"/></w:pPr><w:r><w:rPr><w:b/><w:sz w:val="36"/></w:rPr><w:t>入库单</w:t></w:r></w:p>""");
        body.Append("""<w:p><w:r><w:t>单据编号：RK202612140001　仓库：成品仓</w:t></w:r></w:p>""");
        body.Append("""<w:tbl><w:tblPr><w:tblW w:w="0" w:type="auto"/><w:tblBorders>""");
        foreach (var side in new[] { "top", "left", "bottom", "right", "insideH", "insideV" })
            body.Append($"""<w:{side} w:val="single" w:sz="4" w:space="0" w:color="000000"/>""");
        body.Append("</w:tblBorders></w:tblPr>");
        for (var n = 1; n <= 3; n++)
        {
            body.Append($"""<w:tr><w:tc><w:tcPr><w:tcW w:w="1200" w:type="dxa"/></w:tcPr><w:p><w:r><w:t>{n}</w:t></w:r></w:p></w:tc>""");
            body.Append($"""<w:tc><w:tcPr><w:tcW w:w="4800" w:type="dxa"/></w:tcPr><w:p><w:r><w:t>示例物料{n}</w:t></w:r></w:p></w:tc></w:tr>""");
        }
        body.Append("</w:tbl>");
        for (var page = 2; page <= pages; page++)
        {
            body.Append("""<w:p><w:r><w:br w:type="page"/></w:r></w:p>""");
            body.Append($"""<w:p><w:r><w:t>第 {page} 页</w:t></w:r></w:p>""");
        }
        var document = """<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body>"""
            + body
            + """<w:sectPr><w:pgSz w:w="11906" w:h="16838"/><w:pgMar w:top="1440" w:right="1440" w:bottom="1440" w:left="1440"/></w:sectPr></w:body></w:document>""";
        return Zip(
            ("[Content_Types].xml", ContentTypes(
                """<Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/>""")),
            ("_rels/.rels", string.Format(PackageRels, "word/document.xml")),
            ("word/document.xml", document));
    }

    /// <summary>压缩包完好、认得出是 Word，但正文部件不是 XML：LibreOffice 转换一定失败。</summary>
    public static byte[] DamagedWord()
    {
        using var source = new ZipArchive(new MemoryStream(Word()), ZipArchiveMode.Read);
        var parts = source.Entries.Select(entry => (entry.FullName,
            Bytes: entry.FullName == "word/document.xml" ? "这不是 XML。"u8.ToArray() : Read(entry))).ToArray();
        return Zip(parts);
    }

    /// <summary>压缩包被截断的 Word 文档：连压缩包都打不开，认不出格式。</summary>
    public static byte[] TruncatedWord()
    {
        var word = Word();
        return word[..(word.Length / 2)];
    }

    /// <summary>一页 A4 的 Excel 单据：标题、单据编号、若干行物料。列宽固定，打印时缩放到一页宽。</summary>
    public static byte[] Excel(int rows = 12)
    {
        var data = new StringBuilder();
        data.Append("""<row r="1"><c r="A1" t="inlineStr"><is><t>入库单</t></is></c></row>""");
        data.Append("""<row r="2"><c r="A2" t="inlineStr"><is><t>单据编号：RK202612140001</t></is></c></row>""");
        for (var n = 1; n <= rows; n++)
        {
            var r = n + 2;
            data.Append($"""<row r="{r}"><c r="A{r}"><v>{n}</v></c><c r="B{r}" t="inlineStr"><is><t>示例物料{n}</t></is></c><c r="C{r}"><v>{n * 12}</v></c></row>""");
        }
        var sheet = """<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">"""
            + """<sheetPr><pageSetUpPr fitToPage="1"/></sheetPr>"""
            + $"""<dimension ref="A1:C{rows + 2}"/>"""
            + """<sheetViews><sheetView workbookViewId="0"/></sheetViews><sheetFormatPr defaultRowHeight="15"/>"""
            + """<cols><col min="1" max="1" width="8" customWidth="1"/><col min="2" max="2" width="24" customWidth="1"/><col min="3" max="3" width="12" customWidth="1"/></cols>"""
            + "<sheetData>" + data + "</sheetData>"
            + """<pageMargins left="0.5" right="0.5" top="0.6" bottom="0.6" header="0.3" footer="0.3"/>"""
            + """<pageSetup paperSize="9" orientation="portrait" fitToWidth="1" fitToHeight="0"/></worksheet>""";
        var workbook = """<workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="入库单" sheetId="1" r:id="rId1"/></sheets></workbook>""";
        return Zip(
            ("[Content_Types].xml", ContentTypes(
                """<Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>""",
                """<Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>""")),
            ("_rels/.rels", string.Format(PackageRels, "xl/workbook.xml")),
            ("xl/workbook.xml", workbook),
            ("xl/_rels/workbook.xml.rels",
                """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/></Relationships>"""),
            ("xl/worksheets/sheet1.xml", sheet));
    }

    /// <summary>旧格式 Office 文档（doc、xls）的文件头，后面全是零。</summary>
    public static byte[] LegacyOffice()
    {
        var bytes = new byte[512];
        new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 }.CopyTo(bytes, 0);
        return bytes;
    }

    /// <summary>同样是 OOXML 压缩包，但是别的格式（演示文稿）。</summary>
    public static byte[] OtherPackage() => Zip(
        ("[Content_Types].xml", ContentTypes("""<Override PartName="/ppt/presentation.xml" ContentType="application/vnd.openxmlformats-officedocument.presentationml.presentation.main+xml"/>""")),
        ("_rels/.rels", string.Format(PackageRels, "ppt/presentation.xml")),
        ("ppt/presentation.xml", "<presentation/>"));

    static string ContentTypes(params string[] overrides) =>
        """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">"""
        + ContentTypesCommon + string.Concat(overrides) + "</Types>";

    static byte[] Zip(params (string Name, string Text)[] parts) =>
        Zip(parts.Select(part => (part.Name, Encoding.UTF8.GetBytes(part.Text))).ToArray());

    static byte[] Zip((string Name, byte[] Bytes)[] parts)
    {
        using var stream = new MemoryStream();
        // 条目的时间戳不设：默认值固定，同一个文档每次拼出来的字节相同
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, bytes) in parts)
            {
                using var entry = archive.CreateEntry(name, CompressionLevel.Optimal).Open();
                entry.Write(bytes);
            }
        }
        return stream.ToArray();
    }

    static byte[] Read(ZipArchiveEntry entry)
    {
        using var source = entry.Open();
        using var copy = new MemoryStream();
        source.CopyTo(copy);
        return copy.ToArray();
    }
}
