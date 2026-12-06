using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace Flyknit.Core.Documents;

/// <summary>Excel 里的一张表。</summary>
public sealed class XlsxSheet
{
    public string Name { get; set; } = "Sheet1";

    /// <summary>每行一组单元格：string / double / long / bool / null。以 = 开头的字符串写成公式（Excel 打开时重算）。</summary>
    public List<List<object?>> Rows { get; set; } = new();

    /// <summary>第一行是表头：加粗、底色、冻结、筛选。</summary>
    public bool Header { get; set; } = true;

    /// <summary>每列的格式：text / int / number / money / percent / date（空 = 按内容自动）。</summary>
    public List<string> Formats { get; set; } = new();
}

/// <summary>
/// 写 Excel（.xlsx）。和 <see cref="DocxWriter"/> 一样只用 System.IO.Compression，不引入第三方库。
/// 做的是办公表格常用的那些：表头样式、冻结首行、自动筛选、按内容算列宽、数字 / 金额 / 百分比 / 日期格式、公式。
/// 公式不算缓存值，打开时 Excel / WPS 重算（fullCalcOnLoad）。
/// </summary>
public static partial class XlsxWriter
{
    public const int MaxSheets = 30;
    public const int MaxCells = 500_000;

    public static byte[] ToBytes(IReadOnlyList<XlsxSheet> sheets, string title = "", string accent = "1F4E79")
    {
        using var ms = new MemoryStream();
        Write(ms, sheets, title, accent);
        return ms.ToArray();
    }

    public static void Write(Stream output, IReadOnlyList<XlsxSheet> sheets, string title = "", string accent = "1F4E79")
    {
        if (sheets.Count == 0)
        {
            throw new ArgumentException("至少要有一张表");
        }
        var names = UniqueNames(sheets.Select(s => s.Name).ToList());
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);

