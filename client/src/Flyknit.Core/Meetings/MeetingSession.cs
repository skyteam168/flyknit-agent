using System.Diagnostics;

namespace Flyknit.Core.Meetings;

/// <summary>一路声音：麦克风或系统播放的声音（宿主实现：winmm 麦克风、WASAPI 环回）。送出来的已经是 16kHz 单声道 16 位。</summary>
public interface IAudioSource : IDisposable
{
    event Action<short[]>? Samples;

    void Start();

    void Stop();
}

/// <summary>
/// 一次录音纪要：两路声音混成一路 → 写进本机 WAV → 同时送去实时转写。
///
/// - 节奏按真实时间走（每 100 毫秒取一块），某一路没声音就补静音，录音文件和时间轴始终对得上；
/// - 暂停 = 停掉声音和这一段转写；继续 = 新的一段，时间接着录音文件的长度往后算；
/// - 转写断了（网络、服务端忙）不影响录音，隔几秒自动重连；额度用完、没开放就不再重连，录音照常；
/// - 定稿的句子随时存进 meeting.json，程序意外退出也不丢。
/// </summary>
public sealed class MeetingSession : IAsyncDisposable
{
    public const int Mic = 0;
    public const int System = 1;

    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(5);
    private static readonly HashSet<string> NoRetry = new(StringComparer.Ordinal) { "disabled", "not_configured", "quota_exceeded", "bad_request" };

    private readonly MeetingStore _store;
    private readonly IAudioSource?[] _sources;
    private readonly Func<IRealtimeTranscriber> _newTranscriber;
    private readonly Action<object> _post;
    private readonly PcmMixer _mixer = new(2);
    private readonly object _gate = new();

    private WavFileWriter? _wav;
    private IRealtimeTranscriber? _asr;
    private CancellationTokenSource? _loop;
    private Task? _loopTask;
    private long _segmentOffsetMs;
    private bool _asrBlocked;
    private DateTimeOffset _nextReconnect = DateTimeOffset.MinValue;
    private string _partial = "";
    private int _connecting;
    /// <summary>每 100 毫秒两路声音的能量（毫秒、麦克风、电脑声音），用来判断一句话是谁说的</summary>
    private readonly List<(long Ms, double Mic, double Sys)> _energy = new();

    public MeetingSession(MeetingStore store, IAudioSource? mic, IAudioSource? system, Func<IRealtimeTranscriber> newTranscriber, Action<object> post)
    {
        _store = store;
        _sources = new[] { mic, system };
        _newTranscriber = newTranscriber;
        _post = post;
        for (var i = 0; i < _sources.Length; i++)
        {
            var index = i;
            if (_sources[i] is { } s)
            {
                s.Samples += samples => _mixer.Push(index, samples);
            }
        }
    }

    public MeetingRecord? Record { get; private set; }

    /// <summary>测试用：不按真实时间自动取声音，由测试自己调 <see cref="ProcessFrameAsync"/>。</summary>
    public bool ManualClock { get; init; }

    /// <summary>recording / paused / ended</summary>
    public string Status { get; private set; } = "idle";

    public string Partial => _partial;

    public string AsrState { get; private set; } = "idle"; // live / offline / blocked

    public string AsrMessage { get; private set; } = "";

    public long ElapsedMs => _wav is null ? Record?.DurationMs ?? 0 : MeetingAudio.MillisOf(_wav.DataBytes);

    public async Task StartAsync(string language, bool mic, bool system, CancellationToken ct) =>
        await StartAsync(language, mic, system, "general", ct);

    public async Task StartAsync(string language, bool mic, bool system, string template, CancellationToken ct)
    {
        if (!mic && !system)
        {
            throw new MeetingException("至少要录一路声音（麦克风或电脑声音）", "bad_request");
        }
        if ((mic && _sources[Mic] is null) || (system && _sources[System] is null))
        {
            throw new MeetingException(mic && _sources[Mic] is null ? "这台电脑没有可用的麦克风" : "这台电脑录不了系统声音", "no_device");
        }
        Record = _store.Create(DateTimeOffset.Now, language, mic, system);
        Record.Title = Record.StartedAt.LocalDateTime.ToString("M月d日 HH:mm");
        Record.Template = MeetingTemplates.Normalize(template);
        _store.Save(Record);
        _wav = new WavFileWriter(_store.AudioPath(Record.Id));
        try
        {
            await BeginSegmentAsync(ct);
        }
        catch (MeetingException)
        {
            // 一路声音都开不了：这场没录成，别在历史里留一条空记录
            _wav.Dispose();
            _wav = null;
            _store.Delete(Record.Id);
            Record = null;
            throw;
        }
    }

