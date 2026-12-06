using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Flyknit.Core.Agent;
using Flyknit.Core.Agent.Extensions;
using Flyknit.Core.Security;
using Flyknit.Core.Sharing;
using Flyknit.Core.Tools;

namespace Flyknit.Core.Images;

/// <summary>服务端说这台电脑能不能生图（GET /api/v1/images/status）。</summary>
public sealed record ImageStatus(bool Enabled, int Remaining, int DailyLimit, string Model, bool EditEnabled = false)
{
    public static readonly ImageStatus Off = new(false, 0, 0, "");
}

/// <summary>
/// 把 HTML / SVG 排版画成 PNG（宿主用一个看不见的 WebView2 实现，见 Flyknit.Client/Services/HtmlImageRenderer）。
/// 字百分百准确、不花模型的钱，适合海报、通知、排班表、流程图、数据图。返回 null 表示画不出来。
/// </summary>
public interface IHtmlImageRenderer
{
    Task<byte[]?> RenderAsync(string html, int width, CancellationToken ct);
}

/// <summary>保存图片的共用逻辑：放在工作区的「图片」文件夹里，文件名安全、不覆盖已有的。</summary>
public static class ImageFiles
{
    public const string Folder = "图片";

    private static readonly Regex Unsafe = new(@"[\\/:*?""<>|\x00-\x1f]+", RegexOptions.Compiled);

    public static string SafeName(string name, string fallback)
    {
        var n = Unsafe.Replace(name ?? "", "").Trim().Trim('.');
        if (n.Length > 40)
        {
            n = n[..40];
        }
        return n.Length > 0 ? n : fallback;
    }

    /// <summary>工作区里不重名的路径：图片\名字.png、名字-2.png……</summary>
    public static string NextPath(string workspace, string name, string ext)
    {
        var dir = Path.Combine(workspace, Folder);
        var path = Path.Combine(dir, name + ext);
        for (var i = 2; File.Exists(path); i++)
        {
            path = Path.Combine(dir, $"{name}-{i}{ext}");
        }
        return path;
    }

    /// <summary>
    /// 把服务端 /images/generate 的回应存成文件（generate_image、edit_image 共用）。返回存好的路径；一张都没有返回空列表。
    /// </summary>
    public static async Task<List<string>> SaveAsync(JsonElement body, string workspace, string name, ToolContext ctx, string tool, CancellationToken ct)
    {
        var saved = new List<string>();
        if (!body.TryGetProperty("images", out var images) || images.ValueKind != JsonValueKind.Array)
        {
            return saved;
        }
        foreach (var img in images.EnumerateArray())
        {
            var data = img.TryGetProperty("data", out var d) ? d.GetString() : null;
            if (string.IsNullOrEmpty(data))
            {
                continue;
            }
            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(data);
            }
            catch (FormatException)
            {
                continue;
            }
            var mime = img.TryGetProperty("mime", out var m) ? m.GetString() ?? "image/png" : "image/png";
            var path = NextPath(workspace, name, ExtOf(mime));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(path, bytes, ct).ConfigureAwait(false);
            ctx.NoteChange(new FileChange(path, FileChange.Created, null, tool));
            saved.Add(path);
        }
        return saved;
    }

    /// <summary>生成 / 改图成功后给模型的说明。</summary>
    public static string Report(string verb, IReadOnlyList<string> saved, JsonElement body)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"已{verb} {saved.Count} 张图片（模型：{(body.TryGetProperty("model", out var model) ? model.GetString() : "")}），员工在界面上能直接看到：");
        foreach (var p in saved)
        {
            sb.AppendLine("- " + p);
        }
        if (body.TryGetProperty("note", out var note) && note.GetString() is { Length: > 0 } n)
        {
            sb.AppendLine(n);
        }
        sb.Append("你看不到图片内容：不要描述图里具体画了什么，请员工看一下是否满意，需要的话按员工的意见改描述重新生成。");
        return sb.ToString();
    }

    public static string ExtOf(string mime) => mime switch
    {
        "image/jpeg" => ".jpg",
        "image/webp" => ".webp",
        _ => ".png",
    };
}

/// <summary>
/// generate_image：让服务端配好的生图模型（阿里百炼 Qwen-Image / 万相等）画图，存进工作区的「图片」文件夹。
/// 模型和密钥只在服务端（docs/image-generation.md）；描述照常经过数据脱敏；每天张数有上限，按张计费。
/// </summary>
public sealed class GenerateImageTool : ITool
{
    private readonly Func<HttpMethod, string, object?, CancellationToken, Task<ShareResponse>> _send;

