using System.Text.Json;
using System.Text.Json.Nodes;
using Flyknit.Core.Documents;
using Flyknit.Core.Security;

namespace Flyknit.Core.Tools;

/// <summary>
/// 读 Word / Excel / PPT 的内容（带编号和格子地址），给 edit_document 定位用，也能单纯用来看表格里的数。
/// 只读：和 read_file 一样不用确认。不需要 Office / Python。
/// </summary>
public sealed class ReadDocumentTool : ITool
{
    private readonly IWorkConverter? _iwork;

    /// <param name="iwork">Mac 上装了 Keynote / Pages / Numbers 时给：.key / .pages / .numbers 先交给 App 导出成 Office 再读。</param>
    public ReadDocumentTool(IWorkConverter? iwork = null)
    {
        _iwork = iwork;
    }

    public string Name => "read_document";

    private const string BaseDescription =
        "读取 Word（.docx）、Excel（.xlsx）、PPT（.pptx）的内容，电脑上不需要装 Office 或 Python。" +
        "Word 按段落（P1、P2…）和表格（T1…）编号列出；Excel 列出有哪些表，并按行列出格子（B3=值，公式写成 [=公式] 结果），用 sheet 选表、range（如 A1:H50）或 start_row 翻页；" +
        "PPT 按页列出每个文本框和表格。要改已有文件时先用它看清楚编号和原文，再用 edit_document。";

    // Mac 上能读 iWork 文件时，描述里也写上，AI 才知道可以读
    public string Description => _iwork is null ? BaseDescription : BaseDescription + "Mac 上也能读 Keynote（.key）、Pages（.pages）、Numbers（.numbers）文件（只读，要改请先 convert_document 转成 Office）。";

    public JsonObject Parameters => ToolArgs.Schema(
        ("path", "string", "文件路径（.docx / .xlsx / .pptx，也认 .docm / .xlsm / .pptm；Mac 上还认 .key / .pages / .numbers）", true),
        ("sheet", "string", "Excel：表名，不填读第一张", false),
        ("range", "string", "Excel：只读这个范围，如 A1:H50", false),
        ("start_row", "integer", $"Excel：从第几行开始，默认 1", false),
        ("max_rows", "integer", $"Excel：最多读几行，默认 {OfficeReader.DefaultRows}，最多 {OfficeReader.MaxRows}", false),
        ("start", "integer", "Word：从第几个块开始；PPT：从第几页开始。默认 1", false));

    public PolicyDecision Assess(JsonElement args, ToolContext ctx) => PolicyDecision.Auto();

    public string Describe(JsonElement args) => $"读取 {args.Str("path")}";

