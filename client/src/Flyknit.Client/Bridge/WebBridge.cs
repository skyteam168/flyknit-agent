using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
#if MACOS
// Mac 外壳（Flyknit.Mac）：同名的 WebView / Dispatcher 兼容层，桥接代码一行不改（见 Flyknit.Mac/Mac/Compat）
using Flyknit.Client.Mac.Compat;
#else
using System.Windows.Threading;
#endif
using Flyknit.Client.Services;
using Flyknit.Core.Agent;
using Flyknit.Core.Storage;
using Flyknit.Core.Library;
#if !MACOS
using Microsoft.Web.WebView2.Core;
#endif

namespace Flyknit.Client.Bridge;

/// <summary>
/// WebView2 页面与宿主之间的消息通道，协议见 client/web/src/bridge.ts。
/// 同时负责把“需要用户确认”的请求转给页面并等待结果。
/// </summary>
public sealed partial class WebBridge : IHostEvents, IConfirmationHandler, IBatchConfirmationHandler, Flyknit.Core.Tools.IQuestionHandler
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly CoreWebView2 _web;
    private readonly Dispatcher _dispatcher;
    private readonly AgentHost _host;
    private readonly AppSettings _settings;
    private readonly IWindowActions _window;

    /// <summary>最近一次网络检测（设置 → 网络 再打开时直接显示，不用重测）。</summary>
    private (Flyknit.Core.Diagnostics.NetworkReport Report, string Path)? _lastNetwork;
    private readonly ConcurrentDictionary<string, PendingConfirm> _confirms = new();

    /// <summary>合并卡上逐项的回答（docs/approval-p0.md 第 7 节）：请求 ID → 调用 ID → 选择。</summary>
    private readonly ConcurrentDictionary<string, TaskCompletionSource<Dictionary<string, ConfirmChoice>>> _batches = new();
    private readonly ConcurrentDictionary<string, PendingQuestion> _questions = new();

    /// <summary>界面当前打开的任务。用户在看别的任务时，这个任务的通知照常弹。</summary>
    public string? ActiveConversationId { get; private set; }

    /// <summary>按文件类型分派的预览实现。加一种格式只要注册一个 Provider。</summary>
    private readonly Flyknit.Core.Preview.PreviewRegistry _preview = Flyknit.Core.Preview.PreviewRegistry.CreateDefault();

    /// <summary>语音输入。录音在本机，转写在服务端。</summary>
    private readonly SpeechService _speech;

    /// <summary>等待用户确认的数量变化（悬浮球提示用）。</summary>
    public event Action<int>? PendingConfirmsChanged;

    /// <summary>界面已经调过 app.init：这之后发的事件界面都收得到。</summary>
    public bool UiReady { get; private set; }

    /// <summary>新的确认请求（宿主据此弹出系统通知或闪烁窗口）。</summary>
    public event Action<PendingConfirm>? ConfirmRequested;

    /// <summary>确认请求已结束（已回答、取消或超时），对应的系统通知应撤下。</summary>
    public event Action<PendingConfirm>? ConfirmClosed;

    /// <summary>AI 用选项向员工提问（参数是对话 ID）。宿主据此提醒员工回来回答。</summary>
    public event Action<string>? QuestionRequested;

    /// <summary>等员工处理的数量：确认 + 提问（悬浮球角标）。</summary>
    private int WaitingCount => _confirms.Count + _questions.Count;

    public WebBridge(CoreWebView2 web, Dispatcher dispatcher, AgentHost host, AppSettings settings, IWindowActions window)
    {
        _web = web;
        _dispatcher = dispatcher;
        _host = host;
        _settings = settings;
        _window = window;
        _web.WebMessageReceived += OnMessage;
        _host.AttachUi(this, this);
        // 项目参考文件夹：只弹选文件夹，不把它加进工作区
        _host.Projects.PickFolder = _window.PickFolder;
        // 迁移包：保存到哪、选哪个文件
        _host.Migration.PickSaveFile = name => _window.PickSaveFile(name, "FlyknitBuddy 迁移包|*.fkmig");
        _host.Migration.PickOpenFile = () => _window.PickFiles("FlyknitBuddy 迁移包|*.fkmig").FirstOrDefault();
        // 分享图片：截界面上的长图、保存到哪、复制到剪贴板
        _host.Shares.CapturePage = _window.CapturePageAsync;
        _host.Shares.PickSaveImage = name => _window.PickSaveFile(name, "PNG 图片 (*.png)|*.png");
        // 录音纪要导出 Word / TXT：保存到哪
        if (_host.Meetings is { } meetings)
        {
            meetings.PickSaveFile = _window.PickSaveFile;
        }
        _host.Shares.CopyImage = _window.CopyPng;
        _host.Scheduler.Changed += () => Post(new { type = "schedules.changed" });
        _host.Library.Changed += () => Post(new { type = "library.changed" });
        // 任务开始 / 结束 / 换了一步 / 暂停：任务中心跟着刷新（界面只在任务中心打开时才去取）
        _host.RunStatusChanged += () => Post(new { type = "runs.changed" });
        _host.Updater.Changed += state => Post(UpdateEvent(state));
        _speech = new SpeechService(_host.Server);
        // 录音时把响度和时长推给界面画动效。回调在音频线程上，Post 内部会切回 UI 线程
        _speech.Tick += (level, elapsed) => Post(new
        {
            type = "speech.tick",
            level,
            elapsedMs = (long)elapsed.TotalMilliseconds,
            maxMs = (long)Flyknit.Core.Speech.RecordingLimits.MaxDuration.TotalMilliseconds,
        });
        _speech.AutoStopped += () => Post(new { type = "speech.autoStop" });
        _host.StatusChanged += () => Post(new
        {
            type = "app.status",
            connected = _host.Connected,
            serverMessage = _host.ServerMessage,
            modelName = _host.ModelName,
            department = _host.Department,
            owner = _host.Owner,
            // IT 在安全中心改了配置，客户端长轮询一两秒内就拿到；界面上跟着变的几项也要一起推过去，
            // 不然要重启客户端才看得到（比如关了工作区隔离，「完全权限」还是锁着）
            sandboxed = _host.Security.On(Flyknit.Core.Security.SecuritySettings.Sandbox),
            notifications = _settings.EnableNotifications,
            notificationSound = _host.NotificationSoundChoice(),
            soundEvents = new { done = _settings.SoundOnDone, attention = _settings.SoundOnAttention, failed = _settings.SoundOnFailed },
            notificationsLocked = _host.Security.Get(Flyknit.Core.Security.SecuritySettings.Notifications)?.Locked ?? false,
            soundLocked = _host.Security.Get(Flyknit.Core.Security.SecuritySettings.NotificationSound)?.Locked ?? false,
            keepAwakeAllowed = _host.KeepAwakeAllowed,
            keepScreenAllowed = _host.KeepScreenOnAllowed,
            contextDetails = _host.Security.On(Flyknit.Core.Security.SecuritySettings.ContextDetails, fallback: true),
            longTasks = _host.Security.On(Flyknit.Core.Security.SecuritySettings.LongTasks, fallback: true),
            developerTools = _host.Security.On(Flyknit.Core.Security.SecuritySettings.DeveloperTools, fallback: false),
            routerSplit = _host.RouterSplitOn,
            teams = _host.Teams.On,
            teamCreate = _host.Teams.CreateOn,
            teamMaxMembers = _host.Teams.MaxMembers,
            sandboxTasks = _host.SandboxSwitchOn,
            webSearchEnabled = _host.WebSearchEnabled,
            deepThinking = _settings.DeepThinking,
            webSearch = _settings.WebSearch,
        });
    }

    /// <summary>任务中心：正在跑的、上次没跑完的、最近跑完的。</summary>
    private async Task<object> RunsListAsync()
    {
        var recent = await Task.Run(() => _host.Store.RecentRuns(30));
        return new
        {
            running = _host.RunSnapshots().Select(r => new
            {
                conversationId = r.ConversationId,
                title = r.Title,
                step = r.Step,
                done = r.Done,
                total = r.Total,
                paused = r.Paused,
                startedAt = r.StartedAt.ToString("O"),
                remote = r.Remote,
            }).ToList(),
            interrupted = _host.InterruptedRuns().Select(r => new
            {
                conversationId = r.ConversationId,
                title = r.Title,
                startedAt = r.StartedAt.ToString("O"),
                origin = r.Origin,
                stage = r.Stage,
            }).ToList(),
            recent = recent.Select(r => new
            {
                conversationId = r.ConversationId,
                title = r.Title,
                stopReason = r.StopReason,
                steps = r.Steps,
                toolCalls = r.ToolCalls,
                finishedAt = r.FinishedAt.ToString("O"),
            }).ToList(),
        };
    }

    /// <summary>安全中心要显示的全部条目。锁住的也要显示——让用户看见自己被什么规则管着。</summary>
    private static object UpdateEvent(Services.UpdateState state) => new
    {
        type = "update.state",
        stage = state.Stage.ToString().ToLowerInvariant(),
        version = state.Version,
        notes = state.Notes,
        progress = state.Progress,
        message = state.Message,
    };

    private static object UpdateInfo(Services.UpdateState state) => new
    {
        stage = state.Stage.ToString().ToLowerInvariant(),
        version = state.Version,
        notes = state.Notes,
        progress = state.Progress,
        message = state.Message,
    };

    private object SecurityList() => _host.Security.Items
        .Select(kv => new
        {
            key = kv.Key,
            value = kv.Value.Value,
            locked = kv.Value.Locked,
            kind = kv.Value.Kind,
            title = kv.Value.Title,
            risk = kv.Value.Risk,
            min = kv.Value.Min,
            max = kv.Value.Max,
        })
        .ToList();

    /// <summary>改一项安全设置：锁住的拒绝，改成功了立即生效并写一条配置变更。返回 null 表示成功，否则是原因。</summary>
    private string? SetSecurityValue(string key, object value)
    {
        var before = _host.Security.Get(key) is { } old ? SecurityValueText(old) : "";
        if (!_host.Security.TrySet(key, value, out var why))
        {
            return why;
        }
        _settings.SecurityChoices = _host.Security.LocalChanges();
        _settings.Save();
        _host.RefreshSecurity();
        if (_host.Security.Get(key) is { } changed && SecurityValueText(changed) != before)
        {
            _host.RecordSettingChange(key, changed.Title, before, SecurityValueText(changed));
        }
        return null;
    }

    private static string SecurityValueText(Flyknit.Core.Security.SecurityItem item) =>
        item.Kind == "int" ? item.AsInt(0).ToString() : item.AsBool() ? "开启" : "关闭";

    // ---------- 宿主 → 页面 ----------

    public void Post(object evt)
    {
        if (evt is StreamDelta delta)
        {
            Enqueue(delta); // 字块先放着：同一段连着来的合成一条再发
            return;
        }
        Send(new { kind = "event", @event = evt });
    }

    private void Send(object message, CoreWebView2? to = null) => Enqueue(new Outgoing(JsonSerializer.Serialize(message, Json), to));

    // ---------- 额外的界面窗口（面板拆成独立窗口，task.md B5） ----------
    // 同一个宿主、同一份对话：拆出去的窗口也是这套界面，只是只显示右侧面板。
    // 它发来的请求照常走 OnMessage（来源检查、同一套处理），回复只发回它自己；事件两边都发。
    private readonly List<CoreWebView2> _extraViews = new();

    /// <summary>接上一个额外的界面窗口（在界面线程上调）。</summary>
    public void AttachView(CoreWebView2 view)
    {
        if (_extraViews.Contains(view))
        {
            return;
        }
        view.WebMessageReceived += OnMessage;
        _extraViews.Add(view);
    }

    /// <summary>窗口关了：不再给它发东西（在界面线程上调）。</summary>
    public void DetachView(CoreWebView2 view)
    {
        view.WebMessageReceived -= OnMessage;
        _extraViews.Remove(view);
    }

    /// <summary>发给某一个窗口的回复（To = null 时是发给所有窗口的事件）。</summary>
    private sealed record Outgoing(string Json, CoreWebView2? To);

    // ---------- 发件箱 ----------
    // 原来每条消息一个 BeginInvoke（Normal 优先级，比鼠标键盘输入高）。深度思考时模型几个字一条，
    // 界面线程的队列被推送塞满，点「停止」要排很久才轮到——看起来就是点了没反应。
    // 现在所有消息进同一个队列（顺序不变），只排一个 Background 优先级的任务一次推完：
    // 输入、重绘、界面发来的请求先处理；连着的同类字块合成一条，推送次数少几十倍。
    private readonly object _outboxGate = new();
    private readonly List<object> _outbox = new(); // 序列化好的 Outgoing，或者还在攒的 StreamDelta
    private bool _flushScheduled;

    private void Enqueue(object item)
    {
        lock (_outboxGate)
        {
            if (item is StreamDelta d && _outbox.Count > 0 && _outbox[^1] is StreamDelta last
                && last.type == d.type && last.conversationId == d.conversationId)
            {
                _outbox[^1] = last with { text = last.text + d.text };
            }
            else
            {
                _outbox.Add(item);
            }
            if (_flushScheduled)
            {
                return;
            }
            _flushScheduled = true;
        }
        _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(Flush));
    }

    private void Flush()
    {
        object[] items;
        lock (_outboxGate)
        {
            items = _outbox.ToArray();
            _outbox.Clear();
            _flushScheduled = false;
        }
        foreach (var item in items)
        {
            var target = (item as Outgoing)?.To;
            var json = (item as Outgoing)?.Json ?? JsonSerializer.Serialize(new { kind = "event", @event = item }, Json);
            if (target is not null)
            {
                PostTo(target, json);
                continue;
            }
            PostTo(_web, json);
            foreach (var view in _extraViews.ToArray())
            {
                PostTo(view, json);
            }
        }
    }

    private static void PostTo(CoreWebView2 view, string json)
    {
        try
        {
            view.PostWebMessageAsJson(json);
        }
        catch (Exception ex)
        {
            Log.Warn("PostWebMessage 失败", ex);
        }
    }

    // ---------- 确认 ----------

    public async Task<ConfirmChoice> ConfirmAsync(ConfirmRequest request, CancellationToken ct)
    {
        var pending = new PendingConfirm
        {
            RequestId = Guid.NewGuid().ToString("N"),
            ConversationId = request.ConversationId,
            CallId = request.Call.Id,
            ToolName = request.Call.Name,
            Detail = ToolDetail.From(request.Call.ArgumentsJson) is { Length: > 0 } d ? d : request.Summary,
            Rationale = request.Rationale,
            Rememberable = request.Decision.Rememberable,
            RuleDisplay = request.Decision.Rule?.Display ?? "",
            Effect = request.Decision.Effect.ToString().ToLowerInvariant(),
            Title = _host.Store.Get(request.ConversationId)?.Title ?? "",
            Request = request,
        };
        _confirms[pending.RequestId] = pending;
        PendingConfirmsChanged?.Invoke(WaitingCount);
        Post(new
        {
            type = "tool.confirm",
            conversationId = request.ConversationId,
            requestId = pending.RequestId,
            callId = request.Call.Id,
            reason = request.Decision.Reason,
            rationale = request.Rationale,
            rememberable = request.Decision.Rememberable,
            ruleDisplay = request.Decision.Rule?.Display ?? "",
            effect = request.Decision.Effect.ToString().ToLowerInvariant(),
            // 一句话拆开的几件事：同一组的确认在原对话的汇总卡里合成一张（docs/c2-router.md 3.3）
            groupId = _host.GroupIdOf(request.ConversationId),
            // 派遣出去的专家在请求：卡片上标明是哪位专家、要执行什么
            actor = request.Actor is { } actor
                ? new { kind = "expert", id = actor.ExpertId, name = actor.Name, avatar = actor.Avatar, subtaskId = actor.SubtaskId, toolName = request.Call.Name, summary = request.Summary }
                : null,
            // 派遣时的一次授权：列出这次可能要用的工具（docs/approval-p0.md 第 5 节）
            bundle = request.Bundle,
        });
        ConfirmRequested?.Invoke(pending);

        await using var registration = ct.Register(() => pending.Completion.TrySetResult(ConfirmChoice.Reject));
        try
        {
            return await pending.Completion.Task;
        }
        finally
        {
            _confirms.TryRemove(pending.RequestId, out _);
            PendingConfirmsChanged?.Invoke(WaitingCount);
            ConfirmClosed?.Invoke(pending);
        }
    }

    /// <summary>界面起来了才合并；没起来时照旧一个一个问（和以前一样）。</summary>
    public bool CanBatch => UiReady;

    /// <summary>
    /// 同一步里的几个确认合成一张卡（docs/approval-p0.md 第 7 节）。
    /// 界面上逐项勾选；高危、污染模式、IT 规定必须确认的项默认不勾，「全部允许」不替员工勾它们；
    /// 没勾也没拒绝的项不回答，执行到它时再单独问。
    /// 同时登记一个普通的确认（系统通知上的「允许 / 拒绝」用它）：允许 = 只放行不用逐个勾的项，拒绝 = 全部拒绝。
    /// </summary>
    public async Task<IReadOnlyDictionary<string, ConfirmChoice>> ConfirmBatchAsync(IReadOnlyList<ConfirmRequest> requests, CancellationToken ct)
    {
        var first = requests[0];
        var pending = new PendingConfirm
        {
            RequestId = Guid.NewGuid().ToString("N"),
            ConversationId = first.ConversationId,
            CallId = first.Call.Id,
            ToolName = first.Call.Name,
            Detail = string.Join("\n", requests.Select(r => r.Summary)),
            Rationale = first.Rationale,
            Effect = requests.Any(r => r.MustTick) ? "destructive" : "write",
            Title = _host.Store.Get(first.ConversationId)?.Title ?? "",
        };
        var detailed = new TaskCompletionSource<Dictionary<string, ConfirmChoice>>(TaskCreationOptions.RunContinuationsAsynchronously);
        _batches[pending.RequestId] = detailed;
        _confirms[pending.RequestId] = pending;
        PendingConfirmsChanged?.Invoke(WaitingCount);
        Post(new
        {
            type = "tool.confirmBatch",
            conversationId = first.ConversationId,
            requestId = pending.RequestId,
            rationale = first.Rationale,
            groupId = _host.GroupIdOf(first.ConversationId),
            items = requests.Select(r => new
            {
                callId = r.Call.Id,
                toolName = r.Call.Name,
                summary = r.Summary,
                reason = r.Decision.Reason,
                effect = r.Decision.Effect.ToString().ToLowerInvariant(),
                mustTick = r.MustTick,
                // 「本任务内同类不再询问」只对能记进会话授权的项生效
                sessionable = !r.MustTick,
            }).ToList(),
        });
        ConfirmRequested?.Invoke(pending);

        await using var registration = ct.Register(() =>
        {
            pending.Completion.TrySetResult(ConfirmChoice.Reject);
            detailed.TrySetCanceled();
        });
        try
        {
            var done = await Task.WhenAny(pending.Completion.Task, detailed.Task);
            if (done == detailed.Task && detailed.Task.IsCompletedSuccessfully)
            {
                return detailed.Task.Result;
            }
            if (ct.IsCancellationRequested)
            {
                return requests.ToDictionary(r => r.Call.Id, _ => ConfirmChoice.Reject);
            }
            // 从通知或老界面上回答的：允许只放行不用逐个勾的项，必须勾的留到执行时单独问；拒绝就全部拒绝
            var coarse = pending.Completion.Task.Result;
            return coarse == ConfirmChoice.Reject
                ? requests.ToDictionary(r => r.Call.Id, _ => ConfirmChoice.Reject)
                : requests.Where(r => !r.MustTick).ToDictionary(r => r.Call.Id, _ => ConfirmChoice.AllowOnce);
        }
        finally
        {
            _batches.TryRemove(pending.RequestId, out _);
            _confirms.TryRemove(pending.RequestId, out _);
            PendingConfirmsChanged?.Invoke(WaitingCount);
            ConfirmClosed?.Invoke(pending);
            Post(new { type = "tool.confirmBatchResolved", conversationId = pending.ConversationId, requestId = pending.RequestId });
        }
    }

    /// <summary>
    /// 在界面以外（例如系统通知的按钮）回答确认请求，并通知页面更新卡片状态。
    /// 返回 false 表示该请求已经结束。
    /// </summary>
    public bool ResolveConfirm(string requestId, ConfirmChoice choice)
    {
        if (!_confirms.TryGetValue(requestId, out var pending) || !pending.Completion.TrySetResult(choice))
        {
            return false;
        }
        Post(new
        {
            type = "tool.confirmResolved",
            conversationId = pending.ConversationId,
            callId = pending.CallId,
            choice = choice == ConfirmChoice.Reject ? "reject" : "allow",
        });
        return true;
    }

    public PendingConfirm? FindConfirm(string requestId) => _confirms.TryGetValue(requestId, out var p) ? p : null;

    // ---------- 选项提问 ----------

    public async Task<IReadOnlyList<Flyknit.Core.Tools.AskAnswer>?> AskAsync(Flyknit.Core.Tools.AskRequest request, CancellationToken ct)
    {
        if (!UiReady)
        {
            return null; // 界面还没起来，没人能回答
        }
        var pending = new PendingQuestion(Guid.NewGuid().ToString("N"), request.ConversationId, request.CallId);
        _questions[pending.RequestId] = pending;
        PendingConfirmsChanged?.Invoke(WaitingCount);
        Post(new
        {
            type = "tool.ask",
            conversationId = request.ConversationId,
            requestId = pending.RequestId,
            callId = request.CallId,
            questions = request.Questions.Select(q => new
            {
                header = q.Header,
                question = q.Question,
                multiSelect = q.MultiSelect,
                options = q.Options.Select(o => new { label = o.Label, description = o.Description }),
            }),
        });
        QuestionRequested?.Invoke(request.ConversationId);

        await using var registration = ct.Register(() => pending.Completion.TrySetResult(null));
        try
        {
            return await pending.Completion.Task;
        }
        finally
        {
            _questions.TryRemove(pending.RequestId, out _);
            PendingConfirmsChanged?.Invoke(WaitingCount);
            // 停止、超时时卡片也要收起来；已经回答过的，页面自己已经收了，再发一次无妨
            Post(new { type = "tool.askResolved", conversationId = pending.ConversationId, callId = pending.CallId });
        }
    }

    private static IReadOnlyList<Flyknit.Core.Tools.AskAnswer> ParseAnswers(JsonElement p)
    {
        var answers = new List<Flyknit.Core.Tools.AskAnswer>();
        if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty("answers", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return answers;
        }
        foreach (var a in list.EnumerateArray().Take(Flyknit.Core.Tools.AskUserTool.MaxQuestions))
        {
            var selected = a.ValueKind == JsonValueKind.Object && a.TryGetProperty("selected", out var sel) && sel.ValueKind == JsonValueKind.Array
                ? sel.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).Take(Flyknit.Core.Tools.AskUserTool.MaxOptions).ToList()
                : new List<string>();
            var other = a.ValueKind == JsonValueKind.Object && a.TryGetProperty("other", out var o) && o.ValueKind == JsonValueKind.String ? o.GetString() ?? "" : "";
            answers.Add(new Flyknit.Core.Tools.AskAnswer(selected, other));
        }
        return answers;
    }

    // ---------- 页面 → 宿主 ----------

    private async void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string? id = null;
        // 回复发回发请求的那个窗口（主窗口，或者拆出去的面板窗口）
        var from = sender as CoreWebView2 ?? _web;
        // 只认界面自己发来的请求。网页预览放在沙箱 iframe 里，不该有机会调宿主——
        // WebView2 本来就只把顶层页面的消息送到这里，这一行是再保险一层
        if (!Uri.TryCreate(e.Source, UriKind.Absolute, out var source)
            || !source.Host.Equals(Flyknit.Client.Windows.MainWindow.VirtualHost, StringComparison.OrdinalIgnoreCase))
        {
            Log.Warn($"忽略来源不明的界面消息：{e.Source}");
            return;
        }
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            if (root.GetProperty("kind").GetString() != "request")
            {
                return;
            }
            id = root.GetProperty("id").GetString();
            var method = root.GetProperty("method").GetString() ?? "";
            var p = root.TryGetProperty("params", out var pe) ? pe.Clone() : default;

            // 拖入的文件：WebView2 通过 AdditionalObjects 提供真实路径
            var droppedPaths = new List<string>();
            if (e.AdditionalObjects is { } objects)
            {
                foreach (var obj in objects)
                {
                    if (obj is CoreWebView2File file)
                    {
                        droppedPaths.Add(file.Path);
                    }
                }
            }

            var watch = System.Diagnostics.Stopwatch.StartNew();
            Log.Info($"页面请求 {method} ({id})");
            var result = await HandleAsync(method, p, droppedPaths);
            Send(new { kind = "response", id, ok = true, result }, from);
            Log.Info($"页面请求 {method} ({id}) 完成，耗时 {watch.ElapsedMilliseconds} ms");
        }
        catch (Exception ex)
        {
            Log.Warn("处理页面请求失败", ex);
            if (id is not null)
            {
                Send(new { kind = "response", id, ok = false, error = ex.Message }, from);
            }
        }
    }

    /// <summary>分文件的处理方法认不出某个方法名时返回它（不能用 null：很多方法本来就返回 null）</summary>
    private static readonly object NotHandled = new();

    private async Task<object?> HandleAsync(string method, JsonElement p, List<string> droppedPaths)
    {
        List<string> StrList(string name) => p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
            : new List<string>();
        List<string> Ids() => StrList("ids");
        string Str(string name) => p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        bool Bool(string name) => p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        string? OptStr(string name) => Str(name) is { Length: > 0 } v ? v : null;
        int? Int(string name) => p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

        // 功能模块注册的方法（docs/extension-architecture.md）：新功能的界面接口放在自己的模块里，不再往下面这个大 switch 里加
        if (_host.BridgeModules.TryGet(method, out var module))
        {
            return await module.HandleAsync(method, new Flyknit.Core.Hosting.BridgeArgs(p), CancellationToken.None);
        }

        // 按类别拆到几个分文件里（WebBridge.Settings.cs / Library.cs / Conversations.cs），认不出的再看下面的 switch
        if (await HandleSettingsAsync(method, p) is var rSettings && !ReferenceEquals(rSettings, NotHandled))
        {
            return rSettings;
        }
        if (await HandleLibraryAsync(method, p, droppedPaths) is var rLibrary && !ReferenceEquals(rLibrary, NotHandled))
        {
            return rLibrary;
        }
        if (await HandleConversationsAsync(method, p, droppedPaths) is var rConversations && !ReferenceEquals(rConversations, NotHandled))
        {
            return rConversations;
        }

        switch (method)
        {
            case "app.init":
                UiReady = true;
                return new
                {
                    version = typeof(WebBridge).Assembly.GetName().Version?.ToString(3) ?? "0.1.0",
                    uiLanguage = _settings.ResolveUiLanguage(),
                    theme = _settings.Theme,
                    userName = Environment.UserName,
                    machineName = Environment.MachineName,
                    // 免安装版不会自动升级：「关于」页提示去装安装程序
                    installKind = AgentHost.CurrentInstallKind,
                    serverUrl = _settings.ServerUrl,
                    department = _host.Department,
                    owner = _host.Owner,
                    connected = _host.Connected,
                    serverMessage = _host.ServerMessage,
                    modelName = _host.ModelName,
                    defaultModelId = _settings.DefaultModelId,
                    defaultWorkspace = _settings.ResolveWorkspace(_settings.DefaultWorkspace),
                    defaultPermission = _settings.DefaultPermission == "readonly" ? "readonly" : "workspace",
                    workspaces = WorkspaceList(),
                    learning = _settings.EnableLearning,
                    maxSteps = _settings.ResolveAgentMaxSteps(),
                    // 自动压缩线（万 token）：员工的选择、IT 定的「自动」、员工能选的档位（会话信息面板）
                    compactAt = _settings.ContextCompactAt,
                    compactAuto = _host.CompactAutoWan,
                    compactChoices = Flyknit.Core.Context.CompactLine.Allowed(_host.CompactMaxWan),
                    notifications = _settings.EnableNotifications,
                    notificationSound = _host.NotificationSoundChoice(),
            soundEvents = new { done = _settings.SoundOnDone, attention = _settings.SoundOnAttention, failed = _settings.SoundOnFailed },
                    notificationsLocked = _host.Security.Get(Flyknit.Core.Security.SecuritySettings.Notifications)?.Locked ?? false,
                    soundLocked = _host.Security.Get(Flyknit.Core.Security.SecuritySettings.NotificationSound)?.Locked ?? false,
                    fontScale = _settings.FontScale,
                    autoStart = AutoStart.IsEnabled(),   // 以注册表为准，用户可能在任务管理器里关过
                    explorerMenu = _settings.ExplorerMenu,
                    keepAwake = Flyknit.Core.Settings.KeepAwake.Normalize(_settings.KeepAwakeMode),
                    keepAwakeAllowed = _host.KeepAwakeAllowed,
                    keepScreenAllowed = _host.KeepScreenOnAllowed,
                    contextDetails = _host.Security.On(Flyknit.Core.Security.SecuritySettings.ContextDetails, fallback: true),
                    longTasks = _host.Security.On(Flyknit.Core.Security.SecuritySettings.LongTasks, fallback: true),
                    developerTools = _host.Security.On(Flyknit.Core.Security.SecuritySettings.DeveloperTools, fallback: false),
                    routerSplit = _host.RouterSplitOn,
                    teams = _host.Teams.On,
                    teamCreate = _host.Teams.CreateOn,
                    teamMaxMembers = _host.Teams.MaxMembers,
                    sandboxTasks = _host.SandboxSwitchOn,
                    webSearchEnabled = _host.WebSearchEnabled,
                    deepThinking = _settings.DeepThinking,
                    webSearch = _settings.WebSearch,
                    proxyMode = _settings.ProxyMode,
                    proxyUrl = _settings.ProxyUrl,
                    proxyUser = _settings.ProxyUser,
                    dataDir = AppPaths.Root,
                    shortcuts = ShortcutList(),
                    maximized = _window.IsMaximized,
                    micAvailable = SpeechService.Available(), // 没有麦克风就不显示语音按钮
                    // 工作区隔离开着时「完全权限」实际按「工作区内修改」算。界面据此把那一项
                    // 置灰并说明原因——选了却悄悄降级，比不给选更糟
                    sandboxed = _host.Security.On(Flyknit.Core.Security.SecuritySettings.Sandbox),
                };

            case "workspaces.list":
                return WorkspaceList();

            case "workspaces.add":
            {
                var folder = OptStr("path") ?? _window.PickFolder();
                if (folder is null || !Directory.Exists(folder))
                {
                    return null;
                }
                var full = AppSettings.NormalizeDir(folder);
                _settings.AddWorkspace(full);
                _settings.Save();
                return full;
            }

            case "workspaces.remove":
            {
                var path = Str("path");
                if (!string.Equals(path, AppPaths.DefaultWorkspace, StringComparison.OrdinalIgnoreCase))
                {
                    _settings.Workspaces.RemoveAll(w => w.Equals(path, StringComparison.OrdinalIgnoreCase));
                    if (string.Equals(_settings.DefaultWorkspace, path, StringComparison.OrdinalIgnoreCase))
                    {
                        _settings.DefaultWorkspace = null;
                    }
                    _settings.Save();
                }
                return WorkspaceList();
            }

            case "workspaces.reorder":
            {
                // 侧栏手动排序：拖动工作区。默认工作区也可以挪位置，只是不能删
                var order = StrList("paths");
                var known = _settings.Workspaces;
                var next = order.Select(path => known.Find(w => w.Equals(path, StringComparison.OrdinalIgnoreCase)))
                    .OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                next.AddRange(known.Where(w => !next.Contains(w, StringComparer.OrdinalIgnoreCase)));
                _settings.Workspaces = next;
                _settings.Save();
                return WorkspaceList();
            }

            case "schedules.list":
                return await Task.Run(() => _host.Store.Schedules.List().Select(ScheduleDto).ToList());

            case "schedules.save":
            {
                var id = Str("id");
                var task = id.Length > 0 ? _host.Store.Schedules.Get(id) : null;
                task ??= new Flyknit.Core.Scheduling.ScheduledTask();
                task.Name = Str("name");
                task.Instructions = Str("instructions");
                task.Schedule = ParseSchedule(p);
                task.Workspace = OptStr("workspace");
                task.Permission = Flyknit.Core.Security.PermissionModes.Parse(Str("permission"));
                task.ModelId = Int("modelId");
                task.CatchUp = !p.TryGetProperty("catchUp", out var cu) || cu.ValueKind != JsonValueKind.False;
                task.Rehearsal = p.TryGetProperty("rehearsal", out var rh) && rh.ValueKind == JsonValueKind.True;
                // 交给团队做（团队模式开着才收；到点时团队不可用了就按普通办事跑）
                task.TeamId = _host.Teams.On ? OptStr("teamId") : null;
                // 预先授权（到点自动跑时不等人确认的范围）：没传就保持原样（旧界面不会把它清掉）
                if (p.TryGetProperty("authorization", out var auth) && auth.ValueKind == JsonValueKind.Object)
                {
                    task.Authorization = new Flyknit.Core.Scheduling.ScheduleAuthorization
                    {
                        Enabled = auth.TryGetProperty("enabled", out var ae) && ae.ValueKind == JsonValueKind.True,
                        Workspace = auth.TryGetProperty("workspace", out var aw) && aw.ValueKind == JsonValueKind.True,
                        Sites = auth.TryGetProperty("sites", out var asites) && asites.ValueKind == JsonValueKind.Array
                            ? asites.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? "").ToList()
                            : new List<string>(),
                        Apps = auth.TryGetProperty("apps", out var aapps) && aapps.ValueKind == JsonValueKind.Array
                            ? aapps.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString() ?? "").ToList()
                            : task.Authorization.Apps.ToList(), // 旧界面不传 apps：保持原样
                    }.Normalized();
                }
                if (p.TryGetProperty("enabled", out var en))
                {
                    task.Enabled = en.ValueKind != JsonValueKind.False;
                }
                _host.Store.Schedules.Reschedule(task, DateTimeOffset.Now);
                return ScheduleDto(task);
            }

            case "schedules.setEnabled":
            {
                var task = _host.Store.Schedules.Get(Str("id"));
                if (task is null)
                {
                    return null;
                }
                task.Enabled = Bool("enabled");
                _host.Store.Schedules.Reschedule(task, DateTimeOffset.Now);
                return ScheduleDto(task);
            }

            case "schedules.delete":
                _host.Store.Schedules.Delete(Str("id"));
                return null;

            case "schedules.run":
            {
                var task = _host.Store.Schedules.Get(Str("id"));
                if (task is null)
                {
                    return new { ok = false, message = "任务不存在" };
                }
                var (ok, message) = _host.Scheduler.Run(task, DateTimeOffset.Now, manual: true);
                return new { ok, message, conversationId = task.LastConversationId };
            }

            case "channels.get":
            {
                if (!_host.Connected || !_host.Server.IsRegistered)
                {
                    return new { dingtalk = false, wecom = false, online = false, bindings = Array.Empty<object>() };
                }
                var state = await _host.Server.GetChannelsAsync(CancellationToken.None);
                return new
                {
                    dingtalk = state.DingTalk,
                    wecom = state.WeCom,
                    online = true,
                    // 手机的绑定在「设置 → 手机」里管理
                    bindings = state.Bindings.Where(b => b.Channel != "mobile")
                        .Select(b => new { id = b.Id, channel = b.Channel, name = b.ExternalName, createdAt = b.CreatedAt, lastUsed = b.LastUsed }).ToList(),
                };
            }

            case "channels.bindCode":
            {
                var code = await _host.Server.NewChannelBindCodeAsync(CancellationToken.None);
                // 员工接下来要去钉钉里发码：中继先开始等，绑上之后第一条消息不用等 5 分钟
                _host.NotifyChannelsChanged(expectBinding: true);
                return new { code = code.Code, expiresAt = code.ExpiresAt };
            }

            case "channels.unbind":
                await _host.Server.RemoveChannelBindingAsync(Int("id") ?? 0, CancellationToken.None);
                _host.NotifyChannelsChanged();
                return null;

            // ---------- 手机 App：扫码绑定 ----------
            case "mobile.get":
            {
                if (!_host.Connected || !_host.Server.IsRegistered)
                {
                    return new { enabled = false, online = false, phones = Array.Empty<object>(), app = (object?)null };
                }
                var state = await _host.Server.GetMobileAsync(CancellationToken.None);
                return new
                {
                    enabled = state.Enabled,
                    online = true,
                    // 还没装 App 的手机扫这个下载（不用登录，链接里带随机串）
                    app = state.App is { } app
                        ? new { versionName = app.VersionName, url = _host.Server.ServerUrl + app.DownloadPath }
                        : null,
                    phones = state.Phones.Select(m => new { id = m.Id, name = m.Name, appVersion = m.AppVersion, createdAt = m.CreatedAt, lastSeen = m.LastSeen, connected = m.Connected }).ToList(),
                };
            }

            case "mobile.pairCode":
            {
                var code = await _host.Server.NewMobilePairCodeAsync(CancellationToken.None);
                // 手机扫完马上就能让电脑办事：中继先开始等，不用等 5 分钟一轮的状态检查
                _host.NotifyChannelsChanged(expectBinding: true);
                // 二维码内容：配对码 + 服务器地址（放最后、不转义，手机端好解析；地址里不会有 &）。
                // 手机和电脑连同一个服务器，扫完直接配对
                var payload = $"flyknit://pair?c={code.Code}&s={_host.Server.ServerUrl}";
                return new { code = code.Code, expiresAt = code.ExpiresAt, payload, server = _host.Server.ServerUrl };
            }

            case "mobile.unpair":
                await _host.Server.RemoveMobilePhoneAsync(Int("id") ?? 0, CancellationToken.None);
                _host.NotifyChannelsChanged();
                return null;

            // ---------- MCP 连接器（和技能分开的一组调用） ----------
            case "subscriptions.list":
                return _host.SubscriptionsOf(Str("conversationId")).Select(AgentHost.SubscriptionDto).ToList();

            case "subscriptions.cancel":
                return _host.CancelSubscription(Str("conversationId"), Str("id"));

            case "workspace.list":
            {
                var conv = Str("conversationId");
                var listing = await Task.Run(() => _host.ListWorkspace(conv, Str("path")));
                return new
                {
                    root = _host.WorkspaceOf(conv) ?? "",
                    exists = listing.Exists,
                    truncated = listing.Truncated,
                    error = listing.Error,
                    entries = listing.Entries.Select(WorkspaceEntryDto).ToList(),
                };
            }

            case "workspace.search":
            {
                var conv = Str("conversationId");
                var found = await Task.Run(() => _host.SearchWorkspace(conv, Str("query")));
                return new { truncated = found.Truncated, entries = found.Results.Select(WorkspaceEntryDto).ToList() };
            }

            case "workspace.attach":
                // 把工作区里的文件加进输入框（和拖进来一样成为附件）
                return _host.WorkspaceFile(Str("conversationId"), Str("path")) is { } wsFile ? AttachmentDto.FromPath(wsFile) : null;

            // ---------- 文档画布：AI 写的 Markdown 文稿，员工直接改、导出 Word ----------
            case "router.suggestSplit":
            {
                var suggestion = await _host.SuggestSplitAsync(Str("text"), CancellationToken.None);
                // 会怎么隔离（沙箱 / 独立工作副本 / 不隔离）：当前对话用它自己的工作区和沙箱开关，新对话用界面上选的
                var conv = _host.Store.Get(Str("conversationId"));
                var isolation = suggestion is null ? "" : await _host.IsolationHintAsync(conv?.Workspace ?? OptStr("workspace"), conv?.Sandbox ?? Bool("sandbox"));
                return suggestion is null ? null : new
                {
                    isolation,
                    items = suggestion.Items!.Select(i => new { title = i.Title, instruction = i.Instruction }).ToList(),
                    final = suggestion.Final is { } f ? new { title = f.Title, instruction = f.Instruction } : null,
                };
            }

            case "router.split":
            {
                var items = (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("items", out var splitItems) && splitItems.ValueKind == JsonValueKind.Array
                        ? splitItems.EnumerateArray().ToList() : new List<JsonElement>())
                    .Where(i => i.ValueKind == JsonValueKind.Object)
                    .Select(i => new Flyknit.Core.Router.SplitItem(
                        i.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()! : "",
                        i.TryGetProperty("instruction", out var x) && x.ValueKind == JsonValueKind.String ? x.GetString()! : ""))
                    .ToList();
                Flyknit.Core.Router.SplitItem? final = null;
                if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("final", out var fin) && fin.ValueKind == JsonValueKind.Object
                    && fin.TryGetProperty("instruction", out var fi) && fi.ValueKind == JsonValueKind.String && fi.GetString() is { Length: > 0 } finalText)
                {
                    final = new Flyknit.Core.Router.SplitItem(
                        fin.TryGetProperty("title", out var ft) && ft.ValueKind == JsonValueKind.String ? ft.GetString()! : "", finalText);
                }
                return await _host.StartSplitAsync(Str("conversationId"), Str("text"), items, final, _settings.ResolveUiLanguage(), this, this);
            }

            case "router.groups":
                return _host.GroupsOf(Str("conversationId"));

            case "router.queued":
                return _host.QueuedSplits();

            // 看门狗提醒后员工点「不用管」：这个任务后面不再提醒
            default:
                throw new NotSupportedException($"未知方法：{method}");
        }
    }

    private static object WorkspaceEntryDto(Flyknit.Core.Workspace.WorkspaceEntry e) => new
    {
        name = e.Name,
        path = e.Path,
        fullPath = e.FullPath,
        isDir = e.IsDirectory,
        size = e.Size,
        modifiedAt = e.ModifiedAt.ToString("O"),
        noise = e.Noise,
        // 能不能在右侧分屏里预览：和产出文件用同一套判断
        previewable = !e.IsDirectory && OutputFileDto.From(e.FullPath).Previewable,
    };

    private static string PasteDir => Path.Combine(AppPaths.Temp, "paste");

    /// <summary>
    /// 宿主自己存下的粘贴文本（files.saveBlob 写到临时目录里的 .txt）才能整段放进消息；
    /// 录音纪要的转写稿（meetings\{id}\transcript.txt）也是宿主自己写的，结束后自动开的纪要任务靠它把转写稿交给 AI
    /// </summary>
    private static bool IsPastedText(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var dir = Path.GetFullPath(PasteDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var meetings = Path.GetFullPath(AppPaths.Meetings).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (full.StartsWith(meetings, StringComparison.OrdinalIgnoreCase)
                && string.Equals(Path.GetFileName(full), "transcript.txt", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return full.StartsWith(dir, StringComparison.OrdinalIgnoreCase)
                   && string.Equals(Path.GetExtension(full), ".txt", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static object LibraryDto(LibraryItem i) => new
    {
        id = i.Id,
        name = i.Name,
        path = i.Path,
        kind = i.Kind,
        mime = i.Mime,
        size = i.Size,
        source = i.Source,
        conversationId = i.ConversationId,
        folderId = i.FolderId,
        favorite = i.Favorite,
        managed = i.Managed,
        hidden = i.Hidden,
        exists = i.Exists,
        createdAt = i.CreatedAt.ToString("O"),
        updatedAt = i.UpdatedAt.ToString("O"),
        deletedAt = i.DeletedAt?.ToString("O"),
        // 带上修改时间：文件变了缩略图要重新取，不能用浏览器缓存的旧图
        url = $"https://{LibraryService.Host}/{i.Id}?v={i.UpdatedAt.UtcTicks}",
        thumbUrl = i.Kind == "image" ? $"https://{LibraryService.Host}/{i.Id}?thumb=1&v={i.UpdatedAt.UtcTicks}" : null,
    };

    private static object FolderDto(LibraryFolder f) => new
    {
        id = f.Id,
        name = f.Name,
        count = f.Count,
        createdAt = f.CreatedAt.ToString("O"),
        updatedAt = f.UpdatedAt.ToString("O"),
    };

    /// <summary>默认值叠加用户改动后的最终快捷键表，界面直接按它渲染和分派。</summary>
    private object ShortcutList()
    {
        var resolved = Flyknit.Core.Settings.Shortcuts.Resolve(_settings.Shortcuts);
        return Flyknit.Core.Settings.Shortcuts.All.Select(c => new
        {
            id = c.Id,
            group = c.Group,
            binding = resolved[c.Id],
            @default = Flyknit.Core.Settings.Shortcuts.Normalize(c.Default),
            global = c.Global,
            @fixed = c.Fixed,
            customized = _settings.Shortcuts.ContainsKey(c.Id),
        }).ToList();
    }

    private static object ScheduleDto(Flyknit.Core.Scheduling.ScheduledTask t) => new
    {
        id = t.Id,
        name = t.Name,
        instructions = t.Instructions,
        kind = t.Schedule.Kind.ToString().ToLowerInvariant(),
        hour = t.Schedule.Hour,
        minute = t.Schedule.Minute,
        weekday = (int)t.Schedule.Weekday,
        dayOfMonth = t.Schedule.DayOfMonth,
        at = t.Schedule.At?.ToString("O"),
        watchPath = t.Schedule.WatchPath,
        pattern = t.Schedule.Pattern,
        enabled = t.Enabled,
        workspace = t.Workspace,
        permission = Flyknit.Core.Security.PermissionModes.ToText(t.Permission),
        modelId = t.ModelId,
        catchUp = t.CatchUp,
        rehearsal = t.Rehearsal,
        teamId = t.TeamId,
        authorization = new { enabled = t.Authorization.Enabled, workspace = t.Authorization.Workspace, sites = t.Authorization.Sites, apps = t.Authorization.Apps },
        nextRunAt = t.NextRunAt?.ToString("O"),
        lastRunAt = t.LastRunAt?.ToString("O"),
        lastStatus = t.LastStatus,
        lastSummary = t.LastSummary,
        lastConversationId = t.LastConversationId,
        runCount = t.RunCount,
    };

    private static Flyknit.Core.Scheduling.ScheduleSpec ParseSchedule(JsonElement p)
    {
        string S(string n) => p.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        int I(string n, int fallback) => p.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : fallback;
        var kind = Enum.TryParse<Flyknit.Core.Scheduling.ScheduleKind>(S("kind"), ignoreCase: true, out var k)
            ? k
            : Flyknit.Core.Scheduling.ScheduleKind.Manual;
        return new Flyknit.Core.Scheduling.ScheduleSpec(
            kind,
            I("hour", 9),
            I("minute", 0),
            (DayOfWeek)Math.Clamp(I("weekday", 1), 0, 6),
            I("dayOfMonth", 1),
            DateTimeOffset.TryParse(S("at"), out var at) ? at : null,
            S("watchPath").Trim(),
            S("pattern").Trim());
    }

    private object SkillList() => _host.Skills.Skills.Select(s => new
    {
        name = s.Name,
        description = s.Description,
        version = s.Version,
        mcpServers = s.RequiredMcp,
        author = s.Author,
        license = s.License,
        homepage = s.Homepage,
        origin = s.Origin,
        source = s.Source.ToString().ToLowerInvariant(),
        organization = s.IsOrganization,
        learned = s.IsLearned,
        required = s.Required,
        enabled = s.Enabled,
        directory = s.Directory,
        files = s.ListFiles(60),
        scripts = s.ListScripts(),
        bytes = s.TotalBytes(),
    }).ToList();

    private object Inspection(Flyknit.Core.Skills.SkillInspection i) => new
    {
        ok = i.Ok,
        error = i.Error,
        name = i.Name,
        description = i.Description,
        version = i.Version,
        files = i.Files,
        scripts = i.Scripts,
        bytes = i.Bytes,
        warnings = i.Warnings,
        replaces = i.Replaces,
    };

    private object InstallOutcome(List<Flyknit.Core.Skills.SkillInstallResult> results) => new
    {
        ok = results.Any(r => r.Ok),
        installed = results.Where(r => r.Ok).Select(r => r.Inspection.Name).ToList(),
        messages = results.Select(r => r.Message).ToList(),
        warnings = results.Where(r => r.Ok).SelectMany(r => r.Inspection.Warnings).Distinct().ToList(),
        skills = SkillList(),
    };

    /// <summary>个性化页面需要的全部内容。</summary>
    private object PersonaInfo()
    {
        var soul = _host.Memory.Read(Flyknit.Core.Memory.MemoryStore.SoulFile);
        var about = Flyknit.Core.Settings.AboutMe.Parse(_host.Memory.Read(Flyknit.Core.Memory.MemoryStore.RoleFile));
        return new
        {
            preset = _host.PersonaKey,
            effective = Flyknit.Core.Settings.Personas.Effective(_host.PersonaKey, _host.PlayfulPersonasAllowed, _host.CustomPersonaAllowed),
            custom = string.Join("\n", soul.Replace("\r", "").Split('\n').Where(l => !l.TrimStart().StartsWith('#'))).Trim(),
            callName = _settings.UserCallName,
            assistantName = _settings.AssistantName,
            playfulAllowed = _host.PlayfulPersonasAllowed,
            customAllowed = _host.CustomPersonaAllowed,
            presets = Flyknit.Core.Settings.Personas.Presets.Select(x => new { key = x.Key, playful = x.Playful }).ToList(),
            about = new
            {
                department = about.Department,
                position = about.Position,
                language = about.Language,
                systems = about.Systems,
                folders = about.Folders,
                other = about.Other,
            },
        };
    }

    private object WorkspaceList()
    {
        _settings.EnsureWorkspaces();
        return _settings.Workspaces.Select(w => new
        {
            path = w,
            name = WorkspaceName(w),
            exists = Directory.Exists(w),
            isDefault = string.Equals(w, AppPaths.DefaultWorkspace, StringComparison.OrdinalIgnoreCase),
        }).ToList();
    }

    private static string WorkspaceName(string path)
    {
        var name = Path.GetFileName(path.TrimEnd('\\', '/'));
        return string.IsNullOrEmpty(name) ? path : name;
    }

    private static string SafeWebViewVersion()
    {
        try
        {
            return CoreWebView2Environment.GetAvailableBrowserVersionString();
        }
        catch (Exception)
        {
            return "";
        }
    }

    private static object NetworkInfo(Flyknit.Core.Diagnostics.NetworkReport r, string path) => new
    {
        at = r.At.ToString("O"),
        endpoint = r.Endpoint,
        host = r.Host,
        port = r.Port,
        scheme = r.Scheme,
        proxyMode = r.Proxy.Mode,
        proxyUrl = r.Proxy.Url,
        overall = r.Overall.ToString().ToLowerInvariant(),
        checks = r.Checks.Select(c => new
        {
            id = c.Id,
            status = c.Status.ToString().ToLowerInvariant(),
            code = c.Code,
            value = c.Value,
            ms = c.Ms,
            error = c.Error,
        }).ToList(),
        reportPath = path,
        reportDir = Path.Combine(AppPaths.Logs, "network"),
    };
}

/// <summary>主窗口提供给桥接层的操作。</summary>
public interface IWindowActions
{
    void HideMain();
    void MinimizeMain();

    /// <summary>界面底色（#rrggbb），跟着主题变。</summary>
    void SetBackground(string color);

    bool ToggleTopmost();
    void RequestAttention();
    void LanguageChanged(string language);
    /// <param name="filter">文件类型过滤（SaveFileDialog 格式），为空表示所有文件。</param>
    IReadOnlyList<string> PickFiles(string? filter = null);
    string? PickFolder();
    string? PickSaveFile(string defaultName, string filter);
    /// <summary>分享图片：把界面临时撑到（宽，高）、按倍率截下左上角这一块，返回 PNG（features/share/SharePoster）。</summary>
    Task<byte[]?> CapturePageAsync(int width, int height, double scale);
    /// <summary>把 PNG 放进剪贴板。</summary>
    bool CopyPng(byte[] png);
    bool IsMaximized { get; }
    bool ToggleMaximize();
    void StartResize(string direction);

    /// <summary>WebView2 运行时太旧、页面拖动区域不可用时，由宿主拖动窗口。</summary>
    void StartDrag();

    /// <summary>全局热键改了之后重新注册。</summary>
    void RefreshHotkey();

    /// <summary>面板拆成独立窗口（task.md B5）：打开；已经开着就换成这个对话。query 是界面地址后面的参数。</summary>
    bool OpenPanelWindow(string conversationId, string query);

    /// <summary>关掉面板窗口（放回主窗口）。</summary>
    void ClosePanelWindow();
}

/// <summary>一个等员工回答的选项提问。结果 null = 没有回答（跳过、停止、超时）。</summary>
public sealed record PendingQuestion(string RequestId, string ConversationId, string CallId)
{
    public TaskCompletionSource<IReadOnlyList<Flyknit.Core.Tools.AskAnswer>?> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

/// <summary>一个等待用户回答的确认请求。</summary>
public sealed class PendingConfirm
{
    public required string RequestId { get; init; }
    public required string ConversationId { get; init; }
    public required string CallId { get; init; }
    public required string ToolName { get; init; }
    public required string Detail { get; init; }
    public string Rationale { get; init; } = "";
    public bool Rememberable { get; init; }

    /// <summary>勾选「以后自动执行」后生效的规则，例如 "npm run *（在 D:\\工作区 内）"。</summary>
    public string RuleDisplay { get; init; } = "";

    /// <summary>read / write / destructive / unknown，界面按这个给确认卡片配色。</summary>
    public string Effect { get; init; } = "unknown";
    public string Title { get; init; } = "";

    /// <summary>原始的确认请求（语音确认按它判断能不能用嘴说，见 Core/Voice/VoiceConfirmRules）。</summary>
    public ConfirmRequest? Request { get; init; }

    public TaskCompletionSource<ConfirmChoice> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}