    public GenerateImageTool(Func<HttpMethod, string, object?, CancellationToken, Task<ShareResponse>> send) => _send = send;

    public string Name => "generate_image";

    public string Description =>
        "用 AI 生图模型画图（照片、产品效果图、插画、配色方案、创意图），图片存到工作区的「图片」文件夹并显示给员工。" +
        "按张计费、每天有上限，一次最多 4 张。图里要有准确的中文字（通知、海报文字、表格、流程图）时改用 render_image。";

    public JsonObject Parameters => ToolArgs.Schema(
        ("prompt", "string", "画什么：主体、场景、风格、光线、构图写具体（中文即可，最多 800 字）。不要写员工姓名、电话这类个人信息", true),
        ("shape", "string", "square（方图，默认）/ landscape（横图 16:9）/ portrait（竖图 9:16）", false),
        ("n", "integer", "要几张（1–4，默认 1）", false),
        ("negative_prompt", "string", "不想出现的东西，比如：文字、水印、模糊", false),
        ("file_name", "string", "文件名（不含扩展名），比如：白色飞织跑鞋-配色1", false));

    public PolicyDecision Assess(JsonElement args, ToolContext ctx) =>
        ctx.Workspace is { Length: > 0 } ws
            ? ctx.AssessWrite(Path.Combine(ws, ImageFiles.Folder, "x.png"))
            : PolicyDecision.Blocked("这个对话还没有工作区，图片没地方存：请先选一个工作区");

    public string Describe(JsonElement args) => $"生成图片：{Clip(args.Str("prompt"), 60)}";

    public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext ctx, CancellationToken ct)
    {
        if (ctx.Workspace is not { Length: > 0 } workspace)
        {
            return ToolResult.Fail("这个对话还没有工作区，图片没地方存：请员工先选一个工作区");
        }
        var prompt = args.Str("prompt").Trim();
        if (prompt.Length == 0)
        {
            return ToolResult.Fail("prompt 不能为空：写清楚要画什么");
        }
        var shape = args.Str("shape", "square").Trim().ToLowerInvariant() is "landscape" or "portrait" ? args.Str("shape").Trim().ToLowerInvariant() : "square";
        var n = Math.Clamp(args.Int("n", 1), 1, 4);
        var r = await _send(HttpMethod.Post, "api/v1/images/generate", new
        {
            prompt,
            negative_prompt = args.Str("negative_prompt"),
            shape,
            n,
            conversation_id = ctx.ConversationId,
        }, ct).ConfigureAwait(false);
        if (!r.Ok || r.Body is not { } body)
        {
            return ToolResult.Fail("生图没成功：" + (r.Error.Length > 0 ? r.Error : $"HTTP {r.Status}") +
                                   (r.Status is 403 or 503 ? "。需要文字准确的图（海报、通知、图表）可以改用 render_image" : ""));
        }
        var name = ImageFiles.SafeName(args.Str("file_name"), $"AI生图-{DateTime.Now:MMdd-HHmm}");
        var saved = await ImageFiles.SaveAsync(body, workspace, name, ctx, Name, ct).ConfigureAwait(false);
        if (saved.Count == 0)
        {
            return ToolResult.Fail("生图服务没有返回图片，换个说法再试一次");
        }
        return new ToolResult(true, ImageFiles.Report("生成", saved, body)) { Outputs = saved };
    }

    private static string Clip(string s, int max) => s.Length > max ? s[..max] + "…" : s;
}

