using System.Threading.Channels;
using Flyknit.Core.Agent.Extensions;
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
        "- 员工的话是语音识别出来的，可能有同音错字，按意思理解；听不清或有歧义时先用一句话问清楚，不要猜着去做会改东西的事；\n" +
        "- 用员工说话的语言回答。";

    private readonly Func<IAudioSource?> _mic;
    private readonly Func<IRealtimeTranscriber> _transcriber;
    private readonly Func<CancellationToken, Task<MeetingServerStatus?>> _status;
    private readonly Action<object> _post;
    private readonly Func<string?> _busyReason;
    private readonly VoiceTiming _timing;
    private readonly Func<long> _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Turn? _turn;
    private int _turnId;
    private volatile string? _conversationId;

    /// <param name="mic">每句开一个麦克风（宿主：winmm 麦克风）；没有麦克风返回 null。</param>
    /// <param name="transcriber">每句一条转写连接（宿主：带 purpose=voice 的服务端实时转写）。</param>
    /// <param name="status">服务端的语音对话设置（/api/v1/speech/voice-status）；老服务端返回 null。</param>
    /// <param name="busyReason">麦克风正被别的功能占着（比如正在录音纪要）时返回原因，这时不开始。</param>
    public VoiceFeature(Func<IAudioSource?> mic, Func<IRealtimeTranscriber> transcriber,
        Func<CancellationToken, Task<MeetingServerStatus?>> status, Action<object> post,
        Func<string?>? busyReason = null, VoiceTiming? timing = null, Func<long>? clock = null)
    {
        _mic = mic;
        _transcriber = transcriber;
        _status = status;
        _post = post;
        _busyReason = busyReason ?? (() => null);
        _timing = timing ?? new VoiceTiming();
        _clock = clock ?? (() => Environment.TickCount64);
    }

    public IReadOnlyCollection<string> Methods { get; } = new[] { "voice.status", "voice.listen", "voice.commit", "voice.cancel", "voice.session" };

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
            case "voice.cancel":
                await FinishCurrentAsync(Finish.Cancel);
                return new { ok = true };
            case "voice.session":
                var id = args.OptStr("conversationId");
                if (args.Bool("active") && id is not null)
                {
                    _conversationId = id;
                }
                else if (id is null || id == _conversationId)
                {
                    _conversationId = null;
                    await FinishCurrentAsync(Finish.Cancel);
                }
                return new { ok = true };
            default:
                throw new ArgumentException($"未知的方法：{method}");
        }
    }

    // ---------- 运行扩展：语音对话里的这一轮，回答要口语、简短 ----------

    string IRunExtension<RunScope>.Id => ExtensionId;

    ValueTask<RunContribution?> IRunExtension<RunScope>.PrepareAsync(RunScope scope, CancellationToken ct) =>
        ValueTask.FromResult(scope.Conversation.Id == _conversationId && !scope.Unattended
            ? new RunContribution { SystemPrompt = SpokenPrompt }
            : null);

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

        await FinishCurrentAsync(Finish.Cancel);
        var mic = _mic();
        if (mic is null)
        {
            return Fail("no_mic", "这台电脑没有可用的麦克风");
        }
        await _gate.WaitAsync(ct);
        Turn turn;
        try
        {
            turn = new Turn(this, Interlocked.Increment(ref _turnId), mic, _transcriber(), language);
            _turn = turn;
        }
        finally
        {
            _gate.Release();
        }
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
            if (ReferenceEquals(_turn, turn))
            {
                _turn = null;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _conversationId = null;
        await FinishCurrentAsync(Finish.Cancel);
    }

    private enum Finish
    {
        End,
        Timeout,
        Cancel,
        Error,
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

        public Turn(VoiceFeature owner, int id, IAudioSource mic, IRealtimeTranscriber asr, string language)
        {
            _owner = owner;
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
            await _asr.StartAsync(_language, ct);
            lock (_lock)
            {
                _detector = new UtteranceDetector(_owner._timing, _owner._clock());
            }
            _mic.Samples += OnSamples;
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
            if (Volatile.Read(ref _ended) == 0)
            {
                _owner._post(new { type = "voice.partial", turn = Id, text });
            }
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
                    case Finish.End:
                        var text = Text();
                        if (text.Length > 0)
                        {
                            _owner._post(new { type = "voice.utterance", turn = Id, text });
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
            }
        }
    }
}
