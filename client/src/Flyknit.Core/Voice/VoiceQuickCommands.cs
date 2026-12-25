using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Flyknit.Core.Agent;
using Flyknit.Core.Agent.Extensions;
using Flyknit.Core.Chat;
using Flyknit.Core.Desktop;
using Flyknit.Core.Gateway;
using Flyknit.Core.Storage;

namespace Flyknit.Core.Voice;

/// <summary>语音快捷命令的种类。</summary>
public enum QuickCommandKind
{
    /// <summary>打开程序（open_app）。</summary>
    Open,

    /// <summary>点当前窗口里的一个控件（desktop_click）。</summary>
    Click,

    /// <summary>滚动当前窗口（desktop_scroll）。</summary>
    Scroll,
}

/// <summary>认出来的一句快捷命令。Target：程序名 / 控件名 / 滚动方向（up、down）。Language：zh / vi / en，回话用。</summary>
public sealed record QuickCommand(QuickCommandKind Kind, string Target, string Language);

/// <summary>
/// 「一句话办」的本机快捷命令（docs/voice-chat.md 第三期）：语音对话里很短的一句「打开 ERP」「点保存」「往下翻」，
/// 不问模型、直接给出对应的工具调用，省掉一次模型往返。
/// <para>
/// 只是替模型「说」出这个工具调用：调用照样过办事循环的全部闸门（禁止规则、分级、权限、白名单、确认、审计），
/// 「点保存」照样先问员工；做成了回一句固定的话，没做成（拦下、员工拒绝、出错、找不到控件）就交还给模型接着办。
/// 认不准就不认：句子长、带「然后 / 再」、点的名字在窗口里不是正好一个，一律交给模型。
/// </para>
/// </summary>
public static class QuickCommands
{
    /// <summary>整句（规整以后）超过这么长就不当快捷命令：长句多半带条件、要模型理解。</summary>
    public const int MaxLength = 24;

    /// <summary>程序名、控件名最长几个字。</summary>
    public const int MaxTarget = 20;

    // 句子里有这些就是几件事连着说，交给模型
    private static readonly string[] Compound =
    {
        "然后", "再", "并且", "并", "接着", "之后", "以后", "如果", "和", "、",
        " rồi ", " và ", " sau đó ", " nếu ",
        " then ", " and ", " after ", " if ",
    };

    private static readonly (Regex Pattern, QuickCommandKind Kind, string Language)[] Patterns =
    {
        // 中文：打开 / 启动 / 点 / 点击 / 按
        (new Regex(@"^(?:请|帮我|麻烦|给我)?(?:打开|启动|开一下|打开一下)(.+)$"), QuickCommandKind.Open, "zh"),
        (new Regex(@"^(?:请|帮我|麻烦|给我)?(?:点击|点一下|点|按一下|按下|按)(.+)$"), QuickCommandKind.Click, "zh"),
        // 越南语
        (new Regex(@"^(?:hãy |giúp tôi )?(?:mở|khởi động) (.+)$"), QuickCommandKind.Open, "vi"),
        (new Regex(@"^(?:hãy |giúp tôi )?(?:bấm vào|nhấn vào|nhấp vào|bấm|nhấn|nhấp) (.+)$"), QuickCommandKind.Click, "vi"),
        // 英语
        (new Regex(@"^(?:please )?(?:open|launch|start) (.+)$"), QuickCommandKind.Open, "en"),
        (new Regex(@"^(?:please )?(?:click on|click|press|tap) (.+)$"), QuickCommandKind.Click, "en"),
    };

    private static readonly Dictionary<string, (string Direction, string Language)> Scrolls = new()
    {
        ["往下翻"] = ("down", "zh"), ["向下翻"] = ("down", "zh"), ["下翻"] = ("down", "zh"), ["往下滚"] = ("down", "zh"),
        ["向下滚动"] = ("down", "zh"), ["往下滚动"] = ("down", "zh"), ["下一页"] = ("down", "zh"), ["往下翻一页"] = ("down", "zh"), ["往下翻一下"] = ("down", "zh"),
        ["往上翻"] = ("up", "zh"), ["向上翻"] = ("up", "zh"), ["上翻"] = ("up", "zh"), ["往上滚"] = ("up", "zh"),
        ["向上滚动"] = ("up", "zh"), ["往上滚动"] = ("up", "zh"), ["上一页"] = ("up", "zh"), ["往上翻一页"] = ("up", "zh"), ["往上翻一下"] = ("up", "zh"),
        ["cuộn xuống"] = ("down", "vi"), ["kéo xuống"] = ("down", "vi"), ["trang sau"] = ("down", "vi"),
        ["cuộn lên"] = ("up", "vi"), ["kéo lên"] = ("up", "vi"), ["trang trước"] = ("up", "vi"),
        ["scroll down"] = ("down", "en"), ["page down"] = ("down", "en"), ["next page"] = ("down", "en"),
        ["scroll up"] = ("up", "en"), ["page up"] = ("up", "en"), ["previous page"] = ("up", "en"),
    };

