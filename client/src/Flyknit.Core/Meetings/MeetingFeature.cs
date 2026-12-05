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
/// - meeting.delete / meeting.group：历史里删掉几场、归到员工自己起的分组
/// - meeting.update / attach / detach：会议面板编辑模式改标题、笔记、纪要，加删附件（附件复制到这场的文件夹）
/// - meeting.export：AI 纪要连同笔记导出成 Word 或 TXT（员工选保存位置）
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
    private readonly Func<string, string, CancellationToken, Task<string>>? _translate;
    private readonly Func<bool> _reminderGet;
    private readonly Action<bool> _reminderSet;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _translating = new(2, 2);
    private MeetingSession? _session;
    private IAudioSource? _micSource;
    private IAudioSource? _systemSource;

    public MeetingFeature(MeetingStore store, Func<IAudioSource?> mic, Func<IAudioSource?> system, Func<IRealtimeTranscriber> transcriber,
        Func<CancellationToken, Task<MeetingServerStatus?>> status, Action<object> post,
        Func<string, string, CancellationToken, Task<string>>? translate = null, Func<bool>? reminderGet = null, Action<bool>? reminderSet = null)
    {
        _translate = translate;
        var reminder = false;
        _reminderGet = reminderGet ?? (() => reminder);
        _reminderSet = reminderSet ?? (v => reminder = v);
        _store = store;
        _mic = mic;
        _system = system;
        _transcriber = transcriber;
        _status = status;
        _post = post;
    }

    /// <summary>
    /// 导出纪要：内容由界面拼好传过来（和面板上看到的一致：员工改过的纪要、或 AI 最新的回答，加上笔记）。
    /// Word 用界面按 markdown 拆好的块（DocModel）写；TXT 直接写文字（带 BOM，老版记事本也不乱码）。
    /// 文件名由宿主按标题拼，保存位置由员工在「另存为」里选，不接受页面给的路径。
    /// </summary>
    private async Task<object> ExportAsync(BridgeArgs args, CancellationToken ct)
    {
        var record = Find(args.Str("id")) ?? throw new MeetingException("找不到这条录音纪要", "not_found");
        var format = args.OptStr("format") == "txt" ? "txt" : "docx";
        Documents.DocModel? doc = null;
        var text = "";
        if (format == "docx")
        {
            if (args.Raw.TryGetProperty("doc", out var d) && d.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                doc = System.Text.Json.JsonSerializer.Deserialize<Documents.DocModel>(d);
            }
            if (doc is null || doc.Blocks.Count == 0)
            {
                throw new MeetingException("没有可导出的内容", "empty");
            }
        }
        else
        {
            text = args.OptStr("text") ?? "";
            if (text.Trim().Length == 0)
            {
                throw new MeetingException("没有可导出的内容", "empty");
            }
        }
        if (PickSaveFile is null)
        {
            throw new MeetingException("这个版本不能导出", "unsupported");
        }
        var name = ExportFileName(record.Title, record.StartedAt, format);
        var target = PickSaveFile(name, format == "txt" ? "文本文件 (*.txt)|*.txt" : "Word 文档 (*.docx)|*.docx");
        if (target is null)
        {
            return new { ok = false, cancelled = true, kind = "", message = "", path = "" };
        }
        try
        {
            if (format == "txt")
            {
                await File.WriteAllTextAsync(target, text.Replace("\r\n", "\n").Replace("\n", "\r\n"), new System.Text.UTF8Encoding(true), ct);
            }
            else
            {
                var bytes = await Task.Run(() => Documents.DocxWriter.ToBytes(doc!), ct);
                await File.WriteAllBytesAsync(target, bytes, ct);
            }
            return new { ok = true, cancelled = false, kind = "", message = "", path = target };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Word 里正开着同名文件时写不进去
            return new { ok = false, cancelled = false, kind = "io", message = ex.Message, path = target };
        }
    }

    /// <summary>导出的默认文件名：「标题 2026-12-04.docx」，去掉文件名里不能用的字符。</summary>
    public static string ExportFileName(string title, DateTimeOffset startedAt, string format)
    {
        var baseName = string.IsNullOrWhiteSpace(title) ? "会议纪要" : title.Trim();
        var name = $"{baseName} {startedAt.ToLocalTime():yyyy-MM-dd}";
        foreach (var ch in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(ch, '_');
        }
        if (name.Length > 80)
        {
            name = name[..80];
        }
        return name + (format == "txt" ? ".txt" : ".docx");
    }

    public IReadOnlyCollection<string> Methods { get; } = new[]
    {
        "meeting.status", "meeting.start", "meeting.pause", "meeting.resume", "meeting.stop", "meeting.sources",
        "meeting.notes", "meeting.list", "meeting.link", "meeting.get", "meeting.translate", "meeting.retemplate", "meeting.reminder",
        "meeting.update", "meeting.attach", "meeting.detach", "meeting.import", "meeting.delete", "meeting.group", "meeting.export",
    };

    /// <summary>导出时弹「另存为」（默认文件名, 过滤器）→ 选的路径，取消为 null。宿主（WPF）设置；没设置时不能导出</summary>
    public Func<string, string, string?>? PickSaveFile { get; set; }

    /// <summary>手机录音纪要（宿主在服务端支持时设置）；null = 不领手机录的会</summary>
    public PhoneMeetingImporter? Phone { get; set; }

    /// <summary>领服务端转好的手机录音（通道长轮询说有、程序启动时各叫一次）。没开手机录音时什么也不做。</summary>
    public Task<int> ImportFromPhoneAsync(CancellationToken ct) => Phone?.ImportAsync(ct) ?? Task.FromResult(0);

    /// <summary>正在录（或暂停中）：退出程序前要提醒。</summary>
    public bool Active => _session is { Status: "recording" or "paused" };

    public async Task<object?> HandleAsync(string method, BridgeArgs args, CancellationToken ct)
    {
        // 领手机录音要下载、可能还要等 AI 整理：不占录音控制的锁（领的那边自己保证同时只跑一次）
        if (method == "meeting.import")
        {
            try
            {
                return new { ok = true, imported = await ImportFromPhoneAsync(ct) };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new { ok = false, kind = "import_failed", message = ex.Message };
            }
        }
        // 翻译走网关、可能要几秒：不占录音控制的锁（同时最多翻两句）
        if (method == "meeting.translate")
        {
            try
            {
                return await TranslateAsync(args, ct);
            }
            catch (MeetingException ex)
            {
                return new { ok = false, kind = ex.Kind, message = ex.Message };
            }
        }
        // 导出要弹另存为：在界面线程上直接弹，不排在录音控制后面
        if (method == "meeting.export")
        {
            try
            {
                return await ExportAsync(args, ct);
            }
            catch (MeetingException ex)
            {
                return new { ok = false, cancelled = false, kind = ex.Kind, message = ex.Message, path = "" };
            }
        }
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
                    reminder = _reminderGet(),
                    templates = MeetingTemplates.Keys,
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
                await _session.StartAsync(args.OptStr("language") ?? "zh-CN", args.Bool("mic"), args.Bool("system"), args.OptStr("template") ?? "general", ct);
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
                // 全部列出（界面按时间 / 分组折叠、搜索）；一场一个小 JSON，几百场也很快
                return _store.List(MaxHistory).Select(r => new
                {
                    id = r.Id,
                    title = r.Title,
                    startedAt = r.StartedAt,
                    durationMs = r.DurationMs,
                    chars = r.Chars,
                    conversationId = r.ConversationId,
                    audioPath = File.Exists(_store.AudioPath(r.Id)) ? _store.AudioPath(r.Id) : null,
                    transcriptPath = File.Exists(_store.TranscriptPath(r.Id)) ? _store.TranscriptPath(r.Id) : null,
                    phone = r.PhoneId is null ? null : r.PhoneName,
                    summarized = r.Summary.Length > 0 || r.AiSummary.Length > 0,
                    group = r.Group,
                    template = r.Template,
                }).ToList();
            case "meeting.delete":
            {
                // 员工在历史里删：录音、转写稿、笔记附件一起删；正在录的那场不能删。纪要任务（对话）不动，员工可以在任务列表里另删
                var ids = args.StrList("ids").Distinct().ToList();
                if (ids.Count == 0)
                {
                    throw new MeetingException("没有选要删的录音纪要", "bad_request");
                }
                if (ids.Any(IsLive))
                {
                    throw new MeetingException("这场还在录，结束后再删", "busy");
                }
                var deleted = 0;
                foreach (var id in ids)
                {
                    if (_store.Load(id) is null)
                    {
                        continue;
                    }
                    _store.Delete(id);
                    deleted++;
                }
                return new { ok = true, deleted };
            }
            case "meeting.group":
            {
                // 归到一个分组（空 = 移出分组）。分组只是记录上的一个名字，没有单独的分组表：没人用的分组自然消失
                var ids = args.StrList("ids").Distinct().ToList();
                var group = string.Join(' ', args.Str("group").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                if (group.Length > MaxGroup)
                {
                    group = group[..MaxGroup];
                }
                var changed = 0;
                foreach (var id in ids)
                {
                    if (Find(id) is null)
                    {
                        continue;
                    }
                    Change(id, r => r.Group = group);
                    changed++;
                }
                return new { ok = true, changed, group };
            }
            case "meeting.link":
            {
                var record = _store.Load(args.Str("id")) ?? throw new MeetingException("找不到这条录音纪要", "not_found");
                record.ConversationId = args.OptStr("conversationId");
                _store.Save(record);
                return new { ok = true };
            }
            case "meeting.get":
            {
                var record = Find(args.Str("id")) ?? throw new MeetingException("找不到这条录音纪要", "not_found");
                return new
                {
                    ok = true,
                    id = record.Id,
                    title = record.Title,
                    startedAt = record.StartedAt,
                    durationMs = record.DurationMs,
                    language = record.Language,
                    template = record.Template,
                    notes = record.Notes,
                    summary = record.Summary,
                    aiSummary = record.AiSummary,
                    phone = record.PhoneId is null ? null : record.PhoneName,
                    attachments = Attachments(record),
                    conversationId = record.ConversationId,
                    segments = IsLive(record.Id) ? _session!.SegmentsCopy() : record.Segments,
                    live = IsLive(record.Id),
                    audioPath = File.Exists(_store.AudioPath(record.Id)) ? _store.AudioPath(record.Id) : null,
                    transcriptPath = File.Exists(_store.TranscriptPath(record.Id)) ? _store.TranscriptPath(record.Id) : null,
                };
            }
            case "meeting.retemplate":
            {
                // 换个模板重新整理：重写转写稿开头的要求，界面再把它发进同一个纪要任务
                if (IsLive(args.Str("id")))
                {
                    throw new MeetingException("这场还在录，结束后再换模板", "busy");
                }
                var record = _store.Load(args.Str("id")) ?? throw new MeetingException("找不到这条录音纪要", "not_found");
                record.Template = MeetingTemplates.Normalize(args.Str("template"));
                // 员工改过的纪要让位给重新整理出来的新版本
                record.Summary = "";
                _store.Save(record);
                var path = _store.WriteTranscript(record);
                return new { ok = true, transcriptPath = path, chars = record.Chars, title = record.Title, templateName = MeetingTemplates.Name(record.Template) };
            }
            case "meeting.update":
            {
                // 会议面板编辑模式保存：只改传了的字段
                string? title = null;
                if (args.Raw.TryGetProperty("title", out _))
                {
                    title = args.Str("title").Trim();
                    if (title.Length == 0)
                    {
                        throw new MeetingException("标题不能为空", "bad_request");
                    }
                    if (title.Length > MaxTitle)
                    {
                        title = title[..MaxTitle];
                    }
                }
                var notes = args.Raw.TryGetProperty("notes", out _) ? args.Str("notes") : null;
                var summary = args.Raw.TryGetProperty("summary", out _) ? args.Str("summary") : null;
                // AI 整理出来的纪要（手机录音到了自动开的纪要任务答完时由界面回填），员工改过的 summary 仍然优先
                var aiSummary = args.Raw.TryGetProperty("aiSummary", out _) ? args.Str("aiSummary").Trim() : null;
                var record = Change(args.Str("id"), r =>
                {
                    r.Title = title ?? r.Title;
                    r.Notes = notes ?? r.Notes;
                    r.Summary = summary ?? r.Summary;
                    r.AiSummary = aiSummary is { Length: > 0 } ? aiSummary : r.AiSummary;
                });
                // 手机录的：纪要、标题改了也回传手机（失败不影响保存，返回 published=false）
                var published = (summary is not null || title is not null || aiSummary is { Length: > 0 }) && Phone is not null && await Phone.PublishAsync(record, ct);
                return new { ok = true, title = record.Title, notes = record.Notes, summary = record.Summary, published };
            }
            case "meeting.attach":
            {
                var id = args.Str("id");
                var existing = (Find(id) ?? throw new MeetingException("找不到这条录音纪要", "not_found")).Attachments.Select(x => x.Name).ToList();
                var items = new List<MeetingAttachment>();
                var errors = new List<string>();
                foreach (var path in args.StrList("paths"))
                {
                    try
                    {
                        var item = _store.CopyAttachment(id, existing, path);
                        existing.Add(item.Name);
                        items.Add(item);
                    }
                    catch (Exception ex) when (ex is MeetingException or IOException or UnauthorizedAccessException)
                    {
                        errors.Add($"{Path.GetFileName(path)}：{ex.Message}");
                    }
                }
                var record = Change(id, r => r.Attachments.AddRange(items));
                return new
                {
                    ok = errors.Count == 0 || items.Count > 0,
                    added = items.Select(x => x.Name).ToList(),
                    errors,
                    message = string.Join("\n", errors),
                    attachments = Attachments(record),
                };
            }
            case "meeting.detach":
            {
                var id = args.Str("id");
                var name = args.Str("name");
                var removed = false;
                var record = Change(id, r => removed = r.Attachments.RemoveAll(x => x.Name == name) > 0);
                if (!removed)
                {
                    throw new MeetingException("找不到这个附件", "not_found");
                }
                _store.DeleteAttachmentFile(id, name);
                return new { ok = true, attachments = Attachments(record) };
            }
            case "meeting.reminder":
                if (args.Raw.TryGetProperty("on", out _))
                {
                    _reminderSet(args.Bool("on"));
                }
                return new { ok = true, on = _reminderGet() };
            default:
                throw new ArgumentOutOfRangeException(nameof(method), method, null);
        }
    }

    private const int MaxTitle = 100;
    private const int MaxGroup = 30;
    private const int MaxHistory = 2000;

    /// <summary>改一场的记录：正在录的改会话里的（会话负责存盘），其余读盘、改完存回去</summary>
    private MeetingRecord Change(string id, Action<MeetingRecord> change)
    {
        if (IsLive(id))
        {
            _session!.Edit(change);
            return _session.Record!;
        }
        var record = _store.Load(id) ?? throw new MeetingException("找不到这条录音纪要", "not_found");
        change(record);
        _store.Save(record);
        return record;
    }

    private object Attachments(MeetingRecord record) => record.Attachments.Select(a => new
    {
        name = a.Name,
        size = a.Size,
        addedAt = a.AddedAt,
        path = _store.AttachmentPath(record.Id, a.Name),
    }).ToList();

    private MeetingSession Require() => _session ?? throw new MeetingException("没有在录音", "bad_request");

    /// <summary>正在录的那场用内存里的记录（随时在变），其余从磁盘读</summary>
    private MeetingRecord? Find(string id) => IsLive(id) ? _session!.Record : _store.Load(id);

    private bool IsLive(string id) => _session is { Record: { } live, Status: not "ended" } && live.Id == id;

    /// <summary>
    /// 翻译一句转写：经网关的翻译场景（服务端照常做数据保护），结果存进记录，下次打开直接用。
    /// </summary>
    private async Task<object> TranslateAsync(BridgeArgs args, CancellationToken ct)
    {
        var id = args.Str("id");
        var index = args.Int("index") ?? -1;
        var target = args.Str("target").Trim();
        if (!Flyknit.Core.Agent.Languages.TranslateTargets.ContainsKey(target))
        {
            throw new MeetingException("翻译目标语言不对", "bad_request");
        }
        (string Text, string? Cached)? found;
        var live = IsLive(id);
        if (live)
        {
            found = _session!.Segment(index, target);
        }
        else
        {
            var record = _store.Load(id) ?? throw new MeetingException("找不到这条录音纪要", "not_found");
            found = index >= 0 && index < record.Segments.Count
                ? (record.Segments[index].Text, record.Segments[index].Translations.GetValueOrDefault(target))
                : null;
        }
        if (found is not { } seg)
        {
            throw new MeetingException("找不到这一句", "not_found");
        }
        if (seg.Cached is not null)
        {
            return new { ok = true, text = seg.Cached };
        }
        if (_translate is null)
        {
            throw new MeetingException("翻译不可用", "unsupported");
        }
        await _translating.WaitAsync(ct);
        string text;
        try
        {
            text = (await _translate(seg.Text, target, ct)).Trim();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new MeetingException("翻译失败：" + ex.Message, "translate_failed");
        }
        finally
        {
            _translating.Release();
        }
        if (IsLive(id))
        {
            _session!.SetTranslation(index, target, text);
        }
        else if (_store.Load(id) is { } stored && index < stored.Segments.Count)
        {
            stored.Segments[index].Translations[target] = text;
            _store.Save(stored);
        }
        return new { ok = true, text };
    }

    /// <summary>
    /// 正在录一场会（录着或暂停着，麦克风归录音纪要；语音对话这时不开始）。
    /// 录完的那场 _session 还留着（面板要看结果），所以不能用「有没有 _session」判断，否则录过一次以后语音对话一直说麦克风被占用。
    /// </summary>
    public bool Recording => Active;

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
