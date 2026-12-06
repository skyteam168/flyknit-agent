using System.Text.Json;
using System.Text.Json.Nodes;
using Flyknit.Core.Documents;
using Flyknit.Core.Security;

namespace Flyknit.Core.Tools;

/// <summary>
/// 生成 Word / Excel / PPT 文件。员工要的多半是「给我一份能直接发出去的文件」，
/// 以前只能写 Markdown / CSV，或者靠员工电脑上装 Python 再装库——工厂办公电脑上基本没有。
/// 这里用 Core 自带的写入器（只用 System.IO.Compression），不需要任何额外软件。
/// 权限、备份、改动记录和 write_file 完全一样（同一个 AssessWrite）；图片只读本机文件，不联网。
/// </summary>
public sealed class CreateDocumentTool : ITool
{
    public const int MaxMarkdownChars = 200_000;

    public string Name => "create_document";

    public string Description =>
        "生成 Word（.docx）、Excel（.xlsx）或 PPT（.pptx）文件，格式由 path 的扩展名决定，电脑上不需要装 Office 或 Python。" +
        "Word：把正文写成 Markdown 放进 markdown（标题、列表、表格、引用、代码、**粗体**、单独一行的 ![说明](本机图片路径) 都会排好版）。" +
        "Excel：sheets 里每张表给 name 和 rows（二维数组，第一行是表头），数字直接写数字，以 = 开头的写成公式；formats 按列指定 text/int/number/money/percent/date。" +
        "PPT：slides 里每页给 kind（title 封面 / section 章节 / content 要点 / table 表格 / image 图片）、title，" +
        "content 页写 bullets（每条一句，最多 " + PptxWriter.MaxBullets + " 条，可用 {\"text\":…,\"level\":1} 缩进），可加 image 放右边；table 页写 rows。" +
        "图片只支持本机的 PNG / JPG / GIF。要改已有 Office 文件里的个别内容不要用它（会整份重写）。";

