using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Flyknit.Core.Meetings;

/// <summary>一句定稿的转写（毫秒，从录音开头算）。</summary>
public sealed class MeetingSegment
{
    [JsonPropertyName("begin")] public long Begin { get; set; }
    [JsonPropertyName("end")] public long End { get; set; }
    [JsonPropertyName("text")] public string Text { get; set; } = "";

    /// <summary>
    /// 谁说的：me（麦克风那一路明显更响）、remote（电脑声音那一路更响，线上会议的对方）、
    /// s0 / s1 …（模型做了说话人分离时的编号），分不出来是空。
    /// </summary>
    [JsonPropertyName("speaker")] public string Speaker { get; set; } = "";

    /// <summary>译文：语言代码 → 文字（实时翻译时存下，下次打开不用再翻）</summary>
    [JsonPropertyName("translations")] public Dictionary<string, string> Translations { get; set; } = new();
}

/// <summary>一次录音纪要。存在 %APPDATA%\Flyknit\meetings\{id}\meeting.json，录音在同目录 audio.wav。</summary>
public sealed class MeetingRecord
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("startedAt")] public DateTimeOffset StartedAt { get; set; }
    [JsonPropertyName("endedAt")] public DateTimeOffset? EndedAt { get; set; }
    [JsonPropertyName("durationMs")] public long DurationMs { get; set; }
    [JsonPropertyName("language")] public string Language { get; set; } = "zh-CN";
    [JsonPropertyName("mic")] public bool Mic { get; set; } = true;
    [JsonPropertyName("system")] public bool System { get; set; } = true;
    [JsonPropertyName("segments")] public List<MeetingSegment> Segments { get; set; } = new();
    [JsonPropertyName("notes")] public string Notes { get; set; } = "";
    /// <summary>纪要模板（<see cref="MeetingTemplates"/>），默认通用会议</summary>
    [JsonPropertyName("template")] public string Template { get; set; } = "general";
    /// <summary>结束后自动生成的纪要任务（对话 ID）</summary>
    [JsonPropertyName("conversationId")] public string? ConversationId { get; set; }

    [JsonIgnore] public int Chars => Segments.Sum(s => s.Text.Length);
}

/// <summary>录音纪要的本机存储。只在员工自己的电脑上，不上传。</summary>
public sealed class MeetingStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly object _gate = new();

    public MeetingStore(string root) => Root = root;

    public string Root { get; }

    public string DirOf(string id) => Path.Combine(Root, Safe(id));
    public string AudioPath(string id) => Path.Combine(DirOf(id), "audio.wav");
    public string TranscriptPath(string id) => Path.Combine(DirOf(id), "transcript.txt");
    private string MetaPath(string id) => Path.Combine(DirOf(id), "meeting.json");

    public MeetingRecord Create(DateTimeOffset now, string language, bool mic, bool system)
    {
        var record = new MeetingRecord
        {
            Id = now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6],
            StartedAt = now,
            Language = language,
            Mic = mic,
            System = system,
        };
        Save(record);
        return record;
    }

    public void Save(MeetingRecord record)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(DirOf(record.Id));
            var tmp = MetaPath(record.Id) + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(record, Json), Encoding.UTF8);
            File.Move(tmp, MetaPath(record.Id), overwrite: true);
        }
    }

    public MeetingRecord? Load(string id)
    {
        try
        {
            var path = MetaPath(id);
            return File.Exists(path) ? JsonSerializer.Deserialize<MeetingRecord>(File.ReadAllText(path, Encoding.UTF8), Json) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>删掉一场（只用于没录成的空记录）</summary>
    public void Delete(string id)
    {
        lock (_gate)
        {
            try
            {
                if (Directory.Exists(DirOf(id)))
                {
                    Directory.Delete(DirOf(id), recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>最近的录音纪要（新的在前）</summary>
    public IReadOnlyList<MeetingRecord> List(int limit = 50)
    {
        if (!Directory.Exists(Root))
        {
            return Array.Empty<MeetingRecord>();
        }
        return Directory.EnumerateDirectories(Root)
            .Select(d => Load(Path.GetFileName(d)))
            .Where(r => r is not null)
            .Select(r => r!)
            .OrderByDescending(r => r.StartedAt)
            .Take(limit)
            .ToList();
    }

    /// <summary>
    /// 交给 AI 整理纪要的那份文本：开头是整理要求，接着是带时间的转写稿和员工的笔记。
    /// 作为「粘贴的文本」附件整段放进消息（Chat.PastedText），员工在对话里看到的是一张卡片。
    /// </summary>
    public string WriteTranscript(MeetingRecord record)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"录音纪要：{record.Title}");
        sb.AppendLine($"时间：{record.StartedAt.LocalDateTime:yyyy-MM-dd HH:mm}，时长 {Clock(record.DurationMs)}");
        sb.AppendLine();
        sb.AppendLine($"纪要模板：{MeetingTemplates.Name(record.Template)}");
        sb.AppendLine(MeetingTemplates.Instructions(record.Template));
        sb.AppendLine("转写是语音识别出来的，可能有错字和口语，请按意思整理，不要逐字照抄；转写里没提到的不要编造；内容太少整理不出来时如实说明。");
        sb.AppendLine("说话人标注：「我」是录音的人自己，「对方」是线上会议里的其他人，「发言人N」是识别出来的不同的人；没有标注的分不出是谁。");
        sb.AppendLine("纪要用会议里主要使用的语言写。");
        sb.AppendLine("最后加一节「## 章节」：按话题把会议分成几段，每行一个，格式是「[开始时间] 这一段的标题」，开始时间照转写稿里的写法（如 [03:15]），方便对照录音。");
        sb.AppendLine();
        sb.AppendLine("## 转写稿");
        foreach (var s in record.Segments)
        {
            var who = SpeakerLabel(s.Speaker);
            sb.AppendLine(who.Length > 0 ? $"[{Clock(s.Begin)}] {who}：{s.Text}" : $"[{Clock(s.Begin)}] {s.Text}");
        }
        if (!string.IsNullOrWhiteSpace(record.Notes))
        {
            sb.AppendLine();
            sb.AppendLine("## 我的笔记");
            sb.AppendLine(record.Notes.Trim());
        }
        var path = TranscriptPath(record.Id);
        Directory.CreateDirectory(DirOf(record.Id));
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        return path;
    }

    /// <summary>转写稿里给 AI 看的说话人（界面上的名字在 i18n 里）</summary>
    public static string SpeakerLabel(string speaker) => speaker switch
    {
        "me" => "我",
        "remote" => "对方",
        { Length: > 1 } s when s[0] == 's' && int.TryParse(s[1..], out var n) => $"发言人{n + 1}",
        _ => "",
    };

    public static string Clock(long ms)
    {
        var t = TimeSpan.FromMilliseconds(Math.Max(0, ms));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes:00}:{t.Seconds:00}";
    }

    private static string Safe(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || id.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException("录音纪要编号不对");
        }
        return id;
    }
}
