using System.Text.Json;
using Flyknit.Core.Hosting;
using Flyknit.Core.Meetings;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>
/// 手机录音纪要的电脑这一半（docs/meeting-minutes.md「手机录音」）：领回来存成本机的一场（录音、转写稿、发言人），
/// 告诉服务端删掉它那份、后台整理纪要回传手机；下载断了不留半场；存好了没来得及回报的不重复存；
/// 整理失败照样存下；员工改纪要、改标题回传手机；电脑上录的不回传。服务端和 AI 都用假的。
/// </summary>
public sealed class PhoneMeetingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "flyknit-phone-meeting-" + Guid.NewGuid().ToString("N"));

    public PhoneMeetingTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (Exception) { }
    }

    private sealed class FakeServer : IPhoneMeetingServer
    {
        public List<PhoneMeeting> Pending { get; } = new();
        public List<(int Id, string Local)> Delivered { get; } = new();
        public List<(int Id, string Summary, string? Title)> Published { get; } = new();
        public bool FailDownload { get; set; }

        public Task<IReadOnlyList<PhoneMeeting>> PendingPhoneMeetingsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PhoneMeeting>>(Pending.Where(p => Delivered.All(d => d.Id != p.Id)).ToList());

        public Task DownloadPhoneMeetingAudioAsync(int id, string path, CancellationToken ct)
        {
            File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
            if (FailDownload)
            {
                throw new HttpRequestException("断了");
            }
            return Task.CompletedTask;
        }

        public Task PhoneMeetingDeliveredAsync(int id, string localId, CancellationToken ct)
        {
            Delivered.Add((id, localId));
            return Task.CompletedTask;
        }

        public Task PublishPhoneMeetingSummaryAsync(int id, string summary, string? title, CancellationToken ct)
        {
            Published.Add((id, summary, title));
            return Task.CompletedTask;
        }
    }

    private static PhoneMeeting Sample(int id = 7) => new()
    {
        Id = id,
        Title = "车间早会",
        Template = "production",
        Language = "vi-VN",
        DurationSeconds = 125,
        CreatedAt = new DateTimeOffset(2026, 12, 4, 1, 0, 0, TimeSpan.Zero),
        Phone = "PDA-01",
        Segments =
        {
            new PhoneSegment { Begin = 0, End = 4000, Text = "今天先说二号线换线的安排。", Speaker = 0 },
            new PhoneSegment { Begin = 65000, End = 70000, Text = "物料周五前到齐，张经理负责确认。", Speaker = 1 },
            new PhoneSegment { Begin = 71000, End = 71500, Text = "  " },
            new PhoneSegment { Begin = 72000, End = 75000, Text = "好的。" },
        },
    };

    private static JsonElement Json(object? result) => JsonDocument.Parse(JsonSerializer.Serialize(result)).RootElement;
    private static BridgeArgs Args(object value) => new(JsonDocument.Parse(JsonSerializer.Serialize(value)).RootElement);

    [Fact]
    public async Task ImportsStoresDeliversSummarizesAndPublishes()
    {
        var store = new MeetingStore(_dir);
        var server = new FakeServer { Pending = { Sample() } };
        var events = new List<object>();
        string? asked = null;
        var importer = new PhoneMeetingImporter(store, server, (text, _) =>
        {
            asked = text;
            return Task.FromResult("## 要点\n- 二号线换线");
        }, events.Add);

        Assert.Equal(1, await importer.ImportAsync(CancellationToken.None));

        var record = Assert.Single(store.List());
        Assert.Equal("车间早会", record.Title);
        Assert.Equal(7, record.PhoneId);
        Assert.Equal("PDA-01", record.PhoneName);
        Assert.Equal("production", record.Template);
        Assert.Equal("vi-VN", record.Language);
        Assert.Equal(125_000, record.DurationMs);
        Assert.False(record.System);
        // 空句去掉；上游的发言人编号记成 s0 / s1，没有的不标
        Assert.Equal(new[] { "s0", "s1", "" }, record.Segments.Select(s => s.Speaker));
        Assert.True(File.Exists(store.AudioPath(record.Id)));
        Assert.False(File.Exists(store.AudioPath(record.Id) + ".download"));
        var transcript = File.ReadAllText(store.TranscriptPath(record.Id));
        Assert.Contains("[01:05] 发言人2：物料周五前到齐", transcript);
        // 交给 AI 的就是转写稿（开头是生产会议模板的整理要求）
        Assert.NotNull(asked);
        Assert.Contains(MeetingTemplates.Name("production"), asked);
        Assert.Contains("二号线换线", asked);
        Assert.Equal("## 要点\n- 二号线换线", record.AiSummary);

        Assert.Equal(new[] { (7, record.Id) }, server.Delivered);
        Assert.Equal(new[] { (7, "## 要点\n- 二号线换线", (string?)"车间早会") }, server.Published);
        var evt = Json(Assert.Single(events));
        Assert.Equal("meeting.imported", evt.GetProperty("type").GetString());
        Assert.True(evt.GetProperty("summarized").GetBoolean());

        // 服务端那份已经领走：再领一遍什么也没有
        Assert.Equal(0, await importer.ImportAsync(CancellationToken.None));
        Assert.Single(store.List());
    }

    [Fact]
    public async Task BrokenDownloadLeavesNothingAndRetriesLater()
    {
        var store = new MeetingStore(_dir);
        var server = new FakeServer { Pending = { Sample() }, FailDownload = true };
        var importer = new PhoneMeetingImporter(store, server, null, _ => { });

        await Assert.ThrowsAsync<HttpRequestException>(() => importer.ImportAsync(CancellationToken.None));
        Assert.Empty(store.List());
        Assert.Empty(Directory.GetDirectories(_dir));
        Assert.Empty(server.Delivered);

        server.FailDownload = false;
        Assert.Equal(1, await importer.ImportAsync(CancellationToken.None));
        Assert.Single(store.List());
    }

    [Fact]
    public async Task AlreadyStoredIsOnlyAcknowledged()
    {
        // 上次存好了、还没告诉服务端就断网：不再存第二份，只补一句「存好了」
        var store = new MeetingStore(_dir);
        var existing = store.Create(DateTimeOffset.Now, "zh-CN", true, false);
        existing.PhoneId = 7;
        store.Save(existing);
        var server = new FakeServer { Pending = { Sample() } };
        var importer = new PhoneMeetingImporter(store, server, (_, _) => throw new InvalidOperationException("不该整理"), _ => { });

        Assert.Equal(0, await importer.ImportAsync(CancellationToken.None));
        Assert.Single(store.List());
        Assert.Equal(new[] { (7, existing.Id) }, server.Delivered);
    }

    [Fact]
    public async Task SummaryFailureStillKeepsTheMeeting()
    {
        var store = new MeetingStore(_dir);
        var server = new FakeServer { Pending = { Sample() } };
        var events = new List<object>();
        var importer = new PhoneMeetingImporter(store, server, (_, _) => throw new HttpRequestException("网关 502"), events.Add);

        Assert.Equal(1, await importer.ImportAsync(CancellationToken.None));
        var record = Assert.Single(store.List());
        Assert.Equal("", record.AiSummary);
        Assert.Single(server.Delivered);
        Assert.Empty(server.Published); // 没有纪要就不回传
        Assert.False(Json(Assert.Single(events)).GetProperty("summarized").GetBoolean());
    }

    [Fact]
    public async Task TooLittleTextIsNotSentToAi()
    {
        var store = new MeetingStore(_dir);
        var sample = Sample();
        sample.Title = "";
        sample.Segments = new() { new PhoneSegment { Begin = 0, End = 500, Text = "嗯" } };
        var server = new FakeServer { Pending = { sample } };
        var importer = new PhoneMeetingImporter(store, server, (_, _) => throw new InvalidOperationException("不该整理"), _ => { });

        Assert.Equal(1, await importer.ImportAsync(CancellationToken.None));
        var record = Assert.Single(store.List());
        Assert.StartsWith("手机录音 ", record.Title); // 没起名字的按时间起一个
    }

    [Fact]
    public async Task FeatureListsPhoneMeetingsAndPublishesEdits()
    {
        var store = new MeetingStore(_dir);
        var server = new FakeServer { Pending = { Sample() } };
        var feature = new MeetingFeature(store, () => null, () => null, () => throw new InvalidOperationException(),
            _ => Task.FromResult<MeetingServerStatus?>(new MeetingServerStatus(true, true, 240, 14400)), _ => { });
        feature.Phone = new PhoneMeetingImporter(store, server, (_, _) => Task.FromResult("AI 纪要"), _ => { });

        var imported = Json(await feature.HandleAsync("meeting.import", Args(new { }), CancellationToken.None));
        Assert.Equal(1, imported.GetProperty("imported").GetInt32());

        var list = Json(await feature.HandleAsync("meeting.list", Args(new { }), CancellationToken.None));
        var item = list.EnumerateArray().Single();
        Assert.Equal("PDA-01", item.GetProperty("phone").GetString());
        Assert.True(item.GetProperty("summarized").GetBoolean());
        var id = item.GetProperty("id").GetString()!;
        var detail = Json(await feature.HandleAsync("meeting.get", Args(new { id }), CancellationToken.None));
        Assert.Equal("AI 纪要", detail.GetProperty("aiSummary").GetString());

        // 员工在电脑上改了纪要：手机上看到的跟着变
        server.Published.Clear();
        var updated = Json(await feature.HandleAsync("meeting.update", Args(new { id, summary = "改过的纪要", title = "排产早会" }), CancellationToken.None));
        Assert.True(updated.GetProperty("published").GetBoolean());
        Assert.Equal(new[] { (7, "改过的纪要", (string?)"排产早会") }, server.Published);
        // 只改笔记不回传
        server.Published.Clear();
        Json(await feature.HandleAsync("meeting.update", Args(new { id, notes = "笔记" }), CancellationToken.None));
        Assert.Empty(server.Published);
        // 「恢复 AI 版本」：回传的是后台整理的那份
        Json(await feature.HandleAsync("meeting.update", Args(new { id, summary = "" }), CancellationToken.None));
        Assert.Equal("AI 纪要", Assert.Single(server.Published).Summary);
    }

    [Fact]
    public async Task DesktopMeetingsAreNeverPublished()
    {
        var store = new MeetingStore(_dir);
        var record = store.Create(DateTimeOffset.Now, "zh-CN", true, true);
        record.Summary = "电脑上录的纪要";
        var server = new FakeServer();
        var importer = new PhoneMeetingImporter(store, server, null, _ => { });
        Assert.False(await importer.PublishAsync(record, CancellationToken.None));
        Assert.Empty(server.Published);

        // 没有手机录音功能的老服务端 / 没设置：领一遍什么也不做
        var feature = new MeetingFeature(store, () => null, () => null, () => throw new InvalidOperationException(),
            _ => Task.FromResult<MeetingServerStatus?>(null), _ => { });
        Assert.Equal(0, await feature.ImportFromPhoneAsync(CancellationToken.None));
    }
}
