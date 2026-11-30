using System.Text.Json;
using System.Text.RegularExpressions;
using Flyknit.Core.Agent;
using Flyknit.Core.Chat;
using Flyknit.Core.Hosting;
using Flyknit.Core.Storage;

namespace Flyknit.Core.Sharing;

/// <summary>服务端的一次回应：状态码、JSON 正文、出错时的说明（服务端的 detail）。</summary>
public sealed record ShareResponse(int Status, JsonElement? Body, string Error)
{
    public bool Ok => Status is >= 200 and < 300;
}

/// <summary>分享接口的服务端（由 <see cref="Gateway.FlyknitServerClient"/> 实现，带设备令牌）。</summary>
public interface IShareServer
{
    string ServerUrl { get; }

    Task<ShareResponse> SendShareAsync(HttpMethod method, string path, object? body, CancellationToken ct);

    /// <summary>上传一个附件（multipart，字段名 file）。</summary>
    Task<ShareResponse> UploadShareFileAsync(string path, string fileName, Stream content, CancellationToken ct);

    /// <summary>下载一个附件，写进 destination。</summary>
    Task<ShareResponse> DownloadShareFileAsync(string path, Stream destination, CancellationToken ct);
}

/// <summary>
/// 分享对话（docs/conversation-share.md）：界面桥模块。
///
/// 对话只在这台电脑上，分享时从本机数据库取员工勾选的消息，只带「员工说的话」和「AI 的回答」的文字
/// （工具调用、工具结果、思考过程、附件文件都不带，附件只写个文件名），传一份快照给服务端。
/// 谁能看、谁能管全在服务端判断（routers/shares.py）；这里不做第二套权限。
///
/// 别人分享来的对话「复制到我的任务」时建成一个**对话模式**的新任务：别人的内容进了自己的上下文，
/// 不应该带着工具（办事模式）直接接着跑——要办事，员工自己新开任务。
/// </summary>
public sealed class ShareFeature : IBridgeModule
{
    private static readonly Regex IdPattern = new("^[A-Za-z0-9_-]{16,40}$", RegexOptions.Compiled);
    private static readonly Regex LinkPattern = new(@"(?:flyknit://share/|/s/)([A-Za-z0-9_-]{16,40})(?:[/?#\s]|$)", RegexOptions.Compiled);

    private readonly IShareServer _server;
    private readonly ConversationStore _store;

    public ShareFeature(IShareServer server, ConversationStore store)
    {
        _server = server;
        _store = store;
    }

    public IReadOnlyCollection<string> Methods { get; } = new[]
    {
        "share.status", "share.directory", "share.create", "share.mine", "share.inbox", "share.open",
        "share.patch", "share.content", "share.addMember", "share.removeMember", "share.revoke",
        "share.copyToTask", "share.parseLink", "share.download", "share.deleteFile", "share.image",
    };

    // ---------- 第三期：分享图片（选中的消息生成一张长图，只在本机，不上传） ----------

    /// <summary>宿主截图：把界面临时撑到（宽，高）、按倍率截下左上角这一块，返回 PNG。截不了返回 null。</summary>
    public Func<int, int, double, Task<byte[]?>>? CapturePage { get; set; }

    /// <summary>宿主弹「保存到哪」（建议的文件名）→ 选好的路径；取消返回 null。</summary>
    public Func<string, string?>? PickSaveImage { get; set; }

    /// <summary>宿主把 PNG 放进剪贴板。</summary>
    public Func<byte[], bool>? CopyImage { get; set; }

    public const int MinImageWidth = 320;
    public const int MaxImageWidth = 1200;
    /// <summary>图片最长多少像素（Chromium 一张截图的上限附近）；超过就让员工少选几条</summary>
    public const int MaxImagePixels = 16000;

    /// <summary>按长度定倍率：短的出 2 倍清晰图，太长的出 1 倍；1 倍也放不下返回 0。</summary>
    public static double ImageScale(int height) =>
        height * 2 <= MaxImagePixels ? 2 : height <= MaxImagePixels ? 1 : 0;

