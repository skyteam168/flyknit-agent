using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using Flyknit.Core.Preview;
using Flyknit.Core.Tools;

namespace Flyknit.Core.Documents;

/// <summary>改 Office 文件时某一步做不了：整份不写，把原因交给模型。</summary>
public sealed class OfficeEditException(string message) : Exception(message);

/// <summary>
/// 改已有的 Word / Excel / PPT（edit_document）：在原文件的 XML 上做小改动，没动的部分原样保留，
/// 所以模板的版式、页眉页脚、样式、图片、公式、宏都还在。
///
/// 一次调用的几步要么全做、要么都不做：哪一步对不上（找不到要替换的字、表格编号不对……）就整份不写，
/// 返回第几步出了什么问题，免得留下改了一半的文件。
/// </summary>
public static class OfficeEditor
{
    public const int MaxOperations = 60;
    public const int MaxCells = 20_000;
    public const int MaxNewRows = 5_000;

    private static readonly XNamespace W = OfficeText.W;
    private static readonly XNamespace A = OfficeText.A;
    private static readonly XNamespace S = XlsxParts.S;

    public static readonly IReadOnlySet<string> Extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".docx", ".docm", ".xlsx", ".xlsm", ".pptx", ".pptm",
    };

    public sealed record Result(byte[] Bytes, IReadOnlyList<string> Done, IReadOnlyList<string> Notes);

    /// <summary>按扩展名把 operations 一步步做完，返回新文件的内容。</summary>
    public static Result Apply(byte[] original, string extension, JsonElement operations)
    {
        if (operations.ValueKind != JsonValueKind.Array || operations.GetArrayLength() == 0)
        {
            throw new OfficeEditException("要给 operations：[{\"op\":\"replace\",\"find\":\"…\",\"replace\":\"…\"}]");
        }
        if (operations.GetArrayLength() > MaxOperations)
        {
            throw new OfficeEditException($"一次最多 {MaxOperations} 步，请分几次改");
        }
        var kind = extension.ToLowerInvariant()[1] switch { 'd' => 'w', 'x' => 'x', _ => 'p' };
        OfficeEditPackage pkg;
        try
        {
            pkg = OfficeEditPackage.Open(original);
        }
        catch (InvalidDataException)
        {
            throw new OfficeEditException("文件打不开：不是有效的 Office 文件（可能已损坏，或是改了扩展名的旧格式 .doc / .xls / .ppt）");
        }
        using (pkg)
        {
            var ctx = new Ctx(pkg);
            var n = 0;
            foreach (var op in operations.EnumerateArray())
            {
                n++;
                var name = op.ValueKind == JsonValueKind.Object ? op.Str("op").Trim().ToLowerInvariant() : "";
                try
                {
                    var done = (kind, name) switch
                    {
                        (_, "replace") => Replace(ctx, kind, op.Required("find"), op.Str("replace"), op.Bool("all", true), op.Bool("optional", false)),
                        (_, "fill") => Fill(ctx, kind, op),
                        ('w', "set_paragraph") => SetParagraph(ctx, op),
                        ('w', "insert_paragraphs") => InsertParagraphs(ctx, op),
                        ('w', "delete_paragraphs") => DeleteParagraphs(ctx, op),
                        ('w', "table_add_rows") => TableAddRows(ctx, op),
                        ('w', "table_set_cell") => TableSetCell(ctx, op),
                        ('x', "set_cells") => SetCells(ctx, op),
                        ('x', "append_rows") => AppendRows(ctx, op),
                        _ => throw new OfficeEditException(Unknown(kind, name)),
                    };
                    ctx.Done.Add(done);
                }
                catch (OfficeEditException e)
                {
                    throw new OfficeEditException($"第 {n} 步（{(name.Length > 0 ? name : "没写 op")}）：{e.Message}。文件没有改动");
                }
                catch (ArgumentException e)
                {
                    throw new OfficeEditException($"第 {n} 步（{name}）：{e.Message}。文件没有改动");
                }
            }
            if (kind == 'x' && ctx.WorkbookChanged)
            {
                RecalculateOnOpen(pkg, ctx.Notes);
            }
            return new Result(pkg.Save(), ctx.Done, ctx.Notes);
        }
    }

    private static string Unknown(char kind, string name) => kind switch
    {
        'w' => $"Word 不认识「{name}」，能用：replace、fill、set_paragraph、insert_paragraphs、delete_paragraphs、table_add_rows、table_set_cell",
        'x' => $"Excel 不认识「{name}」，能用：replace、fill、set_cells、append_rows",
        _ => $"PPT 不认识「{name}」，能用：replace、fill",
    };

    private sealed class Ctx(OfficeEditPackage pkg)
    {
        public OfficeEditPackage Pkg { get; } = pkg;
        public List<string> Done { get; } = new();
        public List<string> Notes { get; } = new();
        public int Cells;
        public bool WorkbookChanged;
    }

    // ---------- 替换 / 填占位符（三种格式都能用） ----------

    /// <summary>每种格式「装文字的段落」在哪些部件里。</summary>
    private static IEnumerable<(string Part, List<XElement> Paragraphs)> TextParts(Ctx ctx, char kind)
    {
        var pkg = ctx.Pkg;
        switch (kind)
        {
            case 'w':
                foreach (var part in new[] { WordParts.Document }.Concat(WordParts.HeaderFooterParts(pkg.Package)))
                {
                    if (pkg.Xml(part)?.Root is { } root)
                    {
                        yield return (part, root.Descendants(W + "p").ToList());
                    }
                }
                break;
            case 'p':
                foreach (var part in WordParts.Slides(pkg.Package))
                {
                    if (pkg.Xml(part)?.Root is { } root)
                    {
                        yield return (part, root.Descendants(A + "p").ToList());
                    }
                }
                break;
            default:
                var shared = pkg.Package.TargetOfType(XlsxParts.Workbook, "sharedStrings") ?? "xl/sharedStrings.xml";
                if (pkg.Xml(shared)?.Root is { } sst)
                {
                    yield return (shared, sst.Elements(S + "si").ToList());
                }
                foreach (var sheet in XlsxParts.Sheets(pkg.Package))
                {
                    if (pkg.Xml(sheet.Part)?.Root is { } root)
                    {
                        yield return (sheet.Part, root.Descendants(S + "is").ToList());
                    }
                }
                break;
        }
    }

    private static int ReplaceAll(Ctx ctx, char kind, string find, string replacement, bool all)
    {
        var count = 0;
        foreach (var (part, paragraphs) in TextParts(ctx, kind))
        {
            var before = count;
            foreach (var p in paragraphs)
            {
                count += OfficeText.Replace(p, find, replacement, all ? int.MaxValue : 1 - count);
                if (!all && count > 0)
                {
                    break;
                }
            }
            if (count > before)
            {
                ctx.Pkg.Touch(part);
                if (kind == 'x')
                {
                    ctx.WorkbookChanged = true;
                }
            }
            if (!all && count > 0)
            {
                break;
            }
        }
        return count;
    }

    private static string Replace(Ctx ctx, char kind, string find, string replacement, bool all, bool optional)
    {
        var n = ReplaceAll(ctx, kind, find, replacement, all);
        if (n == 0 && !optional)
        {
            throw new OfficeEditException($"没找到「{Short(find)}」。先用 read_document 看原文怎么写的（空格、全角半角、标点要一致）");
        }
        return n == 0 ? $"「{Short(find)}」没找到，跳过" : $"把「{Short(find)}」换成「{Short(replacement)}」{n} 处";
    }

    /// <summary>模板里的 {{名字}} 一次填好。没出现的占位符记一句提醒，不算失败（模板不一定每处都有）。</summary>
    private static string Fill(Ctx ctx, char kind, JsonElement op)
    {
        if (!op.TryGetProperty("values", out var values) || values.ValueKind != JsonValueKind.Object)
        {
            throw new OfficeEditException("fill 要给 values：{\"客户\":\"…\",\"日期\":\"…\"}，替换文件里的 {{客户}}、{{日期}}");
        }
        var filled = 0;
        var missing = new List<string>();
        foreach (var prop in values.EnumerateObject())
        {
            var value = prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() ?? "" : prop.Value.ValueKind == JsonValueKind.Null ? "" : prop.Value.ToString();
            var n = ReplaceAll(ctx, kind, "{{" + prop.Name + "}}", value, true) + ReplaceAll(ctx, kind, "{{ " + prop.Name + " }}", value, true);
            if (n == 0)
            {
                missing.Add(prop.Name);
            }
            filled += n;
        }
        if (filled == 0)
        {
            throw new OfficeEditException("文件里一个 {{占位符}} 都没对上。先用 read_document 看模板里实际写的是什么");
        }
        if (missing.Count > 0)
        {
            ctx.Notes.Add($"文件里没有这些占位符：{string.Join("、", missing.Select(m => "{{" + m + "}}"))}");
        }
        return $"填了 {filled} 处占位符";
    }

    // ---------- Word ----------

    private static (XElement Body, List<WordParts.Block> Blocks) Word(Ctx ctx)
    {
        var body = WordParts.Body(ctx.Pkg.Xml(WordParts.Document)) ?? throw new OfficeEditException("这个 Word 文件里没有正文");
        return (body, WordParts.Blocks(body));
    }

    private static WordParts.Block Block(List<WordParts.Block> blocks, string id, string kind)
    {
        id = id.Trim().ToUpperInvariant();
        return blocks.FirstOrDefault(b => b.Id == id && (kind == "P" ? !b.IsTable : b.IsTable))
            ?? throw new OfficeEditException($"没有 {id}（{(kind == "P" ? "段落" : "表格")}编号看 read_document 的结果，比如 {kind}3）");
    }

    /// <summary>按编号（P3）或按内容（after_text / containing）找段落。</summary>
    private static XElement Paragraph(List<WordParts.Block> blocks, JsonElement op, string idKey, string textKey)
    {
        var id = op.Str(idKey).Trim();
        if (id.Length > 0)
        {
            return Block(blocks, id, "P").Element;
        }
        var text = op.Str(textKey);
        if (text.Length == 0)
        {
            throw new OfficeEditException($"要给 {idKey}（段落编号，如 P3）或 {textKey}（段落里的一句话）");
        }
        var hits = blocks.Where(b => !b.IsTable && OfficeText.Text(b.Element).Contains(text, StringComparison.Ordinal)).ToList();
        return hits.Count switch
        {
            0 => throw new OfficeEditException($"没有段落包含「{Short(text)}」"),
            1 => hits[0].Element,
            _ => throw new OfficeEditException($"有 {hits.Count} 个段落包含「{Short(text)}」（{string.Join("、", hits.Take(5).Select(h => h.Id))}），请用段落编号"),
        };
    }

    private static string SetParagraph(Ctx ctx, JsonElement op)
    {
        var (_, blocks) = Word(ctx);
        var p = Paragraph(blocks, op, "paragraph", "containing");
        if (p.Descendants(W + "drawing").Any() || p.Descendants(W + "object").Any() || p.Descendants(W + "pict").Any())
        {
            throw new OfficeEditException("这个段落里有图片 / 图形，整段重写会把它删掉。改其中的字请用 replace");
        }
        WordParts.SetParagraphText(p, op.Str("text"));
        ctx.Pkg.Touch(WordParts.Document);
        return "改写了 1 个段落";
    }

    private static string InsertParagraphs(Ctx ctx, JsonElement op)
    {
        var (body, blocks) = Word(ctx);
        var text = op.Str("text");
        if (text.Length == 0)
        {
            throw new OfficeEditException("insert_paragraphs 要给 text（每行一段）");
        }
        XElement anchor;
        var before = false;
        if (op.Str("after").Trim().Equals("end", StringComparison.OrdinalIgnoreCase))
        {
            anchor = blocks.LastOrDefault(b => !b.IsTable)?.Element ?? throw new OfficeEditException("正文里没有段落可以参照格式");
        }
        else if (op.Str("before").Length > 0 || op.Str("before_text").Length > 0)
        {
            anchor = Paragraph(blocks, op, "before", "before_text");
            before = true;
        }
        else
        {
            anchor = Paragraph(blocks, op, "after", "after_text");
        }
        // 新段落照着参照段落的格式（段落样式、列表编号、缩进、字体），只是换了字
        var template = op.Str("like").Trim() is { Length: > 0 } like ? Block(blocks, like, "P").Element : anchor;
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var created = lines.Select(line =>
        {
            var p = new XElement(template);
            // 分节符留在原段落：复制过来就成了多一个分节
            p.Element(W + "pPr")?.Element(W + "sectPr")?.Remove();
            WordParts.SetParagraphText(p, line);
            return p;
        }).ToList();
        if (op.Str("after").Trim().Equals("end", StringComparison.OrdinalIgnoreCase))
        {
            // 正文最后是 sectPr（页面设置），新段落要放在它前面
            if (body.Elements(W + "sectPr").LastOrDefault() is { } sect)
            {
                sect.AddBeforeSelf(created);
            }
            else
            {
                body.Add(created);
            }
        }
        else if (before)
        {
            anchor.AddBeforeSelf(created);
        }
        else
        {
            anchor.AddAfterSelf(created);
        }
        ctx.Pkg.Touch(WordParts.Document);
        return $"插入了 {created.Count} 个段落";
    }

    private static string DeleteParagraphs(Ctx ctx, JsonElement op)
    {
        var (_, blocks) = Word(ctx);
        var targets = new List<XElement>();
        if (op.TryGetProperty("paragraphs", out var ids) && ids.ValueKind == JsonValueKind.Array)
        {
            foreach (var id in ids.EnumerateArray())
            {
                targets.Add(Block(blocks, id.ValueKind == JsonValueKind.String ? id.GetString() ?? "" : id.ToString(), "P").Element);
            }
        }
        else
        {
            targets.Add(Paragraph(blocks, op, "paragraph", "containing"));
        }
        foreach (var p in targets.Distinct())
        {
            if (p.Element(W + "pPr")?.Element(W + "sectPr") is not null)
            {
                throw new OfficeEditException("这个段落带着分节符（页面方向 / 页边距在这里定义），删了版面会乱。改字请用 set_paragraph");
            }
        }
        foreach (var p in targets.Distinct())
        {
            p.Remove();
        }
        ctx.Pkg.Touch(WordParts.Document);
        return $"删了 {targets.Distinct().Count()} 个段落";
    }

    private static string TableAddRows(Ctx ctx, JsonElement op)
    {
        var (_, blocks) = Word(ctx);
        var table = Block(blocks, op.Required("table"), "T").Element;
        var rows = WordParts.Rows(table);
        if (rows.Count == 0)
        {
            throw new OfficeEditException("这个表格没有行，没法照着加");
        }
        var data = Rows(op, "rows");
        var templateIndex = op.Int("template_row", rows.Count);
        if (templateIndex < 1 || templateIndex > rows.Count)
        {
            throw new OfficeEditException($"template_row 要在 1~{rows.Count} 之间");
        }
        var afterIndex = op.Int("after_row", rows.Count);
        if (afterIndex < 1 || afterIndex > rows.Count)
        {
            throw new OfficeEditException($"after_row 要在 1~{rows.Count} 之间");
        }
        var template = rows[templateIndex - 1];
        var anchor = rows[afterIndex - 1];
        var columns = WordParts.Cells(template).Count;
        foreach (var values in data)
        {
            if (values.Count > columns)
            {
                throw new OfficeEditException($"模板行只有 {columns} 格，给了 {values.Count} 个值");
            }
            var row = new XElement(template);
            // 跨行合并的「起点」复制过来会和原来的合并区搅在一起，新行一律不合并
            foreach (var vMerge in row.Descendants(W + "vMerge").ToList())
            {
                vMerge.Remove();
            }
            var cells = WordParts.Cells(row);
            for (var i = 0; i < cells.Count; i++)
            {
                WordParts.SetCellText(cells[i], i < values.Count ? values[i] : "");
            }
            anchor.AddAfterSelf(row);
            anchor = row;
        }
        ctx.Pkg.Touch(WordParts.Document);
        return $"表格 {op.Required("table").Trim().ToUpperInvariant()} 加了 {data.Count} 行";
    }

    private static string TableSetCell(Ctx ctx, JsonElement op)
    {
        var (_, blocks) = Word(ctx);
        var id = op.Required("table").Trim().ToUpperInvariant();
        var rows = WordParts.Rows(Block(blocks, id, "T").Element);
        var r = op.Int("row", 0);
        var c = op.Int("col", 0);
        if (r < 1 || r > rows.Count)
        {
            throw new OfficeEditException($"{id} 有 {rows.Count} 行，row 要在 1~{rows.Count} 之间");
        }
        var cells = WordParts.Cells(rows[r - 1]);
        if (c < 1 || c > cells.Count)
        {
            throw new OfficeEditException($"{id} 第 {r} 行有 {cells.Count} 格，col 要在 1~{cells.Count} 之间");
        }
        if (cells[c - 1].Descendants(W + "drawing").Any())
        {
            throw new OfficeEditException("这个格子里有图片，整格重写会把它删掉。改其中的字请用 replace");
        }
        WordParts.SetCellText(cells[c - 1], op.Str("text"));
        ctx.Pkg.Touch(WordParts.Document);
        return $"改了 {id} 第 {r} 行第 {c} 格";
    }

    /// <summary>rows：二维数组，格子转成文字。</summary>
    private static List<List<string>> Rows(JsonElement op, string key)
    {
        if (!op.TryGetProperty(key, out var rows) || rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() == 0)
        {
            throw new OfficeEditException($"要给 {key}（二维数组，每个元素是一行）");
        }
        if (rows.GetArrayLength() > MaxNewRows)
        {
            throw new OfficeEditException($"一次最多加 {MaxNewRows} 行");
        }
        return rows.EnumerateArray()
            .Select(r => r.ValueKind == JsonValueKind.Array ? r.EnumerateArray().Select(CellString).ToList() : new List<string> { CellString(r) })
            .ToList();
    }

    private static string CellString(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => v.GetString() ?? "",
        JsonValueKind.Null or JsonValueKind.Undefined => "",
        _ => v.ToString(),
    };

    // ---------- Excel ----------

    private sealed class SheetEdit
    {
        public required XlsxParts.Sheet Sheet { get; init; }
        public required XElement Root { get; init; }
        public required XElement Data { get; init; }
        public required XlsxPreview.NumberFormats Formats { get; init; }
        public List<((int Col, int Row) From, (int Col, int Row) To)> Merges { get; } = new();
    }

    private static SheetEdit Sheet(Ctx ctx, JsonElement op)
    {
        var sheets = XlsxParts.Sheets(ctx.Pkg.Package);
        var sheet = XlsxParts.Find(sheets, op.Str("sheet"))
            ?? throw new OfficeEditException($"没有叫「{op.Str("sheet")}」的表，有：{string.Join("、", sheets.Select(s => s.Name))}");
        var root = ctx.Pkg.Xml(sheet.Part)?.Root ?? throw new OfficeEditException($"表「{sheet.Name}」读不出来（可能太大或已损坏）");
        var data = root.Element(S + "sheetData") ?? throw new OfficeEditException($"表「{sheet.Name}」没有数据区");
        XlsxParts.Normalize(data);
        var workbook = ctx.Pkg.Xml(XlsxParts.Workbook)?.Root;
        var edit = new SheetEdit
        {
            Sheet = sheet,
            Root = root,
            Data = data,
            Formats = XlsxPreview.NumberFormats.Load(ctx.Pkg.Package, XlsxParts.Workbook, workbook),
        };
        foreach (var m in root.Element(S + "mergeCells")?.Elements(S + "mergeCell") ?? Enumerable.Empty<XElement>())
        {
            if (XlsxParts.ParseRange((string?)m.Attribute("ref") ?? "") is { } range)
            {
                edit.Merges.Add(range);
            }
        }
        return edit;
    }

    private static XElement Row(SheetEdit s, int r, bool create)
    {
        XElement? before = null;
        foreach (var row in s.Data.Elements(S + "row"))
        {
            var n = XlsxParts.RowNumber(row);
            if (n == r)
            {
                return row;
            }
            if (n > r)
            {
                before = row;
                break;
            }
        }
        if (!create)
        {
            return null!;
        }
        var created = new XElement(S + "row", new XAttribute("r", r));
        if (before is null)
        {
            s.Data.Add(created);
        }
        else
        {
            before.AddBeforeSelf(created);
        }
        return created;
    }

    private static XElement Cell(SheetEdit s, int col, int r)
    {
        var row = Row(s, r, create: true);
        XElement? before = null;
        foreach (var c in row.Elements(S + "c"))
        {
            var n = XlsxParts.CellColumn(c);
            if (n == col)
            {
                return c;
            }
            if (n > col)
            {
                before = c;
                break;
            }
        }
        var cell = new XElement(S + "c", new XAttribute("r", XlsxParts.Ref(col, r)));
        // 新格子沿用同一列上面最近一个格子的样式（字体、边框、数字格式），没有就用这一行的样式
        if ((StyleAbove(s, col, r) ?? (string?)row.Attribute("s")) is { } style)
        {
            cell.SetAttributeValue("s", style);
        }
        if (before is null)
        {
            row.Add(cell);
        }
        else
        {
            before.AddBeforeSelf(cell);
        }
        return cell;
    }

    private static string? StyleAbove(SheetEdit s, int col, int r)
    {
        string? style = null;
        foreach (var row in s.Data.Elements(S + "row"))
        {
            if (XlsxParts.RowNumber(row) >= r)
            {
                break;
            }
            if (row.Elements(S + "c").FirstOrDefault(c => XlsxParts.CellColumn(c) == col) is { } c && (string?)c.Attribute("s") is { } st)
            {
                style = st;
            }
        }
        return style;
    }

    private static void SetValue(SheetEdit s, XElement cell, JsonElement value)
    {
        var address = (string?)cell.Attribute("r") ?? "";
        if (cell.Element(S + "f") is { } f && (string?)f.Attribute("t") == "shared" && f.Attribute("ref") is not null)
        {
            throw new OfficeEditException($"{address} 是一组共享公式的起点（{(string?)f.Attribute("ref")} 都跟着它算），改它会连带改坏这些格子。请改用别的格子，或者让员工在 Excel 里改");
        }
        if (cell.Element(S + "f") is { } array && (string?)array.Attribute("t") == "array")
        {
            throw new OfficeEditException($"{address} 是数组公式，不能单独改");
        }
        var hadNumber = (string?)cell.Attribute("t") is null or "n" && cell.Element(S + "v") is { Value.Length: > 0 };
        var style = int.TryParse((string?)cell.Attribute("s"), out var st) ? st : 0;
        cell.RemoveNodes();
        cell.Attribute("t")?.Remove();
        switch (value.ValueKind)
        {
            case JsonValueKind.Null or JsonValueKind.Undefined:
                return; // 清空，样式留着
            case JsonValueKind.Number:
                cell.Add(new XElement(S + "v", value.GetRawText()));
                return;
            case JsonValueKind.True or JsonValueKind.False:
                cell.SetAttributeValue("t", "b");
                cell.Add(new XElement(S + "v", value.ValueKind == JsonValueKind.True ? "1" : "0"));
                return;
        }
        var text = value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.GetRawText();
        if (text.Length > 1 && text[0] == '=')
        {
            cell.Add(new XElement(S + "f", text[1..]));
            return;
        }
        if (text.Length > 32767)
        {
            throw new OfficeEditException($"{address} 的文字超过 Excel 单个格子的上限（32767 字）");
        }
        // 日期格子里写「2026-12-01」：存成日期序号，显示照原来的日期格式
        if (s.Formats.IsDate(style) && DateTime.TryParseExact(text.Trim(),
                new[] { "yyyy-MM-dd", "yyyy/M/d", "yyyy-M-d", "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss", "yyyy/M/d H:mm" },
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            cell.Add(new XElement(S + "v", s.Formats.ToSerial(date).ToString("R", CultureInfo.InvariantCulture)));
            return;
        }
        // 原来是数字的格子写进「1200」「-3.5」：还按数字存，公式、求和才算得上
        if (hadNumber && double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number))
        {
            cell.Add(new XElement(S + "v", number.ToString("R", CultureInfo.InvariantCulture)));
            return;
        }
        if (text.Length == 0)
        {
            return;
        }
        cell.SetAttributeValue("t", "inlineStr");
        var t = new XElement(S + "t", text);
        if (char.IsWhiteSpace(text[0]) || char.IsWhiteSpace(text[^1]))
        {
            t.SetAttributeValue(XNamespace.Xml + "space", "preserve");
        }
        cell.Add(new XElement(S + "is", t));
    }

    private static void CheckMerge(SheetEdit s, int col, int r)
    {
        foreach (var (from, to) in s.Merges)
        {
            if (col >= from.Col && col <= to.Col && r >= from.Row && r <= to.Row && (col, r) != from)
            {
                throw new OfficeEditException($"{XlsxParts.Ref(col, r)} 在合并单元格 {XlsxParts.Ref(from.Col, from.Row)}:{XlsxParts.Ref(to.Col, to.Row)} 里，要写在左上角的 {XlsxParts.Ref(from.Col, from.Row)}");
            }
        }
    }

    private static void Count(Ctx ctx, int n)
    {
        ctx.Cells += n;
        if (ctx.Cells > MaxCells)
        {
            throw new OfficeEditException($"一次最多改 {MaxCells} 个格子，大量数据请分几次，或者另存新表");
        }
    }

    private static string SetCells(Ctx ctx, JsonElement op)
    {
        if (!op.TryGetProperty("cells", out var cells) || cells.ValueKind != JsonValueKind.Object)
        {
            throw new OfficeEditException("set_cells 要给 cells：{\"B3\": 120, \"C3\": \"已完成\", \"D3\": \"=B3*2\"}");
        }
        var s = Sheet(ctx, op);
        var n = 0;
        int maxCol = 0, maxRow = 0;
        foreach (var prop in cells.EnumerateObject())
        {
            var at = XlsxParts.Parse(prop.Name) ?? throw new OfficeEditException($"「{prop.Name}」不是格子地址（要写成 B3 这样）");
            CheckMerge(s, at.Col, at.Row);
            SetValue(s, Cell(s, at.Col, at.Row), prop.Value);
            maxCol = Math.Max(maxCol, at.Col);
            maxRow = Math.Max(maxRow, at.Row);
            n++;
        }
        if (n == 0)
        {
            throw new OfficeEditException("cells 是空的");
        }
        Count(ctx, n);
        Extend(s, maxCol, maxRow);
        ctx.Pkg.Touch(s.Sheet.Part);
        ctx.WorkbookChanged = true;
        return $"表「{s.Sheet.Name}」写了 {n} 个格子";
    }

    private static string AppendRows(Ctx ctx, JsonElement op)
    {
        if (!op.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() == 0)
        {
            throw new OfficeEditException("append_rows 要给 rows（二维数组，每个元素是一行）");
        }
        if (rows.GetArrayLength() > MaxNewRows)
        {
            throw new OfficeEditException($"一次最多加 {MaxNewRows} 行");
        }
        var s = Sheet(ctx, op);
        var startCol = op.Str("start_col", "A").Trim();
        var col0 = XlsxParts.Parse(startCol + "1")?.Col ?? throw new OfficeEditException($"start_col「{startCol}」不是列名（A、B、AA…）");

        // 最后一行有内容的行：新行接在它下面，样式照它
        XElement? last = null;
        foreach (var row in s.Data.Elements(S + "row"))
        {
            if (row.Elements(S + "c").Any(XlsxParts.HasValue))
            {
                last = row;
            }
        }
        var lastRow = last is null ? 0 : XlsxParts.RowNumber(last);
        var styles = last?.Elements(S + "c").Where(c => c.Attribute("s") is not null)
            .GroupBy(XlsxParts.CellColumn).ToDictionary(g => g.Key, g => (string)g.First().Attribute("s")!) ?? new Dictionary<int, string>();

        var r = lastRow;
        var n = 0;
        var maxCol = 0;
        foreach (var values in rows.EnumerateArray())
        {
            r++;
            var row = Row(s, r, create: true);
            // 行高、行样式照最后一行
            foreach (var attr in new[] { "ht", "customHeight", "s", "customFormat" })
            {
                if (last?.Attribute(attr) is { } a && row.Attribute(attr) is null)
                {
                    row.SetAttributeValue(attr, a.Value);
                }
            }
            var items = values.ValueKind == JsonValueKind.Array ? values.EnumerateArray().ToList() : new List<JsonElement> { values };
            for (var i = 0; i < items.Count; i++)
            {
                var col = col0 + i;
                CheckMerge(s, col, r);
                var cell = Cell(s, col, r);
                if (styles.TryGetValue(col, out var st))
                {
                    cell.SetAttributeValue("s", st);
                }
                SetValue(s, cell, items[i]);
                maxCol = Math.Max(maxCol, col);
                n++;
            }
        }
        Count(ctx, n);
        Extend(s, maxCol, r);
        ExtendTables(ctx, s, lastRow, r);
        ctx.Pkg.Touch(s.Sheet.Part);
        ctx.WorkbookChanged = true;
        return $"表「{s.Sheet.Name}」第 {lastRow + 1}~{r} 行加了 {r - lastRow} 行";
    }

    /// <summary>工作表的已用范围（dimension）跟着扩大，有的程序只读这个范围里的数据。</summary>
    private static void Extend(SheetEdit s, int maxCol, int maxRow)
    {
        if (s.Root.Element(S + "dimension") is not { } dim || XlsxParts.ParseRange((string?)dim.Attribute("ref") ?? "") is not { } range)
        {
            return;
        }
        var to = (Math.Max(range.To.Col, maxCol), Math.Max(range.To.Row, maxRow));
        dim.SetAttributeValue("ref", $"{XlsxParts.Ref(range.From.Col, range.From.Row)}:{XlsxParts.Ref(to.Item1, to.Item2)}");
    }

    /// <summary>
    /// 数据接在「表格」（插入 → 表格，带筛选按钮和样式的那种）或筛选区域正下方时，范围跟着往下扩，
    /// 新加的行才在表里（筛选、汇总行、引用这个表的公式都认得到）。
    /// </summary>
    private static void ExtendTables(Ctx ctx, SheetEdit s, int oldLast, int newLast)
    {
        if (oldLast <= 0 || newLast <= oldLast)
        {
            return;
        }
        void Grow(XElement? element)
        {
            if (element is null || XlsxParts.ParseRange((string?)element.Attribute("ref") ?? "") is not { } range || range.To.Row != oldLast)
            {
                return;
            }
            element.SetAttributeValue("ref", $"{XlsxParts.Ref(range.From.Col, range.From.Row)}:{XlsxParts.Ref(range.To.Col, newLast)}");
        }
        Grow(s.Root.Element(S + "autoFilter"));
        foreach (var rel in ctx.Pkg.Package.Rels(s.Sheet.Part).Values.Where(r => !r.External && r.Is("table")))
        {
            if (ctx.Pkg.Xml(rel.Target)?.Root is { } table)
            {
                var before = (string?)table.Attribute("ref");
                Grow(table);
                Grow(table.Element(S + "autoFilter"));
                if ((string?)table.Attribute("ref") != before)
                {
                    ctx.Pkg.Touch(rel.Target);
                    ctx.Notes.Add($"表格「{(string?)table.Attribute("displayName")}」的范围扩到了第 {newLast} 行");
                }
            }
        }
    }

    /// <summary>
    /// 改过数字或公式后，文件里存的旧计算结果就不准了：去掉计算顺序缓存（calcChain，留着会让 Excel 报「修复」），
    /// 并让 Excel / WPS 打开时全部重算。
    /// </summary>
    private static void RecalculateOnOpen(OfficeEditPackage pkg, List<string> notes)
    {
        var workbook = pkg.Xml(XlsxParts.Workbook);
        if (workbook?.Root is not { } root)
        {
            return;
        }
        var calcChain = pkg.Package.TargetOfType(XlsxParts.Workbook, "calcChain");
        if (calcChain is not null)
        {
            pkg.Delete(calcChain);
            const string rels = "xl/_rels/workbook.xml.rels";
            if (pkg.Xml(rels)?.Root is { } relsRoot)
            {
                relsRoot.Elements().Where(e => ((string?)e.Attribute("Type") ?? "").EndsWith("/calcChain", StringComparison.Ordinal)).Remove();
                pkg.Touch(rels);
            }
            if (pkg.Xml("[Content_Types].xml")?.Root is { } types)
            {
                types.Elements().Where(e => string.Equals(((string?)e.Attribute("PartName") ?? "").TrimStart('/'), calcChain, StringComparison.OrdinalIgnoreCase)).Remove();
                pkg.Touch("[Content_Types].xml");
            }
        }
        var calcPr = root.Element(S + "calcPr");
        if (calcPr is null)
        {
            calcPr = new XElement(S + "calcPr");
            // calcPr 在 workbook 里有固定位置：definedNames 之后、oleSize 之前
            var after = root.Elements().LastOrDefault(e => e.Name.LocalName is "sheets" or "functionGroups" or "externalReferences" or "definedNames");
            if (after is null)
            {
                root.Add(calcPr);
            }
            else
            {
                after.AddAfterSelf(calcPr);
            }
        }
        calcPr.SetAttributeValue("fullCalcOnLoad", "1");
        pkg.Touch(XlsxParts.Workbook);
        notes.Add("公式会在 Excel / WPS 打开时重新计算（文件里暂存的旧结果已作废）");
    }

    private static string Short(string s) => s.Length <= 30 ? s.Replace("\n", "⏎") : s[..30].Replace("\n", "⏎") + "…";
}
