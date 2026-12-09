using System.Text.Json;
using Flyknit.Core.Commands;
using Flyknit.Core.Gateway;
using Flyknit.Core.Hosting;

namespace Flyknit.Core.Demonstrations;

/// <summary>
/// 录制来源：浏览器（AI 浏览器窗口里注入录制脚本）、桌面程序（UI 自动化事件）。由宿主实现。
/// 只「看」员工的操作并报给 <paramref name="sink"/>，不做任何操作；密码框不取值。
/// </summary>
public interface IDemoCaptureSource
{
    /// <summary>开始录。<paramref name="sink"/> 可能在任意线程被调用。</summary>
    Task StartAsync(Action<DemoEvent> sink, CancellationToken ct);

    Task StopAsync();
}

/// <summary>保存草稿的去处（宿主接到「AI 学会的技能」和「我的快捷指令」）。返回 null 表示成功，否则是给员工看的原因。</summary>
public sealed class DemoSaveTargets
{
    /// <summary>(名字, 一句话说明, SKILL.md 正文) → (保存后的技能名, 出错原因)。</summary>
    public required Func<string, string, string, (string? Name, string? Error)> SaveSkill { get; init; }

    public required Func<SlashCommand, string?> SaveShortcut { get; init; }
}

/// <summary>
/// 演示一遍，AI 学会（docs/demonstrations.md）：员工在浏览器或程序里操作一遍，录下步骤，整理成技能或自己的快捷指令。
///
/// - 安全中心 demonstrations（默认关、锁定）打开后才能录；
/// - 录下来的是给员工审阅的**草稿**：员工可以删步骤、改说明，点保存才落盘；保存的是给 AI 看的做法说明，
///   不会自动回放——AI 照着做时每一步照常确认；
/// - 敏感输入不录（<see cref="DemoPrivacy"/>）：密码框、验证码、卡号、密钥只记「员工自己填」；
/// - 一次最多录 <see cref="MaxDuration"/>，超时自动停。
///
/// 界面方法：demo.status / demo.start / demo.stop / demo.cancel / demo.draft / demo.saveSkill / demo.saveShortcut；
/// 事件：demo.step（新录到一步）、demo.state（开始、停止）。
/// </summary>
public sealed class DemonstrationFeature : IBridgeModule
{
    public static readonly TimeSpan MaxDuration = TimeSpan.FromMinutes(30);
    public static readonly IReadOnlyList<string> SourceNames = new[] { "browser", "desktop" };
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly Func<bool> _allowed;
    private readonly Func<string, IDemoCaptureSource?> _source;
    private readonly Action<object> _post;
    private readonly IChatGateway? _gateway;
    private readonly DemoSaveTargets _save;
    private readonly DemoRecorder _recorder = new();
    private IDemoCaptureSource? _active;
    private DateTime _startedAt;

    public DemonstrationFeature(Func<bool> allowed, Func<string, IDemoCaptureSource?> source, Action<object> post, IChatGateway? gateway, DemoSaveTargets save)
    {
        _allowed = allowed;
        _source = source;
        _post = post;
        _gateway = gateway;
        _save = save;
    }

    public Func<DateTime> Clock { get; init; } = () => DateTime.Now;

    public bool Recording => _recorder.Recording;

    public IReadOnlyCollection<string> Methods { get; } = new[]
    {
        "demo.status", "demo.start", "demo.stop", "demo.cancel", "demo.draft", "demo.saveSkill", "demo.saveShortcut",
    };