    /// <summary>下载的附件放哪（宿主可改）。默认「下载\FlyknitBuddy 分享附件」。</summary>
    public Func<string> DownloadDir { get; set; } = () => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads", "FlyknitBuddy 分享附件");

    /// <summary>从链接里认出分享编号：flyknit://share/&lt;id&gt; 或 https://服务器/s/&lt;id&gt;。认不出返回 null。</summary>
    public static string? ParseLink(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }
        var t = text.Trim();
        if (IdPattern.IsMatch(t))
        {
            return t;
        }
        var m = LinkPattern.Match(t);
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>
    /// 程序启动参数里的分享链接（点了 flyknit://share/编号 时 Windows 把整个链接当第一个参数传进来）。
    /// 只认这一种写法，别的参数一律不管：链接是别人发来的，不能借它让员工端做别的事。
    /// </summary>
    public static string? FromArgs(IReadOnlyList<string> args)
    {
        foreach (var a in args)
        {
            var t = a.Trim().Trim('"');
            if (t.StartsWith("flyknit://share/", StringComparison.OrdinalIgnoreCase) && ParseLink(t) is { } id)
            {
                return id;
            }
        }
        return null;
    }

    public string LinkFor(string id) => $"{_server.ServerUrl}/s/{id}";

    public async Task<object?> HandleAsync(string method, BridgeArgs args, CancellationToken ct)
    {
        switch (method)
        {
            case "share.parseLink":
                return new { id = ParseLink(args.Str("text")) };
            case "share.image":
                return await Image(args, ct);
            case "share.status":
                return await Call(HttpMethod.Get, "status", null, ct);
            case "share.directory":
                return await Call(HttpMethod.Get, "directory?q=" + Uri.EscapeDataString(args.Str("q")), null, ct);
            case "share.mine":
                return await Call(HttpMethod.Get, "mine", null, ct);
            case "share.inbox":
                return await Call(HttpMethod.Get, "inbox", null, ct);
            case "share.create":
            {
                var messages = Collect(args.Str("conversationId"), args.StrList("messageIds"));
                if (messages.Count == 0)
                {
                    return Fail("没有选中要分享的消息");
                }
                var created = await _server.SendShareAsync(HttpMethod.Post, "api/v1/shares", new
                {
                    conversation_id = args.Str("conversationId"),
                    title = args.Str("title"),
                    messages,
                    scope = args.OptStr("scope") ?? "invited",
                    members = args.Get<List<JsonElement>>("members") ?? new(),
                    settings = (object?)args.Get<Dictionary<string, JsonElement>>("settings") ?? new { },
                    expiry_days = Math.Max(0, args.Int("expiryDays") ?? 0),
                }, ct);
                if (!created.Ok || created.Body is not { } body || !body.TryGetProperty("id", out var idProp) || idProp.GetString() is not { } newId)
                {
                    return new { ok = false, status = created.Status, message = created.Error };
                }
                var files = args.Bool("attach")
                    ? await UploadFiles(newId, args.Str("conversationId"), args.StrList("messageIds"), args.Int("attachmentMb") ?? 0, Array.Empty<string>(), ct)
                    : new FileUploadResult();
                return new { ok = true, data = body, link = LinkFor(newId), files };
            }
        }
        // 下面这些都针对一条分享：编号先认一遍，免得拼出奇怪的路径
        var id = args.Str("id");
        if (!IdPattern.IsMatch(id))
        {
            return Fail("分享链接不对");
        }
        return method switch
        {
            "share.open" => await Call(HttpMethod.Get, id, null, ct),
            "share.patch" => await Call(HttpMethod.Patch, id, new
            {
                scope = args.OptStr("scope"),
                settings = args.Get<Dictionary<string, JsonElement>>("settings"),
                expiry_days = args.Int("expiryDays"),
            }, ct),
            "share.download" => await Download(id, args.Str("fileId"), args.Str("name"), ct),
            "share.deleteFile" => FileIdPattern.IsMatch(args.Str("fileId"))
                ? await Call(HttpMethod.Delete, $"{id}/files/{args.Str("fileId")}", null, ct)
                : Fail("没有这个附件"),
            "share.content" => await Content(id, args, ct),
            "share.addMember" => await Call(HttpMethod.Post, $"{id}/members", new
            {
                kind = args.Str("kind"),
                key = args.Str("key"),
                role = args.OptStr("role") ?? "reader",
            }, ct),
            "share.removeMember" => args.Int("memberId") is { } member
                ? await Call(HttpMethod.Delete, $"{id}/members/{member}", null, ct)
                : Fail("没有这个协作者"),
            "share.revoke" => await Call(HttpMethod.Delete, id, null, ct),
            "share.copyToTask" => await CopyToTask(id, ct),
            _ => null,
        };
    }