    public async Task PauseAsync()
    {
        if (Status != "recording")
        {
            return;
        }
        await EndSegmentAsync();
        Status = "paused";
        Persist();
        PostState();
    }

    public async Task ResumeAsync(CancellationToken ct)
    {
        if (Status != "paused")
        {
            return;
        }
        await BeginSegmentAsync(ct);
    }

    /// <summary>结束：收尾最后几句、写好录音和转写稿，返回记录。</summary>
    public async Task<MeetingRecord> StopAsync(string notes)
    {
        if (Record is null)
        {
            throw new MeetingException("没有在录音", "bad_request");
        }
        if (Status == "recording")
        {
            await EndSegmentAsync();
        }
        Record.Notes = notes ?? Record.Notes;
        Record.DurationMs = ElapsedMs;
        Record.EndedAt = DateTimeOffset.Now;
        _wav?.Dispose();
        _wav = null;
        Status = "ended";
        _store.WriteTranscript(Record);
        _store.Save(Record);
        PostState();
        return Record;
    }

    public void SetSources(bool mic, bool system)
    {
        if (Record is null)
        {
            return;
        }
        if (!mic && !system)
        {
            throw new MeetingException("至少要录一路声音（麦克风或电脑声音）", "bad_request");
        }
        Apply(Mic, mic && _sources[Mic] is not null);
        Apply(System, system && _sources[System] is not null);
        Record.Mic = mic;
        Record.System = system;
        Persist();
        PostState();

        void Apply(int index, bool on)
        {
            _mixer.SetEnabled(index, on);
            if (Status != "recording" || _sources[index] is not { } s)
            {
                return;
            }
            try
            {
                if (on)
                {
                    s.Start();
                }
                else
                {
                    s.Stop();
                }
            }
            catch (Exception ex)
            {
                _post(new { type = "meeting.error", kind = "no_device", message = ex.Message });
            }
        }
    }

    public void SetNotes(string notes)
    {
        if (Record is null)
        {
            return;
        }
        Record.Notes = notes;
        Persist();
    }

    /// <summary>员工在会议面板里改标题 / 笔记 / 纪要 / 附件：改内存里的记录并存盘，标题变了界面跟着变</summary>
    public void Edit(Action<MeetingRecord> change)
    {
        if (Record is null)
        {
            return;
        }
        lock (_gate)
        {
            change(Record);
        }
        Persist();
        PostState();
    }

    // ---------- 录音一段 ----------

    private async Task BeginSegmentAsync(CancellationToken ct)
    {
        var rec = Record!;
        _segmentOffsetMs = ElapsedMs;
        _mixer.SetEnabled(Mic, rec.Mic);
        _mixer.SetEnabled(System, rec.System);
        // 两路分开开：一路开不了（比如声卡不支持录电脑声音）就用另一路接着录，提示一下，不整场失败
        var failures = new List<string>();
        foreach (var (index, on) in new[] { (Mic, rec.Mic), (System, rec.System) })
        {
            if (!on || _sources[index] is not { } source)
            {
                continue;
            }
            try
            {
                source.Start();
            }
            catch (Exception ex)
            {
                failures.Add(ex.Message);
                _mixer.SetEnabled(index, false);
                if (index == Mic)
                {
                    rec.Mic = false;
                }
                else
                {
                    rec.System = false;
                }
            }
        }
        if (!rec.Mic && !rec.System)
        {
            StopSources();
            throw new MeetingException(string.Join("；", failures), "no_device");
        }
        if (failures.Count > 0)
        {
            _post(new { type = "meeting.error", kind = "no_device", message = failures[0] + "。先只录另一路声音，可以在设置按钮里再试" });
        }
        Status = "recording";
        // 先开始录（声音一刻不丢），再连转写；连上之前的那几百毫秒只进录音文件
        _loop = new CancellationTokenSource();
        var token = _loop.Token;
        _loopTask = ManualClock ? Task.CompletedTask : Task.Run(() => PumpAsync(token));
        PostState();
        await ConnectAsync(ct);
    }

    private async Task EndSegmentAsync()
    {
        if (_loop is not null)
        {
            _loop.Cancel();
            try
            {
                if (_loopTask is not null)
                {
                    await _loopTask;
                }
            }
            catch (OperationCanceledException)
            {
            }
            _loop.Dispose();
            _loop = null;
        }
        StopSources();
        await DisconnectAsync();
        _partial = "";
    }