        var ct = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
            "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
            "<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>" +
            "<Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>" +
            "<Override PartName=\"/docProps/core.xml\" ContentType=\"application/vnd.openxmlformats-package.core-properties+xml\"/>");
        var wbRels = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">");
        var wbSheets = new StringBuilder();
        var defined = new StringBuilder();
        for (var i = 0; i < sheets.Count; i++)
        {
            var n = i + 1;
            ct.Append($"<Override PartName=\"/xl/worksheets/sheet{n}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
            wbRels.Append($"<Relationship Id=\"rId{n}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet{n}.xml\"/>");
            wbSheets.Append($"<sheet name=\"{X(names[i])}\" sheetId=\"{n}\" r:id=\"rId{n}\"/>");
            var (xml, filter) = Sheet(sheets[i]);
            if (filter is not null)
            {
                defined.Append($"<definedName name=\"_xlnm._FilterDatabase\" localSheetId=\"{i}\" hidden=\"1\">'{X(names[i].Replace("'", "''"))}'!{filter}</definedName>");
            }
            Add(zip, $"xl/worksheets/sheet{n}.xml", xml);
        }
        wbRels.Append($"<Relationship Id=\"rId{sheets.Count + 1}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/></Relationships>");
        ct.Append("</Types>");

        Add(zip, "[Content_Types].xml", ct.ToString());
        Add(zip, "_rels/.rels", "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
            "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/>" +
            "<Relationship Id=\"rId2\" Type=\"http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties\" Target=\"docProps/core.xml\"/></Relationships>");
        Add(zip, "docProps/core.xml", OfficeParts.Core(title));
        Add(zip, "xl/_rels/workbook.xml.rels", wbRels.ToString());
        Add(zip, "xl/workbook.xml", "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
            "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">" +
            $"<bookViews><workbookView/></bookViews><sheets>{wbSheets}</sheets>" +
            (defined.Length > 0 ? $"<definedNames>{defined}</definedNames>" : "") +
            "<calcPr calcId=\"191029\" fullCalcOnLoad=\"1\"/></workbook>");
        Add(zip, "xl/styles.xml", Styles(OfficeParts.Hex(accent, "1F4E79")));
    }

    // 样式编号（cellXfs 里的顺序）
    private const int SHeader = 1, SText = 2, SInt = 3, SNumber = 4, SMoney = 5, SPercent = 6, SDate = 7, SGeneral = 8;

    private static (string Xml, string? Filter) Sheet(XlsxSheet sheet)
    {
        var rows = sheet.Rows;
        var cols = rows.Count == 0 ? 0 : rows.Max(r => r.Count);
        var widths = new double[cols];
        var data = new StringBuilder();
        for (var r = 0; r < rows.Count; r++)
        {
            var header = r == 0 && sheet.Header;
            data.Append($"<row r=\"{r + 1}\">");
            for (var c = 0; c < rows[r].Count; c++)
            {
                var value = rows[r][c];
                if (value is null || value is string { Length: 0 })
                {
                    if (!header && sheet.Header)
                    {
                        data.Append($"<c r=\"{Ref(c, r)}\" s=\"{SText}\"/>"); // 空格子也带边框，表格看着完整
                    }
                    continue;
                }
                var format = header ? "header" : c < sheet.Formats.Count ? sheet.Formats[c].Trim().ToLowerInvariant() : "";
                data.Append(Cell(Ref(c, r), value, format, out var shown));
                widths[c] = Math.Max(widths[c], DisplayWidth(shown) + (header ? 2 : 0));
            }
            data.Append("</row>");
        }

        var xml = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
            "<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">");
        string? filter = null;
        if (sheet.Header && rows.Count > 1 && cols > 0)
        {
            xml.Append("<sheetViews><sheetView workbookViewId=\"0\"><pane ySplit=\"1\" topLeftCell=\"A2\" activePane=\"bottomLeft\" state=\"frozen\"/></sheetView></sheetViews>");
            filter = $"${Col(0)}$1:${Col(cols - 1)}${rows.Count}";
        }
        else
        {
            xml.Append("<sheetViews><sheetView workbookViewId=\"0\"/></sheetViews>");
        }
        xml.Append("<sheetFormatPr defaultRowHeight=\"18\"/>");
        if (cols > 0)
        {
            xml.Append("<cols>");
            for (var c = 0; c < cols; c++)
            {
                var w = Math.Clamp(widths[c] + 2, 8, 60);
                xml.Append($"<col min=\"{c + 1}\" max=\"{c + 1}\" width=\"{w.ToString("0.#", CultureInfo.InvariantCulture)}\" customWidth=\"1\"/>");
            }
            xml.Append("</cols>");
        }
        xml.Append("<sheetData>").Append(data).Append("</sheetData>");
        if (filter is not null)
        {
            xml.Append($"<autoFilter ref=\"{filter.Replace("$", "")}\"/>");
        }
        xml.Append("<pageMargins left=\"0.7\" right=\"0.7\" top=\"0.75\" bottom=\"0.75\" header=\"0.3\" footer=\"0.3\"/></worksheet>");
        return (xml.ToString(), filter);
    }

    private static string Cell(string r, object value, string format, out string shown)
    {
        if (format == "header")
        {
            shown = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
            return InlineString(r, shown, SHeader);
        }
        switch (value)
        {
            case bool b:
                shown = b ? "TRUE" : "FALSE";
                return $"<c r=\"{r}\" s=\"{SGeneral}\" t=\"b\"><v>{(b ? 1 : 0)}</v></c>";
            case double or float or decimal or int or long:
                var d = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                return Number(r, d, format, out shown);
            case string s when s.StartsWith('=') && s.Length > 1:
                shown = new string('0', 10);
                return $"<c r=\"{r}\" s=\"{StyleFor(format, numeric: true)}\"><f>{X(s[1..])}</f></c>";
            case string s:
                // 按列格式把文字里的数字、日期转成真正的数字（能求和、能排序）
                if (format == "date" && DateText().IsMatch(s) && DateTime.TryParse(s.Replace('/', '-').Replace('.', '-'), CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                {
                    shown = "2000-00-00";
                    var serial = (date - new DateTime(1899, 12, 30)).TotalDays;
                    return $"<c r=\"{r}\" s=\"{SDate}\"><v>{serial.ToString(CultureInfo.InvariantCulture)}</v></c>";
                }
                if (format is "int" or "number" or "money" or "percent" && TryNumber(s, format == "percent", out var n))
                {
                    return Number(r, n, format, out shown);
                }
                shown = s;
                return InlineString(r, s, SText);
            default:
                shown = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
                return InlineString(r, shown, SText);
        }
    }

    private static string Number(string r, double d, string format, out string shown)
    {
        if (double.IsNaN(d) || double.IsInfinity(d))
        {
            shown = "";
            return InlineString(r, "", SText);
        }
        shown = format switch
        {
            "percent" => d.ToString("0.0%", CultureInfo.InvariantCulture),
            "money" or "number" => d.ToString("#,##0.00", CultureInfo.InvariantCulture),
            "int" => d.ToString("#,##0", CultureInfo.InvariantCulture),
            _ => d.ToString(CultureInfo.InvariantCulture),
        };
        return $"<c r=\"{r}\" s=\"{StyleFor(format, numeric: true)}\"><v>{d.ToString("R", CultureInfo.InvariantCulture)}</v></c>";
    }

    private static int StyleFor(string format, bool numeric) => format switch
    {
        "int" => SInt,
        "number" => SNumber,
        "money" => SMoney,
        "percent" => SPercent,
        "date" => SDate,
        "text" => SText,
        _ => numeric ? SGeneral : SText,
    };

    private static bool TryNumber(string s, bool percent, out double n)
    {
        var t = s.Trim().Replace(",", "").Replace("，", "").TrimStart('¥', '$', '€', '￥').Trim();
        var isPercent = t.EndsWith('%');
        if (isPercent)
        {
            t = t[..^1];
        }
        if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out n))
        {
            if (isPercent || percent && n > 1)
            {
                n /= 100; // 「12.5%」或者百分比列里写的 12.5 都当 12.5%
            }
            return true;
        }
        return false;
    }

    private static string InlineString(string r, string text, int style) =>
        $"<c r=\"{r}\" s=\"{style}\" t=\"inlineStr\"><is><t xml:space=\"preserve\">{X(text)}</t></is></c>";

    /// <summary>显示宽度：中日韩全角字算 2 个字符宽。</summary>
    private static double DisplayWidth(string s)
    {
        double w = 0;
        foreach (var line in s.Split('\n'))
        {
            double lw = 0;
            foreach (var ch in line)
            {
                lw += ch >= 0x2E80 ? 2 : 1.1;
            }
            w = Math.Max(w, lw);
        }
        return w;
    }

    internal static string Col(int c)
    {
        var s = "";
        for (c++; c > 0; c = (c - 1) / 26)
        {
            s = (char)('A' + (c - 1) % 26) + s;
        }
        return s;
    }

    private static string Ref(int c, int r) => $"{Col(c)}{r + 1}";

    /// <summary>表名：去掉 Excel 不许的字符、最长 31 个字、不能重名。</summary>
    internal static List<string> UniqueNames(List<string> raw)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var names = new List<string>();
        for (var i = 0; i < raw.Count; i++)
        {
            var name = BadSheetChars().Replace(raw[i] ?? "", "").Trim().Trim('\'');
            if (name.Length == 0)
            {
                name = $"Sheet{i + 1}";
            }
            name = name.Length > 31 ? name[..31] : name;
            var candidate = name;
            for (var k = 2; !used.Add(candidate); k++)
            {
                var suffix = $"({k})";
                candidate = (name.Length + suffix.Length > 31 ? name[..(31 - suffix.Length)] : name) + suffix;
            }
            names.Add(candidate);
        }
        return names;
    }

    private static string Styles(string accent) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">" +
        "<numFmts count=\"4\"><numFmt numFmtId=\"164\" formatCode=\"#,##0\"/><numFmt numFmtId=\"165\" formatCode=\"#,##0.00\"/>" +
        "<numFmt numFmtId=\"166\" formatCode=\"0.0%\"/><numFmt numFmtId=\"167\" formatCode=\"yyyy-mm-dd\"/></numFmts>" +
        "<fonts count=\"2\"><font><sz val=\"11\"/><color theme=\"1\"/><name val=\"Calibri\"/><family val=\"2\"/><scheme val=\"minor\"/></font>" +
        "<font><b/><sz val=\"11\"/><color rgb=\"FFFFFFFF\"/><name val=\"Calibri\"/><family val=\"2\"/><scheme val=\"minor\"/></font></fonts>" +
        $"<fills count=\"3\"><fill><patternFill patternType=\"none\"/></fill><fill><patternFill patternType=\"gray125\"/></fill>" +
        $"<fill><patternFill patternType=\"solid\"><fgColor rgb=\"FF{accent}\"/><bgColor indexed=\"64\"/></patternFill></fill></fills>" +
        "<borders count=\"2\"><border><left/><right/><top/><bottom/><diagonal/></border>" +
        "<border><left style=\"thin\"><color rgb=\"FFD0D7DE\"/></left><right style=\"thin\"><color rgb=\"FFD0D7DE\"/></right>" +
        "<top style=\"thin\"><color rgb=\"FFD0D7DE\"/></top><bottom style=\"thin\"><color rgb=\"FFD0D7DE\"/></bottom><diagonal/></border></borders>" +
        "<cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs>" +
        "<cellXfs count=\"9\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/>" +
        "<xf numFmtId=\"0\" fontId=\"1\" fillId=\"2\" borderId=\"1\" xfId=\"0\" applyFont=\"1\" applyFill=\"1\" applyBorder=\"1\" applyAlignment=\"1\"><alignment horizontal=\"center\" vertical=\"center\" wrapText=\"1\"/></xf>" +
        "<xf numFmtId=\"49\" fontId=\"0\" fillId=\"0\" borderId=\"1\" xfId=\"0\" applyNumberFormat=\"1\" applyBorder=\"1\" applyAlignment=\"1\"><alignment vertical=\"center\" wrapText=\"1\"/></xf>" +
        "<xf numFmtId=\"164\" fontId=\"0\" fillId=\"0\" borderId=\"1\" xfId=\"0\" applyNumberFormat=\"1\" applyBorder=\"1\"/>" +
        "<xf numFmtId=\"165\" fontId=\"0\" fillId=\"0\" borderId=\"1\" xfId=\"0\" applyNumberFormat=\"1\" applyBorder=\"1\"/>" +
        "<xf numFmtId=\"165\" fontId=\"0\" fillId=\"0\" borderId=\"1\" xfId=\"0\" applyNumberFormat=\"1\" applyBorder=\"1\"/>" +
        "<xf numFmtId=\"166\" fontId=\"0\" fillId=\"0\" borderId=\"1\" xfId=\"0\" applyNumberFormat=\"1\" applyBorder=\"1\"/>" +
        "<xf numFmtId=\"167\" fontId=\"0\" fillId=\"0\" borderId=\"1\" xfId=\"0\" applyNumberFormat=\"1\" applyBorder=\"1\" applyAlignment=\"1\"><alignment horizontal=\"center\"/></xf>" +
        "<xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"1\" xfId=\"0\" applyBorder=\"1\"/></cellXfs>" +
        "<cellStyles count=\"1\"><cellStyle name=\"Normal\" xfId=\"0\" builtinId=\"0\"/></cellStyles></styleSheet>";

    private static string X(string s) => DocxWriter.Escape(s);

    private static void Add(ZipArchive zip, string name, string content) => OfficeParts.Add(zip, name, content);

    [GeneratedRegex(@"[\[\]:*?/\\]")]
    private static partial Regex BadSheetChars();

    [GeneratedRegex(@"^\d{4}[-/.]\d{1,2}[-/.]\d{1,2}$")]
    private static partial Regex DateText();
}
