using System.Text.Json;
using Flyknit.Core.Hosting;
using Flyknit.Core.Meetings;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>
/// 录音纪要（docs/meeting-minutes.md）：重采样、混音、边录边写 WAV、本机存储与交给 AI 的转写稿、
/// 录音会话（转写结果加时间偏移、暂停继续、断线重连、额度用完不再重连、录音不受转写影响）、界面桥模块。
/// 声音设备和服务端都用假的。
/// </summary>
public sealed class MeetingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "flyknit-meeting-" + Guid.NewGuid().ToString("N"));

    public MeetingTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (Exception) { }
    }

    // ---------- 音频 ----------

    [Fact]
    public void ResamplerTurns48kStereoInto16kMonoWithoutSeams()
    {
        var r = new StreamResampler(48000, 2);
        var total = 0;
        // 1 秒分 10 块送进去：每块 4800 帧立体声，左右一样
        for (var b = 0; b < 10; b++)
        {
            var block = new float[4800 * 2];
            for (var i = 0; i < 4800; i++)
            {
                block[i * 2] = block[i * 2 + 1] = 0.5f;
            }
            total += r.Process(block).Length;
        }
        Assert.InRange(total, 15990, 16000);
        Assert.All(r.Process(new float[] { 0.5f, 0.5f, 0.5f, 0.5f, 0.5f, 0.5f, 0.5f, 0.5f }), s => Assert.Equal(16384, s));
        Assert.Equal(short.MaxValue, StreamResampler.ToShort(2f));
        Assert.Equal(short.MinValue, StreamResampler.ToShort(-2f));
    }

    [Fact]
    public void MixerPadsSilenceSumsAndClampsAndDropsBacklog()
    {
        var m = new PcmMixer(2);
        m.Push(0, new short[] { 100, 200, 30000 });
        m.Push(1, new short[] { 1, 2, 30000, 5 });
        Assert.Equal(new short[] { 101, 202, short.MaxValue, 5, 0 }, m.Pull(5));
        m.SetEnabled(1, false);
        m.Push(1, new short[] { 9, 9 });
        Assert.Equal(new short[] { 0, 0 }, m.Pull(2));
        m.Push(0, new short[PcmMixer.MaxBacklog + 500]);
        m.Push(0, new short[] { 7 });
        var all = m.Pull(PcmMixer.MaxBacklog + 10);
        Assert.Equal(7, all[PcmMixer.MaxBacklog - 1]);
    }

    [Fact]
    public void WavWriterPatchesLengthAndCanAppend()
    {
        var path = Path.Combine(_dir, "a.wav");
        using (var w = new WavFileWriter(path))
        {
            w.Write(new short[16000]);
        }
        var bytes = File.ReadAllBytes(path);
        Assert.Equal(44 + 32000, bytes.Length);
        Assert.Equal(32000, BitConverter.ToInt32(bytes, 40));
        Assert.Equal(16000, BitConverter.ToInt32(bytes, 24));
        using (var w = new WavFileWriter(path, append: true))
        {
            Assert.Equal(32000, w.DataBytes);
            w.Write(new short[10]);
        }
        Assert.Equal(32020, BitConverter.ToInt32(File.ReadAllBytes(path), 40));
    }

    // ---------- 存储 ----------

    [Fact]
    public void StoreSavesListsAndWritesTranscriptForAi()
    {
        var store = new MeetingStore(_dir);
        var r = store.Create(DateTimeOffset.Parse("2026-12-03T20:35:00+08:00"), "zh-CN", true, true);
        r.Title = "12月3日 20:35";
        r.DurationMs = 64_000;
        r.Segments.Add(new MeetingSegment { Begin = 44_000, End = 45_500, Text = "这周的排产先按订单交期排。" });
        r.Notes = "张经理负责周五前确认物料";
        store.Save(r);

        Assert.Equal("这周的排产先按订单交期排。", store.Load(r.Id)!.Segments[0].Text);
        Assert.Single(store.List());
        var text = File.ReadAllText(store.WriteTranscript(r));
        Assert.Contains("[00:44] 这周的排产先按订单交期排。", text);
        Assert.Contains("## 我的笔记", text);
        Assert.Contains("待办事项", text);
        Assert.Contains("不要编造", text);
        Assert.Throws<ArgumentException>(() => store.DirOf("..\\x"));
        Assert.Equal("1:02:03", MeetingStore.Clock(3_723_000));
    }

    // ---------- 会话 ----------

    private sealed class FakeSource : IAudioSource
    {
        public int Starts;
        public int Stops;
        public bool Running;
        public string? Fail;
        public event Action<short[]>? Samples;
        public void Start() { Starts++; if (Fail is not null) throw new InvalidOperationException(Fail); Running = true; }
        public void Stop() { Stops++; Running = false; }
        public void Emit(short[] s) => Samples?.Invoke(s);
        public void Dispose() { }
    }

    private sealed class FakeAsr : IRealtimeTranscriber
    {
        public static readonly List<FakeAsr> Made = new();
        public static Func<int, MeetingException?> FailStart = _ => null;
        public readonly List<int> Sent = new();
        public string Language = "";
        public bool Stopped;
        public event Action<TranscriptEvent>? Event;

        public Task StartAsync(string language, CancellationToken ct)
        {
            Language = language;
            Made.Add(this);
            if (FailStart(Made.Count) is { } ex)
            {
                throw ex;
            }
            return Task.CompletedTask;
        }

        public Task SendAsync(ReadOnlyMemory<byte> pcm, CancellationToken ct)
        {
            Sent.Add(pcm.Length);
            return Task.CompletedTask;
        }

        public Task StopAsync(TimeSpan timeout)
        {
            Stopped = true;
            return Task.CompletedTask;
        }

        public void Raise(TranscriptEvent e) => Event?.Invoke(e);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private (MeetingSession Session, FakeSource Mic, FakeSource Sys, List<string> Events) NewSession()
    {
        FakeAsr.Made.Clear();
        FakeAsr.FailStart = _ => null;
        var mic = new FakeSource();
        var sys = new FakeSource();
        var events = new List<string>();
        var session = new MeetingSession(new MeetingStore(_dir), mic, sys, () => new FakeAsr(),
            e => { lock (events) { events.Add(JsonSerializer.Serialize(e)); } })
        { ManualClock = true };
        return (session, mic, sys, events);
    }

    private static short[] Frame(short value = 1000) => Enumerable.Repeat(value, MeetingAudio.FrameSamples).ToArray();

    [Fact]
    public async Task RecordsTranscribesWithOffsetsAndSavesOnStop()
    {
        var (s, mic, sys, events) = NewSession();
        await s.StartAsync("vi-VN", mic: true, system: true, CancellationToken.None);
        Assert.Equal(1, mic.Starts);
        Assert.Equal(1, sys.Starts);
        var asr = FakeAsr.Made.Single();
        Assert.Equal("vi-VN", asr.Language);

        mic.Emit(Frame(1000));
        sys.Emit(Frame(500));
        await s.ProcessFrameAsync(Frame());
        Assert.Equal(new[] { MeetingAudio.FrameSamples * 2 }, asr.Sent);

        asr.Raise(new TranscriptEvent("partial", "Xin"));
        Assert.Equal("Xin", s.Partial);
        asr.Raise(new TranscriptEvent("final", "Xin chào mọi người.", 0, 900));

        // 暂停：停设备、结束这一段；继续：时间从录音长度往后接
        for (var i = 0; i < 9; i++)
        {
            await s.ProcessFrameAsync(Frame());
        }
        await s.PauseAsync();
        Assert.True(asr.Stopped);
        Assert.False(mic.Running);
        Assert.Equal("paused", s.Status);
        await s.ResumeAsync(CancellationToken.None);
        var asr2 = FakeAsr.Made[1];
        asr2.Raise(new TranscriptEvent("final", "Tiếp tục.", 200, 700));

        var record = await s.StopAsync("ghi chú");
        Assert.Equal("ended", s.Status);
        Assert.Equal(1000, record.DurationMs);
        Assert.Equal(new[] { (0L, 900L), (1200L, 1700L) }, record.Segments.Select(x => (x.Begin, x.End)).ToArray());
        Assert.Equal("ghi chú", record.Notes);
        var store = new MeetingStore(_dir);
        Assert.True(File.Exists(store.AudioPath(record.Id)));
        Assert.Equal(44 + 1000 * 32, new FileInfo(store.AudioPath(record.Id)).Length);
        Assert.Contains("Tiếp tục.", File.ReadAllText(store.TranscriptPath(record.Id)));
        Assert.Contains(events, e => e.Contains("\"type\":\"meeting.segment\""));
    }

    [Fact]
    public async Task TranscriptionFailureNeverStopsRecordingAndReconnects()
    {
        var (s, mic, sys, events) = NewSession();
        FakeAsr.FailStart = n => n == 1 ? new MeetingException("连不上服务器", "offline") : null;
        await s.StartAsync("zh-CN", mic: true, system: false, CancellationToken.None);
        Assert.Equal("offline", s.AsrState);
        Assert.Equal(0, sys.Starts);
        await s.ProcessFrameAsync(Frame());
        Assert.Equal(100, s.ElapsedMs); // 录音照常
        Assert.Contains(events, e => e.Contains("\"type\":\"meeting.error\""));

        // 断线的一段：服务端推 error → 丢掉连接，过几秒重连（测试里把时间拨到可以重连）
        typeof(MeetingSession).GetField("_nextReconnect", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(s, DateTimeOffset.MinValue);
        await s.ProcessFrameAsync(Frame());
        for (var i = 0; i < 50 && s.AsrState != "live"; i++)
        {
            await Task.Delay(20);
        }
        Assert.Equal("live", s.AsrState);
        Assert.Equal(2, FakeAsr.Made.Count);
        await s.StopAsync("");
    }

    [Fact]
    public async Task QuotaExceededBlocksReconnectButKeepsRecording()
    {
        var (s, mic, _, _) = NewSession();
        await s.StartAsync("zh-CN", mic: true, system: false, CancellationToken.None);
        FakeAsr.Made[0].Raise(new TranscriptEvent("error", Kind: "quota_exceeded", Message: "今天的录音转写时长用完了"));
        for (var i = 0; i < 50 && s.AsrState != "blocked"; i++)
        {
            await Task.Delay(20);
        }
        Assert.Equal("blocked", s.AsrState);
        typeof(MeetingSession).GetField("_nextReconnect", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(s, DateTimeOffset.MinValue);
        await s.ProcessFrameAsync(Frame());
        await Task.Delay(50);
        Assert.Single(FakeAsr.Made);
        Assert.Equal(100, s.ElapsedMs);
        Assert.True(mic.Running);
        await s.StopAsync("");
    }

    [Fact]
    public async Task NeedsAtLeastOneSourceAndADevice()
    {
        var (s, _, _, _) = NewSession();
        var ex = await Assert.ThrowsAsync<MeetingException>(() => s.StartAsync("zh-CN", false, false, CancellationToken.None));
        Assert.Equal("bad_request", ex.Kind);
        var noSystem = new MeetingSession(new MeetingStore(_dir), new FakeSource(), null, () => new FakeAsr(), _ => { }) { ManualClock = true };
        Assert.Equal("no_device", (await Assert.ThrowsAsync<MeetingException>(() => noSystem.StartAsync("zh-CN", true, true, CancellationToken.None))).Kind);
    }

    [Fact]
    public void ParsesServerEvents()
    {
        Assert.Equal(new TranscriptEvent("final", "好的", 100, 900), ServerRealtimeTranscriber.Parse("""{"type":"final","text":"好的","begin":100,"end":900}"""));
        Assert.Equal("quota_exceeded", ServerRealtimeTranscriber.Parse("""{"type":"error","kind":"quota_exceeded","message":"x"}""").Kind);
        Assert.Equal("", ServerRealtimeTranscriber.Parse("not json").Type);
    }

    // ---------- 界面桥 ----------

    private static BridgeArgs Args(object value) => new(JsonDocument.Parse(JsonSerializer.Serialize(value)).RootElement);

    private static JsonElement Json(object? result) => JsonDocument.Parse(JsonSerializer.Serialize(result)).RootElement;

    [Fact]
    public async Task FeatureRefusesWhenServerHasNotEnabledIt()
    {
        var feature = new MeetingFeature(new MeetingStore(_dir), () => new FakeSource(), () => null, () => new FakeAsr(),
            _ => Task.FromResult<MeetingServerStatus?>(new MeetingServerStatus(false, true, 240, 14400)), _ => { });
        var status = Json(await feature.HandleAsync("meeting.status", Args(new { }), CancellationToken.None));
        Assert.False(status.GetProperty("enabled").GetBoolean());
        Assert.True(status.GetProperty("mic").GetBoolean());
        Assert.False(status.GetProperty("system").GetBoolean());
        var start = Json(await feature.HandleAsync("meeting.start", Args(new { language = "zh-CN", mic = true, system = false }), CancellationToken.None));
        Assert.False(start.GetProperty("ok").GetBoolean());
        Assert.Equal("disabled", start.GetProperty("kind").GetString());
        Assert.False(feature.Active);
    }

    [Fact]
    public async Task FeatureListsAndLinksMeetings()
    {
        var store = new MeetingStore(_dir);
        var r = store.Create(DateTimeOffset.Now, "zh-CN", true, false);
        var feature = new MeetingFeature(store, () => null, () => null, () => new FakeAsr(),
            _ => Task.FromResult<MeetingServerStatus?>(null), _ => { });
        await feature.HandleAsync("meeting.link", Args(new { id = r.Id, conversationId = "c1" }), CancellationToken.None);
        var list = Json(await feature.HandleAsync("meeting.list", Args(new { }), CancellationToken.None));
        Assert.Equal("c1", list[0].GetProperty("conversationId").GetString());
        var status = Json(await feature.HandleAsync("meeting.status", Args(new { }), CancellationToken.None));
        Assert.False(status.GetProperty("supported").GetBoolean());
    }

    [Fact]
    public async Task FeatureGroupsAndDeletesHistoryButNotTheLiveMeeting()
    {
        var store = new MeetingStore(_dir);
        var a = store.Create(DateTimeOffset.Now.AddHours(-2), "zh-CN", true, false);
        var b = store.Create(DateTimeOffset.Now.AddHours(-1), "zh-CN", true, false);
        File.WriteAllText(store.TranscriptPath(a.Id), "转写");
        var feature = new MeetingFeature(store, () => new FakeSource(), () => null, () => new FakeAsr(),
            _ => Task.FromResult<MeetingServerStatus?>(new MeetingServerStatus(true, true, 240, 14400)), _ => { });

        // 分组：多余空白收成一个、太长截断；空 = 移出分组
        var g = Json(await feature.HandleAsync("meeting.group", Args(new { ids = new[] { a.Id, b.Id, "20200101-000000-abcdef" }, group = "  生产   例会 " }), CancellationToken.None));
        Assert.Equal(2, g.GetProperty("changed").GetInt32());
        Assert.Equal("生产 例会", store.Load(a.Id)!.Group);
        await feature.HandleAsync("meeting.group", Args(new { ids = new[] { b.Id }, group = new string('组', 50) }), CancellationToken.None);
        Assert.Equal(30, store.Load(b.Id)!.Group.Length);
        await feature.HandleAsync("meeting.group", Args(new { ids = new[] { b.Id }, group = "" }), CancellationToken.None);
        Assert.Equal("", store.Load(b.Id)!.Group);
        var list = Json(await feature.HandleAsync("meeting.list", Args(new { }), CancellationToken.None));
        Assert.Equal("生产 例会", list.EnumerateArray().Single(x => x.GetProperty("id").GetString() == a.Id).GetProperty("group").GetString());
        Assert.Equal("general", list[0].GetProperty("template").GetString());

        // 正在录的那场不能删，也不会顺带删掉别的
        var start = Json(await feature.HandleAsync("meeting.start", Args(new { language = "zh-CN", mic = true, system = false }), CancellationToken.None));
        Assert.True(start.GetProperty("ok").GetBoolean(), start.ToString());
        Assert.True(feature.Recording);   // 麦克风归录音纪要：语音对话不开始
        var liveId = start.GetProperty("state").GetProperty("id").GetString()!;
        var busy = Json(await feature.HandleAsync("meeting.delete", Args(new { ids = new[] { a.Id, liveId } }), CancellationToken.None));
        Assert.Equal("busy", busy.GetProperty("kind").GetString());
        Assert.NotNull(store.Load(a.Id));
        // 正在录的也能归组（记在会话里）
        var live = Json(await feature.HandleAsync("meeting.group", Args(new { ids = new[] { liveId }, group = "周会" }), CancellationToken.None));
        Assert.Equal(1, live.GetProperty("changed").GetInt32());
        await feature.HandleAsync("meeting.stop", Args(new { notes = "" }), CancellationToken.None);
        // 录完了麦克风就放出来：语音对话不能再说「正在录音纪要，麦克风被占用」
        Assert.False(feature.Recording);
        Assert.False(feature.Active);

        var del = Json(await feature.HandleAsync("meeting.delete", Args(new { ids = new[] { a.Id, a.Id, "20200101-000000-abcdef" } }), CancellationToken.None));
        Assert.Equal(1, del.GetProperty("deleted").GetInt32());
        Assert.Null(store.Load(a.Id));
        Assert.False(Directory.Exists(store.DirOf(a.Id)));
        Assert.NotNull(store.Load(b.Id));
        var none = Json(await feature.HandleAsync("meeting.delete", Args(new { ids = Array.Empty<string>() }), CancellationToken.None));
        Assert.Equal("bad_request", none.GetProperty("kind").GetString());
    }

    [Fact]
    public async Task FeatureExportsSummaryAndNotesAsTxtOrWord()
    {
        var store = new MeetingStore(_dir);
        var a = store.Create(new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.FromHours(8)), "zh-CN", true, false);
        a.Title = "二号线/早会";
        store.Save(a);
        var feature = new MeetingFeature(store, () => new FakeSource(), () => null, () => new FakeAsr(),
            _ => Task.FromResult<MeetingServerStatus?>(new MeetingServerStatus(true, true, 240, 14400)), _ => { });

        // 宿主没给「另存为」：不能导出
        var unsupported = Json(await feature.HandleAsync("meeting.export", Args(new { id = a.Id, format = "txt", text = "x" }), CancellationToken.None));
        Assert.Equal("unsupported", unsupported.GetProperty("kind").GetString());

        string? askedName = null;
        string? answer = Path.Combine(_dir, "out.txt");
        feature.PickSaveFile = (name, _) => { askedName = name; return answer; };
        var txt = Json(await feature.HandleAsync("meeting.export", Args(new { id = a.Id, format = "txt", text = "# 纪要\n一、排产\n\n笔记：下周换线" }), CancellationToken.None));
        Assert.True(txt.GetProperty("ok").GetBoolean(), txt.ToString());
        // 文件名里不能用的字符换掉，带上日期
        Assert.Equal("二号线_早会 2026-12-04.txt", askedName);
        var bytes = File.ReadAllBytes(answer);
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
        // 换行写成 Windows 的 CRLF，记事本里不挤成一行
        Assert.Equal("# 纪要\r\n一、排产\r\n\r\n笔记：下周换线", System.Text.Encoding.UTF8.GetString(bytes[3..]));

        answer = Path.Combine(_dir, "out.docx");
        var doc = new { title = "早会", blocks = new object[] { new { type = "heading", level = 1, runs = new[] { new { text = "早会" } } }, new { type = "paragraph", runs = new[] { new { text = "一、排产" } } } } };
        var docx = Json(await feature.HandleAsync("meeting.export", Args(new { id = a.Id, format = "docx", doc }), CancellationToken.None));
        Assert.True(docx.GetProperty("ok").GetBoolean(), docx.ToString());
        Assert.EndsWith(".docx", askedName);
        using (var zip = System.IO.Compression.ZipFile.OpenRead(answer))
        {
            using var reader = new StreamReader(zip.GetEntry("word/document.xml")!.Open());
            Assert.Contains("一、排产", reader.ReadToEnd());
        }

        // 员工在另存为里点了取消；没内容不弹框
        answer = null;
        var cancelled = Json(await feature.HandleAsync("meeting.export", Args(new { id = a.Id, format = "txt", text = "x" }), CancellationToken.None));
        Assert.True(cancelled.GetProperty("cancelled").GetBoolean());
        askedName = null;
        var empty = Json(await feature.HandleAsync("meeting.export", Args(new { id = a.Id, format = "txt", text = "  " }), CancellationToken.None));
        Assert.Equal("empty", empty.GetProperty("kind").GetString());
        Assert.Null(askedName);
        var missing = Json(await feature.HandleAsync("meeting.export", Args(new { id = "20200101-000000-abcdef", format = "txt", text = "x" }), CancellationToken.None));
        Assert.Equal("not_found", missing.GetProperty("kind").GetString());
    }

    [Fact]
    public async Task FeatureStoresAiSummaryFromTheSummaryTaskWithoutOverridingEdits()
    {
        var store = new MeetingStore(_dir);
        var a = store.Create(DateTimeOffset.Now, "zh-CN", true, false);
        var feature = new MeetingFeature(store, () => new FakeSource(), () => null, () => new FakeAsr(),
            _ => Task.FromResult<MeetingServerStatus?>(new MeetingServerStatus(true, true, 240, 14400)), _ => { });
        await feature.HandleAsync("meeting.update", Args(new { id = a.Id, aiSummary = "  # AI 纪要  " }), CancellationToken.None);
        Assert.Equal("# AI 纪要", store.Load(a.Id)!.AiSummary);
        Assert.Equal("", store.Load(a.Id)!.Summary);
        // 空的不覆盖已有的
        await feature.HandleAsync("meeting.update", Args(new { id = a.Id, aiSummary = "" }), CancellationToken.None);
        Assert.Equal("# AI 纪要", store.Load(a.Id)!.AiSummary);
    }

    // ---------- 第二期：说话人、模板、翻译、开会提醒 ----------

    [Fact]
    public void MixerReportsEnergyPerSource()
    {
        var m = new PcmMixer(2);
        m.Push(0, new short[] { 1000, 1000 });
        m.Push(1, new short[] { 10, -10 });
        var energies = new double[2];
        m.Pull(2, energies);
        Assert.True(energies[0] > energies[1] * 100);
    }

    [Fact]
    public async Task AttributesSpeakerByLouderChannelOrModelSpeakerId()
    {
        var (s, mic, sys, events) = NewSession();
        await s.StartAsync("zh-CN", mic: true, system: true, "production", CancellationToken.None);
        Assert.Equal("production", s.Record!.Template);
        // 0～500 毫秒：麦克风响；500～1000：电脑声音响；1000～1500：差不多
        for (var i = 0; i < 5; i++) await s.ProcessFrameAsync(Frame(), new[] { 1e6, 1e3 });
        for (var i = 0; i < 5; i++) await s.ProcessFrameAsync(Frame(), new[] { 1e3, 1e6 });
        for (var i = 0; i < 5; i++) await s.ProcessFrameAsync(Frame(), new[] { 1e6, 0.8e6 });
        var asr = FakeAsr.Made.Single();
        asr.Raise(new TranscriptEvent("final", "我们先看产量", 0, 400));
        asr.Raise(new TranscriptEvent("final", "好的我这边说一下", 500, 900));
        asr.Raise(new TranscriptEvent("final", "一起", 1000, 1400));
        asr.Raise(new TranscriptEvent("final", "模型分出来的", 1000, 1400, Speaker: 1));
        Assert.Equal(new[] { "me", "remote", "", "s1" }, s.Record.Segments.Select(x => x.Speaker).ToArray());
        Assert.Contains(events, e => e.Contains("\"index\":3"));

        // 只开了一路时不标（分不出）
        Assert.Equal("", new MeetingSession(new MeetingStore(_dir), new FakeSource(), null, () => new FakeAsr(), _ => { }).Attribute(0, 100));

        s.SetTranslation(0, "en", "Let's look at output first");
        Assert.Equal(("我们先看产量", (string?)"Let's look at output first"), s.Segment(0, "en"));
        Assert.Null(s.Segment(9, "en"));
        var record = await s.StopAsync("");
        var text = File.ReadAllText(new MeetingStore(_dir).TranscriptPath(record.Id));
        Assert.Contains("纪要模板：生产例会", text);
        Assert.Contains("[00:00] 我：我们先看产量", text);
        Assert.Contains("[00:00] 对方：好的我这边说一下", text);
        Assert.Contains("[00:01] 一起", text);
        Assert.Contains("[00:01] 发言人2：模型分出来的", text);
        Assert.Contains("## 章节", text);
        Assert.Equal("Let's look at output first", new MeetingStore(_dir).Load(record.Id)!.Segments[0].Translations["en"]);
    }

    [Fact]
    public void ParsesSpeakerFromServer()
    {
        Assert.Equal(2, ServerRealtimeTranscriber.Parse("""{"type":"final","text":"a","begin":0,"end":1,"speaker":2}""").Speaker);
        Assert.Equal(-1, ServerRealtimeTranscriber.Parse("""{"type":"final","text":"a"}""").Speaker);
        Assert.Equal("发言人1", MeetingStore.SpeakerLabel("s0"));
        Assert.Equal("", MeetingStore.SpeakerLabel("sx"));
        Assert.Equal("general", MeetingTemplates.Normalize("../evil"));
    }

    [Fact]
    public async Task FeatureTranslatesOnceCachesAndRetemplates()
    {
        var store = new MeetingStore(_dir);
        var r = store.Create(DateTimeOffset.Now, "zh-CN", true, false);
        r.Segments.Add(new MeetingSegment { Begin = 0, End = 900, Text = "交期提前一周" });
        store.Save(r);
        var calls = new List<(string, string)>();
        var feature = new MeetingFeature(store, () => null, () => null, () => new FakeAsr(),
            _ => Task.FromResult<MeetingServerStatus?>(null), _ => { },
            (text, target, _) => { calls.Add((text, target)); return Task.FromResult(" <ship one week early> "); });

        var t1 = Json(await feature.HandleAsync("meeting.translate", Args(new { id = r.Id, index = 0, target = "en" }), CancellationToken.None));
        Assert.Equal("<ship one week early>", t1.GetProperty("text").GetString());
        var t2 = Json(await feature.HandleAsync("meeting.translate", Args(new { id = r.Id, index = 0, target = "en" }), CancellationToken.None));
        Assert.Equal("<ship one week early>", t2.GetProperty("text").GetString());
        Assert.Single(calls); // 第二次用存下的
        Assert.Equal("<ship one week early>", store.Load(r.Id)!.Segments[0].Translations["en"]);

        var bad = Json(await feature.HandleAsync("meeting.translate", Args(new { id = r.Id, index = 0, target = "xx-evil" }), CancellationToken.None));
        Assert.Equal("bad_request", bad.GetProperty("kind").GetString());
        var missing = Json(await feature.HandleAsync("meeting.translate", Args(new { id = r.Id, index = 5, target = "vi" }), CancellationToken.None));
        Assert.Equal("not_found", missing.GetProperty("kind").GetString());

        var get = Json(await feature.HandleAsync("meeting.get", Args(new { id = r.Id }), CancellationToken.None));
        Assert.Equal("交期提前一周", get.GetProperty("segments")[0].GetProperty("text").GetString());
        Assert.Equal("general", get.GetProperty("template").GetString());

        var re = Json(await feature.HandleAsync("meeting.retemplate", Args(new { id = r.Id, template = "quality" }), CancellationToken.None));
        Assert.Equal("质量会议", re.GetProperty("templateName").GetString());
        Assert.Contains("纪要模板：质量会议", File.ReadAllText(re.GetProperty("transcriptPath").GetString()!));
        Assert.Equal("quality", store.Load(r.Id)!.Template);

        Assert.False(Json(await feature.HandleAsync("meeting.reminder", Args(new { }), CancellationToken.None)).GetProperty("on").GetBoolean());
        Assert.True(Json(await feature.HandleAsync("meeting.reminder", Args(new { on = true }), CancellationToken.None)).GetProperty("on").GetBoolean());
    }

    [Fact]
    public void RecognizesMeetingAppsUsingTheMic()
    {
        Assert.Equal("腾讯会议", MeetingAppDetector.Recognize("C:#Program Files#Tencent#WeMeet#3.20#wemeetapp.exe"));
        Assert.Equal("钉钉", MeetingAppDetector.Recognize("C:#Program Files (x86)#DingDing#main#current#DingTalk.exe"));
        Assert.Equal("Microsoft Teams", MeetingAppDetector.Recognize("MSTeams_8wekyb3d8bbwe"));
        Assert.Null(MeetingAppDetector.Recognize("C:#Program Files#Audacity#audacity.exe"));
        // Mac：按最外层的 .app 认，包里的辅助进程算外面那个程序
        Assert.Equal("Zoom", MeetingAppDetector.Recognize("/Applications/zoom.us.app/Contents/MacOS/zoom.us"));
        Assert.Equal("飞书", MeetingAppDetector.Recognize("/Applications/Feishu.app/Contents/Frameworks/Feishu Helper.app/Contents/MacOS/Feishu Helper"));
        Assert.Equal("腾讯会议", MeetingAppDetector.Recognize("/Applications/腾讯会议.app/Contents/MacOS/TencentMeeting"));
        Assert.Equal("Microsoft Teams", MeetingAppDetector.Recognize("/Applications/Microsoft Teams.app/Contents/Helpers/Microsoft Teams WebView.app/Contents/MacOS/x"));
        Assert.Equal("企业微信", MeetingAppDetector.Recognize("/Users/a/Applications/企业微信.app/Contents/MacOS/企业微信"));
        Assert.Null(MeetingAppDetector.Recognize("/Applications/QuickTime Player.app/Contents/MacOS/QuickTime Player"));
        Assert.Null(MeetingAppDetector.Recognize("/usr/libexec/coreaudiod"));
        // 路径里只是带了会议软件的名字、外层不是它：不算
        Assert.Null(MeetingAppDetector.Recognize("/Applications/Recorder.app/Contents/Resources/zoom.us.app/x"));
        Assert.Null(MeetingAppDetector.Recognize(""));
    }

    [Fact]
    public void ReminderFiresOnceWhenAMeetingAppStartsUsingTheMic()
    {
        var gate = new MeetingReminderGate();
        var t = DateTimeOffset.Parse("2026-12-03T09:00:00+08:00");
        const string zoom = "C:#Users#a#AppData#Roaming#Zoom#bin#Zoom.exe";
        Assert.Null(gate.Observe(new[] { "C:#x#audacity.exe" }, t, recording: false));
        Assert.Equal("Zoom", gate.Observe(new[] { zoom }, t, false));
        Assert.Null(gate.Observe(new[] { zoom }, t.AddSeconds(10), false)); // 一直开着不重复
        Assert.Null(gate.Observe(Array.Empty<string>(), t.AddMinutes(5), false));
        Assert.Null(gate.Observe(new[] { zoom }, t.AddMinutes(10), false)); // 30 分钟内不再提醒
        Assert.Null(gate.Observe(Array.Empty<string>(), t.AddMinutes(40), false));
        Assert.Null(gate.Observe(new[] { zoom }, t.AddMinutes(41), recording: true)); // 正在录不提醒
        Assert.Null(gate.Observe(Array.Empty<string>(), t.AddMinutes(42), false));
        Assert.Equal("Zoom", gate.Observe(new[] { zoom }, t.AddMinutes(43), false));
    }

    [Fact]
    public async Task OneSourceFailingKeepsRecordingWithTheOther()
    {
        var (s, mic, sys, events) = NewSession();
        sys.Fail = "声卡不支持录这种格式（0x88890008）";
        await s.StartAsync("zh-CN", mic: true, system: true, CancellationToken.None);
        Assert.Equal("recording", s.Status);
        Assert.True(mic.Running);
        Assert.False(s.Record!.System);
        Assert.True(s.Record.Mic);
        Assert.Contains(events, e => e.Contains("meeting.error") && e.Contains("0x88890008"));
        await s.StopAsync("");
    }

    [Fact]
    public async Task AllSourcesFailingLeavesNoEmptyRecord()
    {
        var (s, mic, sys, _) = NewSession();
        mic.Fail = "麦克风被占用";
        sys.Fail = "0x88890008";
        var ex = await Assert.ThrowsAsync<MeetingException>(() => s.StartAsync("zh-CN", true, true, CancellationToken.None));
        Assert.Equal("no_device", ex.Kind);
        Assert.Contains("0x88890008", ex.Message);
        Assert.Empty(new MeetingStore(_dir).List());
        Assert.Null(s.Record);
    }

    // ---------- 会议面板编辑：标题、笔记、纪要、附件 ----------

    [Fact]
    public async Task FeatureEditsTitleNotesSummaryOnlyForGivenFields()
    {
        var store = new MeetingStore(_dir);
        var r = store.Create(DateTimeOffset.Now, "zh-CN", true, false);
        r.Title = "旧标题";
        r.Notes = "旧笔记";
        store.Save(r);
        var feature = new MeetingFeature(store, () => null, () => null, () => new FakeAsr(),
            _ => Task.FromResult<MeetingServerStatus?>(null), _ => { });

        var u = Json(await feature.HandleAsync("meeting.update", Args(new { id = r.Id, title = "  周会 " + new string('长', 200), summary = "## 结论\n- 交期提前" }), CancellationToken.None));
        Assert.True(u.GetProperty("ok").GetBoolean());
        var saved = store.Load(r.Id)!;
        Assert.StartsWith("周会 ", saved.Title);
        Assert.Equal(100, saved.Title.Length);
        Assert.Equal("旧笔记", saved.Notes); // 没传的不动
        Assert.Equal("## 结论\n- 交期提前", saved.Summary);

        await feature.HandleAsync("meeting.update", Args(new { id = r.Id, notes = "新笔记" }), CancellationToken.None);
        Assert.Equal("新笔记", store.Load(r.Id)!.Notes);
        Assert.Equal("## 结论\n- 交期提前", store.Load(r.Id)!.Summary);

        var empty = Json(await feature.HandleAsync("meeting.update", Args(new { id = r.Id, title = "  " }), CancellationToken.None));
        Assert.Equal("bad_request", empty.GetProperty("kind").GetString());
        var missing = Json(await feature.HandleAsync("meeting.update", Args(new { id = "20200101-000000-abcdef", notes = "x" }), CancellationToken.None));
        Assert.Equal("not_found", missing.GetProperty("kind").GetString());

        var get = Json(await feature.HandleAsync("meeting.get", Args(new { id = r.Id }), CancellationToken.None));
        Assert.Equal("## 结论\n- 交期提前", get.GetProperty("summary").GetString());

        // 换模板重新整理：改过的纪要让位给新版本
        await feature.HandleAsync("meeting.retemplate", Args(new { id = r.Id, template = "quality" }), CancellationToken.None);
        Assert.Equal("", store.Load(r.Id)!.Summary);
    }

    [Fact]
    public async Task FeatureCopiesAttachmentsRenamesDuplicatesAndRemoves()
    {
        var store = new MeetingStore(_dir);
        var r = store.Create(DateTimeOffset.Now, "zh-CN", true, false);
        var feature = new MeetingFeature(store, () => null, () => null, () => new FakeAsr(),
            _ => Task.FromResult<MeetingServerStatus?>(null), _ => { });
        var src = Path.Combine(_dir, "src");
        Directory.CreateDirectory(src);
        var file = Path.Combine(src, "报价单.xlsx");
        File.WriteAllText(file, "abc");

        var a = Json(await feature.HandleAsync("meeting.attach", Args(new { id = r.Id, paths = new[] { file, file, src, Path.Combine(src, "没有.txt") } }), CancellationToken.None));
        Assert.True(a.GetProperty("ok").GetBoolean());
        Assert.Equal(new[] { "报价单.xlsx", "报价单 (2).xlsx" }, a.GetProperty("added").EnumerateArray().Select(x => x.GetString()).ToArray());
        Assert.Equal(2, a.GetProperty("errors").GetArrayLength()); // 文件夹和不存在的文件都拒绝
        var copied = a.GetProperty("attachments")[0].GetProperty("path").GetString()!;
        Assert.Equal(store.AttachmentsDir(r.Id), Path.GetDirectoryName(copied));
        Assert.Equal("abc", File.ReadAllText(copied));
        Assert.Equal(3, a.GetProperty("attachments")[0].GetProperty("size").GetInt64());
        Assert.Equal(2, store.Load(r.Id)!.Attachments.Count);
        Assert.Contains("- 报价单.xlsx", File.ReadAllText(store.WriteTranscript(store.Load(r.Id)!)));

        // 只认记录里有的名字：带路径的、.. 的都删不了别处的文件
        var outside = Path.Combine(_dir, "keep.txt");
        File.WriteAllText(outside, "keep");
        foreach (var bad in new[] { "../keep.txt", "..\\keep.txt", outside, "" })
        {
            var d = Json(await feature.HandleAsync("meeting.detach", Args(new { id = r.Id, name = bad }), CancellationToken.None));
            Assert.Equal("not_found", d.GetProperty("kind").GetString());
        }
        Assert.True(File.Exists(outside));
        Assert.Null(store.AttachmentPath(r.Id, "../keep.txt"));

        var del = Json(await feature.HandleAsync("meeting.detach", Args(new { id = r.Id, name = "报价单.xlsx" }), CancellationToken.None));
        Assert.Single(del.GetProperty("attachments").EnumerateArray());
        Assert.False(File.Exists(copied));
        Assert.Equal("报价单 (2).xlsx", store.Load(r.Id)!.Attachments.Single().Name);
    }

    [Fact]
    public async Task FeatureLimitsAttachmentCount()
    {
        var store = new MeetingStore(_dir);
        var r = store.Create(DateTimeOffset.Now, "zh-CN", true, false);
        var feature = new MeetingFeature(store, () => null, () => null, () => new FakeAsr(),
            _ => Task.FromResult<MeetingServerStatus?>(null), _ => { });
        var file = Path.Combine(_dir, "a.txt");
        File.WriteAllText(file, "x");
        var a = Json(await feature.HandleAsync("meeting.attach", Args(new { id = r.Id, paths = Enumerable.Repeat(file, MeetingStore.MaxAttachments + 2).ToArray() }), CancellationToken.None));
        Assert.Equal(MeetingStore.MaxAttachments, a.GetProperty("attachments").GetArrayLength());
        Assert.Equal(2, a.GetProperty("errors").GetArrayLength());
    }

    [Fact]
    public async Task EditingTheLiveMeetingChangesTheSessionRecord()
    {
        var (s, mic, sys, events) = NewSession();
        await s.StartAsync("zh-CN", true, false, CancellationToken.None);
        s.Edit(r => r.Title = "客户来访");
        Assert.Equal("客户来访", new MeetingStore(_dir).Load(s.Record!.Id)!.Title);
        Assert.Contains(events, e => System.Text.RegularExpressions.Regex.Unescape(e).Contains("客户来访"));
        var record = await s.StopAsync("");
        Assert.Equal("客户来访", record.Title);
    }
}
