using System.Text;
using System.Xml.Linq;
using Flyknit.Core.Preview;

namespace Flyknit.Core.Documents;

/// <summary>
/// read_document：把 Word / Excel / PPT 读成带编号的文字，给模型看清楚「改哪里」。
/// Word 段落 P1、P2…、表格 T1…；Excel 每个格子带地址（B3），公式和算出来的值都给；PPT 按页列出每个文本框。
/// 这些编号和 edit_document 用的是同一套（<see cref="WordParts"/>、<see cref="XlsxParts"/>）。
/// </summary>
public static class OfficeReader
{
    public const int MaxChars = 60_000;
    public const int DefaultRows = 100;
    public const int MaxRows = 1000;

    private static readonly XNamespace W = OfficeText.W;
    private static readonly XNamespace A = OfficeText.A;
    private static readonly XNamespace S = XlsxParts.S;

    public sealed record Options(string? Sheet = null, string? Range = null, int StartRow = 1, int MaxRows = DefaultRows, int Start = 1);

    public static string Read(byte[] bytes, string extension, Options options)
    {
        using var pkg = OfficeEditPackage.Open(bytes);
        var sb = new StringBuilder();
        switch (extension.ToLowerInvariant()[1])
        {
            case 'd':
                Word(pkg, sb, options);
                break;
            case 'x':
                Excel(pkg, sb, options);
                break;
            default:
                Slides(pkg, sb, options);
                break;
        }
        if (sb.Length > MaxChars)
        {
            sb.Length = MaxChars;
            sb.AppendLine().Append("…（内容太长，后面没显示：Word / PPT 用 start 从后面接着读，Excel 用 start_row 或 range）");
        }
        return sb.ToString().TrimEnd();
    }

    private static void Word(OfficeEditPackage pkg, StringBuilder sb, Options o)
    {
        var body = WordParts.Body(pkg.Xml(WordParts.Document));
        if (body is null)
        {
            sb.Append("这个 Word 文件里没有正文（可能是加密的）");
            return;
        }
        var blocks = WordParts.Blocks(body);
        sb.AppendLine($"Word：{blocks.Count(b => !b.IsTable)} 个段落、{blocks.Count(b => b.IsTable)} 个表格。P 是段落编号、T 是表格编号（edit_document 用）；空段落不显示。");
        foreach (var part in WordParts.HeaderFooterParts(pkg.Package))
        {
            var text = string.Join(" ", pkg.Xml(part)?.Descendants(W + "p").Select(OfficeText.Text).Where(t => t.Length > 0) ?? Enumerable.Empty<string>());
            if (text.Length > 0)
            {
                sb.AppendLine($"[{(part.Contains("header", StringComparison.OrdinalIgnoreCase) ? "页眉" : "页脚")}] {text}");
            }
        }
        var start = Math.Max(1, o.Start);
        var shown = 0;
        foreach (var block in blocks.Skip(start - 1))
        {
            if (sb.Length > MaxChars)
            {
                sb.AppendLine($"…（还有内容，可用 start={start + shown} 接着读）");
                return;
            }
            shown++;
            if (block.IsTable)
            {
                var rows = WordParts.Rows(block.Element);
                sb.AppendLine($"{block.Id} 表格 {rows.Count} 行");
                for (var r = 0; r < rows.Count; r++)
                {
                    sb.AppendLine($"  第{r + 1}行: {string.Join(" | ", WordParts.Cells(rows[r]).Select(WordParts.CellText))}");
                }
                continue;
            }
            var text = OfficeText.Text(block.Element);
            var hasImage = block.Element.Descendants(W + "drawing").Any() || block.Element.Descendants(W + "pict").Any();
            if (text.Length == 0 && !hasImage)
            {
                continue;
            }
            var style = block.Element.Element(W + "pPr")?.Element(W + "pStyle")?.Attribute(W + "val")?.Value;
            var list = block.Element.Element(W + "pPr")?.Element(W + "numPr") is not null || (style?.StartsWith("List", StringComparison.OrdinalIgnoreCase) ?? false) ? "•" : "";
            sb.Append(block.Id).Append(' ');
            if (!string.IsNullOrEmpty(style))
            {
                sb.Append('[').Append(style).Append("] ");
            }
            sb.Append(list).Append(text);
            if (hasImage)
            {
                sb.Append(" [图片]");
            }
            sb.AppendLine();
        }
    }

