using System.Threading.Channels;
using Flyknit.Core.Agent;
using Flyknit.Core.Agent.Extensions;
using Flyknit.Core.Gateway;
using Flyknit.Core.Hosting;
using Flyknit.Core.Meetings;
using Flyknit.Core.Speech;

namespace Flyknit.Core.Voice;

/// <summary>
/// 语音对话第一期（docs/voice-chat.md）：员工按快捷键或点按钮，跟 AI 一来一回地说话。
///
/// 这里只管「听」：开麦克风 → 经服务端实时转写（/api/v1/speech/realtime?purpose=voice）→ 判断这句说完了 → 把文字交给界面。
/// 界面拿到文字后照常发进对话（和打字发送一样走安全闸门、确认、审计），AI 的回答由界面按句子朗读；
/// 朗读时这里不收音（半双工：不会把电脑自己念的话当成员工在说）。
///
/// 界面方法：
/// - voice.status：服务端开没开（voice_chat）、配没配实时识别模型、今天还剩多少秒；这台电脑有没有麦克风
/// - voice.listen：开始听一句（同一时间只有一句）；voice.commit：员工点了「说完了」；voice.cancel：不要这一句
/// - voice.session：界面打开 / 关上语音对话浮层，告诉这里是哪个对话（这个对话这一轮的提示词加上「口语、简短」）
///
/// 推给界面的事件（都带 turn，界面只认当前这一句）：voice.level（响度）、voice.partial（到目前为止听到的话）、
/// voice.utterance（这句说完了）、voice.timeout（一直没人说话）、voice.error（没开、没配、额度用完、断网）。
///
/// 只有员工打开浮层、轮到员工说话时麦克风才开着；声音不落盘，只送去转写。
///
/// 第二期（都要 IT 在安全中心打开，见 <see cref="VoiceExtras"/>）：
/// - 唤醒词：浮层关着时用本机离线识别听「你好小飞」，认到了推 voice.wake（声音不出这台电脑）；
/// - 语音确认：voice.confirm 把员工说的「确认 / 取消」换成「允许这一次 / 拒绝」，只对 <see cref="VoiceConfirmRules"/> 放行的确认有效；
/// - 说话打断：AI 念的时候（voice.monitor）同时录麦克风和扬声器，员工开口就推 voice.bargein 并直接开始听下一句，
///   开口那一下的声音也交给转写（<see cref="BargeInDetector"/>）。
/// </summary>
public sealed class VoiceFeature : IBridgeModule, IRunExtension<RunScope>, IAsyncDisposable
{
    public const string ExtensionId = "voice";

    /// <summary>语音对话里每轮加在系统提示词后面的话：回答会被念出来，要口语、简短。</summary>
    public const string SpokenPrompt =
        "## 语音对话\n" +
        "员工现在是开口跟你说话，你的回答会被念出来。\n" +
        "- 用口语回答，先说结论，一般一到三句话；\n" +
        "- 不要用表格、代码块、链接、列表符号和表情；必须给出表格、清单、长文档时照常做完（写进文件或放在回答后面），开头先用一两句话说清结论，并提一句「详细的在聊天窗口里」；\n" +
        "- 不要在回答里贴代码、命令或文件内容，也不要说「这里有一段代码」：直接说做了什么、结果怎样；员工明确要代码时写进文件，口头只说写在哪；\n" +
        "- 员工的话是语音识别出来的，可能有同音错字，按意思理解；听不清或有歧义时先用一句话问清楚，不要猜着去做会改东西的事；\n" +
        "- 用员工说话的语言回答。";

    /// <summary>界面认这个记号：对话模式里 AI 只回这一行，表示这件事要动手做，界面把这个对话转成办事模式重新答这一句。</summary>
    public const string HandoffMarker = "[[TASK]]";

    /// <summary>
    /// 语音对话默认是「对话」模式（没有工具，不会有确认打断聊天）。员工要动手做事时 AI 回一个记号，
    /// 界面把同一个对话转成办事模式再答这一句（办事模式的确认、安全闸门照旧）。
    /// </summary>
    public const string ChatHandoffPrompt =
        "\n- 你现在在「对话」模式，没有工具，不能操作电脑、文件、网页、软件。员工要你动手做事（打开、查找、整理、新建、修改文件，执行命令，查电脑上的东西，发消息之类）时，" +
        "不要说做不到，也不要假装做了：整个回答只写一行 " + HandoffMarker + "，不加别的字，系统会转到办事模式接着做。只是聊天、问问题、出主意时照常回答。";

