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
        public event Action<short[]>? Samples;
        public void Start() { Starts++; Running = true; }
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
}
