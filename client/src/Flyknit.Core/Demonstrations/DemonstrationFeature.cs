using System.Text.Json;
using System.Text.RegularExpressions;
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

    /// <summary>暂停 / 继续（录制状态不变）。捕获端可以借此不再报、不再闪提示；不实现也行，暂停时 Core 不收。</summary>
    Task SetPausedAsync(bool paused) => Task.CompletedTask;
}

/// <summary>保存草稿的去处（宿主接到「AI 学会的技能」和「我的快捷指令」）。返回 null 表示成功，否则是给员工看的原因。</summary>
public sealed class DemoSaveTargets
{
    /// <summary>(名字, 一句话说明, SKILL.md 正文) → (保存后的技能名, 出错原因)。</summary>
    public required Func<string, string, string, (string? Name, string? Error)> SaveSkill { get; init; }

    public required Func<SlashCommand, string?> SaveShortcut { get; init; }
}

/// <summary>
/// 录制时给员工看的提示（宿主实现）：框住正在操作的窗口、屏幕上的浮动控制条（录制中 / 已暂停、用时、步数、
/// 刚记下的那一步，暂停 / 撤销 / 完成 / 放弃）、记下一步时在那个控件上闪一下。
/// 只是「让员工知道在录」，不参与判断录什么；方法可能在任意线程被调用，宿主自己切到界面线程。
/// </summary>
public interface IDemoIndicator
{
    /// <summary>
    /// 开始前倒数（桌面程序：给员工几秒切到要操作的程序，FlyknitBuddy 自己让开）。
    /// 员工在倒数时点了「取消」返回 false。
    /// </summary>
    Task<bool> CountdownAsync(DemoIndicatorState state, CancellationToken ct);

    /// <summary>显示或刷新（开始、暂停 / 继续、步数变了）。</summary>
    void Update(DemoIndicatorState state);

    /// <summary>新记下（或更新）了一步；<paramref name="bounds"/> 是控件在屏幕上的位置（有的话闪一下）。</summary>
    void StepRecorded(DemoStep step, DemoBounds? bounds);

    /// <summary>录制结束：收起。</summary>
    void Hide();
}

/// <summary>提示上显示的状态。</summary>
public sealed record DemoIndicatorState(string Source, string Title, bool Paused, DateTime StartedAt, DateTime Deadline, int Count, DemoStep? Last);