    private readonly Func<IAudioSource?> _mic;
    private readonly Func<IRealtimeTranscriber> _transcriber;
    private readonly Func<CancellationToken, Task<MeetingServerStatus?>> _status;
    private readonly Action<object> _post;
    private readonly Func<string?> _busyReason;
    private readonly VoiceTiming _timing;
    private readonly Func<long> _clock;
    private readonly VoiceExtras _extras;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _wakeGate = new(1, 1);
    private Turn? _turn;

    /// <summary>麦克风正在听员工说一句（悬浮球显示「在听」）。</summary>
    public bool Listening => Volatile.Read(ref _turn) is not null;

    /// <summary>开始听 / 听完（true / false）。在后台线程上触发，订阅方自己切到界面线程。</summary>
    public event Action<bool>? ListeningChanged;

    private void RaiseListening(bool on)
    {
        try
        {
            ListeningChanged?.Invoke(on);
        }
        catch (Exception)
        {
            // 悬浮球更新出错不影响听
        }
    }
    private Monitor? _monitor;
    private IWakeWordSpotter? _spotter;
    private string? _wakeProblem;
    private long _wokeAt = long.MinValue / 4;
    private int _turnId;
    private volatile string? _conversationId;
    /// <summary>浮层开着（还没发第一句、没有对话时也算）：这时不听唤醒词。</summary>
    private volatile bool _overlayOpen;

    /// <param name="mic">每句开一个麦克风（宿主：winmm 麦克风）；没有麦克风返回 null。</param>
    /// <param name="transcriber">每句一条转写连接（宿主：带 purpose=voice 的服务端实时转写）。</param>
    /// <param name="status">服务端的语音对话设置（/api/v1/speech/voice-status）；老服务端返回 null。</param>
    /// <param name="busyReason">麦克风正被别的功能占着（比如正在录音纪要）时返回原因，这时不开始。</param>
    public VoiceFeature(Func<IAudioSource?> mic, Func<IRealtimeTranscriber> transcriber,
        Func<CancellationToken, Task<MeetingServerStatus?>> status, Action<object> post,
        Func<string?>? busyReason = null, VoiceTiming? timing = null, Func<long>? clock = null, VoiceExtras? extras = null)
    {
        _extras = extras ?? new VoiceExtras();
        _mic = mic;
        _transcriber = transcriber;
        _status = status;
        _post = post;
        _busyReason = busyReason ?? (() => null);
        _timing = timing ?? new VoiceTiming();
        _clock = clock ?? (() => Environment.TickCount64);
    }

    public IReadOnlyCollection<string> Methods { get; } = new[]
    {
        "voice.status", "voice.listen", "voice.commit", "voice.cancel", "voice.session",
        "voice.prefs", "voice.confirmable", "voice.confirm", "voice.monitor", "voice.speech", "voice.quick",
    };

    /// <summary>打断判断的参数（测试里调小）。</summary>
    public BargeInTiming BargeIn { get; init; } = new();

    /// <summary>语音控制层：AI 念的话、念完的时间；哪些声音能送去识别、哪些识别结果算员工说的（docs/voice-chat.md「回声与打断」）。</summary>
    public VoiceGate Gate { get; init; } = new();

    /// <summary>界面打开着语音对话浮层的那个对话；没开时为 null。</summary>
    public string? ActiveConversation => _conversationId;

