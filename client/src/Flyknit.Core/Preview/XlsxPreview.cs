using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Flyknit.Core.Preview.Pptx;

namespace Flyknit.Core.Preview;

/// <summary>
/// Excel 预览：按工作簿里的顺序和名字列出工作表，单元格按它的数字格式显示（日期、百分比、千分位、小数位），
/// 和在 Excel 里看到的一样，而不是存储用的原始数字（日期在文件里是 45900 这种序号）。
/// 工作表按行流式读，读够行数就停，几十 MB 的大表也不会整份载入内存。
/// </summary>
internal static class XlsxPreview
{
    private static readonly XNamespace S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    /// <summary>中间连续空行超过这么多就只留一行，免得一个写在第 10000 行的单元格把预览撑满空行。</summary>
    private const int MaxBlankGap = 20;

    public const int MaxColumns = 200;

    public static PreviewDocument Read(ZipArchive zip, int maxRows, CancellationToken ct)
    {
        var pkg = new OoxmlPackage(zip);
        const string workbookPart = "xl/workbook.xml";
        var workbook = pkg.Xml(workbookPart)?.Root;
        var shared = SharedStrings(pkg, workbookPart);
        var formats = NumberFormats.Load(pkg, workbookPart, workbook);

        var sheets = new List<(string Name, string Part, bool Hidden)>();
        foreach (var sheet in workbook?.Element(S + "sheets")?.Elements(S + "sheet") ?? Enumerable.Empty<XElement>())
        {
            var state = (string?)sheet.Attribute("state");
            if (state == "veryHidden")
            {
                continue;
            }
            var target = pkg.Target(workbookPart, (string?)sheet.Attribute(R + "id"));
            // 图表工作表（chartsheet）没有单元格
            if (target is null || !target.Contains("/worksheets/", StringComparison.OrdinalIgnoreCase) || !pkg.Exists(target))
            {
                continue;
            }
            sheets.Add(((string?)sheet.Attribute("name") ?? "", target, state == "hidden"));
        }
        if (sheets.Count == 0)
        {
            // 没有 workbook.xml 或关系表不全的文件：退回按文件名排，名字按顺序对上 workbook 里写的
            var names = workbook?.Element(S + "sheets")?.Elements(S + "sheet").Select(x => (string?)x.Attribute("name") ?? "").ToList() ?? new List<string>();
            sheets = zip.Entries
                .Where(e => e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase)
                            && e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => SlideRenderer.NumberIn(e.Name))
                .Select((e, i) => (i < names.Count && names[i].Length > 0 ? names[i] : $"工作表 {i + 1}", e.FullName, false))
                .ToList();
        }
        if (sheets.Count == 0)
        {
            return PreviewDocument.Unavailable("这个工作簿里没有工作表");
        }

        var sections = new List<PreviewSection>();
        var truncatedRows = false;
        var truncatedCols = false;
        foreach (var (name, part, hidden) in sheets)
        {
            ct.ThrowIfCancellationRequested();
            var rows = ReadSheet(pkg, part, shared, formats, maxRows, ct, ref truncatedRows, ref truncatedCols);
            sections.Add(new PreviewSection(hidden ? $"{name}（隐藏）" : name, Rows: rows));
        }