    private void StopSources()
    {
        foreach (var s in _sources)
        {
            try
            {
                s?.Stop();
            }
            catch (Exception)
            {
                // 设备已经拔了：不影响收尾
            }
        }
    }

    /// <summary>每 100 毫秒取一块：写文件、算音量、送转写。按真实时间补齐，避免定时器抖动让录音变短。</summary>
    private async Task PumpAsync(CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        long produced = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(MeetingAudio.FrameMillis, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            var due = clock.ElapsedMilliseconds * MeetingAudio.SampleRate / 1000 - produced;
            while (due >= MeetingAudio.FrameSamples)
            {
                var energies = new double[2];
                await ProcessFrameAsync(_mixer.Pull(MeetingAudio.FrameSamples, energies), energies);
                produced += MeetingAudio.FrameSamples;
                due -= MeetingAudio.FrameSamples;
            }
        }
    }

    /// <summary>处理一块（测试里直接调，不用等真实时间）。energies：这一块里麦克风、电脑声音各自的能量。</summary>
    public async Task ProcessFrameAsync(short[] frame, double[]? energies = null)
    {
        if (energies is { Length: >= 2 })
        {
            lock (_gate)
            {
                _energy.Add((ElapsedMs, energies[Mic], energies[System]));
            }
        }
        _wav?.Write(frame);
        _post(new { type = "meeting.level", level = Math.Round(MeetingAudio.Level(frame), 3), elapsedMs = ElapsedMs });
        var asr = _asr;
        if (asr is null)
        {
            // 后台重连，不卡录音
            if (!_asrBlocked && Status == "recording" && DateTimeOffset.Now >= _nextReconnect && Interlocked.CompareExchange(ref _connecting, 1, 0) == 0)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await ConnectAsync(CancellationToken.None);
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _connecting, 0);
                    }
                });
            }
            return;
        }
        var bytes = new byte[frame.Length * 2];
        Buffer.BlockCopy(frame, 0, bytes, 0, bytes.Length);
        try
        {
            // 网络卡住时最多等 2 秒，等不到就断开重连，录音照常
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await asr.SendAsync(bytes, cts.Token);
        }
        catch (Exception)
        {
            await DropTranscriberAsync("offline", "和服务器的连接断了，录音会继续保存");
        }
    }

    // ---------- 转写 ----------

    private async Task ConnectAsync(CancellationToken ct)
    {
        if (_asrBlocked)
        {
            return;
        }
        var asr = _newTranscriber();
        asr.Event += OnTranscript;
        try
        {
            await asr.StartAsync(Record!.Language, ct);
            _segmentOffsetMs = ElapsedMs;
            lock (_gate)
            {
                _asr = asr;
            }
            AsrState = "live";
            AsrMessage = "";
            PostState();
        }
        catch (MeetingException ex)
        {
            asr.Event -= OnTranscript;
            await asr.DisposeAsync();
            Block(ex.Kind, ex.Message);
        }
    }

    private void Block(string kind, string message)
    {
        _nextReconnect = DateTimeOffset.Now + ReconnectDelay;
        if (NoRetry.Contains(kind))
        {
            _asrBlocked = true;
            AsrState = "blocked";
        }
        else
        {
            AsrState = "offline";
        }
        AsrMessage = message;
        _post(new { type = "meeting.error", kind, message });
        PostState();
    }

    private async Task DisconnectAsync()
    {
        IRealtimeTranscriber? asr;
        lock (_gate)
        {
            asr = _asr;
            _asr = null;
        }
        if (asr is null)
        {
            return;
        }
        await asr.StopAsync(TimeSpan.FromSeconds(8));
        asr.Event -= OnTranscript;
        await asr.DisposeAsync();
        if (AsrState == "live")
        {
            AsrState = "idle";
        }
    }

    private async Task DropTranscriberAsync(string kind, string message)
    {
        IRealtimeTranscriber? asr;
        lock (_gate)
        {
            asr = _asr;
            _asr = null;
        }
        if (asr is null)
        {
            return;
        }
        asr.Event -= OnTranscript;
        await asr.DisposeAsync();
        Block(kind, message);
    }

    private void OnTranscript(TranscriptEvent e)
    {
        switch (e.Type)
        {
            case "partial":
                _partial = e.Text;
                _post(new { type = "meeting.partial", text = e.Text });
                break;
            case "final":
            {
                var text = e.Text.Trim();
                _partial = "";
                if (text.Length == 0 || Record is null)
                {
                    break;
                }
                var seg = new MeetingSegment { Begin = _segmentOffsetMs + e.Begin, End = _segmentOffsetMs + Math.Max(e.End, e.Begin), Text = text };
                // 模型分得出说话人就用模型的；分不出时按两路声音谁更响：麦克风 = 我，电脑声音 = 线上会议的对方
                seg.Speaker = e.Speaker >= 0 ? $"s{e.Speaker}" : Attribute(seg.Begin, seg.End);
                int index;
                lock (_gate)
                {
                    Record.Segments.Add(seg);
                    index = Record.Segments.Count - 1;
                }
                Persist();
                _post(new { type = "meeting.segment", segment = seg, index });
                break;
            }
            case "error":
                // 读循环里报的断线、服务端推的错误：丢掉这条连接，按种类决定要不要重连
                _ = DropTranscriberAsync(e.Kind.Length > 0 ? e.Kind : "asr_failed", e.Message);
                break;
        }
    }

    /// <summary>这段时间里哪一路明显更响（两路都开着才判断；差不多响就不标，免得标错）。</summary>
    public string Attribute(long begin, long end)
    {
        if (Record is not { Mic: true, System: true })
        {
            return "";
        }
        double mic = 0, sys = 0;
        lock (_gate)
        {
            foreach (var (ms, m, sy) in _energy)
            {
                if (ms >= begin && ms <= Math.Max(end, begin + MeetingAudio.FrameMillis))
                {
                    mic += m;
                    sys += sy;
                }
            }
        }
        const double Ratio = 2.0;
        if (mic <= 0 && sys <= 0)
        {
            return "";
        }
        return mic > sys * Ratio ? "me" : sys > mic * Ratio ? "remote" : "";
    }

    /// <summary>已定稿的句子（拷一份，边录边读不会撞上新加的句子）</summary>
    public List<MeetingSegment> SegmentsCopy()
    {
        lock (_gate)
        {
            return Record?.Segments.Select(x => new MeetingSegment
            {
                Begin = x.Begin, End = x.End, Text = x.Text, Speaker = x.Speaker,
                Translations = new Dictionary<string, string>(x.Translations),
            }).ToList() ?? new();
        }
    }

    /// <summary>正在录的这场里第 index 句：原文和已有的这种译文（没有为 null）；越界返回 null</summary>
    public (string Text, string? Cached)? Segment(int index, string language)
    {
        lock (_gate)
        {
            if (Record is null || index < 0 || index >= Record.Segments.Count)
            {
                return null;
            }
            var seg = Record.Segments[index];
            return (seg.Text, seg.Translations.TryGetValue(language, out var t) ? t : null);
        }
    }

    /// <summary>存一句的译文（实时翻译）；序号越界就忽略</summary>
    public void SetTranslation(int index, string language, string text)
    {
        if (Record is null)
        {
            return;
        }
        lock (_gate)
        {
            if (index < 0 || index >= Record.Segments.Count)
            {
                return;
            }
            Record.Segments[index].Translations[language] = text;
        }
        Persist();
    }

    private void Persist()
    {
        if (Record is null)
        {
            return;
        }
        Record.DurationMs = ElapsedMs;
        try
        {
            lock (_gate)
            {
                _store.Save(Record);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 存不了也不打断录音，结束时再存一次
        }
    }

    public object Snapshot()
    {
        var r = Record;
        List<MeetingSegment> segments;
        lock (_gate)
        {
            segments = r?.Segments.ToList() ?? new();
        }
        return new
        {
            active = r is not null && Status is "recording" or "paused",
            id = r?.Id,
            title = r?.Title,
            status = Status,
            startedAt = r?.StartedAt,
            elapsedMs = ElapsedMs,
            language = r?.Language,
            mic = r?.Mic ?? false,
            template = r?.Template ?? "general",
            system = r?.System ?? false,
            notes = r?.Notes ?? "",
            segments,
            partial = _partial,
            asr = AsrState,
            asrMessage = AsrMessage,
        };
    }

    private void PostState() => _post(new { type = "meeting.state", state = Snapshot() });

    public async ValueTask DisposeAsync()
    {
        if (Status == "recording")
        {
            await EndSegmentAsync();
        }
        _wav?.Dispose();
        _wav = null;
    }
}
