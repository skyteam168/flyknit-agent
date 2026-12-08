using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Flyknit.Core.Preview;
using Flyknit.Core.Preview.Pptx;

namespace Flyknit.Core.Documents;

/// <summary>Excel 的工作表定位、单元格地址，读和改共用。</summary>
internal static partial class XlsxParts
{
    public static readonly XNamespace S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    public const string Workbook = "xl/workbook.xml";

    public sealed record Sheet(string Name, string Part, bool Hidden);

    public static List<Sheet> Sheets(OoxmlPackage pkg)
    {
        var list = new List<Sheet>();
        foreach (var sheet in pkg.Xml(Workbook)?.Root?.Element(S + "sheets")?.Elements(S + "sheet") ?? Enumerable.Empty<XElement>())
        {
            var target = pkg.Target(Workbook, (string?)sheet.Attribute(R + "id"));
            if (target is null || !target.Contains("/worksheets/", StringComparison.OrdinalIgnoreCase) || !pkg.Exists(target))
            {
                continue;
            }
            var state = (string?)sheet.Attribute("state");
            list.Add(new Sheet((string?)sheet.Attribute("name") ?? "", target, state is "hidden" or "veryHidden"));
        }
        return list;
    }

    /// <summary>按名字找表（不分大小写，前后空格不算）；不给名字用第一张没隐藏的表。</summary>
    public static Sheet? Find(List<Sheet> sheets, string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return sheets.FirstOrDefault(s => !s.Hidden) ?? sheets.FirstOrDefault();
        }
        name = name.Trim();
        return sheets.FirstOrDefault(s => s.Name == name)
            ?? sheets.FirstOrDefault(s => string.Equals(s.Name.Trim(), name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>「B12」→ (列 2, 行 12)；「$B$12」也认。不合法返回 null。</summary>
    public static (int Col, int Row)? Parse(string address)
    {
        var m = Address().Match(address.Trim().Replace("$", ""));
        if (!m.Success)
        {
            return null;
        }
        var col = OfficePreviewProvider.ColumnIndex(m.Groups[1].Value);
        var row = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        return col is >= 1 and <= 16384 && row is >= 1 and <= 1048576 ? (col, row) : null;
    }

    /// <summary>「A1:D20」→ 起止；单个格子当成一格的范围。</summary>
    public static ((int Col, int Row) From, (int Col, int Row) To)? ParseRange(string range)
    {
        var parts = range.Split(':');
        var a = Parse(parts[0]);
        var b = parts.Length > 1 ? Parse(parts[1]) : a;
        if (a is null || b is null || parts.Length > 2)
        {
            return null;
        }
        return ((Math.Min(a.Value.Col, b.Value.Col), Math.Min(a.Value.Row, b.Value.Row)),
                (Math.Max(a.Value.Col, b.Value.Col), Math.Max(a.Value.Row, b.Value.Row)));
    }

    public static string ColumnName(int col)
    {
        var s = "";
        while (col > 0)
        {
            var m = (col - 1) % 26;
            s = (char)('A' + m) + s;
            col = (col - 1) / 26;
        }
        return s;
    }

    public static string Ref(int col, int row) => ColumnName(col) + row.ToString(CultureInfo.InvariantCulture);

    public static int RowNumber(XElement row) => int.TryParse((string?)row.Attribute("r"), out var r) ? r : 0;

    public static int CellColumn(XElement cell) => (string?)cell.Attribute("r") is { } r ? OfficePreviewProvider.ColumnIndex(r) : 0;

    /// <summary>格子里有没有内容（只有样式的空格子不算）。</summary>
    public static bool HasValue(XElement cell) =>
        cell.Element(S + "v") is { Value.Length: > 0 } || cell.Element(S + "f") is not null || cell.Element(S + "is") is not null;

    /// <summary>
    /// 有的程序生成的表格不写行号 / 格子地址（按顺序排）。改之前补上，后面按地址找格子才不会错位。
    /// </summary>
    public static void Normalize(XElement sheetData)
    {
        var expectedRow = 1;
        foreach (var row in sheetData.Elements(S + "row"))
        {
            var r = RowNumber(row);
            if (r < expectedRow)
            {
                r = expectedRow;
                row.SetAttributeValue("r", r);
            }
            expectedRow = r + 1;
            var expectedCol = 1;
            foreach (var c in row.Elements(S + "c"))
            {
                var col = CellColumn(c);
                if ((string?)c.Attribute("r") is null || col < expectedCol)
                {
                    col = expectedCol;
                    c.SetAttributeValue("r", Ref(col, r));
                }
                expectedCol = col + 1;
            }
        }
    }

    [GeneratedRegex(@"^([A-Za-z]{1,3})([0-9]{1,7})$")]
    private static partial Regex Address();
}
