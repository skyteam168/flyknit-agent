using System.Text.Json;
using System.Text.Json.Nodes;
using Flyknit.Core.Documents;
using Flyknit.Core.Security;

namespace Flyknit.Core.Tools;

/// <summary>
/// Office 和 Keynote / Pages / Numbers 互转、导出 PDF（只在装了 iWork 的 Mac 上注册）。
/// 交给 App 自己打开、另存（<see cref="IWorkConverter"/>），先存到临时目录，再按 write_file 那一套写到目标：
/// 同一个写权限判断（AssessWrite）、覆盖前备份、记进「改动了 N 个文件」，能还原。原文件不动。
/// </summary>
public sealed class ConvertDocumentTool : ITool
{
    private readonly IWorkConverter _iwork;

    public ConvertDocumentTool(IWorkConverter iwork)
    {
        _iwork = iwork;
    }

    public string Name => "convert_document";

    public string Description =>
        "用 Mac 上的 Keynote 讲演 / Pages 文稿 / Numbers 表格转换文件格式：" +
        ".key→pptx/pdf，.pages→docx/pdf，.numbers→xlsx/pdf；反过来 .pptx→keynote，.docx→pages，.xlsx→numbers，Office 文件也能导出 pdf。" +
        "员工要 Keynote / Pages / Numbers 格式时，先用 create_document 生成 Office 文件，再用它转；要发给用 Windows 的同事时把 iWork 文件转成 Office。原文件不动。";

    public JsonObject Parameters => ToolArgs.Schema(
        ("path", "string", "要转换的文件", true),
        ("to", "string", "转成什么：keynote / pages / numbers / pptx / docx / xlsx / pdf", true),
        ("save_as", "string", "可选：保存到哪里，不填就放在原文件旁边、同名换后缀", false));

    public PolicyDecision Assess(JsonElement args, ToolContext ctx)
    {
        var output = OutputPath(args, ctx);
        return output is null ? PolicyDecision.Auto() : ctx.AssessWrite(output);
    }

    public string Describe(JsonElement args) => $"把 {args.Str("path")} 转成 {args.Str("to")}";

    /// <summary>输出路径：save_as，或原文件旁边同名换后缀。转不了（后缀不对）返回 null，执行时再报原因。</summary>
    private static string? OutputPath(JsonElement args, ToolContext ctx)
    {
        var source = args.Str("path");
        if (string.IsNullOrWhiteSpace(source))
        {
            return null;
        }
        var (plan, _) = IWorkFormats.PlanFor(source, args.Str("to"));
        if (plan is null)
        {
            return null;
        }
        var saveAs = args.Str("save_as");
        if (!string.IsNullOrWhiteSpace(saveAs))
        {
            var target = ctx.ResolvePath(saveAs);
            return Path.HasExtension(target) ? target : target + plan.Extension;
        }
        var full = ctx.ResolvePath(source).TrimEnd('/');
        return Path.Combine(Path.GetDirectoryName(full) ?? "", Path.GetFileNameWithoutExtension(full) + plan.Extension);
    }

    public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext ctx, CancellationToken ct)
    {
        var source = ctx.ResolvePath(args.Required("path")).TrimEnd('/');
        var (plan, error) = IWorkFormats.PlanFor(source, args.Required("to"));
        if (plan is null)
        {
            return ToolResult.Fail(error!);
        }
        var appName = IWorkFormats.AppName(plan.App);
        if (!_iwork.IsInstalled(plan.App))
        {
            return ToolResult.Fail($"这台 Mac 上没装 {appName}（可以在 App Store 免费下载）");
        }
        if (!File.Exists(source) && !Directory.Exists(source))
        {
            return ToolResult.Fail($"文件不存在：{source}");
        }
        var output = OutputPath(args, ctx)!;
        if (!string.Equals(Path.GetExtension(output), plan.Extension, StringComparison.OrdinalIgnoreCase))
        {
            return ToolResult.Fail($"save_as 的后缀要是 {plan.Extension}");
        }
        if (string.Equals(Path.GetFullPath(output), Path.GetFullPath(source), StringComparison.Ordinal))
        {
            return ToolResult.Fail("输出和原文件是同一个，换个文件名");
        }

        var dir = Path.Combine(Path.GetTempPath(), "flyknit-iwork", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var temp = Path.Combine(dir, Path.GetFileName(output));
        try
        {
            try
            {
                await _iwork.ConvertAsync(plan.App, source, temp, plan.Target, ct);
            }
            catch (IWorkException e)
            {
                return ToolResult.Fail(e.Message);
            }
            // 老版本 App 可能存成文件夹形式的包：照样能用，只是不能备份覆盖，要求换个没有的文件名
            var isPackage = Directory.Exists(temp);
            if (!isPackage && !File.Exists(temp))
            {
                return ToolResult.Fail($"{appName} 没有存出文件");
            }
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            if (isPackage)
            {
                if (File.Exists(output) || Directory.Exists(output))
                {
                    return ToolResult.Fail($"{output} 已经存在，换个文件名再转（{appName} 存出的是文件夹形式的包，不能覆盖）");
                }
                ctx.NoteChange(new FileChange(output, FileChange.Created, null, Name));
                Directory.Move(temp, output);
                return ToolResult.Success($"已用 {appName} 转换，保存到 {output}").WithOutputs(output);
            }
            var existed = File.Exists(output);
            var saved = ctx.Backup?.Capture(output);
            ctx.NoteChange(existed
                ? new FileChange(output, FileChange.Modified, saved, Name)
                : new FileChange(output, FileChange.Created, null, Name));
            try
            {
                File.Copy(temp, output, overwrite: true);
            }
            catch (IOException e) when (existed)
            {
                return ToolResult.Fail($"写不进 {output}：{e.Message}。文件可能正在别的程序里打开，请员工关掉后再试，或者换个文件名");
            }
            var note = saved is null ? "" : "（原来的同名文件已备份）";
            return ToolResult.Success($"已用 {appName} 转换，保存到 {output}{note}").WithOutputs(output);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
