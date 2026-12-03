using Flyknit.Core.Hosting;

namespace Flyknit.Core.Meetings;

/// <summary>服务端对这台电脑的录音纪要设置（/api/v1/speech/meeting-status）。</summary>
public sealed record MeetingServerStatus(bool Enabled, bool Configured, int DailyMinutes, int LeftSeconds);

/// <summary>
/// 录音纪要（docs/meeting-minutes.md）：界面桥模块。
///
/// - meeting.status：服务端开没开、配没配、今天还剩多少分钟；这台电脑有没有麦克风、能不能录系统声音；正在录的状态
/// - meeting.start / pause / resume / stop / sources / notes：录音控制
/// - meeting.list / meeting.link：历史记录；结束后界面自动开的纪要任务记回这条记录
///
/// 推给界面的事件：meeting.state（整体状态）、meeting.segment（一句定稿）、meeting.partial（这句还在说）、
/// meeting.level（音量和时长，每 100 毫秒）、meeting.error。
/// 同一时间只录一场。录音、转写稿、笔记都只存在这台电脑上（%APPDATA%\Flyknit\meetings）。
/// </summary>
public sealed class MeetingFeature : IBridgeModule, IAsyncDisposable
{
    private readonly MeetingStore _store;
    private readonly Func<IAudioSource?> _mic;
    private readonly Func<IAudioSource?> _system;
    private readonly Func<IRealtimeTranscriber> _transcriber;
    private readonly Func<CancellationToken, Task<MeetingServerStatus?>> _status;
    private readonly Action<object> _post;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private MeetingSession? _session;
    private IAudioSource? _micSource;
    private IAudioSource? _systemSource;

    public MeetingFeature(MeetingStore store, Func<IAudioSource?> mic, Func<IAudioSource?> system, Func<IRealtimeTranscriber> transcriber,
        Func<CancellationToken, Task<MeetingServerStatus?>> status, Action<object> post)
    {
        _store = store;
        _mic = mic;
        _system = system;
        _transcriber = transcriber;
        _status = status;
        _post = post;
    }

    public IReadOnlyCollection<string> Methods { get; } = new[]
    {
        "meeting.status", "meeting.start", "meeting.pause", "meeting.resume", "meeting.stop", "meeting.sources",
        "meeting.notes", "meeting.list", "meeting.link",
    };

    /// <summary>正在录（或暂停中）：退出程序前要提醒。</summary>
    public bool Active => _session is { Status: "recording" or "paused" };

    public async Task<object?> HandleAsync(string method, BridgeArgs args, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return await Handle(method, args, ct);
        }
        catch (MeetingException ex)
        {
            return new { ok = false, kind = ex.Kind, message = ex.Message };
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<object?> Handle(string method, BridgeArgs args, CancellationToken ct)
    {
        switch (method)
        {
            case "meeting.status":
            {
                MeetingServerStatus? server;
                try
                {
                    server = await _status(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    server = null;
                }
                return new
                {
                    supported = server is not null,
                    enabled = server?.Enabled ?? false,
                    configured = server?.Configured ?? false,
                    dailyMinutes = server?.DailyMinutes ?? 0,
                    leftSeconds = server?.LeftSeconds ?? 0,
                    mic = (_micSource ??= _mic()) is not null,
                    system = (_systemSource ??= _system()) is not null,
                    state = _session?.Snapshot(),
                };
            }
            case "meeting.start":
            {
                if (Active)
                {
                    throw new MeetingException("已经在录音了，先结束上一场", "busy");
                }
                var server = await _status(ct);
                if (server is null)
                {
                    throw new MeetingException("服务器还不支持录音纪要，请联系 IT 升级", "disabled");
                }
                if (!server.Enabled)
                {
                    throw new MeetingException("录音纪要还没有开放，请联系 IT 在安全中心打开", "disabled");
                }
                if (_session is not null)
                {
                    await _session.DisposeAsync();
                }
                _micSource ??= _mic();
                _systemSource ??= _system();
                _session = new MeetingSession(_store, _micSource, _systemSource, _transcriber, _post);
                await _session.StartAsync(args.OptStr("language") ?? "zh-CN", args.Bool("mic"), args.Bool("system"), ct);
                return new { ok = true, state = _session.Snapshot() };
            }
            case "meeting.pause":
                await Require().PauseAsync();
                return new { ok = true, state = _session!.Snapshot() };
            case "meeting.resume":
                await Require().ResumeAsync(ct);
                return new { ok = true, state = _session!.Snapshot() };
            case "meeting.sources":
                Require().SetSources(args.Bool("mic"), args.Bool("system"));
                return new { ok = true, state = _session!.Snapshot() };
            case "meeting.notes":
                _session?.SetNotes(args.Str("text"));
                return new { ok = true };
            case "meeting.stop":
            {
                var record = await Require().StopAsync(args.Str("notes"));
                return new
                {
                    ok = true,
                    id = record.Id,
                    title = record.Title,
                    durationMs = record.DurationMs,
                    chars = record.Chars,
                    segments = record.Segments.Count,
                    transcriptPath = _store.TranscriptPath(record.Id),
                    audioPath = _store.AudioPath(record.Id),
                };
            }
            case "meeting.list":
                return _store.List().Select(r => new
                {
                    id = r.Id,
                    title = r.Title,
                    startedAt = r.StartedAt,
                    durationMs = r.DurationMs,
                    chars = r.Chars,
                    conversationId = r.ConversationId,
                    audioPath = File.Exists(_store.AudioPath(r.Id)) ? _store.AudioPath(r.Id) : null,
                    transcriptPath = File.Exists(_store.TranscriptPath(r.Id)) ? _store.TranscriptPath(r.Id) : null,
                }).ToList();
            case "meeting.link":
            {
                var record = _store.Load(args.Str("id")) ?? throw new MeetingException("找不到这条录音纪要", "not_found");
                record.ConversationId = args.OptStr("conversationId");
                _store.Save(record);
                return new { ok = true };
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(method), method, null);
        }
    }

    private MeetingSession Require() => _session ?? throw new MeetingException("没有在录音", "bad_request");

    public async ValueTask DisposeAsync()
    {
        if (_session is not null)
        {
            await _session.DisposeAsync();
        }
        _micSource?.Dispose();
        _systemSource?.Dispose();
    }
}