    // 目标后面可以去掉的字：「点保存按钮」「打开 ERP 吧」
    private static readonly string[] TargetTrailing = { "按钮", "这个按钮", "那个按钮", "吧", "一下", "啊", "呀", "button", "please", "nhé", "nha", "giúp tôi" };
    private static readonly string[] TargetLeading = { "nút ", "the ", "a ", "一下" };

    /// <summary>认一句话；不是快捷命令返回 null。</summary>
    public static QuickCommand? Parse(string? text)
    {
        var s = VoiceIntent.Normalize(text);
        if (s.Length == 0 || s.Length > MaxLength)
        {
            return null;
        }
        if (Compound.Any(c => (" " + s + " ").Contains(c, StringComparison.Ordinal)))
        {
            return null;
        }
        if (Scrolls.TryGetValue(s, out var scroll))
        {
            return new QuickCommand(QuickCommandKind.Scroll, scroll.Direction, scroll.Language);
        }
        foreach (var (pattern, kind, language) in Patterns)
        {
            var m = pattern.Match(s);
            if (!m.Success)
            {
                continue;
            }
            var target = CleanTarget(m.Groups[1].Value);
            if (target.Length == 0 || target.Length > MaxTarget)
            {
                return null;
            }
            return new QuickCommand(kind, target, language);
        }
        return null;
    }

    private static string CleanTarget(string target)
    {
        target = target.Trim();
        foreach (var w in TargetLeading)
        {
            if (target.Length > w.Length && target.StartsWith(w, StringComparison.Ordinal))
            {
                target = target[w.Length..].Trim();
            }
        }
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var w in TargetTrailing.OrderByDescending(x => x.Length))
            {
                if (target.Length > w.Length && target.EndsWith(w, StringComparison.Ordinal))
                {
                    target = target[..^w.Length].Trim();
                    changed = true;
                    break;
                }
            }
        }
        return target;
    }

    /// <summary>
    /// 换成工具调用。点击要在上一次读到的窗口里找名字正好相同（规整以后）、能点的控件，而且只能有一个；
    /// 找不到、有好几个、是密码框，返回 null（交给模型去读窗口、看图）。
    /// </summary>
    public static ToolCall? ToCall(QuickCommand command, DesktopSnapshot? snapshot)
    {
        var id = "quick_" + Guid.NewGuid().ToString("N")[..12];
        switch (command.Kind)
        {
            case QuickCommandKind.Open:
                return new ToolCall(id, "open_app", JsonSerializer.Serialize(new { name = command.Target }));
            case QuickCommandKind.Scroll:
                return snapshot is null ? null : new ToolCall(id, "desktop_scroll", JsonSerializer.Serialize(new { index = 0, direction = command.Target, amount = 1 }));
            case QuickCommandKind.Click:
                if (snapshot is null)
                {
                    return null;
                }
                var want = VoiceIntent.Normalize(command.Target);
                var hits = snapshot.Elements
                    .Where(e => e.Enabled && !e.IsPassword && VoiceIntent.Normalize(e.Name) == want)
                    .Take(2)
                    .ToList();
                return hits.Count == 1 ? new ToolCall(id, "desktop_click", JsonSerializer.Serialize(new { index = hits[0].Index })) : null;
            default:
                return null;
        }
    }

    /// <summary>做成了回的一句话（要念出来，越短越好）。</summary>
    public static string DoneText(QuickCommand command) => (command.Kind, command.Language) switch
    {
        (QuickCommandKind.Open, "vi") => $"Đã mở {command.Target}.",
        (QuickCommandKind.Open, "en") => $"Opened {command.Target}.",
        (QuickCommandKind.Open, _) => $"好了，打开了「{command.Target}」。",
        (QuickCommandKind.Click, "vi") => $"Đã bấm \"{command.Target}\".",
        (QuickCommandKind.Click, "en") => $"Clicked \"{command.Target}\".",
        (QuickCommandKind.Click, _) => $"好了，点了「{command.Target}」。",
        (QuickCommandKind.Scroll, "vi") => command.Target == "up" ? "Đã cuộn lên." : "Đã cuộn xuống.",
        (QuickCommandKind.Scroll, "en") => command.Target == "up" ? "Scrolled up." : "Scrolled down.",
        _ => command.Target == "up" ? "好了，往上翻了。" : "好了，往下翻了。",
    };
}