        var notices = new List<string>();
        if (truncatedRows)
        {
            notices.Add($"每张表只显示前 {maxRows} 行");
        }
        if (truncatedCols)
        {
            notices.Add($"只显示前 {MaxColumns} 列");
        }
        return new PreviewDocument(PreviewKind.Table)
        {
            Sections = sections,
            Notice = notices.Count > 0 ? string.Join("；", notices) : null,
        };
    }

    private static List<IReadOnlyList<string>> ReadSheet(OoxmlPackage pkg, string part, IReadOnlyList<string> shared, NumberFormats formats,
        int maxRows, CancellationToken ct, ref bool truncatedRows, ref bool truncatedCols)
    {
        var rows = new List<IReadOnlyList<string>>();
        var entry = pkg.Entry(part);
        if (entry is null)
        {
            return rows;
        }
        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreWhitespace = true,
        });

        var lastRow = 0;
        reader.MoveToContent();
        while (!reader.EOF)
        {
            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "row")
            {
                reader.Read();
                continue;
            }
            ct.ThrowIfCancellationRequested();
            if (XNode.ReadFrom(reader) is not XElement row)
            {
                continue;
            }

            // 空行在 XML 里直接省略，按 r 补回来（太长的空段压成一行）
            var r = int.TryParse((string?)row.Attribute("r"), out var n) && n > lastRow ? n : lastRow + 1;
            var gap = r - lastRow - 1;
            for (var i = 0; i < Math.Min(gap, MaxBlankGap) && rows.Count < maxRows; i++)
            {
                rows.Add(Array.Empty<string>());
            }
            lastRow = r;
            if (rows.Count >= maxRows)
            {
                truncatedRows = true;
                break;
            }

            var cells = new List<string>();
            var expected = 1;
            foreach (var c in row.Elements(S + "c"))
            {
                var column = (string?)c.Attribute("r") is { } reference ? OfficePreviewProvider.ColumnIndex(reference) : expected;
                if (column > MaxColumns)
                {
                    truncatedCols = true;
                    break;
                }
                // 空单元格也会被省略，按列号补齐，否则后面的列会错位
                while (column > expected)
                {
                    cells.Add("");
                    expected++;
                }
                cells.Add(CellText(c, shared, formats));
                expected++;
            }
            // 行尾的空格子不留（只有样式没有值的单元格很常见）
            while (cells.Count > 0 && cells[^1].Length == 0)
            {
                cells.RemoveAt(cells.Count - 1);
            }
            rows.Add(cells);
        }
        // 末尾补出来的空行也去掉
        while (rows.Count > 0 && rows[^1].Count == 0)
        {
            rows.RemoveAt(rows.Count - 1);
        }
        return rows;
    }

    internal static string CellText(XElement c, IReadOnlyList<string> shared, NumberFormats formats)
    {
        var type = (string?)c.Attribute("t");
        if (type == "inlineStr")
        {
            return Plain(c.Element(S + "is"));
        }
        var v = c.Element(S + "v")?.Value ?? "";
        switch (type)
        {
            case "s":
                return int.TryParse(v, out var i) && i >= 0 && i < shared.Count ? shared[i] : "";
            case "b":
                return v == "1" ? "TRUE" : v == "0" ? "FALSE" : v;
            case "e":    // #N/A、#DIV/0! 之类原样显示
            case "str":  // 公式算出来的文字
                return v;
            case "d":    // ISO 日期（少数工具这样写）
                return DateTime.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var d)
                    ? NumberFormats.FormatDate(d, d.TimeOfDay != TimeSpan.Zero, d.Date != DateTime.MinValue.Date, false)
                    : v;
        }
        if (v.Length == 0)
        {
            return "";
        }
        var style = int.TryParse((string?)c.Attribute("s"), out var s) ? s : 0;
        return formats.Format(v, style);
    }

    /// <summary>富文本（多个 r）拼起来；拼音标注（rPh）不要。</summary>
    private static string Plain(XElement? si) =>
        si is null ? "" : string.Concat(si.Descendants(S + "t").Where(t => t.Parent?.Name != S + "rPh").Select(t => t.Value));

    internal static List<string> SharedStrings(OoxmlPackage pkg, string workbookPart)
    {
        var part = pkg.TargetOfType(workbookPart, "sharedStrings") ?? "xl/sharedStrings.xml";
        var xml = pkg.Xml(part)?.Root;
        return xml is null ? new List<string>() : xml.Elements(S + "si").Select(Plain).ToList();
    }

    /// <summary>
    /// 单元格样式 → 数字格式。Excel 存的是数字，看到的是格式化后的文字：日期序号、百分比、千分位、固定小数位。
    /// 只做最常见的这几类；认不出的格式按「常规」显示数字本身，至少不会错。
    /// </summary>
    internal sealed class NumberFormats
    {
        private readonly List<int> _xfFormat;
        private readonly Dictionary<int, string> _custom;
        private readonly bool _date1904;

        private NumberFormats(List<int> xfFormat, Dictionary<int, string> custom, bool date1904)
        {
            _xfFormat = xfFormat;
            _custom = custom;
            _date1904 = date1904;
        }

        public static NumberFormats Load(OoxmlPackage pkg, string workbookPart, XElement? workbook)
        {
            var date1904 = (string?)workbook?.Element(S + "workbookPr")?.Attribute("date1904") is "1" or "true";
            var styles = pkg.Xml(pkg.TargetOfType(workbookPart, "styles") ?? "xl/styles.xml")?.Root;
            var custom = new Dictionary<int, string>();
            foreach (var f in styles?.Element(S + "numFmts")?.Elements(S + "numFmt") ?? Enumerable.Empty<XElement>())
            {
                if (int.TryParse((string?)f.Attribute("numFmtId"), out var id))
                {
                    custom[id] = (string?)f.Attribute("formatCode") ?? "";
                }
            }
            var xf = (styles?.Element(S + "cellXfs")?.Elements(S + "xf") ?? Enumerable.Empty<XElement>())
                .Select(x => int.TryParse((string?)x.Attribute("numFmtId"), out var id) ? id : 0)
                .ToList();
            return new NumberFormats(xf, custom, date1904);
        }

        /// <summary>这个样式是不是日期 / 时间格式（edit_document 往日期格子里写「2026-12-01」时转成日期序号）。</summary>
        public bool IsDate(int style)
        {
            var id = style >= 0 && style < _xfFormat.Count ? _xfFormat[style] : 0;
            var code = _custom.TryGetValue(id, out var c) ? c : BuiltIn(id);
            if (code.Length == 0 || code.Equals("General", StringComparison.OrdinalIgnoreCase) || code == "@")
            {
                return false;
            }
            var bare = Bare(FirstSection(code));
            return bare.IndexOfAny(new[] { 'y', 'd', 'Y', 'D' }) >= 0 || (id is >= 14 and <= 22) || (id is >= 27 and <= 36) || (id is >= 45 and <= 47) || (id is >= 50 and <= 58);
        }

        /// <summary>日期 → Excel 的日期序号（按工作簿是 1900 还是 1904 起算）。</summary>
        public double ToSerial(DateTime date) => (date - (_date1904 ? new DateTime(1904, 1, 1) : new DateTime(1899, 12, 30))).TotalDays;

        public string Format(string raw, int style)
        {
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            {
                return raw;
            }
            var id = style >= 0 && style < _xfFormat.Count ? _xfFormat[style] : 0;
            var code = _custom.TryGetValue(id, out var c) ? c : BuiltIn(id);
            return Apply(value, code, id);
        }

        private string Apply(double value, string code, int id)
        {
            if (code.Length == 0 || code.Equals("General", StringComparison.OrdinalIgnoreCase) || code == "@")
            {
                return General(value);
            }
            // 正数 ; 负数 ; 零 ; 文字 —— 负数段一般只是加括号或变红，这里统一用第一段、负号照常显示
            var section = FirstSection(code);
            var bare = Bare(section);

            var hasDate = bare.IndexOfAny(new[] { 'y', 'd', 'Y', 'D' }) >= 0 || (id is >= 27 and <= 36) || (id is >= 50 and <= 58);
            var hasTime = bare.IndexOfAny(new[] { 'h', 's', 'H', 'S' }) >= 0;
            if (hasDate || hasTime || (bare.Contains('m') && !bare.Contains('0') && !bare.Contains('#')))
            {
                if (value < 0 || value > 2958465)
                {
                    return General(value);
                }
                var origin = _date1904 ? new DateTime(1904, 1, 1) : new DateTime(1899, 12, 30);
                var date = origin.AddDays(value);
                if (bare.Contains("[h]", StringComparison.OrdinalIgnoreCase))
                {
                    var span = TimeSpan.FromDays(value);
                    return $"{(int)span.TotalHours}:{span.Minutes:00}" + (hasSeconds(bare) ? $":{span.Seconds:00}" : "");
                }
                return FormatDate(date, hasTime || (!hasDate && bare.Contains('m')), hasDate, hasSeconds(bare));
            }

            var percent = bare.Contains('%');
            var scientific = bare.Contains("E+", StringComparison.OrdinalIgnoreCase) || bare.Contains("E-", StringComparison.OrdinalIgnoreCase);
            var dot = bare.IndexOf('.');
            var decimals = 0;
            if (dot >= 0)
            {
                for (var i = dot + 1; i < bare.Length && bare[i] is '0' or '#' or '?'; i++)
                {
                    decimals++;
                }
            }
            var placeholders = bare.IndexOfAny(new[] { '0', '#', '?' });
            if (placeholders < 0)
            {
                // 只有文字没有数字占位符（比如 "已完成"）：显示那段文字
                return Literal(section).Trim() is { Length: > 0 } text ? text : General(value);
            }
            if (percent)
            {
                value *= 100;
            }
            string number;
            if (scientific)
            {
                number = value.ToString((decimals > 0 ? "0." + new string('0', decimals) : "0") + "E+00", CultureInfo.InvariantCulture);
            }
            else
            {
                var thousands = dot >= 0 ? bare[..dot].Contains(',') : bare.Contains(',');
                number = value.ToString((thousands ? "#,##0" : "0") + (decimals > 0 ? "." + new string('0', decimals) : ""), CultureInfo.InvariantCulture);
            }

            // 货币符号、单位这类前后缀（"¥"#,##0、0"件"）
            var (prefix, suffix) = Affixes(section);
            if (percent && !suffix.Contains('%'))
            {
                suffix = "%" + suffix;
            }
            if (number.StartsWith('-') && prefix.Length > 0)
            {
                return "-" + prefix + number[1..] + suffix;
            }
            return prefix + number + suffix;

            static bool hasSeconds(string b) => b.Contains('s') || b.Contains('S');
        }

        public static string FormatDate(DateTime date, bool time, bool day, bool seconds)
        {
            var d = day ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : "";
            if (!time)
            {
                return d;
            }
            // 四舍五入到秒，避免 0.999999 天显示成 23:59:59
            var t = new DateTime(date.Ticks + TimeSpan.TicksPerSecond / 2);
            var clock = t.ToString(seconds ? "HH:mm:ss" : "HH:mm", CultureInfo.InvariantCulture);
            return d.Length > 0 ? d + " " + clock : clock;
        }

        /// <summary>常规：最多 10 位小数，去掉浮点尾巴（0.1+0.2 不显示成 0.30000000000000004）。</summary>
        private static string General(double value)
        {
            if (Math.Abs(value) >= 1e15 || (value != 0 && Math.Abs(value) < 1e-9))
            {
                return value.ToString("0.#####E+00", CultureInfo.InvariantCulture);
            }
            return Math.Round(value, 10).ToString("0.##########", CultureInfo.InvariantCulture);
        }

        private static string FirstSection(string code)
        {
            var inQuote = false;
            for (var i = 0; i < code.Length; i++)
            {
                var ch = code[i];
                if (ch == '"')
                {
                    inQuote = !inQuote;
                }
                else if (ch == '\\')
                {
                    i++;
                }
                else if (ch == ';' && !inQuote)
                {
                    return code[..i];
                }
            }
            return code;
        }

        /// <summary>去掉引号里的文字、转义字符、[颜色]/[$-804] 这类方括号（保留 [h] [m] [s]），剩下的才是格式记号。</summary>
        private static string Bare(string section)
        {
            var sb = new StringBuilder();
            for (var i = 0; i < section.Length; i++)
            {
                var ch = section[i];
                if (ch == '"')
                {
                    var end = section.IndexOf('"', i + 1);
                    i = end < 0 ? section.Length : end;
                }
                else if (ch is '\\' or '_' or '*')
                {
                    i++;
                }
                else if (ch == '[')
                {
                    var end = section.IndexOf(']', i + 1);
                    var inner = end < 0 ? "" : section[(i + 1)..end];
                    if (inner.Length > 0 && inner.All(x => x is 'h' or 'H' or 'm' or 'M' or 's' or 'S'))
                    {
                        sb.Append('[').Append(inner.ToLowerInvariant()).Append(']');
                    }
                    i = end < 0 ? section.Length : end;
                }
                else
                {
                    sb.Append(ch);
                }
            }
            return sb.ToString();
        }

        /// <summary>只取格式里的字面文字（引号里的、反斜杠转义的、$ ¥ 这类符号）。</summary>
        private static string Literal(string section)
        {
            var sb = new StringBuilder();
            for (var i = 0; i < section.Length; i++)
            {
                var ch = section[i];
                if (ch == '"')
                {
                    var end = section.IndexOf('"', i + 1);
                    if (end < 0)
                    {
                        break;
                    }
                    sb.Append(section, i + 1, end - i - 1);
                    i = end;
                }
                else if (ch == '\\' && i + 1 < section.Length)
                {
                    sb.Append(section[++i]);
                }
                else if (ch is '_' or '*')
                {
                    i++;
                }
                else if (ch == '[')
                {
                    // [$¥-804] 里的货币符号要留下
                    var end = section.IndexOf(']', i + 1);
                    if (end < 0)
                    {
                        break;
                    }
                    var inner = section[(i + 1)..end];
                    if (inner.StartsWith('$'))
                    {
                        var dash = inner.IndexOf('-');
                        sb.Append(dash < 0 ? inner[1..] : inner[1..dash]);
                    }
                    i = end;
                }
                else if (ch is '$' or '¥' or '￥' or '€' or '£' or '(' or ')' or '-' or '+' or ' ' or '/' or ':')
                {
                    sb.Append(ch);
                }
            }
            return sb.ToString();
        }

        private static (string Prefix, string Suffix) Affixes(string section)
        {
            // 找到第一个和最后一个数字占位符（不在引号、方括号里）
            int first = -1, last = -1;
            var inQuote = false;
            var depth = 0;
            for (var i = 0; i < section.Length; i++)
            {
                var ch = section[i];
                if (ch == '"')
                {
                    inQuote = !inQuote;
                }
                else if (inQuote)
                {
                    continue;
                }
                else if (ch == '[')
                {
                    depth++;
                }
                else if (ch == ']')
                {
                    depth--;
                }
                else if (ch == '\\' || ch == '_' || ch == '*')
                {
                    i++;
                }
                else if (depth == 0 && ch is '0' or '#' or '?' or '.' or ',' or '%')
                {
                    if (first < 0)
                    {
                        first = i;
                    }
                    last = i;
                }
            }
            if (first < 0)
            {
                return ("", "");
            }
            var prefix = Literal(section[..first]).Trim();
            var suffix = Literal(section[(last + 1)..]).TrimEnd();
            // 去掉负数括号这种成对符号的残留
            return (prefix.Trim('(', ')'), suffix.Trim('(', ')'));
        }

        /// <summary>内置格式号（不写在 styles.xml 里）。14～22 是日期时间，27～36、50～58 是中日韩地区的日期。</summary>
        private static string BuiltIn(int id) => id switch
        {
            1 => "0",
            2 => "0.00",
            3 => "#,##0",
            4 => "#,##0.00",
            9 => "0%",
            10 => "0.00%",
            11 => "0.00E+00",
            14 => "yyyy-mm-dd",
            15 => "d-mmm-yy",
            16 => "d-mmm",
            17 => "mmm-yy",
            18 => "h:mm AM/PM",
            19 => "h:mm:ss AM/PM",
            20 => "h:mm",
            21 => "h:mm:ss",
            22 => "yyyy-mm-dd h:mm",
            37 => "#,##0 ;(#,##0)",
            38 => "#,##0 ;[Red](#,##0)",
            39 => "#,##0.00;(#,##0.00)",
            40 => "#,##0.00;[Red](#,##0.00)",
            45 => "mm:ss",
            46 => "[h]:mm:ss",
            47 => "mm:ss.0",
            48 => "##0.0E+0",
            49 => "@",
            >= 27 and <= 36 => "yyyy-mm-dd",
            >= 50 and <= 58 => "yyyy-mm-dd",
            _ => "General",
        };
    }
}