    public JsonObject Parameters => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["path"] = Prop("string", "保存路径，扩展名 .docx / .xlsx / .pptx，产出优先放在工作区内"),
            ["title"] = Prop("string", "文档标题（写进文件属性；Word 不会自动加到正文，正文要标题请在 markdown 里写 # 标题）"),
            ["markdown"] = Prop("string", "Word 用：正文 Markdown"),
            ["sheets"] = new JsonObject
            {
                ["type"] = "array",
                ["description"] = "Excel 用：一张或几张表",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["name"] = Prop("string", "表名，最多 31 个字"),
                        ["rows"] = new JsonObject
                        {
                            ["type"] = "array",
                            ["description"] = "二维数组，每个元素是一行；单元格可以是文字、数字、true/false 或 null",
                            ["items"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject() },
                        },
                        ["header"] = Prop("boolean", "第一行是否表头（加粗、底色、冻结、筛选），默认 true"),
                        ["formats"] = new JsonObject
                        {
                            ["type"] = "array",
                            ["description"] = "每列格式：text / int / number / money / percent / date，可省略",
                            ["items"] = new JsonObject { ["type"] = "string" },
                        },
                    },
                    ["required"] = new JsonArray("rows"),
                },
            },
            ["slides"] = new JsonObject
            {
                ["type"] = "array",
                ["description"] = "PPT 用：每个元素是一页",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["kind"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["enum"] = new JsonArray("title", "section", "content", "table", "image"),
                        },
                        ["title"] = Prop("string", "这一页的标题"),
                        ["subtitle"] = Prop("string", "封面 / 章节页的副标题，图片页的图片说明"),
                        ["bullets"] = new JsonObject
                        {
                            ["type"] = "array",
                            ["description"] = "content 页的要点：字符串，或 {\"text\":\"…\",\"level\":0-3}",
                            ["items"] = new JsonObject(),
                        },
                        ["image"] = Prop("string", "本机图片路径（content 页放右边，image 页占整页）"),
                        ["rows"] = new JsonObject
                        {
                            ["type"] = "array",
                            ["description"] = $"table 页：二维数组，第一行是表头，最多 {PptxWriter.MaxTableRows} 行 {PptxWriter.MaxTableCols} 列",
                            ["items"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject() },
                        },
                    },
                    ["required"] = new JsonArray("kind"),
                },
            },
            ["accent"] = Prop("string", "主题色，如 #1F4E79（Excel 表头、PPT 色块用），默认深蓝"),
        },
        ["required"] = new JsonArray("path"),
    };

    private static JsonObject Prop(string type, string description) => new() { ["type"] = type, ["description"] = description };

    public PolicyDecision Assess(JsonElement args, ToolContext ctx) => ctx.AssessWrite(args.Str("path"));

    public string Describe(JsonElement args)
    {
        var path = args.Str("path");
        var action = File.Exists(path) ? "覆盖" : "生成";
        return $"{action}{Kind(path) switch { ".docx" => " Word 文档", ".xlsx" => " Excel 表格", ".pptx" => " PPT", _ => "文件" }} {path}";
    }

    private static string Kind(string path) => Path.GetExtension(path.Trim().Trim('"')).ToLowerInvariant();

    public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext ctx, CancellationToken ct)
    {
        var path = ctx.ResolvePath(args.Required("path"));
        var kind = Kind(path);
        var title = args.Str("title").Trim();
        var accent = args.Str("accent");
        var missing = new List<string>();
        OfficeImage? Image(string src) => LoadImage(src, ctx, missing);

        byte[] bytes;
        string summary;
        try
        {
            switch (kind)
            {
                case ".docx":
                {
                    var markdown = args.Str("markdown");
                    if (string.IsNullOrWhiteSpace(markdown))
                    {
                        return ToolResult.Fail("生成 Word 要给 markdown（正文）");
                    }
                    if (markdown.Length > MaxMarkdownChars)
                    {
                        return ToolResult.Fail($"正文太长（{markdown.Length} 字，上限 {MaxMarkdownChars}），请拆成几份文件");
                    }
                    var doc = MarkdownBlocks.Parse(markdown, title);
                    bytes = DocxWriter.ToBytes(doc, Image);
                    summary = $"Word，{doc.Blocks.Count} 段";
                    break;
                }
                case ".xlsx":
                {
                    var (sheets, error) = ReadSheets(args);
                    if (error is not null)
                    {
                        return ToolResult.Fail(error);
                    }
                    bytes = XlsxWriter.ToBytes(sheets, title, accent);
                    summary = $"Excel，{sheets.Count} 张表、{sheets.Sum(s => Math.Max(0, s.Rows.Count - (s.Header ? 1 : 0)))} 行数据";
                    break;
                }
                case ".pptx":
                {
                    var (slides, error) = ReadSlides(args);
                    if (error is not null)
                    {
                        return ToolResult.Fail(error);
                    }
                    bytes = PptxWriter.ToBytes(slides, title, accent, Image);
                    summary = $"PPT，{slides.Count} 页";
                    break;
                }
                default:
                    return ToolResult.Fail("path 的扩展名要是 .docx、.xlsx 或 .pptx（旧格式 .doc / .xls / .ppt 不支持）。其他格式请用 write_file");
            }
        }
        catch (ArgumentException e)
        {
            return ToolResult.Fail(e.Message);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var existed = File.Exists(path);
        var saved = ctx.Backup?.Capture(path);
        ctx.NoteChange(existed
            ? new FileChange(path, FileChange.Modified, saved, Name)
            : new FileChange(path, FileChange.Created, null, Name));
        try
        {
            await File.WriteAllBytesAsync(path, bytes, ct);
        }
        catch (IOException e) when (existed)
        {
            return ToolResult.Fail($"写不进 {path}：{e.Message}。文件可能正在 Office / WPS 里打开，请员工关掉后再试，或者换个文件名");
        }

        var note = saved is null ? "" : "（原文件已备份）";
        var warn = missing.Count == 0 ? "" : $"\n这些图片没放进去（找不到，或者不是 PNG / JPG / GIF，或者超过 10 MB），文件里留了占位文字：{string.Join("、", missing.Distinct())}";
        return ToolResult.Success($"已生成 {path}（{summary}）{note}{warn}").WithOutputs(path);
    }

    /// <summary>图片只读本机文件：不下载网址，不认 SVG（Office 里不显示）。</summary>
    private static OfficeImage? LoadImage(string src, ToolContext ctx, List<string> missing)
    {
        src = src.Trim();
        OfficeImage? img = null;
        if (src.Length > 0 && !src.Contains("://", StringComparison.Ordinal) && !src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var path = ctx.ResolvePath(src.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ? new Uri(src).LocalPath : src);
                var info = new FileInfo(path);
                if (info.Exists && info.Length <= OfficeImage.MaxBytes)
                {
                    img = OfficeImage.From(File.ReadAllBytes(path));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or UriFormatException)
            {
                img = null;
            }
        }
        if (img is null)
        {
            missing.Add(src);
        }
        return img;
    }

    internal static (List<XlsxSheet> Sheets, string? Error) ReadSheets(JsonElement args)
    {
        if (!args.TryGetProperty("sheets", out var arr) || arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() == 0)
        {
            return (new(), "生成 Excel 要给 sheets：[{\"name\":\"表名\",\"rows\":[[\"表头1\",\"表头2\"],[1,2]]}]");
        }
        if (arr.GetArrayLength() > XlsxWriter.MaxSheets)
        {
            return (new(), $"表太多（{arr.GetArrayLength()} 张，上限 {XlsxWriter.MaxSheets}）");
        }
        var sheets = new List<XlsxSheet>();
        var cells = 0;
        foreach (var s in arr.EnumerateArray())
        {
            var sheet = new XlsxSheet { Name = s.Str("name", $"Sheet{sheets.Count + 1}"), Header = s.Bool("header", true) };
            if (s.TryGetProperty("formats", out var f) && f.ValueKind == JsonValueKind.Array)
            {
                sheet.Formats = f.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() ?? "" : "").ToList();
            }
            if (!s.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array)
            {
                return (new(), $"表「{sheet.Name}」缺少 rows（二维数组）");
            }
            foreach (var row in rows.EnumerateArray())
            {
                var line = new List<object?>();
                if (row.ValueKind == JsonValueKind.Array)
                {
                    foreach (var cell in row.EnumerateArray())
                    {
                        line.Add(Cell(cell));
                    }
                }
                else
                {
                    line.Add(Cell(row)); // 模型偶尔把一列数据写成一维数组
                }
                cells += line.Count;
                if (cells > XlsxWriter.MaxCells)
                {
                    return (new(), $"数据太多（超过 {XlsxWriter.MaxCells} 个单元格）。大量数据请先写 CSV，或者分成几个文件");
                }
                sheet.Rows.Add(line);
            }
            sheets.Add(sheet);
        }
        return (sheets, null);
    }

    private static object? Cell(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Number => v.TryGetInt64(out var l) ? l : v.GetDouble(),
        JsonValueKind.String => v.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        _ => v.ToString(),
    };

    internal static (List<PptSlide> Slides, string? Error) ReadSlides(JsonElement args)
    {
        if (!args.TryGetProperty("slides", out var arr) || arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() == 0)
        {
            return (new(), "生成 PPT 要给 slides：[{\"kind\":\"title\",\"title\":\"…\"},{\"kind\":\"content\",\"title\":\"…\",\"bullets\":[\"…\"]}]");
        }
        if (arr.GetArrayLength() > PptxWriter.MaxSlides)
        {
            return (new(), $"页数太多（{arr.GetArrayLength()} 页，上限 {PptxWriter.MaxSlides}），请精简或拆成几份");
        }
        var slides = new List<PptSlide>();
        foreach (var s in arr.EnumerateArray())
        {
            var n = slides.Count + 1;
            var kind = s.Str("kind", "content").Trim().ToLowerInvariant();
            if (kind is not ("title" or "section" or "content" or "table" or "image"))
            {
                return (new(), $"第 {n} 页的 kind「{kind}」不认识，只能是 title / section / content / table / image");
            }
            var slide = new PptSlide { Kind = kind, Title = s.Str("title"), Subtitle = s.Str("subtitle"), Image = s.Str("image") };
            if (s.TryGetProperty("bullets", out var bullets) && bullets.ValueKind == JsonValueKind.Array)
            {
                foreach (var b in bullets.EnumerateArray())
                {
                    slide.Bullets.Add(Bullet(b));
                }
            }
            if (slide.Bullets.Count > PptxWriter.MaxBullets)
            {
                return (new(), $"第 {n} 页要点太多（{slide.Bullets.Count} 条，上限 {PptxWriter.MaxBullets}），一页放不下，请拆成两页");
            }
            if (s.TryGetProperty("rows", out var rows) && rows.ValueKind == JsonValueKind.Array)
            {
                foreach (var row in rows.EnumerateArray())
                {
                    slide.Rows.Add(row.ValueKind == JsonValueKind.Array
                        ? row.EnumerateArray().Select(c => c.ValueKind == JsonValueKind.String ? c.GetString() ?? "" : c.ValueKind == JsonValueKind.Null ? "" : c.ToString()).ToList()
                        : new List<string> { row.ToString() });
                }
            }
            if (kind == "table")
            {
                if (slide.Rows.Count == 0)
                {
                    return (new(), $"第 {n} 页是表格页，要给 rows");
                }
                if (slide.Rows.Count > PptxWriter.MaxTableRows || slide.Rows.Max(r => r.Count) > PptxWriter.MaxTableCols)
                {
                    return (new(), $"第 {n} 页表格太大（最多 {PptxWriter.MaxTableRows} 行 {PptxWriter.MaxTableCols} 列），一页放不下：拆成几页，或者完整数据另存 Excel");
                }
            }
            if (kind == "image" && string.IsNullOrWhiteSpace(slide.Image))
            {
                return (new(), $"第 {n} 页是图片页，要给 image（本机图片路径）");
            }
            slides.Add(slide);
        }
        return (slides, null);
    }

    /// <summary>要点：字符串（前面的空格 / 「- 」算缩进）或 {text, level}。</summary>
    private static PptBullet Bullet(JsonElement b)
    {
        if (b.ValueKind == JsonValueKind.Object)
        {
            return new PptBullet(b.Str("text"), Math.Clamp(b.Int("level", 0), 0, 3));
        }
        var text = b.ValueKind == JsonValueKind.String ? b.GetString() ?? "" : b.ToString();
        var indent = text.Length - text.TrimStart(' ', '\t').Length;
        text = text.Trim();
        if (text.StartsWith("- ", StringComparison.Ordinal) || text.StartsWith("* ", StringComparison.Ordinal) || text.StartsWith("• ", StringComparison.Ordinal))
        {
            text = text[2..].TrimStart();
        }
        return new PptBullet(text, Math.Clamp(indent / 2, 0, 3));
    }
}