    public async Task<object?> HandleAsync(string method, BridgeArgs args, CancellationToken ct)
    {
        switch (method)
        {
            case "voice.status":
                return await StatusAsync(ct);
            case "voice.listen":
                return await ListenAsync(args.OptStr("language") ?? "zh-CN", ct);
            case "voice.commit":
                await FinishCurrentAsync(Finish.End);
                return new { ok = true };
            case "voice.speech":
                // 界面念到哪了：say = 开始念这一句（记下内容，用来认回声）；quiet = 念完了、被停掉了
                if (args.OptStr("state") == "quiet")
                {
                    Gate.Quiet(_clock());
                }
                else
                {
                    Gate.Spoken(args.OptStr("text") ?? "");
                }
                return new { ok = true };
            case "voice.cancel":
                await FinishCurrentAsync(Finish.Cancel);
                return new { ok = true };
            case "voice.session":
                var id = args.OptStr("conversationId");
                if (args.Bool("active"))
                {
                    if (!_overlayOpen)
                    {
                        // 新开一次语音对话：上次念过的话不再拿来比
                        Gate.Reset();
                    }
                    _overlayOpen = true;
                    if (id is not null)
                    {
                        _conversationId = id;
                    }
                }
                else if (id is null || id == _conversationId)
                {
                    _overlayOpen = false;
                    _conversationId = null;
                    Gate.Quiet(_clock());
                    await StopMonitorAsync();
                    await FinishCurrentAsync(Finish.Cancel);
                }
                await ReconcileWakeAsync();
                return new { ok = true };
            case "voice.prefs":
                _extras.SavePrefs?.Invoke(new VoicePrefs(args.Bool("wake"), args.Bool("bargeIn")));
                await ReconcileWakeAsync();
                return Prefs();
            case "voice.confirmable":
                var target = ConfirmTarget(args.Str("requestId"), out var why);
                return new { voice = target is not null, reason = why };
            case "voice.confirm":
                return ConfirmByVoice(args.Str("requestId"), args.Str("text"));
            case "voice.quick":
                // 这句是不是本机快捷命令（「打开 ERP」「点保存」「往下翻」）：是的话界面先把对话转成办事再发。
                // 只是提示：真正替模型给出调用的是 VoiceQuickCommandExtension，这一轮开始时宿主自己再认一遍
                return new { quick = QuickCommands.Parse(args.Str("text")) is not null };
            case "voice.monitor":
                return args.Bool("on")
                    ? await StartMonitorAsync(args.OptStr("language") ?? "zh-CN", ct)
                    : await StopMonitorAsync();
            default:
                throw new ArgumentException($"未知的方法：{method}");
        }
    }

    // ---------- 运行扩展：语音对话里的这一轮，回答要口语、简短 ----------

    string IRunExtension<RunScope>.Id => ExtensionId;

    // 对话模式也要口语回答（语音对话默认就是对话模式）
    bool IRunExtension<RunScope>.InChat => true;

    ValueTask<RunContribution?> IRunExtension<RunScope>.PrepareAsync(RunScope scope, CancellationToken ct) =>
        ValueTask.FromResult(scope.Conversation.Id == _conversationId && !scope.Unattended
            ? new RunContribution { SystemPrompt = PromptFor(scope.Conversation.Mode) }
            : null);

    /// <summary>这个模式的语音对话要求：对话模式多一条「要动手做事就回记号」。</summary>
    public static string PromptFor(ConversationMode mode) => mode == ConversationMode.Chat ? SpokenPrompt + ChatHandoffPrompt : SpokenPrompt;

    // ---------- 听 ----------