    private async Task<object> Content(string id, BridgeArgs args, CancellationToken ct)
    {
        var messages = Collect(args.Str("conversationId"), args.StrList("messageIds"));
        if (messages.Count == 0)
        {
            return Fail("没有选中要分享的消息");
        }
        var r = await _server.SendShareAsync(HttpMethod.Put, $"api/v1/shares/{id}/content", new { title = args.Str("title"), messages }, ct);
        if (!r.Ok)
        {
            return new { ok = false, status = r.Status, message = r.Error };
        }
        // 带附件：已经在分享里的（同名）不重复传
        var files = new FileUploadResult();
        if (args.Bool("attach"))
        {
            var opened = await _server.SendShareAsync(HttpMethod.Get, $"api/v1/shares/{id}", null, ct);
            var have = opened.Body is { } b && b.TryGetProperty("files", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Select(f => f.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "").ToArray()
                : Array.Empty<string>();
            files = await UploadFiles(id, args.Str("conversationId"), args.StrList("messageIds"), args.Int("attachmentMb") ?? 0, have, ct);
        }
        return new { ok = true, data = r.Body, files };
    }

    private static readonly Regex FileIdPattern = new("^[0-9a-f]{32}$", RegexOptions.Compiled);

    /// <summary>附件上传结果：传上去的、没传的（和原因）。</summary>
    public sealed class FileUploadResult
    {
        public List<string> Uploaded { get; } = new();
        public List<SkippedFile> Skipped { get; } = new();
    }

    public sealed record SkippedFile(string Name, string Reason);

    /// <summary>勾选的消息里的附件（本机还在的），去掉重复。</summary>
    public List<Attachment> CollectFiles(string conversationId, IReadOnlyCollection<string> messageIds)
    {
        if (string.IsNullOrEmpty(conversationId) || _store.Get(conversationId) is null)
        {
            return new();
        }
        var wanted = messageIds.Count > 0 ? new HashSet<string>(messageIds, StringComparer.Ordinal) : null;
        return _store.GetMessages(conversationId)
            .Where(m => m.Role is ChatRole.User or ChatRole.Assistant && (wanted is null || wanted.Contains(m.Id)))
            .SelectMany(m => m.Attachments)
            .Where(a => !string.IsNullOrEmpty(a.LocalPath))
            .GroupBy(a => a.LocalPath, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
    }

    /// <summary>
    /// 把勾选消息里的附件传上去。能不能带、什么类型、多大都由服务端判断（这里只先按上限挡一下太大的，免得白传）；
    /// 文件已经不在了、读不了的跳过并说明原因。
    /// </summary>
    private async Task<FileUploadResult> UploadFiles(string id, string conversationId, IReadOnlyCollection<string> messageIds, int limitMb,
        IReadOnlyCollection<string> already, CancellationToken ct)
    {
        var result = new FileUploadResult();
        foreach (var a in CollectFiles(conversationId, messageIds))
        {
            var name = string.IsNullOrWhiteSpace(a.FileName) ? Path.GetFileName(a.LocalPath) : a.FileName;
            if (already.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }
            if (!File.Exists(a.LocalPath))
            {
                result.Skipped.Add(new(name, "文件已经不在这台电脑上了"));
                continue;
            }
            if (limitMb > 0 && new FileInfo(a.LocalPath).Length > limitMb * 1024L * 1024L)
            {
                result.Skipped.Add(new(name, $"超过 {limitMb} MB"));
                continue;
            }
            try
            {
                await using var stream = File.OpenRead(a.LocalPath);
                var r = await _server.UploadShareFileAsync($"api/v1/shares/{id}/files", name, stream, ct);
                if (r.Ok)
                {
                    result.Uploaded.Add(name);
                }
                else
                {
                    result.Skipped.Add(new(name, r.Error));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                result.Skipped.Add(new(name, "读不了这个文件：" + ex.Message));
            }
        }
        return result;
    }

    /// <summary>下载附件到「下载\FlyknitBuddy 分享附件」，重名加序号；返回保存的位置。</summary>
    private async Task<object> Download(string id, string fileId, string name, CancellationToken ct)
    {
        if (!FileIdPattern.IsMatch(fileId))
        {
            return Fail("没有这个附件");
        }
        var dir = DownloadDir();
        Directory.CreateDirectory(dir);
        var target = UniquePath(dir, SafeName(name));
        var temp = target + ".part";
        try
        {
            ShareResponse r;
            await using (var file = File.Create(temp))
            {
                r = await _server.DownloadShareFileAsync($"api/v1/shares/{id}/files/{fileId}", file, ct);
            }
            if (!r.Ok)
            {
                File.Delete(temp);
                return new { ok = false, status = r.Status, message = r.Error };
            }
            File.Move(temp, target);
            return new { ok = true, path = target };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temp); } catch (IOException) { }
            return Fail("保存不了：" + ex.Message);
        }
    }

    /// <summary>文件名来自别人：只留名字本身，去掉路径和 Windows 不允许的字符。</summary>
    public static string SafeName(string name)
    {
        var n = Path.GetFileName((name ?? "").Replace('\\', '/').Split('/').Last()).Trim();
        foreach (var c in Path.GetInvalidFileNameChars().Concat(new[] { '<', '>', ':', '"', '|', '?', '*' }))
        {
            n = n.Replace(c, '_');
        }
        n = n.Trim('.', ' ');
        return n.Length == 0 ? "附件" : n.Length > 120 ? n[^120..] : n;
    }

    private static string UniquePath(string dir, string name)
    {
        var path = Path.Combine(dir, name);
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (var i = 2; File.Exists(path) || File.Exists(path + ".part"); i++)
        {
            path = Path.Combine(dir, $"{stem} ({i}){ext}");
        }
        return path;
    }

    private async Task<object> Image(BridgeArgs args, CancellationToken ct)
    {
        var width = args.Int("width") ?? 0;
        var height = args.Int("height") ?? 0;
        if (width is < MinImageWidth or > MaxImageWidth || height < 100)
        {
            return Fail("图片尺寸不对");
        }
        var scale = ImageScale(height);
        if (scale == 0)
        {
            return new { ok = false, status = 0, message = "", tooLong = true };
        }
        if (CapturePage is null)
        {
            return Fail("这个版本不支持生成图片");
        }
        var png = await CapturePage(width, height, scale);
        if (png is null || png.Length < 8 || png[0] != 0x89 || png[1] != (byte)'P' || png[2] != (byte)'N' || png[3] != (byte)'G')
        {
            return Fail("生成图片失败，请再试一次");
        }
        if (args.Str("action") == "copy")
        {
            return CopyImage?.Invoke(png) == true ? new { ok = true, copied = true } : Fail("复制到剪贴板失败");
        }
        var name = SafeName((string.IsNullOrWhiteSpace(args.Str("title")) ? "对话" : args.Str("title")).Replace('/', '_').Replace('\\', '_'));
        var path = PickSaveImage?.Invoke($"{name}-{DateTime.Now:yyyyMMdd-HHmm}.png");
        if (string.IsNullOrWhiteSpace(path))
        {
            return new { ok = false, status = 0, message = "" }; // 取消了
        }
        try
        {
            await File.WriteAllBytesAsync(path, png, ct);
            return new { ok = true, path };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail("保存不了：" + ex.Message);
        }
    }

    /// <summary>
    /// 从本机取要分享的消息：只取员工说的话和 AI 的回答（有文字的），按对话里的顺序；
    /// 没给 messageIds 就取整段对话。附件不上传，只在末尾写上文件名。
    /// </summary>
    public List<SharedMessage> Collect(string conversationId, IReadOnlyCollection<string> messageIds)
    {
        if (string.IsNullOrEmpty(conversationId) || _store.Get(conversationId) is null)
        {
            return new();
        }
        var wanted = messageIds.Count > 0 ? new HashSet<string>(messageIds, StringComparer.Ordinal) : null;
        var list = new List<SharedMessage>();
        foreach (var m in _store.GetMessages(conversationId))
        {
            if (m.Role is not (ChatRole.User or ChatRole.Assistant) || (wanted is not null && !wanted.Contains(m.Id)))
            {
                continue;
            }
            var text = m.Content ?? "";
            if (m.Attachments.Count > 0)
            {
                text += "\n\n（附件：" + string.Join("、", m.Attachments.Select(a => a.FileName)) + "）";
            }
            if (string.IsNullOrWhiteSpace(text))
            {
                continue; // 只有工具调用、没有文字的那几步
            }
            list.Add(new SharedMessage(m.Role == ChatRole.User ? "user" : "assistant", text.Trim(), m.CreatedAt.ToString("O")));
        }
        return list;
    }

    /// <summary>把一条分享复制成自己的一个新任务（对话模式），返回新任务的编号。</summary>
    private async Task<object> CopyToTask(string id, CancellationToken ct)
    {
        var opened = await _server.SendShareAsync(HttpMethod.Get, $"api/v1/shares/{id}", null, ct);
        if (!opened.Ok || opened.Body is not { } body)
        {
            return Fail(opened.Error);
        }
        var title = body.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
        var owner = body.TryGetProperty("owner", out var o) ? o.GetString() ?? "" : "";
        var messages = new List<ChatMessage>();
        if (body.TryGetProperty("messages", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var m in arr.EnumerateArray())
            {
                var role = m.TryGetProperty("role", out var r) ? r.GetString() : null;
                var content = m.TryGetProperty("content", out var c) ? c.GetString() ?? "" : "";
                if (role is "user" or "assistant" && content.Length > 0)
                {
                    messages.Add(role == "user" ? ChatMessage.User(content) : ChatMessage.Assistant(content));
                }
            }
        }
        if (messages.Count == 0)
        {
            return Fail("这条分享里没有内容");
        }
        var name = $"{title}（{owner} 分享）";
        var conv = _store.Create(ConversationMode.Chat, name);
        _store.Rename(conv.Id, name);
        _store.AddMessages(conv.Id, messages);
        return new { ok = true, conversationId = conv.Id };
    }

    private async Task<object> Call(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        var url = "api/v1/shares" + (path.Length == 0 ? "" : path.StartsWith('?') ? path : "/" + path);
        var r = await _server.SendShareAsync(method, url, body, ct);
        if (!r.Ok)
        {
            return new { ok = false, status = r.Status, message = r.Error };
        }
        object? data = r.Body;
        // 新建、打开时顺带给界面完整链接（服务器地址员工端知道，服务端不用配）
        if (r.Body is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty("id", out var idProp) && idProp.GetString() is { } sid)
        {
            return new { ok = true, data, link = LinkFor(sid) };
        }
        return new { ok = true, data };
    }

    private static object Fail(string message) => new { ok = false, status = 0, message };
}

/// <summary>传给服务端的一条消息（服务端 share_service.clean_messages 再查一遍）。</summary>
public sealed record SharedMessage(
    [property: System.Text.Json.Serialization.JsonPropertyName("role")] string Role,
    [property: System.Text.Json.Serialization.JsonPropertyName("content")] string Content,
    [property: System.Text.Json.Serialization.JsonPropertyName("at")] string At);
