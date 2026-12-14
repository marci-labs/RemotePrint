using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace RemotePrint.Testing;

/// <summary>从 PDF 里取出能说明「内容一样」的几样东西：页数、每页的纸张、页面内容流。</summary>
public static class PdfOutline
{
    static readonly Regex Object = new(@"\d+ 0 obj\b(.*?)\bendobj", RegexOptions.Singleline | RegexOptions.Compiled);
    static readonly Regex Stream = new(@"stream\r?\n(.*?)\r?\nendstream", RegexOptions.Singleline | RegexOptions.Compiled);

    public static int PageCount(byte[] pdf) => Regex.Count(Text(pdf), @"/Type\s*/Page[^s]");

    public static IReadOnlyList<string> MediaBoxes(byte[] pdf) =>
        Regex.Matches(Text(pdf), @"/MediaBox\s*\[[^\]]*\]").Select(m => m.Value.Replace(" ", "")).ToList();

    /// <summary>
    /// 解压之后的页面内容流，按出现顺序。跳过字体程序、ICC 配置文件这类二进制流，ToUnicode 映射，以及带创建时间的 XMP 元数据。
    /// </summary>
    public static IReadOnlyList<string> PageContents(byte[] pdf)
    {
        var contents = new List<string>();
        foreach (Match obj in Object.Matches(Text(pdf)))
        {
            var stream = Stream.Match(obj.Groups[1].Value);
            if (!stream.Success) continue;
            var data = Inflate(Encoding.Latin1.GetBytes(stream.Groups[1].Value));
            if (data is null) continue;
            var binary = data.AsSpan(0, Math.Min(64, data.Length)).IndexOf((byte)0) >= 0;
            if (binary) continue;
            var content = Encoding.Latin1.GetString(data);
            if (content.Contains("begincmap", StringComparison.Ordinal) || content.StartsWith("<?x", StringComparison.Ordinal)) continue;
            contents.Add(content);
        }
        return contents;
    }

    /// <summary>Latin-1 解码是无损的：每个字节对应一个字符，正则可以直接在字符串上跑。</summary>
    static string Text(byte[] pdf) => Encoding.Latin1.GetString(pdf);

    static byte[]? Inflate(byte[] data)
    {
        try
        {
            using var source = new MemoryStream(data);
            using var zlib = new ZLibStream(source, CompressionMode.Decompress);
            using var output = new MemoryStream();
            zlib.CopyTo(output);
            return output.ToArray();
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }
}