/// <summary>
/// edit_image：拿工作区里的图片当参考，让服务端的改图模型（百炼 qwen-image-edit / 万相 2.6 image 等）改：
/// 换颜色、换背景、改局部、出同款不同配色、按参考图出海报。原图不动，结果另存到「图片」文件夹。
/// </summary>
public sealed class EditImageTool : ITool
{
    public const int MaxImages = 3;
    public const long MaxBytes = 10 * 1024 * 1024;
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".webp", ".bmp" };

    private readonly Func<HttpMethod, string, object?, CancellationToken, Task<ShareResponse>> _send;

    public EditImageTool(Func<HttpMethod, string, object?, CancellationToken, Task<ShareResponse>> send) => _send = send;

    public string Name => "edit_image";

    public string Description =>
        "按员工的要求修改已有的图片（换颜色、换背景、改局部、去掉某样东西、出同款不同配色、照参考图出新图）。" +
        "参考图是工作区里的图片文件（1–3 张，PNG/JPG/WEBP/BMP，单张不超过 10 MB），原图不动，结果另存到「图片」文件夹。按张计费。";

    public JsonObject Parameters
    {
        get
        {
            var schema = ToolArgs.Schema(
                ("prompt", "string", "怎么改：要改什么、哪里不要动，写具体（比如：把鞋面换成红色，鞋底和背景保持不变）", true),
                ("shape", "string", "不填 = 保持原图尺寸；要改成 square / landscape / portrait 时才填", false),
                ("n", "integer", "要几张（1–4，默认 1）", false),
                ("file_name", "string", "文件名（不含扩展名），比如：跑鞋-红色", false));
            ((JsonObject)schema["properties"]!)["images"] = new JsonObject
            {
                ["type"] = "array",
                ["description"] = "参考图的路径（工作区里的图片，1–3 张；多张时第一张是主图）",
                ["items"] = new JsonObject { ["type"] = "string" },
            };
            ((JsonArray)schema["required"]!).Add("images");
            return schema;
        }
    }

    public PolicyDecision Assess(JsonElement args, ToolContext ctx) =>
        ctx.Workspace is { Length: > 0 } ws
            ? ctx.AssessWrite(Path.Combine(ws, ImageFiles.Folder, "x.png"))
            : PolicyDecision.Blocked("这个对话还没有工作区，图片没地方存：请先选一个工作区");

    public string Describe(JsonElement args) => $"修改图片：{args.Str("prompt")}";

    public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext ctx, CancellationToken ct)
    {
        if (ctx.Workspace is not { Length: > 0 } workspace)
        {
            return ToolResult.Fail("这个对话还没有工作区，图片没地方存：请员工先选一个工作区");
        }
        var prompt = args.Str("prompt").Trim();
        if (prompt.Length == 0)
        {
            return ToolResult.Fail("prompt 不能为空：写清楚要怎么改");
        }
        var paths = args.TryGetProperty("images", out var arr) && arr.ValueKind == JsonValueKind.Array
            ? arr.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).Where(x => x.Trim().Length > 0).ToList()
            : new List<string>();
        if (paths.Count == 0)
        {
            return ToolResult.Fail("images 不能为空：给出要改的图片路径");
        }
        if (paths.Count > MaxImages)
        {
            return ToolResult.Fail($"参考图最多 {MaxImages} 张");
        }
        var encoded = new List<string>();
        foreach (var raw in paths)
        {
            string full;
            try
            {
                full = ctx.ResolvePath(raw);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
            {
                return ToolResult.Fail($"路径不对：{raw}");
            }
            if (!File.Exists(full))
            {
                return ToolResult.Fail($"找不到图片：{full}");
            }
            if (!Extensions.Contains(Path.GetExtension(full)))
            {
                return ToolResult.Fail($"只能用 PNG、JPG、WEBP、BMP 图片当参考：{Path.GetFileName(full)}");
            }
            if (new FileInfo(full).Length > MaxBytes)
            {
                return ToolResult.Fail($"图片太大（单张最大 10 MB），可以先压缩：{Path.GetFileName(full)}");
            }
            encoded.Add(Convert.ToBase64String(await File.ReadAllBytesAsync(full, ct).ConfigureAwait(false)));
        }
        var shape = args.Str("shape").Trim().ToLowerInvariant() is "square" or "landscape" or "portrait" ? args.Str("shape").Trim().ToLowerInvariant() : "keep";
        var r = await _send(HttpMethod.Post, "api/v1/images/generate", new
        {
            prompt,
            shape,
            n = Math.Clamp(args.Int("n", 1), 1, 4),
            images = encoded,
            conversation_id = ctx.ConversationId,
        }, ct).ConfigureAwait(false);
        if (!r.Ok || r.Body is not { } body)
        {
            return ToolResult.Fail("改图没成功：" + (r.Error.Length > 0 ? r.Error : $"HTTP {r.Status}"));
        }
        var name = ImageFiles.SafeName(args.Str("file_name"), Path.GetFileNameWithoutExtension(paths[0]) + "-修改");
        var saved = await ImageFiles.SaveAsync(body, workspace, name, ctx, Name, ct).ConfigureAwait(false);
        if (saved.Count == 0)
        {
            return ToolResult.Fail("改图服务没有返回图片，换个说法再试一次");
        }
        return new ToolResult(true, ImageFiles.Report("改好", saved, body)) { Outputs = saved };
    }
}