    private async Task<object> StatusAsync(CancellationToken ct)
    {
        MeetingServerStatus? st;
        try
        {
            st = await _status(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            st = null;
        }
        bool mic;
        using (var probe = _mic())
        {
            mic = probe is not null;
        }
        return new
        {
            enabled = st?.Enabled == true,
            configured = st?.Configured == true,
            leftSeconds = st?.LeftSeconds ?? 0,
            mic,
            prefs = Prefs(),
        };
    }

    /// <summary>员工的偏好 + IT 允许了哪些（界面据此显示开关）。</summary>
    private object Prefs()
    {
        var prefs = _extras.Prefs();
        return new
        {
            wake = prefs.Wake,
            bargeIn = prefs.BargeIn,
            wakeAllowed = _extras.WakeSpotter is not null && _extras.WakeAllowed(),
            wakePhrase = WakePhrases.Hint(_extras.Language()),
            wakeProblem = _wakeProblem ?? "",
            bargeInSupported = _extras.Loopback is not null,
            confirmAllowed = _extras.ConfirmAllowed(),
        };
    }

    private static object Fail(string kind, string message) => new { ok = false, turn = 0, kind, message };

    private async Task<object> ListenAsync(string language, CancellationToken ct)
    {
        if (_busyReason() is { Length: > 0 } busy)
        {
            return Fail("busy", busy);
        }
        MeetingServerStatus? st;
        try
        {
            st = await _status(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Fail("offline", "连不上服务器");
        }
        if (st is null)
        {
            return Fail("unsupported", "服务器版本太旧，还不支持语音对话");
        }
        if (!st.Enabled)
        {
            return Fail("disabled", "语音对话还没有开放，请联系 IT 在安全中心打开");
        }
        if (!st.Configured)
        {
            return Fail("not_configured", "还没有配置实时语音识别模型，请联系 IT");
        }
        if (st.LeftSeconds <= 0)
        {
            return Fail("quota_exceeded", "今天的语音转写时长用完了");
        }

        await StopMonitorAsync();
        await FinishCurrentAsync(Finish.Cancel);
        await StopWakeAsync();
        var mic = _mic();
        if (mic is null)
        {
            return Fail("no_mic", "这台电脑没有可用的麦克风");
        }
        await _gate.WaitAsync(ct);
        Turn turn;
        try
        {
            turn = new Turn(this, Interlocked.Increment(ref _turnId), mic, _transcriber(), language, null);
            _turn = turn;
        }
        finally
        {
            _gate.Release();
        }
        RaiseListening(true);
        try
        {
            await turn.StartAsync(ct);
        }
        catch (MeetingException ex)
        {
            await turn.EndAsync(Finish.Cancel);
            return Fail(ex.Kind, ex.Message);
        }
        return new { ok = true, turn = turn.Id, kind = "", message = "" };
    }

    private async Task FinishCurrentAsync(Finish how)
    {
        Turn? turn;
        await _gate.WaitAsync();
        try
        {
            turn = _turn;
        }
        finally
        {
            _gate.Release();
        }
        if (turn is not null)
        {
            await turn.EndAsync(how);
        }
    }

    private void Ended(Turn turn)
    {
        _gate.Wait();
        try
        {
            if (!ReferenceEquals(_turn, turn))
            {
                return;
            }
            _turn = null;
        }
        finally
        {
            _gate.Release();
        }
        RaiseListening(false);
    }

    public async ValueTask DisposeAsync()
    {
        _overlayOpen = false;
        _conversationId = null;
        await StopMonitorAsync();
        await FinishCurrentAsync(Finish.Cancel);
        await StopWakeAsync();
    }

    // ---------- 第二期：语音确认 ----------

    /// <summary>找到能用语音回答的确认；不能时 why 说明原因（界面显示「请点屏幕确认」）。</summary>
    private VoiceConfirmTarget? ConfirmTarget(string requestId, out string why)
    {
        if (!_extras.ConfirmAllowed())
        {
            why = "disabled";
            return null;
        }
        var target = requestId.Length > 0 ? _extras.FindConfirm(requestId) : null;
        if (target is null)
        {
            why = "gone";
            return null;
        }
        // 只认语音对话浮层开着的那个对话：别的对话的确认员工未必看得到
        if (_conversationId is null || target.ConversationId != _conversationId)
        {
            why = "not_voice";
            return null;
        }
        if (!VoiceConfirmRules.Eligible(target.Request))
        {
            why = "click";
            return null;
        }
        why = "";
        return target;
    }

    private object ConfirmByVoice(string requestId, string text)
    {
        if (ConfirmTarget(requestId, out var why) is not { } target)
        {
            return new { ok = false, answer = "", reason = why };
        }
        var answer = VoiceIntent.Parse(text);
        if (VoiceConfirmRules.ChoiceFor(answer) is not { } choice)
        {
            return new { ok = true, answer = "none", reason = "" };
        }
        _extras.Audit?.Invoke(new AuditEntry
        {
            ConversationId = target.ConversationId,
            ToolName = "voice.confirm",
            Arguments = System.Text.Json.JsonSerializer.Serialize(new { tool = target.Request.Call.Name, heard = text.Length > 40 ? text[..40] : text }),
            Scene = "agent",
            Risk = "confirm",
            Decision = choice == ConfirmChoice.AllowOnce ? "approved" : "rejected",
            Status = "ok",
            Summary = $"语音{(choice == ConfirmChoice.AllowOnce ? "确认" : "拒绝")}：{target.Request.Summary}",
            Actor = target.Request.Actor is { } actor ? "expert:" + actor.ExpertId : "main",
            SubtaskId = target.Request.Actor?.SubtaskId,
        });
        target.Resolve(choice);
        return new { ok = true, answer = answer == VoiceAnswer.Yes ? "yes" : "no", reason = "" };
    }

    // ---------- 第二期：唤醒词 ----------

    /// <summary>
    /// 按现在的情况开、关唤醒词：IT 允许 + 员工打开 + 浮层没开 + 没在听 + 麦克风没被录音纪要占着时才听。
    /// 宿主每隔几秒调一次（安全中心开关、录音纪要状态变了都能跟上），浮层开关、偏好变了时这里也会调。
    /// </summary>
    public async Task ReconcileWakeAsync()
    {
        var want = _extras.WakeSpotter is not null && _extras.WakeAllowed() && _extras.Prefs().Wake
            && !_overlayOpen && _conversationId is null && _turn is null && _monitor is null && _busyReason() is null;
        if (!want)
        {
            await StopWakeAsync();
            return;
        }
        await _wakeGate.WaitAsync();
        try
        {
            if (_spotter is not null || _wakeProblem is not null)
            {
                return;
            }
            var spotter = _extras.WakeSpotter!();
            if (spotter is null)
            {
                _wakeProblem = "这台电脑用不了唤醒词";
                _extras.Log?.Invoke("唤醒词用不了：" + _wakeProblem);
                return;
            }
            spotter.Heard += OnWakeHeard;
            string? problem;
            try
            {
                problem = await spotter.StartAsync(_extras.Language(), WakePhrases.All, CancellationToken.None);
            }
            catch (Exception ex)
            {
                problem = "唤醒词启动失败：" + ex.Message;
            }
            if (problem is not null)
            {
                spotter.Heard -= OnWakeHeard;
                await spotter.DisposeAsync();
                // 记下原因，不再反复试（员工重新打开开关时再试）
                _wakeProblem = problem;
                _extras.Log?.Invoke("唤醒词用不了：" + problem);
                return;
            }
            _spotter = spotter;
            _extras.Log?.Invoke($"唤醒词开始听（{_extras.Language()}，说「{WakePhrases.Hint(_extras.Language())}」）");
        }
        finally
        {
            _wakeGate.Release();
        }
    }

    private async Task StopWakeAsync()
    {
        await _wakeGate.WaitAsync();
        try
        {
            var spotter = _spotter;
            _spotter = null;
            if (!(_extras.Prefs().Wake && _extras.WakeAllowed()))
            {
                // 员工关了开关、IT 关了：下次打开时重新试
                _wakeProblem = null;
            }
            if (spotter is null)
            {
                return;
            }
            spotter.Heard -= OnWakeHeard;
            try
            {
                await spotter.StopAsync();
            }
            catch (Exception)
            {
            }
            await spotter.DisposeAsync();
        }
        finally
        {
            _wakeGate.Release();
        }
    }

    private void OnWakeHeard(string phrase)
    {
        // 一句「你好小飞」可能连着报两次
        var now = _clock();
        if (now - Interlocked.Exchange(ref _wokeAt, now) < 3000)
        {
            return;
        }
        _extras.Log?.Invoke("唤醒词：听到了");
        _ = StopWakeAsync();
        _extras.OnWake?.Invoke();
        _post(new { type = "voice.wake", phrase });
    }

    // ---------- 第二期：说话打断 ----------

    private async Task<object> StartMonitorAsync(string language, CancellationToken ct)
    {
        await StopMonitorAsync();
        if (_extras.Loopback is null || !_extras.Prefs().BargeIn || _conversationId is null || _busyReason() is not null)
        {
            return new { ok = false };
        }
        // 打断后要马上转写：现在先确认还能转（开着、配了、有额度），到时候不用再等一次网络
        MeetingServerStatus? st;
        try
        {
            st = await _status(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new { ok = false };
        }
        if (st is not { Enabled: true, Configured: true } || st.LeftSeconds <= 0)
        {
            return new { ok = false };
        }
        var mic = _mic();
        var speaker = _extras.Loopback();
        if (mic is null || speaker is null)
        {
            mic?.Dispose();
            speaker?.Dispose();
            return new { ok = false };
        }
        var monitor = new Monitor(this, mic, speaker, language);
        await _gate.WaitAsync(ct);
        try
        {
            _monitor = monitor;
        }
        finally
        {
            _gate.Release();
        }
        try
        {
            monitor.Start();
        }
        catch (Exception)
        {
            await StopMonitorAsync();
            return new { ok = false };
        }
        return new { ok = true };
    }

    private async Task<object> StopMonitorAsync()
    {
        Monitor? monitor;
        await _gate.WaitAsync();
        try
        {
            monitor = _monitor;
            _monitor = null;
        }
        finally
        {
            _gate.Release();
        }
        monitor?.Stop(disposeMic: true);
        return new { ok = true };
    }

    /// <summary>员工开口了：停掉监听，麦克风和刚才那一下的声音直接交给新的一句。</summary>
    private async Task BargeInAsync(Monitor monitor)
    {
        await _gate.WaitAsync();
        try
        {
            if (!ReferenceEquals(_monitor, monitor))
            {
                return;
            }
            _monitor = null;
        }
        finally
        {
            _gate.Release();
        }
        var (mic, prefill) = monitor.Stop(disposeMic: false);
        await FinishCurrentAsync(Finish.Cancel);
        Turn turn;
        await _gate.WaitAsync();
        try
        {
            turn = new Turn(this, Interlocked.Increment(ref _turnId), mic, _transcriber(), monitor.Language, prefill);
            _turn = turn;
        }
        finally
        {
            _gate.Release();
        }
        RaiseListening(true);
        // 先告诉界面：疑似打断，先停下来（暂停，不扔掉）；识别出员工真在说话才算打断（voice.bargein.confirm），
        // 不是就接着念（voice.bargein.false）。参照 LiveKit 的 min_interruption_words + resume_false_interruption
        _post(new { type = "voice.bargein", turn = turn.Id, candidate = true });
        try
        {
            await turn.StartAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            await turn.EndAsync(Finish.Cancel);
            _post(new { type = "voice.error", turn = turn.Id, kind = ex is MeetingException m ? m.Kind : "asr_failed", message = ex.Message });
        }
    }

    /// <summary>AI 念的时候：麦克风 + 扬声器环回一起录，只算响度，不转写、不上传。</summary>
    private sealed class Monitor
    {
        private const int PrefillMs = 800;
        private readonly VoiceFeature _owner;
        private readonly IAudioSource _mic;
        private readonly IAudioSource _speaker;
        private readonly BargeInDetector _detector;
        private readonly Queue<byte[]> _recent = new();
        private readonly object _lock = new();
        private int _recentMs;
        private int _stopped;

        public Monitor(VoiceFeature owner, IAudioSource mic, IAudioSource speaker, string language)
        {
            _owner = owner;
            _mic = mic;
            _speaker = speaker;
            Language = language;
            _detector = new BargeInDetector(owner.BargeIn, owner._clock());
        }

        public string Language { get; }

        public void Start()
        {
            _speaker.Samples += OnSpeaker;
            _mic.Samples += OnMic;
            _speaker.Start();
            _mic.Start();
        }

        private void OnSpeaker(short[] samples)
        {
            var rms = BargeInDetector.Rms(samples);
            lock (_lock)
            {
                _detector.OnReference(rms, _owner._clock());
            }
        }

        private void OnMic(short[] samples)
        {
            if (Volatile.Read(ref _stopped) != 0)
            {
                return;
            }
            var bytes = new byte[samples.Length * 2];
            Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
            var ms = samples.Length / 16;
            bool hit;
            lock (_lock)
            {
                _recent.Enqueue(bytes);
                _recentMs += ms;
                while (_recentMs > PrefillMs && _recent.Count > 1)
                {
                    _recentMs -= _recent.Dequeue().Length / 32;
                }
                hit = _detector.OnMic(BargeInDetector.Rms(samples), ms, _owner._clock());
            }
            if (hit && Volatile.Read(ref _stopped) == 0)
            {
                _ = _owner.BargeInAsync(this);
            }
        }

        /// <summary>停下；disposeMic=false 时麦克风接着开着，连同最近的声音交给下一句。</summary>
        public (IAudioSource Mic, IReadOnlyList<byte[]> Recent) Stop(bool disposeMic)
        {
            if (Interlocked.Exchange(ref _stopped, 1) != 0)
            {
                return (_mic, Array.Empty<byte[]>());
            }
            _speaker.Samples -= OnSpeaker;
            _mic.Samples -= OnMic;
            try
            {
                _speaker.Stop();
            }
            catch (Exception)
            {
            }
            _speaker.Dispose();
            if (disposeMic)
            {
                try
                {
                    _mic.Stop();
                }
                catch (Exception)
                {
                }
                _mic.Dispose();
                return (_mic, Array.Empty<byte[]>());
            }
            lock (_lock)
            {
                return (_mic, _recent.ToList());
            }
        }
    }

    private enum Finish
    {
        End,
        Timeout,
        Cancel,
        Error,

        /// <summary>疑似打断等了一会儿也没识别出员工的话：误打断，界面接着念。</summary>
        FalseInterruption,
    }

    /// <summary>一句话：一个麦克风 + 一条转写连接，说完（或超时、取消、出错）就全部关掉。</summary>
    private sealed class Turn
    {
        private readonly VoiceFeature _owner;
        private readonly IAudioSource _mic;
        private readonly IRealtimeTranscriber _asr;
        private readonly string _separator;
        private readonly string _language;
        private readonly Channel<byte[]> _audio = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(100) { FullMode = BoundedChannelFullMode.DropOldest });
        private readonly CancellationTokenSource _cts = new();
        private readonly List<string> _finals = new();
        private readonly object _lock = new();
        private UtteranceDetector? _detector;
        private string _partial = "";
        private string _errorKind = "";
        private string _errorMessage = "";
        private Task? _pump;
        private Task? _tick;
        private int _ended;

        private readonly IReadOnlyList<byte[]>? _prefill;

        /// <summary>说话打断开的这一句：还没确认是员工在说话（可能是回声、咳嗽）。确认前不往界面推识别出的字。</summary>
        private bool _candidate;
        private readonly long _startedAt;

        /// <param name="prefill">说话打断时，员工开口那一下已经录到的声音：先送去转写，不丢开头的字。有它就是疑似打断。</param>
        public Turn(VoiceFeature owner, int id, IAudioSource mic, IRealtimeTranscriber asr, string language, IReadOnlyList<byte[]>? prefill)
        {
            _owner = owner;
            _prefill = prefill;
            _candidate = prefill is not null;
            _startedAt = owner._clock();
            Id = id;
            _mic = mic;
            _asr = asr;
            _language = language;
            // 中文、日文句子之间不加空格；越南语、英语要加
            _separator = language.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "" : " ";
        }

        public int Id { get; }

        public async Task StartAsync(CancellationToken ct)
        {
            _asr.Event += OnTranscript;
            if (_prefill is not null)
            {
                // 打断时麦克风一直开着：先接上，连接转写服务这一会儿说的话排在队里，连上后一起送
                foreach (var chunk in _prefill)
                {
                    _audio.Writer.TryWrite(chunk);
                }
                _mic.Samples += OnSamples;
            }
            await _asr.StartAsync(_language, ct);
            lock (_lock)
            {
                _detector = new UtteranceDetector(_owner._timing, _owner._clock());
                if (_prefill is not null)
                {
                    // 员工已经在说了：别按「一直没人说话」收掉
                    _detector.OnLevel(1, _owner._clock());
                }
            }
            if (_prefill is null)
            {
                _mic.Samples += OnSamples;
            }
            _mic.Start();
            _pump = Task.Run(PumpAsync);
            _tick = Task.Run(TickAsync);
            _owner._post(new { type = "voice.listening", turn = Id });
        }

        private string Text()
        {
            lock (_lock)
            {
                var parts = _finals.Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
                if (_partial.Trim().Length > 0)
                {
                    parts.Add(_partial.Trim());
                }
                return string.Join(_separator, parts);
            }
        }

        private void OnSamples(short[] samples)
        {
            if (Volatile.Read(ref _ended) != 0)
            {
                return;
            }
            // 普通的一句：AI 在念、刚念完余音还在时，麦克风的声音不送去识别（打断那一句的声音由打断判断管）
            if (_prefill is null && !_owner.Gate.MicOpen(_owner._clock()))
            {
                return;
            }
            var bytes = new byte[samples.Length * 2];
            Buffer.BlockCopy(samples, 0, bytes, 0, bytes.Length);
            var level = LevelMeter.Measure(bytes);
            lock (_lock)
            {
                _detector?.OnLevel(level, _owner._clock());
            }
            _audio.Writer.TryWrite(bytes);
            _owner._post(new { type = "voice.level", turn = Id, level = Math.Round(level, 3) });
        }

        private void OnTranscript(TranscriptEvent e)
        {
            switch (e.Type)
            {
                case "partial":
                    lock (_lock)
                    {
                        _partial = e.Text;
                    }
                    break;
                case "final":
                    lock (_lock)
                    {
                        _finals.Add(e.Text);
                        _partial = "";
                    }
                    break;
                case "error":
                    lock (_lock)
                    {
                        _errorKind = e.Kind.Length > 0 ? e.Kind : "asr_failed";
                        _errorMessage = e.Message;
                    }
                    _ = EndAsync(Finish.Error);
                    return;
                default:
                    return;
            }
            var text = Text();
            lock (_lock)
            {
                _detector?.OnText(text, _owner._clock());
            }
            if (Volatile.Read(ref _ended) != 0)
            {
                return;
            }
            if (Volatile.Read(ref _candidate))
            {
                // 疑似打断：识别出够多不是 AI 自己念过的字，才算员工真在说话
                if (_owner.Gate.JudgeInterruption(text, _owner._clock() - _startedAt, finished: false) != InterruptVerdict.Confirmed)
                {
                    return;
                }
                Volatile.Write(ref _candidate, false);
                _owner._post(new { type = "voice.bargein.confirm", turn = Id });
            }
            else if (_owner.Gate.IsEcho(text, _owner._clock()))
            {
                // AI 自己的声音（回声的尾巴）：不显示
                return;
            }
            _owner._post(new { type = "voice.partial", turn = Id, text });
        }

        private async Task PumpAsync()
        {
            try
            {
                await foreach (var chunk in _audio.Reader.ReadAllAsync(_cts.Token))
                {
                    await _asr.SendAsync(chunk, _cts.Token);
                }
            }
            catch (Exception)
            {
                // 取消、断网：结束时统一处理
            }
        }

        private async Task TickAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    await Task.Delay(100, _cts.Token);
                    if (Volatile.Read(ref _candidate)
                        && _owner.Gate.JudgeInterruption(Text(), _owner._clock() - _startedAt, finished: false) == InterruptVerdict.False)
                    {
                        _ = EndAsync(Finish.FalseInterruption);
                        return;
                    }
                    UtteranceDecision decision;
                    lock (_lock)
                    {
                        decision = _detector?.Check(_owner._clock()) ?? UtteranceDecision.Continue;
                    }
                    if (decision == UtteranceDecision.End)
                    {
                        _ = EndAsync(Finish.End);
                        return;
                    }
                    if (decision == UtteranceDecision.Timeout)
                    {
                        _ = EndAsync(Finish.Timeout);
                        return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        private void PostUtterance(string text)
        {
            // answer：这句是不是「确认 / 取消 / 结束」这类短句（界面用来做语音确认、说「结束」关掉浮层）
            var answer = VoiceIntent.Parse(text) switch
            {
                VoiceAnswer.Yes => "yes",
                VoiceAnswer.No => "no",
                VoiceAnswer.End => "end",
                _ => "",
            };
            _owner._post(new { type = "voice.utterance", turn = Id, text, answer });
        }

        public async Task EndAsync(Finish how)
        {
            if (Interlocked.Exchange(ref _ended, 1) != 0)
            {
                return;
            }
            try
            {
                _mic.Samples -= OnSamples;
                try
                {
                    _mic.Stop();
                }
                catch (Exception)
                {
                }
                _audio.Writer.TryComplete();
                if (_pump is not null)
                {
                    await Task.WhenAny(_pump, Task.Delay(1000));
                }
                if (how == Finish.End)
                {
                    // 让服务端把最后半句定稿（最多等 2 秒）
                    await _asr.StopAsync(TimeSpan.FromSeconds(2));
                }
                _cts.Cancel();
                switch (how)
                {
                    case Finish.End when Volatile.Read(ref _candidate):
                        // 疑似打断收尾了：最后定稿的字里有员工的话就算打断，没有就是误打断
                        if (_owner.Gate.JudgeInterruption(Text(), _owner._clock() - _startedAt, finished: true) == InterruptVerdict.Confirmed)
                        {
                            Volatile.Write(ref _candidate, false);
                            _owner._post(new { type = "voice.bargein.confirm", turn = Id });
                            PostUtterance(Text());
                        }
                        else
                        {
                            _owner._post(new { type = "voice.bargein.false", turn = Id });
                        }
                        break;
                    case Finish.FalseInterruption:
                        _owner._post(new { type = "voice.bargein.false", turn = Id });
                        break;
                    case Finish.End when _owner.Gate.IsEcho(Text(), _owner._clock()):
                        // 听到的是 AI 自己刚念的话（回声）：不发出去，界面接着听
                        _owner._post(new { type = "voice.echo", turn = Id });
                        break;
                    case Finish.End:
                        var text = Text();
                        if (text.Length > 0)
                        {
                            PostUtterance(text);
                        }
                        else
                        {
                            _owner._post(new { type = "voice.timeout", turn = Id });
                        }
                        break;
                    case Finish.Timeout:
                        _owner._post(new { type = "voice.timeout", turn = Id });
                        break;
                    case Finish.Error:
                        string kind, message;
                        lock (_lock)
                        {
                            kind = _errorKind;
                            message = _errorMessage;
                        }
                        _owner._post(new { type = "voice.error", turn = Id, kind, message });
                        break;
                }
            }
            finally
            {
                _asr.Event -= OnTranscript;
                await _asr.DisposeAsync();
                _mic.Dispose();
                _owner.Ended(this);
                _ = _owner.ReconcileWakeAsync();
            }
        }
    }
}
