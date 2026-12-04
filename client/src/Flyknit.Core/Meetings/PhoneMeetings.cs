using System.Text.Json.Serialization;

namespace Flyknit.Core.Meetings;

/// <summary>手机录的一场会，服务端转写好了、等这台电脑来领（/api/v1/client/mobile-meetings）。</summary>
public sealed class PhoneMeeting
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("template")] public string Template { get; set; } = "general";
    [JsonPropertyName("language")] public string Language { get; set; } = "zh-CN";
    [JsonPropertyName("duration_seconds")] public int DurationSeconds { get; set; }
    [JsonPropertyName("created_at")] public DateTimeOffset CreatedAt { get; set; }
    /// <summary>哪部手机录的（手机的名字）</summary>
    [JsonPropertyName("phone")] public string Phone { get; set; } = "";
    [JsonPropertyName("segments")] public List<PhoneSegment> Segments { get; set; } = new();
}

public sealed class PhoneSegment
{
    [JsonPropertyName("begin")] public long Begin { get; set; }
    [JsonPropertyName("end")] public long End { get; set; }
    [JsonPropertyName("text")] public string Text { get; set; } = "";
    /// <summary>文件转写开了发言人分离时的编号；没有为 null</summary>
    [JsonPropertyName("speaker")] public int? Speaker { get; set; }
}

/// <summary>服务端那一半（FlyknitServerClient 实现；测试里换成假的）。</summary>
public interface IPhoneMeetingServer
{
    Task<IReadOnlyList<PhoneMeeting>> PendingPhoneMeetingsAsync(CancellationToken ct);
    /// <summary>录音下载到 path（WAV）</summary>
    Task DownloadPhoneMeetingAudioAsync(int id, string path, CancellationToken ct);
    /// <summary>电脑存好了：服务端删掉它那份录音和转写</summary>
    Task PhoneMeetingDeliveredAsync(int id, string localId, CancellationToken ct);
    /// <summary>纪要回传，手机上能看</summary>
    Task PublishPhoneMeetingSummaryAsync(int id, string summary, string? title, CancellationToken ct);
}

/// <summary>
/// 手机录音纪要的电脑这一半（docs/meeting-minutes.md「手机录音」）：
/// 领服务端转好的会 → 录音和转写存成本机的一场（和电脑上录的同一套文件，历史里能找到、会议面板能看）→
/// 告诉服务端删掉它那份 → 后台交给 AI 出纪要（对话场景，经网关，数据保护照常）→ 纪要回传手机。
///
/// 不开对话：手机那头的人多半不在电脑前，后台整理好，手机上就能看；员工回到电脑在历史里打开，
/// 照常开一个纪要任务，能接着追问。
/// </summary>
public sealed class PhoneMeetingImporter
{
    private readonly MeetingStore _store;
    private readonly IPhoneMeetingServer _server;
    private readonly Func<string, CancellationToken, Task<string>>? _summarize;
    private readonly Action<object> _post;
    private readonly SemaphoreSlim _running = new(1, 1);

    public PhoneMeetingImporter(MeetingStore store, IPhoneMeetingServer server, Func<string, CancellationToken, Task<string>>? summarize, Action<object> post)
    {
        _store = store;
        _server = server;
        _summarize = summarize;
        _post = post;
    }

    /// <summary>转写稿太少就不交给 AI（和界面上 MIN_CHARS 一致）</summary>
    public const int MinChars = 20;

    /// <summary>领一遍。同时只跑一次（通道长轮询每次都可能叫），已经在领就直接返回 0。</summary>
    public async Task<int> ImportAsync(CancellationToken ct)
    {
        if (!await _running.WaitAsync(0, ct))
        {
            return 0;
        }
        try
        {
            var count = 0;
            foreach (var item in await _server.PendingPhoneMeetingsAsync(ct))
            {
                if (await ImportOneAsync(item, ct) is { } record)
                {
                    count++;
                    _post(new { type = "meeting.imported", id = record.Id, title = record.Title, phone = record.PhoneName, summarized = record.AiSummary.Length > 0 });
                }
            }
            return count;
        }
        finally
        {
            _running.Release();
        }
    }

    private async Task<MeetingRecord?> ImportOneAsync(PhoneMeeting item, CancellationToken ct)
    {
        // 上次存好了、还没来得及告诉服务端就断了：不再存一份，补一句「存好了」
        if (_store.List(500).FirstOrDefault(r => r.PhoneId == item.Id) is { } existing)
        {
            await _server.PhoneMeetingDeliveredAsync(item.Id, existing.Id, ct);
            return null;
        }
        var started = item.CreatedAt == default ? DateTimeOffset.Now : item.CreatedAt.ToLocalTime();
        var record = new MeetingRecord
        {
            Id = started.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..6],
            Title = string.IsNullOrWhiteSpace(item.Title) ? $"手机录音 {started:MM-dd HH:mm}" : item.Title.Trim(),
            StartedAt = started,
            DurationMs = Math.Max(0, item.DurationSeconds) * 1000L,
            Language = item.Language,
            Mic = true,
            System = false,
            Template = MeetingTemplates.Normalize(item.Template),
            PhoneId = item.Id,
            PhoneName = item.Phone,
            Segments = item.Segments
                .Where(s => !string.IsNullOrWhiteSpace(s.Text))
                .Select(s => new MeetingSegment
                {
                    Begin = s.Begin,
                    End = s.End,
                    Text = s.Text.Trim(),
                    Speaker = s.Speaker is { } n and >= 0 ? "s" + n : "",
                })
                .ToList(),
        };
        record.EndedAt = record.StartedAt.AddMilliseconds(record.DurationMs);
        Directory.CreateDirectory(_store.DirOf(record.Id));
        var audio = _store.AudioPath(record.Id);
        var tmp = audio + ".download";
        try
        {
            await _server.DownloadPhoneMeetingAudioAsync(item.Id, tmp, ct);
            File.Move(tmp, audio, overwrite: true);
        }
        catch
        {
            // 下载断了：这场整个不要，下次再领（服务端那份还在）
            _store.Delete(record.Id);
            throw;
        }
        _store.Save(record);
        var transcript = _store.WriteTranscript(record);
        await _server.PhoneMeetingDeliveredAsync(item.Id, record.Id, ct);

        if (_summarize is not null && record.Chars >= MinChars)
        {
            try
            {
                record.AiSummary = (await _summarize(File.ReadAllText(transcript), ct)).Trim();
                _store.Save(record);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 整理失败不要紧：录音和转写已经在这台电脑上了，员工打开时照常开纪要任务
                record.AiSummary = "";
            }
        }
        await PublishAsync(record, ct);
        return record;
    }

    /// <summary>把这场现在的纪要（员工改过的优先）回传手机；不是手机录的、没有纪要的不传。失败只返回 false。</summary>
    public async Task<bool> PublishAsync(MeetingRecord record, CancellationToken ct)
    {
        if (record.PhoneId is not { } phoneId)
        {
            return false;
        }
        var text = record.Summary.Trim().Length > 0 ? record.Summary : record.AiSummary;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }
        try
        {
            await _server.PublishPhoneMeetingSummaryAsync(phoneId, text, record.Title, ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }
}