    public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext ctx, CancellationToken ct)
    {
        var path = ctx.ResolvePath(args.Required("path"));
        if (IWorkFormats.NativeApp(path) is { } app)
        {
            return await ReadIWorkAsync(app, path, args, ctx, ct);
        }
        var (bytes, error) = await OfficeFiles.LoadAsync(path, ct);
        if (bytes is null)
        {
            return ToolResult.Fail(error!);
        }
        string text;
        try
        {
            text = OfficeReader.Read(bytes, Path.GetExtension(path), new OfficeReader.Options(
                Sheet: args.Str("sheet"), Range: args.Str("range"), StartRow: args.Int("start_row", 1),
                MaxRows: args.Int("max_rows", OfficeReader.DefaultRows), Start: args.Int("start", 1)));
        }
        catch (InvalidDataException)
        {
            return ToolResult.Fail("文件打不开：不是有效的 Office 文件（可能已损坏）");
        }
        return ToolResult.Success($"文件：{path}\n{text}");
    }

    /// <summary>
    /// iWork 文件：交给 App 导出成 Office 放到临时目录，按 Office 读，读完删掉临时文件。原文件不动。
    /// </summary>
    private async Task<ToolResult> ReadIWorkAsync(IWorkApp app, string path, JsonElement args, ToolContext ctx, CancellationToken ct)
    {
        var name = IWorkFormats.AppName(app);
        if (_iwork is null || !_iwork.IsInstalled(app))
        {
            return ToolResult.Fail($"这台电脑读不了 {name} 文件（要在装了 {name} 的 Mac 上才行）。请员工在 {name} 里「导出为」{IWorkFormats.OfficeExtension(app)} 后再给你");
        }
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            return ToolResult.Fail($"文件不存在：{path}");
        }
        var dir = Path.Combine(Path.GetTempPath(), "flyknit-iwork", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var temp = Path.Combine(dir, Path.GetFileNameWithoutExtension(path) + IWorkFormats.OfficeExtension(app));
        try
        {
            await _iwork.ConvertAsync(app, path, temp, IWorkFormats.OfficeExtension(app).TrimStart('.'), ct);
            var (bytes, error) = await OfficeFiles.LoadAsync(temp, ct);
            if (bytes is null)
            {
                return ToolResult.Fail(error!);
            }
            var text = OfficeReader.Read(bytes, Path.GetExtension(temp), new OfficeReader.Options(
                Sheet: args.Str("sheet"), Range: args.Str("range"), StartRow: args.Int("start_row", 1),
                MaxRows: args.Int("max_rows", OfficeReader.DefaultRows), Start: args.Int("start", 1)));
            return ToolResult.Success($"文件：{path}\n（{name} 文件，交给 {name} 导出成 {IWorkFormats.OfficeExtension(app)} 后读取；版式、动画以原文件为准）\n{text}");
        }
        catch (IWorkException e)
        {
            return ToolResult.Fail(e.Message);
        }
        catch (InvalidDataException)
        {
            return ToolResult.Fail($"{name} 导出的文件打不开");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}

/// <summary>
/// 改已有的 Word / Excel / PPT，原来的版式、样式、页眉页脚、图片、公式都保留（只改 XML 里对应的那一点）。
/// 权限、备份、改动记录和 write_file / create_document 一样（同一个 AssessWrite），改坏了能在「改动了 N 个文件」里还原。
/// 一次调用的几步全部成功才写文件，哪一步对不上就整份不写。
/// </summary>
public sealed class EditDocumentTool : ITool
{
    public string Name => "edit_document";

    public string Description =>
        "修改已有的 Word / Excel / PPT 文件，保留原来的格式（模板、版式、样式、公式都不变），不需要装 Office 或 Python。先用 read_document 看清原文和编号。" +
        "operations 里一步一个对象，按顺序执行，全部成功才保存：" +
        "通用：{op:\"replace\",find,replace,all?}（换文字，跨格式块也能找到）、{op:\"fill\",values:{名字:值}}（填模板里的 {{名字}}）；" +
        "Word：{op:\"set_paragraph\",paragraph:\"P3\",text}、{op:\"insert_paragraphs\",after:\"P3\"|\"end\",text（每行一段，沿用参照段落格式）}、" +
        "{op:\"delete_paragraphs\",paragraphs:[\"P5\"]}、{op:\"table_add_rows\",table:\"T1\",rows:[[…]]}（照最后一行的格式加行）、{op:\"table_set_cell\",table,row,col,text}；" +
        "Excel：{op:\"set_cells\",sheet?,cells:{\"B3\":120,\"C3\":\"文字\",\"D3\":\"=B3*2\",\"E3\":null}}、{op:\"append_rows\",sheet?,rows:[[…]],start_col?}（接在最后一行下面，沿用上一行样式）；" +
        "PPT：replace / fill。想保留原件就给 save_as 另存一份。";

    public JsonObject Parameters => new()
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["path"] = Prop("string", "要改的文件（.docx / .xlsx / .pptx，也认 .docm / .xlsm / .pptm）"),
            ["save_as"] = Prop("string", "另存为（扩展名和原文件一样）。给了就不动原文件；模板文件建议另存"),
            ["operations"] = new JsonObject
            {
                ["type"] = "array",
                ["description"] = $"要做的修改，按顺序执行，最多 {OfficeEditor.MaxOperations} 步",
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["op"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["enum"] = new JsonArray("replace", "fill", "set_paragraph", "insert_paragraphs", "delete_paragraphs",
                                "table_add_rows", "table_set_cell", "set_cells", "append_rows"),
                        },
                    },
                    ["required"] = new JsonArray("op"),
                },
            },
        },
        ["required"] = new JsonArray("path", "operations"),
    };

    private static JsonObject Prop(string type, string description) => new() { ["type"] = type, ["description"] = description };

    private static string Target(JsonElement args) => args.Str("save_as").Trim() is { Length: > 0 } saveAs ? saveAs : args.Str("path");

    public PolicyDecision Assess(JsonElement args, ToolContext ctx) => ctx.AssessWrite(Target(args));

    public string Describe(JsonElement args)
    {
        var path = args.Str("path");
        var steps = args.TryGetProperty("operations", out var ops) && ops.ValueKind == JsonValueKind.Array ? ops.GetArrayLength() : 0;
        var kind = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".docx" or ".docm" => "Word 文档",
            ".xlsx" or ".xlsm" => "Excel 表格",
            ".pptx" or ".pptm" => "PPT",
            _ => "文件",
        };
        var saveAs = args.Str("save_as").Trim();
        return saveAs.Length > 0
            ? $"修改{kind} {path}（{steps} 处改动），另存为 {saveAs}"
            : $"修改{kind} {path}（{steps} 处改动）";
    }

    public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext ctx, CancellationToken ct)
    {
        var path = ctx.ResolvePath(args.Required("path"));
        var saveAsRaw = args.Str("save_as").Trim();
        var target = saveAsRaw.Length > 0 ? ctx.ResolvePath(saveAsRaw) : path;
        var ext = Path.GetExtension(path);
        if (!OfficeEditor.Extensions.Contains(ext))
        {
            return ToolResult.Fail("只能改 .docx / .xlsx / .pptx（及带宏的 .docm / .xlsm / .pptm）。旧格式 .doc / .xls / .ppt 请员工先另存为新格式；新建文件请用 create_document");
        }
        if (!string.Equals(Path.GetExtension(target), ext, StringComparison.OrdinalIgnoreCase))
        {
            return ToolResult.Fail($"save_as 的扩展名要和原文件一样（{ext}）");
        }
        var (bytes, error) = await OfficeFiles.LoadAsync(path, ct);
        if (bytes is null)
        {
            return ToolResult.Fail(error!);
        }
        if (!args.TryGetProperty("operations", out var ops))
        {
            return ToolResult.Fail("要给 operations");
        }

        OfficeEditor.Result result;
        try
        {
            result = OfficeEditor.Apply(bytes, ext, ops);
        }
        catch (OfficeEditException e)
        {
            return ToolResult.Fail(e.Message);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var existed = File.Exists(target);
        var saved = existed ? ctx.Backup?.Capture(target) : null;
        ctx.NoteChange(existed
            ? new FileChange(target, FileChange.Modified, saved, Name)
            : new FileChange(target, FileChange.Created, null, Name));
        try
        {
            await File.WriteAllBytesAsync(target, result.Bytes, ct);
        }
        catch (IOException e)
        {
            return ToolResult.Fail($"写不进 {target}：{e.Message}。文件可能正在 Office / WPS 里打开，请员工关掉后再试，或者用 save_as 另存");
        }

        var head = target == path ? $"已修改 {target}" : $"已另存为 {target}（原文件没动）";
        var note = saved is null ? "" : "（原文件已备份，可还原）";
        var lines = string.Join("\n", result.Done.Select(d => "- " + d));
        var extra = result.Notes.Count == 0 ? "" : "\n" + string.Join("\n", result.Notes.Select(n => "注意：" + n));
        return ToolResult.Success($"{head}{note}\n{lines}{extra}").WithOutputs(target);
    }
}

/// <summary>两个工具共用：读文件、查大小和格式。</summary>
internal static class OfficeFiles
{
    public static async Task<(byte[]? Bytes, string? Error)> LoadAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            return (null, $"文件不存在：{path}");
        }
        if (!OfficeEditor.Extensions.Contains(Path.GetExtension(path)))
        {
            return (null, "只认 .docx / .xlsx / .pptx（及 .docm / .xlsm / .pptm）。旧格式 .doc / .xls / .ppt 读不了，请员工另存为新格式；文本文件用 read_file");
        }
        var info = new FileInfo(path);
        if (info.Length > OfficeEditPackage.MaxFileBytes)
        {
            return (null, $"文件太大（{Chat.OpenAiSerializer.FormatSize(info.Length)}），超过 {OfficeEditPackage.MaxFileBytes / 1024 / 1024} MB 不处理");
        }
        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(path, ct);
        }
        catch (IOException e)
        {
            return (null, $"读不了 {path}：{e.Message}（文件可能正被别的程序独占打开）");
        }
        return OfficeReader.FormatProblem(bytes) is { } problem ? (null, problem) : (bytes, null);
    }
}