/// <summary>
/// render_image：把 HTML / SVG 排版画成 PNG。字百分百准确、不花模型的钱、不联网（渲染时拦下所有网络请求），
/// 适合通知、海报、排班表、流程图、数据图表、工牌这类要文字准确的图。没配生图模型时也一定能出图。
/// </summary>
public sealed class RenderImageTool : ITool
{
    public const int MaxHtmlChars = 200_000;

    private static readonly Regex BrandRef = new(@"brand:[a-z0-9][a-z0-9_-]{1,39}/[a-z0-9]{6,20}", RegexOptions.Compiled);

    private readonly IHtmlImageRenderer _renderer;
    private readonly Func<string, string?>? _brandAsset;

    /// <param name="brandAsset">品牌素材库（docs/brand-kits.md）：把 brand:套件/文件 换成 data: 地址；没有素材时为 null</param>
    public RenderImageTool(IHtmlImageRenderer renderer, Func<string, string?>? brandAsset = null)
    {
        _renderer = renderer;
        _brandAsset = brandAsset;
    }

    /// <summary>把 HTML 里的 brand:套件/文件 换成本机缓存的图片（渲染不联网，只能内嵌）。返回换好的 HTML 和换不了的引用。</summary>
    public static (string Html, List<string> Missing) InlineBrandAssets(string html, Func<string, string?>? resolve)
    {
        var missing = new List<string>();
        if (resolve is null || !html.Contains("brand:", StringComparison.Ordinal))
        {
            return (html, missing);
        }
        var cache = new Dictionary<string, string?>();
        var output = BrandRef.Replace(html, m =>
        {
            if (!cache.TryGetValue(m.Value, out var uri))
            {
                cache[m.Value] = uri = resolve(m.Value);
                if (uri is null)
                {
                    missing.Add(m.Value);
                }
            }
            return uri ?? m.Value;
        });
        return (output, missing);
    }

    public string Name => "render_image";

    public string Description =>
        "把你写的 HTML（可以内嵌 SVG、CSS、简单脚本）画成一张 PNG 图片，存到工作区的「图片」文件夹并显示给员工。" +
        "适合通知、海报、排班表、流程图、数据图表、价签工牌这类要中文字准确的图。不能加载任何网络资源（外部图片、字体、脚本都会被拦下），所有内容写在一个 HTML 里。";

    public JsonObject Parameters => ToolArgs.Schema(
        ("html", "string", "完整的 HTML（含 <style>）。页面高度按内容自动算，背景请自己设颜色", true),
        ("width", "integer", "图片宽度（像素，320–2400，默认 1080）", false),
        ("file_name", "string", "文件名（不含扩展名），比如：12月排班表", false));

    public PolicyDecision Assess(JsonElement args, ToolContext ctx) =>
        ctx.Workspace is { Length: > 0 } ws
            ? ctx.AssessWrite(Path.Combine(ws, ImageFiles.Folder, "x.png"))
            : PolicyDecision.Blocked("这个对话还没有工作区，图片没地方存：请先选一个工作区");

    public string Describe(JsonElement args) => $"排版成图（{args.Str("html").Length} 个字符的 HTML）";

    public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext ctx, CancellationToken ct)
    {
        if (ctx.Workspace is not { Length: > 0 } workspace)
        {
            return ToolResult.Fail("这个对话还没有工作区，图片没地方存：请员工先选一个工作区");
        }
        var html = args.Str("html");
        if (html.Trim().Length == 0)
        {
            return ToolResult.Fail("html 不能为空");
        }
        if (html.Length > MaxHtmlChars)
        {
            return ToolResult.Fail($"HTML 太长了（最多 {MaxHtmlChars} 个字符），请精简后再试");
        }
        var width = Math.Clamp(args.Int("width", 1080), 320, 2400);
        var (inlined, missing) = InlineBrandAssets(html, _brandAsset);
        var png = await _renderer.RenderAsync(inlined, width, ct).ConfigureAwait(false);
        if (png is null || png.Length == 0)
        {
            return ToolResult.Fail("画不出来（页面可能是空的或者太长了），检查一下 HTML 再试");
        }
        var path = ImageFiles.NextPath(workspace, ImageFiles.SafeName(args.Str("file_name"), $"排版图-{DateTime.Now:MMdd-HHmm}"), ".png");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, png, ct).ConfigureAwait(false);
        ctx.NoteChange(new FileChange(path, FileChange.Created, null, Name));
        var note = missing.Count > 0 ? $"注意：{string.Join("、", missing)} 不是这台电脑有的品牌素材，图上没显示出来。" : "";
        return new ToolResult(true, $"已画成图片：{path}（宽 {width} 像素）。员工在界面上能直接看到；需要调整就改 HTML 重新画。{note}") { Outputs = new[] { path } };
    }
}