/// <summary>
/// 替模型给出快捷命令的那一个工具调用：第一次问模型时直接回这个调用（这一轮的工具表里没有这个工具就照常问模型）；
/// 工具做成了，下一次问模型时回一句固定的话、这一轮结束；没做成就从那以后全部照常问模型。
/// </summary>
public sealed class QuickCommandGateway : IChatGateway
{
    private readonly IChatGateway _inner;
    private readonly QuickCommand _command;
    private readonly Func<DesktopSnapshot?> _snapshot;
    private ToolCall? _call;
    private int _calls;
    private bool _handedOver;
    private bool _done;

    public QuickCommandGateway(IChatGateway inner, QuickCommand command, Func<DesktopSnapshot?> snapshot)
    {
        _inner = inner;
        _command = command;
        _snapshot = snapshot;
    }

    /// <summary>这一轮有没有用快捷命令（测试、日志用）。</summary>
    public bool Used => _call is not null && !_handedOver;

    public Task<ChatTurn> CompleteAsync(ChatRequest request, IStreamSink? sink, CancellationToken ct)
    {
        _calls++;
        if (_handedOver || _done)
        {
            return _inner.CompleteAsync(request, sink, ct);
        }
        if (_calls == 1)
        {
            _call = QuickCommands.ToCall(_command, SafeSnapshot());
            if (_call is null || !Offers(request.Tools, _call.Name))
            {
                _handedOver = true;
                _call = null;
                return _inner.CompleteAsync(request, sink, ct);
            }
            return Task.FromResult(new ChatTurn { ToolCalls = new[] { _call }, ModelName = "quick", FinishReason = "tool_calls" });
        }
        var result = request.Messages.LastOrDefault(m => m.Role == ChatRole.Tool && m.ToolCallId == _call?.Id);
        if (_calls == 2 && result is { Failed: false })
        {
            _done = true;
            var text = QuickCommands.DoneText(_command);
            sink?.OnContent(text); // 和模型一样流给界面：语音浮层边收边念
            return Task.FromResult(new ChatTurn { Content = text, ModelName = "quick", FinishReason = "stop" });
        }
        _handedOver = true;
        // 没做成（或循环要别的回答，比如收尾总结）：交还给模型，它看得到结果，接着办或说明原因
        return _inner.CompleteAsync(request, sink, ct);
    }

    private DesktopSnapshot? SafeSnapshot()
    {
        try
        {
            return _snapshot();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static bool Offers(JsonArray? tools, string name) =>
        tools?.Any(t => t?["function"]?["name"]?.GetValue<string>() == name || t?["name"]?.GetValue<string>() == name) == true;
}

/// <summary>
/// 运行扩展：只在正在语音对话的那个「办事」对话、员工刚说的这一句、员工在场时出场；认出快捷命令就给这一轮的网关包一层。
/// 不加工具、不改权限、不改确认。
/// </summary>
public sealed class VoiceQuickCommandExtension : IRunExtension<RunScope>
{
    public const string ExtensionId = "voice-quick";

    private readonly Func<string?> _voiceConversation;
    private readonly Func<Conversation, IDesktopDriver?> _driverFor;

    /// <param name="voiceConversation">正在语音对话的对话 id（没在语音对话为 null）。</param>
    /// <param name="driverFor">这个对话的电脑操作驱动（没开电脑操作为 null：点击、滚动交给模型，打开程序照样能用）。</param>
    public VoiceQuickCommandExtension(Func<string?> voiceConversation, Func<Conversation, IDesktopDriver?> driverFor)
    {
        _voiceConversation = voiceConversation;
        _driverFor = driverFor;
    }

    public string Id => ExtensionId;

    public IReadOnlyCollection<string> Excludes => Array.Empty<string>();

    public ValueTask<RunContribution?> PrepareAsync(RunScope scope, CancellationToken ct)
    {
        if (scope.Unattended || !scope.NewUserMessage || scope.Conversation.Mode != ConversationMode.Agent
            || scope.Conversation.Id != _voiceConversation() || QuickCommands.Parse(scope.Query) is not { } command)
        {
            return ValueTask.FromResult<RunContribution?>(null);
        }
        var conv = scope.Conversation;
        return ValueTask.FromResult<RunContribution?>(new RunContribution
        {
            WrapGateway = inner => new QuickCommandGateway(inner, command, () => _driverFor(conv)?.Last),
        });
    }
}
