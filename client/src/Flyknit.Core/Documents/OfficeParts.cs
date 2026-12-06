using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace Flyknit.Core.Documents;

/// <summary>Word / Excel / PPT 写入器共用的小零件：写 zip 条目、文档属性、颜色。</summary>
internal static partial class OfficeParts
{
    public static void Add(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var s = entry.Open();
        var bytes = new UTF8Encoding(false).GetBytes(content);
        s.Write(bytes, 0, bytes.Length);
    }

    public static void Add(ZipArchive zip, string name, byte[] content)
    {
        // 图片本身已经压缩过，再压只费时间
        var entry = zip.CreateEntry(name, CompressionLevel.NoCompression);
        using var s = entry.Open();
        s.Write(content, 0, content.Length);
    }

    public static string Core(string title) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
        "<cp:coreProperties xmlns:cp=\"http://schemas.openxmlformats.org/package/2006/metadata/core-properties\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\" " +
        "xmlns:dcterms=\"http://purl.org/dc/terms/\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">" +
        $"<dc:title>{DocxWriter.Escape(title)}</dc:title><dc:creator>FlyknitBuddy</dc:creator>" +
        $"<dcterms:created xsi:type=\"dcterms:W3CDTF\">{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ}</dcterms:created>" +
        "</cp:coreProperties>";

    /// <summary>「#1F4E79」/「1f4e79」→「1F4E79」；格式不对用默认色（不让模型写的任意文字进 XML 属性）。</summary>
    public static string Hex(string? color, string fallback)
    {
        var c = (color ?? "").Trim().TrimStart('#');
        return HexColor().IsMatch(c) ? c.ToUpperInvariant() : fallback;
    }

    [GeneratedRegex("^[0-9A-Fa-f]{6}$")]
    private static partial Regex HexColor();
}
