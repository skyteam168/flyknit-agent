using System.Text.Json;
using Flyknit.Core.Agent.Extensions;
using Flyknit.Core.Hosting;
using Flyknit.Core.Meetings;
using Flyknit.Core.Agent;
using Flyknit.Core.Storage;
using Flyknit.Core.Security;
using Flyknit.Core.Voice;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>语音对话第一期（docs/voice-chat.md）：断句、开关、一句话的完整流程、运行扩展。</summary>
public partial class VoiceTests
{
    // ---------- 断句 ----------

    [Fact]
    public void NobodySpeakingTimesOut()
    {
        var d = new UtteranceDetector(new VoiceTiming(), 0);
        d.OnLevel(0.5, 3000); // 有声音但识别不出字（底噪、咳嗽）不算说话
        Assert.Equal(UtteranceDecision.Continue, d.Check(7999));
        Assert.Equal(UtteranceDecision.Timeout, d.Check(8000));
    }

    [Fact]
    public void QuietAfterWordsEndsQuickly()
    {
        var d = new UtteranceDetector(new VoiceTiming(), 0);
        d.OnLevel(0.5, 1000);
        d.OnText("帮我查一下", 1000);
        d.OnLevel(0.5, 1400);
        d.OnText("帮我查一下排产", 1400);
        Assert.Equal(UtteranceDecision.Continue, d.Check(2100)); // 句中停顿 0.7 秒：还在说
        Assert.Equal(UtteranceDecision.End, d.Check(2200));      // 停了 0.8 秒、也安静了：说完了
    }

    [Fact]
    public void NoisyRoomStillEndsWhenTheWordsStop()
    {
        var d = new UtteranceDetector(new VoiceTiming(), 0);
        d.OnText("今天的日报", 1000);
        for (var t = 1000; t <= 3000; t += 100)
        {
            d.OnLevel(0.4, t); // 车间底噪一直在
        }
        Assert.Equal(UtteranceDecision.Continue, d.Check(2400));
        Assert.Equal(UtteranceDecision.End, d.Check(2500));
    }

    [Fact]
    public void SameTextAgainIsNotStillTalking()
    {
        var d = new UtteranceDetector(new VoiceTiming(), 0);
        d.OnText("你好", 1000);
        d.OnText("你好 ", 1700); // 定稿和临时结果一样：不算新说的
        Assert.Equal(UtteranceDecision.End, d.Check(1800));
    }

    [Fact]
    public void VeryLongTalkIsCutAtTheLimit()
    {
        var d = new UtteranceDetector(new VoiceTiming { MaxUtteranceMs = 5000 }, 0);
        for (var t = 100; t < 5000; t += 100)
        {
            d.OnText("话" + t, t);
            Assert.Equal(UtteranceDecision.Continue, d.Check(t));
        }
        d.OnText("还在说", 5000);
        Assert.Equal(UtteranceDecision.End, d.Check(5000));
    }

    // ---------- 一句话的流程 ----------

    private sealed class FakeMic : IAudioSource
    {
        public bool Running;
        public int Stops;
        public bool Disposed;
        public event Action<short[]>? Samples;
        public void Start() => Running = true;
        public void Stop() { Running = false; Stops++; }
        public void Emit(short level) => Samples?.Invoke(Enumerable.Repeat(level, 1600).ToArray());
        public void Dispose() => Disposed = true;
    }

    private sealed class FakeAsr : IRealtimeTranscriber
    {
        public string Language = "";
        public int SentBytes;
        public bool Stopped;
        public bool Disposed;
        public MeetingException? FailStart;
        public Action<FakeAsr>? OnStop;
        public event Action<TranscriptEvent>? Event;

        public Task StartAsync(string language, CancellationToken ct)
        {
            Language = language;
            return FailStart is null ? Task.CompletedTask : Task.FromException(FailStart);
        }

        public Task SendAsync(ReadOnlyMemory<byte> pcm, CancellationToken ct)
        {
            Interlocked.Add(ref SentBytes, pcm.Length);
            return Task.CompletedTask;
        }

        public Task StopAsync(TimeSpan timeout)
        {
            Stopped = true;
            OnStop?.Invoke(this);
            return Task.CompletedTask;
        }