/// <summary>
/// 出图功能模块（docs/image-generation.md）：办事对话里加 generate_image（服务端开了生图、配了模型时）和
/// render_image（宿主能渲染时，一直都有），并说明什么时候用哪个；对话模式没有工具，只提醒员工切到办事模式。
/// </summary>
public sealed class ImageRunExtension : IRunExtension<RunScope>
{
    public const string ExtensionId = "images";

    private readonly Func<ImageStatus> _status;
    private readonly Func<HttpMethod, string, object?, CancellationToken, Task<ShareResponse>> _send;
    private readonly IHtmlImageRenderer? _renderer;
    private readonly Func<string, string?>? _brandAsset;

    public ImageRunExtension(Func<ImageStatus> status, Func<HttpMethod, string, object?, CancellationToken, Task<ShareResponse>> send,
        IHtmlImageRenderer? renderer, Func<string, string?>? brandAsset = null)
    {
        _status = status;
        _send = send;
        _renderer = renderer;
        _brandAsset = brandAsset;
    }

    public string Id => ExtensionId;
    public IReadOnlyCollection<string> Excludes { get; } = Array.Empty<string>();

    public const string ChatHint =
        "员工要你出一张图片（画图、生成海报、做张图）时：对话模式不能出图，请告诉员工切换到「办事」模式再说一遍，办事模式能生成图片。";

    public ValueTask<RunContribution?> PrepareAsync(RunScope scope, CancellationToken ct)
    {
        var status = _status();
        if (scope.Conversation.Mode != ConversationMode.Agent)
        {
            return ValueTask.FromResult<RunContribution?>(scope.Conversation.Mode == ConversationMode.Chat && (status.Enabled || _renderer is not null)
                ? new RunContribution { SystemPrompt = ChatHint }
                : null);
        }
        var tools = new List<ITool>();
        if (status.Enabled)
        {
            tools.Add(new GenerateImageTool(_send));
        }
        if (status.EditEnabled)
        {
            tools.Add(new EditImageTool(_send));
        }
        if (_renderer is not null)
        {
            tools.Add(new RenderImageTool(_renderer, _brandAsset));
        }
        if (tools.Count == 0)
        {
            return ValueTask.FromResult<RunContribution?>(null);
        }
        return ValueTask.FromResult<RunContribution?>(new RunContribution { SystemPrompt = Guide(status, _renderer is not null), Tools = tools });
    }

    public static string Guide(ImageStatus status, bool canRender)
    {
        var sb = new StringBuilder("## 出图\n");
        if (status.Enabled)
        {
            sb.AppendLine("- 照片、产品效果图、插画、配色方案、创意图：用 generate_image（按张计费、每天有上限：不要一次要太多，不要反复重试同一个描述）。");
        }
        if (status.EditEnabled)
        {
            sb.AppendLine("- 改已有的图（换颜色、换背景、改局部、出同款不同配色）：用 edit_image，传工作区里的图片路径，原图不动、结果另存。");
        }
        if (canRender)
        {
            sb.AppendLine("- 要中文字准确的图（通知、海报、排班表、价签、流程图、数据图表）：用 render_image，自己写 HTML/SVG 排版，不联网、不花钱。" +
                          (status.Enabled ? "" : "这台电脑没开 AI 生图，员工要照片类的图时如实说明，能用排版表达的就用 render_image。"));
        }
        sb.AppendLine("- 员工说「出张图」「画一下」时直接出图，不要只给文字描述或提示词；出完说明存在哪、请员工看看是否满意。");
        // 界面的「生图」入口（Composer / 首页）就是在消息开头加这几个字，见 client/web 的 ui.imageEntry.lead
        sb.AppendLine("- 员工的话以「生成图片：」「Tạo ảnh:」「Generate an image:」开头，是点了界面上的「生图」：这一轮一定要交出图片。");
        return sb.ToString();
    }
}
