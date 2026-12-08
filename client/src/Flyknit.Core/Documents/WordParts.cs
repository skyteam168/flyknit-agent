using System.Xml.Linq;
using Flyknit.Core.Preview.Pptx;

namespace Flyknit.Core.Documents;

/// <summary>
/// Word / PPT 的部件定位，读（read_document）和改（edit_document）共用，
/// 保证读出来的编号（P3、T2、第 4 页）和改的时候指的是同一个东西。
/// </summary>
internal static class WordParts
{
    private static readonly XNamespace W = OfficeText.W;
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    public const string Document = "word/document.xml";

    /// <summary>正文里的块：body 的直接子节点里的段落（P1、P2…）和表格（T1、T2…），各自编号。</summary>
    public sealed record Block(string Id, XElement Element)
    {
        public bool IsTable => Element.Name == W + "tbl";
    }

    public static XElement? Body(XDocument? doc) => doc?.Root?.Element(W + "body");

    public static List<Block> Blocks(XElement body)
    {
        var list = new List<Block>();
        int p = 0, t = 0;
        foreach (var node in body.Elements())
        {
            if (node.Name == W + "p")
            {
                list.Add(new Block($"P{++p}", node));
            }
            else if (node.Name == W + "tbl")
            {
                list.Add(new Block($"T{++t}", node));
            }
        }
        return list;
    }

    /// <summary>页眉、页脚部件（替换文字时一起换：抬头里的公司名、日期常在这里）。</summary>
    public static List<string> HeaderFooterParts(OoxmlPackage pkg) =>
        pkg.Rels(Document).Values
            .Where(r => !r.External && (r.Is("header") || r.Is("footer")) && pkg.Exists(r.Target))
            .Select(r => r.Target)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    public static List<XElement> Rows(XElement table) => table.Elements(W + "tr").ToList();

    public static List<XElement> Cells(XElement row) => row.Elements(W + "tc").ToList();

    public static string CellText(XElement cell) =>
        string.Join(" / ", cell.Elements(W + "p").Select(OfficeText.Text).Where(s => s.Length > 0));

    /// <summary>
    /// 把一个格子的内容换成一段文字：留第一个段落的段落格式和第一个文字块的字体格式，其余内容去掉。
    /// 新建的表格行由模板行复制而来，这样字体、对齐、底色、边框都和原表一致。
    /// </summary>
    public static void SetCellText(XElement cell, string text)
    {
        var paragraphs = cell.Elements(W + "p").ToList();
        var p = paragraphs.FirstOrDefault();
        if (p is null)
        {
            p = new XElement(W + "p");
            cell.Add(p);
        }
        foreach (var extra in paragraphs.Skip(1))
        {
            extra.Remove();
        }
        SetParagraphText(p, text);
    }

    /// <summary>段落只留段落格式（pPr），里面放一个文字块，沿用原来第一个有格式的文字块的字体格式。</summary>
    public static void SetParagraphText(XElement p, string text)
    {
        var rPr = p.Descendants(W + "r").Select(r => r.Element(W + "rPr")).FirstOrDefault(x => x is not null);
        var pPr = p.Element(W + "pPr");
        p.RemoveNodes();
        if (pPr is not null)
        {
            p.Add(pPr);
        }
        if (text.Length == 0)
        {
            return;
        }
        var t = new XElement(W + "t", text);
        p.Add(new XElement(W + "r", rPr is null ? null : new XElement(rPr), t));
        OfficeText.Preserve(t);
        OfficeText.SplitLines(t);
    }

    /// <summary>PPT 的幻灯片部件，按放映顺序。</summary>
    public static List<string> Slides(OoxmlPackage pkg)
    {
        const string presentation = "ppt/presentation.xml";
        var root = pkg.Xml(presentation)?.Root;
        XNamespace p = "http://schemas.openxmlformats.org/presentationml/2006/main";
        var list = new List<string>();
        foreach (var id in root?.Element(p + "sldIdLst")?.Elements(p + "sldId") ?? Enumerable.Empty<XElement>())
        {
            if (pkg.Target(presentation, (string?)id.Attribute(R + "id")) is { } target && pkg.Exists(target))
            {
                list.Add(target);
            }
        }
        return list;
    }
}