    private static void Excel(OfficeEditPackage pkg, StringBuilder sb, Options o)
    {
        var sheets = XlsxParts.Sheets(pkg.Package);
        if (sheets.Count == 0)
        {
            sb.Append("这个工作簿里没有工作表");
            return;
        }
        var workbook = pkg.Xml(XlsxParts.Workbook)?.Root;
        var shared = XlsxPreview.SharedStrings(pkg.Package, XlsxParts.Workbook);
        var formats = XlsxPreview.NumberFormats.Load(pkg.Package, XlsxParts.Workbook, workbook);

        sb.AppendLine("工作簿里的表：" + string.Join("、", sheets.Select(s =>
        {
            var dim = (string?)pkg.Xml(s.Part)?.Root?.Element(S + "dimension")?.Attribute("ref");
            return $"「{s.Name}」{(dim is null ? "" : $"({dim})")}{(s.Hidden ? "（隐藏）" : "")}";
        })));
        var sheet = XlsxParts.Find(sheets, o.Sheet);
        if (sheet is null)
        {
            sb.AppendLine($"没有叫「{o.Sheet}」的表");
            return;
        }
        var root = pkg.Xml(sheet.Part)?.Root;
        var data = root?.Element(S + "sheetData");
        if (data is null)
        {
            sb.AppendLine($"表「{sheet.Name}」读不出来（可能太大或已损坏）");
            return;
        }
        XlsxParts.Normalize(data);

        var range = string.IsNullOrWhiteSpace(o.Range) ? null : XlsxParts.ParseRange(o.Range);
        if (!string.IsNullOrWhiteSpace(o.Range) && range is null)
        {
            sb.AppendLine($"range「{o.Range}」不是范围（要写成 A1:F50）");
            return;
        }
        var startRow = range?.From.Row ?? Math.Max(1, o.StartRow);
        var maxRows = Math.Clamp(o.MaxRows, 1, MaxRows);
        var endRow = range?.To.Row ?? int.MaxValue;
        var allRows = data.Elements(S + "row").ToList();
        var lastRow = allRows.Count == 0 ? 0 : allRows.Max(XlsxParts.RowNumber);

        sb.AppendLine($"表「{sheet.Name}」，有内容的最后一行是第 {lastRow} 行。每行写成「行号: 地址=显示的值」；公式写成 地址=[=公式] 结果；空格子不列。");
        var merges = root!.Element(S + "mergeCells")?.Elements(S + "mergeCell").Select(m => (string?)m.Attribute("ref")).Where(r => r is not null).ToList();
        if (merges is { Count: > 0 })
        {
            sb.AppendLine($"合并单元格：{string.Join("、", merges.Take(40))}{(merges.Count > 40 ? " …" : "")}（写在合并区域左上角的格子）");
        }

        var shownRows = 0;
        foreach (var row in allRows)
        {
            var r = XlsxParts.RowNumber(row);
            if (r < startRow)
            {
                continue;
            }
            if (r > endRow)
            {
                break;
            }
            if (shownRows >= maxRows || sb.Length > MaxChars)
            {
                sb.AppendLine($"…（后面还有，可用 start_row={r} 接着读）");
                return;
            }
            var cells = new List<string>();
            foreach (var c in row.Elements(S + "c"))
            {
                var col = XlsxParts.CellColumn(c);
                if (range is { } rg && (col < rg.From.Col || col > rg.To.Col))
                {
                    continue;
                }
                var shown = XlsxPreview.CellText(c, shared, formats);
                var formula = c.Element(S + "f")?.Value;
                if (shown.Length == 0 && string.IsNullOrEmpty(formula))
                {
                    continue;
                }
                var address = (string?)c.Attribute("r") ?? XlsxParts.Ref(col, r);
                cells.Add(string.IsNullOrEmpty(formula) ? $"{address}={shown}" : $"{address}=[={formula}] {shown}".TrimEnd());
            }
            if (cells.Count == 0)
            {
                continue;
            }
            sb.AppendLine($"{r}: {string.Join(" | ", cells)}");
            shownRows++;
        }
        if (shownRows == 0)
        {
            sb.AppendLine("（这个范围里没有内容）");
        }
    }

    private static void Slides(OfficeEditPackage pkg, StringBuilder sb, Options o)
    {
        var slides = WordParts.Slides(pkg.Package);
        sb.AppendLine($"PPT：{slides.Count} 页。改字用 edit_document 的 replace（版式、图片不变）。");
        var start = Math.Max(1, o.Start);
        for (var i = start - 1; i < slides.Count; i++)
        {
            if (sb.Length > MaxChars)
            {
                sb.AppendLine($"…（还有，可用 start={i + 1} 接着读）");
                return;
            }
            sb.AppendLine($"第 {i + 1} 页");
            var root = pkg.Xml(slides[i])?.Root;
            if (root is null)
            {
                continue;
            }
            XNamespace p = "http://schemas.openxmlformats.org/presentationml/2006/main";
            foreach (var shape in root.Descendants(p + "sp"))
            {
                var lines = shape.Descendants(A + "p").Select(OfficeText.Text).Where(t => t.Length > 0).ToList();
                if (lines.Count == 0)
                {
                    continue;
                }
                var name = (string?)shape.Descendants(p + "cNvPr").FirstOrDefault()?.Attribute("name") ?? "";
                sb.AppendLine($"  [{name}] {string.Join(" / ", lines)}");
            }
            foreach (var table in root.Descendants(A + "tbl"))
            {
                sb.AppendLine("  [表格]");
                foreach (var tr in table.Elements(A + "tr"))
                {
                    sb.AppendLine("    " + string.Join(" | ", tr.Elements(A + "tc").Select(tc => string.Join(" ", tc.Descendants(A + "p").Select(OfficeText.Text)))));
                }
            }
        }
    }

    internal static bool IsZip(byte[] bytes) => bytes.Length > 4 && bytes[0] == 0x50 && bytes[1] == 0x4B;

    internal static bool IsCompound(byte[] bytes) => bytes.Length > 4 && bytes[0] == 0xD0 && bytes[1] == 0xCF && bytes[2] == 0x11 && bytes[3] == 0xE0;

    /// <summary>文件头不是 zip 时给出看得懂的原因。</summary>
    internal static string? FormatProblem(byte[] bytes) =>
        IsCompound(bytes) ? "这个文件设了打开密码（或是旧的 .doc / .xls / .ppt 改了扩展名），读不了。请员工在 Office / WPS 里去掉密码或另存为新格式"
        : !IsZip(bytes) ? "这不是有效的 Office 文件（可能已损坏，或者扩展名不对）"
        : null;
}