        public void Say(string type, string text = "", string kind = "") => Event?.Invoke(new TranscriptEvent(type, text, Kind: kind));

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Rig
    {
        public readonly List<object> Events = new();
        public long Now;
        public FakeMic? Mic = new();
        public readonly FakeAsr Asr = new();
        public MeetingServerStatus? Status = new(true, true, 240, 3600);
        public string? Busy;
        public readonly VoiceFeature Feature;

        public Rig(VoiceExtras? extras = null)
        {
            Feature = new VoiceFeature(() => Mic, () => Asr, _ => Task.FromResult(Status),
                e => { lock (Events) Events.Add(e); }, () => Busy, clock: () => Interlocked.Read(ref Now), extras: extras);
        }

        public async Task<JsonElement> Call(string method, object? args = null)
        {
            var raw = JsonDocument.Parse(JsonSerializer.Serialize(args ?? new { })).RootElement;
            var result = await Feature.HandleAsync(method, new BridgeArgs(raw), CancellationToken.None);
            return JsonDocument.Parse(JsonSerializer.Serialize(result)).RootElement;
        }

        public List<JsonElement> Of(string type)
        {
            lock (Events)
            {
                return Events.Select(e => JsonDocument.Parse(JsonSerializer.Serialize(e)).RootElement)
                    .Where(e => e.GetProperty("type").GetString() == type).ToList();
            }
        }

        public async Task<JsonElement> WaitFor(string type)
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                if (Of(type) is { Count: > 0 } found)
                {
                    return found[0];
                }
                await Task.Delay(20);
            }
            throw new TimeoutException($"等不到 {type}");
        }
    }

    [Theory]
    [InlineData(false, true, 100, "disabled")]
    [InlineData(true, false, 100, "not_configured")]
    [InlineData(true, true, 0, "quota_exceeded")]
    public async Task ServerSettingsDecideWhetherItListens(bool enabled, bool configured, int left, string kind)
    {
        var rig = new Rig { Status = new MeetingServerStatus(enabled, configured, 240, left) };
        var r = await rig.Call("voice.listen", new { language = "zh-CN" });
        Assert.False(r.GetProperty("ok").GetBoolean());
        Assert.Equal(kind, r.GetProperty("kind").GetString());
        Assert.False(rig.Mic!.Running); // 没开麦克风
    }

    [Fact]
    public async Task OldServerNoMicAndBusyMicAreRefused()
    {
        var old = new Rig { Status = null };
        Assert.Equal("unsupported", (await old.Call("voice.listen")).GetProperty("kind").GetString());
        Assert.False((await old.Call("voice.status")).GetProperty("enabled").GetBoolean());

        var noMic = new Rig { Mic = null };
        Assert.Equal("no_mic", (await noMic.Call("voice.listen")).GetProperty("kind").GetString());
        Assert.False((await noMic.Call("voice.status")).GetProperty("mic").GetBoolean());

        var busy = new Rig { Busy = "正在录音纪要" };
        var r = await busy.Call("voice.listen");
        Assert.Equal("busy", r.GetProperty("kind").GetString());
        Assert.False(busy.Mic!.Running);
    }

    [Fact]
    public async Task OneSentenceFromMicToText()
    {
        var rig = new Rig();
        var started = await rig.Call("voice.listen", new { language = "zh-CN" });
        Assert.True(started.GetProperty("ok").GetBoolean());
        var turn = started.GetProperty("turn").GetInt32();
        Assert.True(rig.Mic!.Running);
        Assert.Equal("zh-CN", rig.Asr.Language);

        rig.Mic.Emit(8000);
        rig.Asr.Say("partial", "帮我把昨天的日报");
        rig.Asr.Say("final", "帮我把昨天的日报整理一下，");
        rig.Asr.Say("partial", "发给王经理");
        // 服务端收尾时把最后半句定稿
        rig.Asr.OnStop = a => a.Say("final", "发给王经理。");
        Interlocked.Exchange(ref rig.Now, 5000);

        var done = await rig.WaitFor("voice.utterance");
        Assert.Equal(turn, done.GetProperty("turn").GetInt32());
        Assert.Equal("帮我把昨天的日报整理一下，发给王经理。", done.GetProperty("text").GetString());
        Assert.Contains(rig.Of("voice.partial"), e => e.GetProperty("text").GetString() == "帮我把昨天的日报整理一下，发给王经理");
        Assert.NotEmpty(rig.Of("voice.level"));
        Assert.True(rig.Asr.Stopped && rig.Asr.Disposed);
        Assert.False(rig.Mic.Running);
        Assert.True(rig.Mic.Disposed);
        Assert.True(rig.Asr.SentBytes > 0); // 声音只送去转写
    }

    [Fact]
    public async Task VietnameseSentencesKeepTheirSpaces()
    {
        var rig = new Rig();
        await rig.Call("voice.listen", new { language = "vi-VN" });
        rig.Asr.Say("final", "Xin chào.");
        rig.Asr.Say("final", "Cho tôi báo cáo.");
        await rig.Call("voice.commit");
        Assert.Equal("Xin chào. Cho tôi báo cáo.", (await rig.WaitFor("voice.utterance")).GetProperty("text").GetString());
    }

    [Fact]
    public async Task SilenceTimesOutAndCancelSendsNothing()
    {
        var rig = new Rig();
        await rig.Call("voice.listen");
        Interlocked.Exchange(ref rig.Now, 9000);
        await rig.WaitFor("voice.timeout");
        Assert.Empty(rig.Of("voice.utterance"));
        Assert.False(rig.Mic!.Running);

        var other = new Rig();
        await other.Call("voice.listen");
        other.Asr.Say("partial", "算了");
        await other.Call("voice.cancel");
        Assert.False(other.Mic!.Running);
        Assert.False(other.Asr.Stopped); // 取消不等定稿
        await Task.Delay(300);
        Assert.Empty(other.Of("voice.utterance"));
        Assert.Empty(other.Of("voice.timeout"));
    }

    [Fact]
    public async Task TranscriptionErrorsReachTheUi()
    {
        var rig = new Rig();
        rig.Asr.FailStart = new MeetingException("今天的录音转写时长用完了", "quota_exceeded");
        var r = await rig.Call("voice.listen");
        Assert.Equal("quota_exceeded", r.GetProperty("kind").GetString());
        Assert.False(rig.Mic!.Running);
        Assert.True(rig.Asr.Disposed);

        var mid = new Rig();
        await mid.Call("voice.listen");
        mid.Asr.Say("error", kind: "offline");
        var err = await mid.WaitFor("voice.error");
        Assert.Equal("offline", err.GetProperty("kind").GetString());
        Assert.False(mid.Mic!.Running);
    }

    // ---------- 运行扩展：语音对话里的这一轮要口语、简短 ----------

    private sealed class AllowAll : IConfirmationHandler
    {
        public Task<ConfirmChoice> ConfirmAsync(ConfirmRequest request, CancellationToken ct) => Task.FromResult(ConfirmChoice.AllowOnce);
    }

    private static RunScope Scope(string conversationId, bool unattended = false) => new()
    {
        Conversation = new Conversation { Id = conversationId },
        Query = "日报整理好了吗",
        RunId = "run_1",
        Scene = "agent",
        Unattended = unattended,
        Confirm = new AllowAll(),
    };

    [Fact]
    public async Task SpokenStyleOnlyForTheOpenVoiceConversation()
    {
        var rig = new Rig();
        IRunExtension<RunScope> ext = rig.Feature;
        Assert.Null(await ext.PrepareAsync(Scope("c_voice"), CancellationToken.None));

        await rig.Call("voice.session", new { conversationId = "c_voice", active = true });
        var c = await ext.PrepareAsync(Scope("c_voice"), CancellationToken.None);
        Assert.Equal(VoiceFeature.SpokenPrompt, c!.SystemPrompt);
        Assert.Empty(c.Tools);              // 只加提示词，不加工具、不改权限
        Assert.Null(c.CapPermission);
        Assert.Null(await ext.PrepareAsync(Scope("c_other"), CancellationToken.None));
        Assert.Null(await ext.PrepareAsync(Scope("c_voice", unattended: true), CancellationToken.None));

        await rig.Call("voice.session", new { conversationId = "c_voice", active = false });
        Assert.Null(await ext.PrepareAsync(Scope("c_voice"), CancellationToken.None));
    }

    [Fact]
    public async Task ChatModeVoiceAddsTheHandoffRule()
    {
        // 语音对话默认是对话模式：多一条「要动手做事就只回记号」，界面据此转成办事模式
        var rig = new Rig();
        IRunExtension<RunScope> ext = rig.Feature;
        Assert.True(ext.InChat);
        await rig.Call("voice.session", new { conversationId = "c_voice", active = true });
        var chat = new RunScope
        {
            Conversation = new Conversation { Id = "c_voice", Mode = ConversationMode.Chat },
            Query = "帮我把桌面上的报表整理一下",
            RunId = "run_2",
            Scene = "chat",
            Confirm = new AllowAll(),
        };
        var c = await ext.PrepareAsync(chat, CancellationToken.None);
        Assert.StartsWith(VoiceFeature.SpokenPrompt, c!.SystemPrompt);
        Assert.Contains(VoiceFeature.HandoffMarker, c.SystemPrompt);
        Assert.Empty(c.Tools);
        // 办事模式没有这条（已经能动手了）
        var agent = await ext.PrepareAsync(Scope("c_voice"), CancellationToken.None);
        Assert.DoesNotContain(VoiceFeature.HandoffMarker, agent!.SystemPrompt);
    }

    [Fact]
    public async Task ClosingTheSessionStopsListening()
    {
        var rig = new Rig();
        await rig.Call("voice.session", new { conversationId = "c_voice", active = true });
        await rig.Call("voice.listen");
        Assert.True(rig.Mic!.Running);
        await rig.Call("voice.session", new { conversationId = "c_voice", active = false });
        Assert.False(rig.Mic.Running);
    }
}