/// <summary>
/// 演示一遍，AI 学会（docs/demonstrations.md）：员工在浏览器或程序里操作一遍，录下步骤，整理成技能或自己的快捷指令。
///
/// - 安全中心 demonstrations（默认关、锁定）打开后才能录；
/// - 录下来的是给员工审阅的**草稿**：员工可以删步骤、改说明，点保存才落盘；保存的是给 AI 看的做法说明，
///   不会自动回放——AI 照着做时每一步照常确认；
/// - 敏感输入不录（<see cref="DemoPrivacy"/>）：密码框、验证码、卡号、密钥只记「员工自己填」；
/// - 录的时候屏幕上一直有提示（<see cref="IDemoIndicator"/>）：框住正在录的窗口、浮动控制条，员工随时能暂停、撤销上一步、完成；
/// - 一次最多录 <see cref="MaxDuration"/>，到时间自动停（没有动作也会停）。
///
/// 界面方法：demo.status / start / stop / cancel / pause / undo / draft / saveSkill / saveShortcut；
/// 事件：demo.step（新录到一步）、demo.removed（撤销了一步）、demo.state（开始、暂停、停止及原因）。
/// </summary>
public sealed class DemonstrationFeature : IBridgeModule, IDisposable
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
    private readonly object _gate = new();
    private IDemoCaptureSource? _active;
    private DateTime _startedAt;
    private string _title = "";
    private bool _starting;
    private Timer? _timer;

    public DemonstrationFeature(Func<bool> allowed, Func<string, IDemoCaptureSource?> source, Action<object> post, IChatGateway? gateway, DemoSaveTargets save)
    {
        _allowed = allowed;
        _source = source;
        _post = post;
        _gateway = gateway;
        _save = save;
    }

    public Func<DateTime> Clock { get; init; } = () => DateTime.Now;

    /// <summary>录制提示（宿主的框线和浮动控制条）。没有时只在 FlyknitBuddy 窗口里显示步骤。</summary>
    public IDemoIndicator? Indicator { get; init; }

    public bool Recording => _recorder.Recording;

    public bool Paused => _recorder.Paused;

    public IReadOnlyCollection<string> Methods { get; } = new[]
    {
        "demo.status", "demo.start", "demo.stop", "demo.cancel", "demo.pause", "demo.undo", "demo.draft", "demo.saveSkill", "demo.saveShortcut",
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
            await StopCaptureAsync("disabled");
            return new { ok = false, error = "disabled" };
        }
        switch (method)
        {
            case "demo.start":
                return await StartAsync(args.Str("source"), args.Str("title"), ct);
            case "demo.stop":
                await StopCaptureAsync("finished");
                return new { ok = true, steps = _recorder.Steps, dropped = _recorder.Dropped };
            case "demo.cancel":
                await DiscardAsync();
                return new { ok = true };
            case "demo.pause":
                return new { ok = await PauseAsync(args.Bool("paused")), paused = _recorder.Paused };
            case "demo.undo":
                return new { ok = true, removed = await UndoAsync() };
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
        paused = _recorder.Paused,
        source = _recorder.Source,
        title = _title,
        elapsedSeconds = _recorder.Recording ? (int)Math.Max(0, (Clock() - _startedAt).TotalSeconds) : 0,
        maxSeconds = (int)MaxDuration.TotalSeconds,
        steps = _recorder.Steps,
        sources = SourceNames.Where(s => _source(s) is not null).ToList(),
    };

    private DemoIndicatorState IndicatorState() =>
        new(_recorder.Source, _title, _recorder.Paused, _startedAt, _startedAt + MaxDuration, _recorder.Count, _recorder.Steps.LastOrDefault());

    private object StateEvent(string? reason = null) => new
    {
        type = "demo.state",
        recording = _recorder.Recording,
        paused = _recorder.Paused,
        source = _recorder.Source,
        title = _title,
        reason,
    };

    private async Task<object> StartAsync(string sourceName, string title, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_recorder.Recording || _starting)
            {
                return new { ok = false, error = "busy" };
            }
            _starting = true;
        }
        try
        {
            if (!SourceNames.Contains(sourceName) || _source(sourceName) is not { } source)
            {
                return new { ok = false, error = "unavailable" };
            }
            var oneLine = Regex.Replace(title ?? "", @"\s+", " ").Trim();
            _title = oneLine.Length > 60 ? oneLine[..60] : oneLine;
            var now = Clock();
            // 桌面程序：先倒数几秒，让员工切到要操作的程序（倒数时的点击不录）
            if (sourceName == "desktop" && Indicator is { } indicator)
            {
                var go = await Safe(() => indicator.CountdownAsync(new DemoIndicatorState(sourceName, _title, false, now, now + MaxDuration, 0, null), ct), true);
                if (!go)
                {
                    return new { ok = false, error = "cancelled" };
                }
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
                Safe(() => Indicator?.Hide());
                return new { ok = false, error = "unavailable", message = ex.Message };
            }
            _timer = new Timer(_ => _ = TickAsync(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
            Safe(() => Indicator?.Update(IndicatorState()));
            _post(StateEvent());
            return new { ok = true };
        }
        finally
        {
            lock (_gate)
            {
                _starting = false;
            }
        }
    }

    /// <summary>每秒检查一次：到时间了、IT 关了开关就停（员工一直没动作时也会停）。</summary>
    public async Task TickAsync()
    {
        if (!_recorder.Recording)
        {
            return;
        }
        if (Clock() - _startedAt > MaxDuration)
        {
            await StopCaptureAsync("timeout");
        }
        else if (!_allowed())
        {
            await StopCaptureAsync("disabled");
        }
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
            _ = StopCaptureAsync(_allowed() ? "timeout" : "disabled");
            return;
        }
        if (_recorder.Add(e) is { } step)
        {
            _post(new { type = "demo.step", step });
            Safe(() =>
            {
                // 先刷新步数，再闪一下（闪框上写「第 N 步」）
                Indicator?.Update(IndicatorState());
                Indicator?.StepRecorded(step, e.Bounds is { IsEmpty: false } b ? b : null);
            });
        }
    }

    /// <summary>暂停 / 继续（界面按钮、浮动控制条）。暂停时什么都不记。</summary>
    public async Task<bool> PauseAsync(bool paused)
    {
        if (!_recorder.SetPaused(paused))
        {
            return false;
        }
        if (_active is { } active)
        {
            await Safe(async () =>
            {
                await active.SetPausedAsync(paused);
                return true;
            }, false);
        }
        Safe(() => Indicator?.Update(IndicatorState()));
        _post(StateEvent());
        return true;
    }

    /// <summary>撤销上一步（点错了、走了弯路）。返回去掉的那一步的编号。</summary>
    public Task<int?> UndoAsync()
    {
        if (!_recorder.Recording || _recorder.Undo() is not { } id)
        {
            return Task.FromResult<int?>(null);
        }
        _post(new { type = "demo.removed", id });
        Safe(() => Indicator?.Update(IndicatorState()));
        return Task.FromResult<int?>(id);
    }

    /// <summary>完成：停止录制，步骤留着给员工审阅（界面收到 demo.state 后取步骤）。</summary>
    public Task FinishAsync() => StopCaptureAsync("finished");

    /// <summary>放弃：停止并清掉录下的步骤。</summary>
    public async Task DiscardAsync()
    {
        await StopCaptureAsync("discarded");
        _recorder.Start("");
        _recorder.Stop();
    }

    private async Task StopCaptureAsync(string reason)
    {
        var wasRecording = _recorder.Recording;
        _recorder.Stop();
        Interlocked.Exchange(ref _timer, null)?.Dispose();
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
            Safe(() => Indicator?.Hide());
            _post(StateEvent(reason));
        }
    }

    public void Dispose() => Interlocked.Exchange(ref _timer, null)?.Dispose();

    /// <summary>提示出错只是看不到提示，不能影响录制本身。</summary>
    private static void Safe(Action action)
    {
        try
        {
            action();
        }
        catch (Exception)
        {
        }
    }

    private static async Task<T> Safe<T>(Func<Task<T>> action, T fallback)
    {
        try
        {
            return await action();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return fallback;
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
        return steps.Take(DemoRecorder.MaxSteps)
            // 员工自己加的说明：像密钥的不留，空的不留
            .Where(s => s.Kind != "note" || (s.Label.Trim().Length > 0 && !DemoPrivacy.LooksSecret(s.Label)))
            .Select(s =>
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