    public async Task<object?> HandleAsync(string method, BridgeArgs args, CancellationToken ct)
    {
        if (method == "demo.status")
        {
            return Status();
        }
        // 开关关了：正在录的也停掉，别的一律不做
        if (!_allowed())
        {
            await StopCaptureAsync();
            return new { ok = false, error = "disabled" };
        }
        switch (method)
        {
            case "demo.start":
                return await StartAsync(args.Str("source"), ct);
            case "demo.stop":
                await StopCaptureAsync();
                return new { ok = true, steps = _recorder.Steps, dropped = _recorder.Dropped };
            case "demo.cancel":
                await StopCaptureAsync();
                _recorder.Start("");
                _recorder.Stop();
                return new { ok = true };
            case "demo.draft":
            {
                var steps = ParseSteps(args);
                var lang = args.Str("lang");
                var draft = DemoDraft.Build(steps, args.Str("title"), lang, Clock());
                var polished = args.Bool("polish") && _gateway is not null ? await DemoDraft.PolishAsync(_gateway, draft, lang, ct) : null;
                return new { ok = true, draft = polished is null ? draft : draft with { Body = polished }, polished = polished is not null };
            }
            case "demo.saveSkill":
            {
                var body = args.Str("body");
                var (name, error) = _save.SaveSkill(args.Str("name"), args.Str("description"), body);
                return error is null ? new { ok = true, name, error = (string?)null } : new { ok = false, name = (string?)null, error = (string?)error };
            }
            case "demo.saveShortcut":
            {
                var error = _save.SaveShortcut(new SlashCommand { Name = args.Str("name").Trim().TrimStart('/'), Title = args.Str("title"), Template = args.Str("template") });
                return new { ok = error is null, error };
            }
            default:
                return null;
        }
    }

    private object Status() => new
    {
        allowed = _allowed(),
        recording = _recorder.Recording,
        source = _recorder.Source,
        steps = _recorder.Steps,
        sources = SourceNames.Where(s => _source(s) is not null).ToList(),
    };

    private async Task<object> StartAsync(string sourceName, CancellationToken ct)
    {
        if (_recorder.Recording)
        {
            return new { ok = false, error = "busy" };
        }
        if (!SourceNames.Contains(sourceName) || _source(sourceName) is not { } source)
        {
            return new { ok = false, error = "unavailable" };
        }
        _recorder.Start(sourceName);
        _startedAt = Clock();
        _active = source;
        try
        {
            await source.StartAsync(OnEvent, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _active = null;
            _recorder.Stop();
            return new { ok = false, error = "unavailable", message = ex.Message };
        }
        _post(new { type = "demo.state", recording = true, source = sourceName });
        return new { ok = true };
    }

    /// <summary>捕获端报上来的动作（任意线程）。</summary>
    public void OnEvent(DemoEvent e)
    {
        if (!_recorder.Recording)
        {
            return;
        }
        if (Clock() - _startedAt > MaxDuration || !_allowed())
        {
            _ = StopCaptureAsync();
            return;
        }
        if (_recorder.Add(e) is { } step)
        {
            _post(new { type = "demo.step", step });
        }
    }

    private async Task StopCaptureAsync()
    {
        var wasRecording = _recorder.Recording;
        _recorder.Stop();
        var active = Interlocked.Exchange(ref _active, null);
        if (active is not null)
        {
            try
            {
                await active.StopAsync();
            }
            catch (Exception)
            {
                // 停不下来（窗口已经关了之类）不影响草稿
            }
        }
        if (wasRecording)
        {
            _post(new { type = "demo.state", recording = false });
        }
    }

    /// <summary>
    /// 员工审阅后的步骤（界面传回来，可能删过、改过）。再过一遍：标了敏感的不留内容，
    /// 员工改出来的内容像密钥、卡号的也当敏感。
    /// </summary>
    private static List<DemoStep> ParseSteps(BridgeArgs args)
    {
        if (args.Raw.ValueKind != JsonValueKind.Object || !args.Raw.TryGetProperty("steps", out var raw) || raw.ValueKind != JsonValueKind.Array)
        {
            return new List<DemoStep>();
        }
        var steps = raw.Deserialize<List<DemoStep>>(Json) ?? new List<DemoStep>();
        return steps.Take(DemoRecorder.MaxSteps).Select(s =>
        {
            var sensitive = s.Sensitive || (s.Value is { } v && DemoPrivacy.LooksSecret(v));
            return s with
            {
                Value = sensitive ? null : Clip(s.Value),
                Sensitive = sensitive,
                Label = Clip(s.Label) ?? "",
                Url = DemoPrivacy.CleanUrl(s.Url),
                Title = Clip(s.Title) ?? "",
            };
        }).ToList();
    }

    private static string? Clip(string? text) =>
        text is null ? null : text.Length > DemoRecorder.MaxText ? text[..DemoRecorder.MaxText] : text;
}
