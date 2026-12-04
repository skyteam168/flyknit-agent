using Flyknit.Core.Agent;
using Flyknit.Core.Chat;
using Flyknit.Core.Gateway;
using Flyknit.Core.Meetings;
using Flyknit.Core.Security;
using Flyknit.Core.Voice;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>语音对话第二期（docs/voice-chat.md）：短句识别、语音确认、说话打断、唤醒词。</summary>
public partial class VoiceTests
{
    // ---------- 短句 ----------

    [Theory]
    [InlineData("确认", VoiceAnswer.Yes)]
    [InlineData("确认。", VoiceAnswer.Yes)]
    [InlineData("嗯，好的吧", VoiceAnswer.Yes)]
    [InlineData("没问题", VoiceAnswer.Yes)]
    [InlineData("Yes please", VoiceAnswer.Yes)]
    [InlineData("OK.", VoiceAnswer.Yes)]
    [InlineData("Đồng ý nhé", VoiceAnswer.Yes)]
    [InlineData("取消", VoiceAnswer.No)]
    [InlineData("不行", VoiceAnswer.No)]
    [InlineData("不要执行", VoiceAnswer.No)]
    [InlineData("No, cancel", VoiceAnswer.None)]
    [InlineData("Không", VoiceAnswer.No)]
    [InlineData("结束", VoiceAnswer.End)]
    [InlineData("再见啦", VoiceAnswer.End)]
    [InlineData("Goodbye", VoiceAnswer.End)]
    // 认不出的一律 None：宁可再问一遍
    [InlineData("不确认", VoiceAnswer.None)]
    [InlineData("确认一下删哪个文件", VoiceAnswer.None)]
    [InlineData("好像不行吧", VoiceAnswer.None)]
    [InlineData("帮我把报表发给班长", VoiceAnswer.None)]
    [InlineData("", VoiceAnswer.None)]
    public void ShortAnswersAreRecognizedStrictly(string text, VoiceAnswer expected) =>
        Assert.Equal(expected, VoiceIntent.Parse(text));

    // ---------- 哪些确认能用嘴说 ----------

    private static ConfirmRequest Ask(string tool, CommandEffect effect, bool alwaysAsk = false, IReadOnlyList<string>? bundle = null,
        RiskLevel level = RiskLevel.Confirm) => new()
    {
        ConversationId = "c1",
        Call = new ToolCall("call1", tool, "{}"),
        Summary = "写入 D:\\报表\\日报.xlsx",
        Decision = new PolicyDecision(level, "要写文件") { Effect = effect, AlwaysAsk = alwaysAsk },
        Bundle = bundle,
    };

    [Fact]
    public void OnlyLightLocalConfirmationsCanBeSpoken()
    {
        Assert.True(VoiceConfirmRules.Eligible(Ask("write_file", CommandEffect.Write)));
        Assert.True(VoiceConfirmRules.Eligible(Ask("run_shell", CommandEffect.Read)));
        // 高危、认不出的命令：只能点
        Assert.False(VoiceConfirmRules.Eligible(Ask("delete_path", CommandEffect.Destructive)));
        Assert.False(VoiceConfirmRules.Eligible(Ask("run_shell", CommandEffect.Unknown)));
        // IT 规定必须点、读到疑似注入之后
        Assert.False(VoiceConfirmRules.Eligible(Ask("write_file", CommandEffect.Write, alwaysAsk: true)));
        // 派遣时的一次授权
        Assert.False(VoiceConfirmRules.Eligible(Ask("ask_expert", CommandEffect.Write, bundle: new[] { "MES · 查询工单" })));
        // 发到电脑外面的
        Assert.False(VoiceConfirmRules.Eligible(Ask("mcp__mail__send", CommandEffect.Write)));
        Assert.False(VoiceConfirmRules.Eligible(Ask("browser_click", CommandEffect.Write)));
        Assert.False(VoiceConfirmRules.Eligible(Ask("desktop_type", CommandEffect.Write)));
        // 不是确认
        Assert.False(VoiceConfirmRules.Eligible(Ask("write_file", CommandEffect.Write, level: RiskLevel.Auto)));
        // 只能允许一次或拒绝
        Assert.Equal(ConfirmChoice.AllowOnce, VoiceConfirmRules.ChoiceFor(VoiceAnswer.Yes));
        Assert.Equal(ConfirmChoice.Reject, VoiceConfirmRules.ChoiceFor(VoiceAnswer.No));
        Assert.Null(VoiceConfirmRules.ChoiceFor(VoiceAnswer.None));
        Assert.Null(VoiceConfirmRules.ChoiceFor(VoiceAnswer.End));
    }

    private sealed class ConfirmRig
    {
        public bool Allowed = true;
        public ConfirmRequest Request = Ask("write_file", CommandEffect.Write);
        public string ConversationId = "c1";
        public ConfirmChoice? Answered;
        public readonly List<AuditEntry> Audit = new();
        public readonly Rig Rig;

        public ConfirmRig()
        {
            Rig = new Rig(new VoiceExtras
            {
                ConfirmAllowed = () => Allowed,
                FindConfirm = id => id == "r1" && Answered is null ? new VoiceConfirmTarget(ConversationId, Request, c => Answered = c) : null,
                Audit = Audit.Add,
            });
        }
    }

    [Fact]
    public async Task SpokenConfirmAllowsOnceAndIsAudited()
    {
        var r = new ConfirmRig();
        await r.Rig.Call("voice.session", new { conversationId = "c1", active = true });
        Assert.True((await r.Rig.Call("voice.confirmable", new { requestId = "r1" })).GetProperty("voice").GetBoolean());

        // 没听清：不算回答
        var none = await r.Rig.Call("voice.confirm", new { requestId = "r1", text = "嗯那个" });
        Assert.Equal("none", none.GetProperty("answer").GetString());
        Assert.Null(r.Answered);

        var yes = await r.Rig.Call("voice.confirm", new { requestId = "r1", text = "确认" });
        Assert.Equal("yes", yes.GetProperty("answer").GetString());
        Assert.Equal(ConfirmChoice.AllowOnce, r.Answered);
        var entry = Assert.Single(r.Audit);
        Assert.Equal("voice.confirm", entry.ToolName);
        Assert.Equal("approved", entry.Decision);
        Assert.Contains("write_file", entry.Arguments);
    }

    [Fact]
    public async Task SpokenRejectRejects()
    {
        var r = new ConfirmRig();
        await r.Rig.Call("voice.session", new { conversationId = "c1", active = true });
        var no = await r.Rig.Call("voice.confirm", new { requestId = "r1", text = "取消" });
        Assert.Equal("no", no.GetProperty("answer").GetString());
        Assert.Equal(ConfirmChoice.Reject, r.Answered);
        Assert.Equal("rejected", Assert.Single(r.Audit).Decision);
    }

    [Fact]
    public async Task SpokenConfirmIsRefusedWhenNotAllowed()
    {
        // IT 没开
        var off = new ConfirmRig { Allowed = false };
        await off.Rig.Call("voice.session", new { conversationId = "c1", active = true });
        Assert.Equal("disabled", (await off.Rig.Call("voice.confirm", new { requestId = "r1", text = "确认" })).GetProperty("reason").GetString());

        // 高危
        var risky = new ConfirmRig { Request = Ask("delete_path", CommandEffect.Destructive) };
        await risky.Rig.Call("voice.session", new { conversationId = "c1", active = true });
        var click = await risky.Rig.Call("voice.confirmable", new { requestId = "r1" });
        Assert.False(click.GetProperty("voice").GetBoolean());
        Assert.Equal("click", click.GetProperty("reason").GetString());
        Assert.Equal("click", (await risky.Rig.Call("voice.confirm", new { requestId = "r1", text = "确认" })).GetProperty("reason").GetString());

        // 不是语音对话里的那个对话
        var other = new ConfirmRig { ConversationId = "c2" };
        await other.Rig.Call("voice.session", new { conversationId = "c1", active = true });
        Assert.Equal("not_voice", (await other.Rig.Call("voice.confirm", new { requestId = "r1", text = "确认" })).GetProperty("reason").GetString());

        // 浮层没开
        var closed = new ConfirmRig();
        Assert.Equal("not_voice", (await closed.Rig.Call("voice.confirm", new { requestId = "r1", text = "确认" })).GetProperty("reason").GetString());

        foreach (var r in new[] { off, risky, other, closed })
        {
            Assert.Null(r.Answered);
            Assert.Empty(r.Audit);
        }
    }

    [Fact]
    public async Task UtteranceCarriesTheShortAnswer()
    {
        var rig = new Rig();
        await rig.Call("voice.listen", new { language = "zh-CN" });
        rig.Asr.Say("final", "结束");
        await rig.Call("voice.commit");
        var said = await rig.WaitFor("voice.utterance");
        Assert.Equal("end", said.GetProperty("answer").GetString());
    }

    // ---------- 说话打断：回声和人声 ----------

    [Fact]
    public void EchoAloneNeverInterrupts()
    {
        // 外放：麦克风收到的回声是扬声器的一半
        var d = new BargeInDetector(new BargeInTiming(), 0);
        for (var t = 0; t < 5000; t += 100)
        {
            var speaker = 0.2 + 0.1 * Math.Sin(t / 300.0);
            d.OnReference(speaker, t);
            Assert.False(d.OnMic(speaker * 0.5, 100, t), $"{t} 毫秒被自己的声音打断了");
        }
        Assert.InRange(d.Coupling, 0.3, 0.7);
    }

    [Fact]
    public void TalkingOverTheEchoInterrupts()
    {
        var d = new BargeInDetector(new BargeInTiming(), 0);
        var t = 0;
        for (; t < 2000; t += 100)
        {
            d.OnReference(0.2, t);
            Assert.False(d.OnMic(0.1, 100, t));
        }
        // 员工开口：麦克风明显比回声响，说够 400 毫秒才算
        for (var i = 0; i < 3; i++, t += 100)
        {
            d.OnReference(0.2, t);
            Assert.False(d.OnMic(0.4, 100, t));
        }
        d.OnReference(0.2, t);
        Assert.True(d.OnMic(0.4, 100, t));
    }

    [Fact]
    public void ReverbBetweenSentencesDoesNotInterrupt()
    {
        // 外放：一句念完扬声器停了，房间里的余音还在麦克风里拖一会儿
        var d = new BargeInDetector(new BargeInTiming(), 0);
        var t = 0;
        for (; t < 2000; t += 100)
        {
            d.OnReference(0.25, t);
            Assert.False(d.OnMic(0.15, 100, t));
        }
        foreach (var tail in new[] { 0.14, 0.12, 0.09, 0.06, 0.03 })
        {
            Assert.False(d.OnMic(tail, 100, t), $"{t} 毫秒被余音打断了");
            t += 100;
        }
    }

    [Fact]
    public void NeverInterruptsWhenTheSpeakerIsNotHeard()
    {
        // AI 的声音从录不到的设备放出来：环回一直是静音，麦克风里的全是回声，分不出来就不打断
        var d = new BargeInDetector(new BargeInTiming(), 0);
        for (var t = 0; t < 3000; t += 100)
        {
            d.OnReference(0, t);
            Assert.False(d.OnMic(0.2, 100, t));
        }
    }

    [Fact]
    public void ACoughDoesNotInterruptButSpeechBetweenSentencesDoes()
    {
        var d = new BargeInDetector(new BargeInTiming(), 0);
        for (var t = 0; t < 1000; t += 100)
        {
            d.OnReference(0.2, t);
            d.OnMic(0.02, 100, t); // 戴耳机：几乎没有回声
        }
        // 咳一下（100 毫秒）
        d.OnReference(0.2, 1000);
        Assert.False(d.OnMic(0.4, 100, 1000));
        for (var t = 1100; t < 1800; t += 100)
        {
            d.OnReference(0.2, t);
            Assert.False(d.OnMic(0.01, 100, t));
        }
        // 两句之间扬声器没声音时开口
        Assert.False(d.OnMic(0.15, 100, 2000));
        Assert.False(d.OnMic(0.15, 100, 2100));
        Assert.False(d.OnMic(0.15, 100, 2200));
        Assert.True(d.OnMic(0.15, 100, 2300));
    }

    [Fact]
    public void NothingHappensDuringTheGracePeriod()
    {
        var d = new BargeInDetector(new BargeInTiming(), 0);
        for (var t = 0; t < 400; t += 100)
        {
            Assert.False(d.OnMic(0.5, 100, t));
        }
    }

    [Fact]
    public async Task SpeakingOverTheAnswerStartsTheNextSentenceWithoutLosingTheStart()
    {
        var speaker = new FakeMic();
        var rig = new Rig(new VoiceExtras { Loopback = () => speaker, Prefs = () => new VoicePrefs(false, true) });
        await rig.Call("voice.session", new { conversationId = "c1", active = true });
        var on = await rig.Call("voice.monitor", new { on = true, language = "zh-CN" });
        Assert.True(on.GetProperty("ok").GetBoolean());
        Assert.True(rig.Mic!.Running);
        Assert.True(speaker.Running);

        // 念了一秒：麦克风只有回声
        for (var i = 0; i < 10; i++)
        {
            Interlocked.Add(ref rig.Now, 100);
            speaker.Emit(6000);
            rig.Mic.Emit(2000);
        }
        Assert.Empty(rig.Of("voice.bargein"));

        // 员工开口
        for (var i = 0; i < 8 && rig.Of("voice.bargein").Count == 0; i++)
        {
            Interlocked.Add(ref rig.Now, 100);
            speaker.Emit(6000);
            rig.Mic.Emit(20000);
            await Task.Delay(30);
        }
        var barge = await rig.WaitFor("voice.bargein");
        var listening = await rig.WaitFor("voice.listening");
        Assert.Equal(barge.GetProperty("turn").GetInt32(), listening.GetProperty("turn").GetInt32());
        Assert.True(speaker.Disposed);           // 不再录扬声器
        Assert.True(rig.Mic.Running);            // 麦克风没断，接着听这一句
        Assert.False(rig.Mic.Disposed);
        // 开口前后那一段（最多 0.8 秒）已经送去转写
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (Volatile.Read(ref rig.Asr.SentBytes) == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
        Assert.InRange(Volatile.Read(ref rig.Asr.SentBytes), 3200, 3200 * 8);

        rig.Asr.Say("final", "等一下");
        await rig.Call("voice.commit");
        Assert.Equal("等一下", (await rig.WaitFor("voice.utterance")).GetProperty("text").GetString());
    }

    [Fact]
    public async Task MonitorNeedsTheSpeakerTheSettingAndTheOpenOverlay()
    {
        var speaker = new FakeMic();
        var noLoopback = new Rig();
        await noLoopback.Call("voice.session", new { conversationId = "c1", active = true });
        Assert.False((await noLoopback.Call("voice.monitor", new { on = true })).GetProperty("ok").GetBoolean());

        var prefOff = new Rig(new VoiceExtras { Loopback = () => speaker, Prefs = () => new VoicePrefs(false, false) });
        await prefOff.Call("voice.session", new { conversationId = "c1", active = true });
        Assert.False((await prefOff.Call("voice.monitor", new { on = true })).GetProperty("ok").GetBoolean());

        var closed = new Rig(new VoiceExtras { Loopback = () => speaker, Prefs = () => new VoicePrefs(false, true) });
        Assert.False((await closed.Call("voice.monitor", new { on = true })).GetProperty("ok").GetBoolean());
        Assert.False(speaker.Running);

        // 关掉浮层：监听一起停
        var open = new Rig(new VoiceExtras { Loopback = () => speaker, Prefs = () => new VoicePrefs(false, true) });
        await open.Call("voice.session", new { conversationId = "c1", active = true });
        Assert.True((await open.Call("voice.monitor", new { on = true })).GetProperty("ok").GetBoolean());
        await open.Call("voice.session", new { conversationId = "c1", active = false });
        Assert.False(open.Mic!.Running);
        Assert.True(speaker.Disposed);
    }

    // ---------- 唤醒词 ----------

    private sealed class FakeSpotter : IWakeWordSpotter
    {
        public string? Problem;
        public string Language = "";
        public bool Running;
        public int Starts;
        public event Action<string>? Heard;

        public Task<string?> StartAsync(string language, IReadOnlyDictionary<string, string[]> phrases, CancellationToken ct)
        {
            Starts++;
            Language = language;
            Running = Problem is null;
            return Task.FromResult(Problem);
        }

        public Task StopAsync()
        {
            Running = false;
            return Task.CompletedTask;
        }

        public void Say(string phrase) => Heard?.Invoke(phrase);

        public ValueTask DisposeAsync()
        {
            Running = false;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class WakeRig
    {
        public bool Allowed = true;
        public VoicePrefs Prefs = new(true, true);
        public readonly FakeSpotter Spotter = new();
        public int Woken;
        public readonly Rig Rig;

        public WakeRig()
        {
            Rig = new Rig(new VoiceExtras
            {
                WakeSpotter = () => Spotter,
                WakeAllowed = () => Allowed,
                Prefs = () => Prefs,
                SavePrefs = p => Prefs = p,
                Language = () => "zh-CN",
                OnWake = () => Woken++,
            });
        }
    }

    [Fact]
    public async Task WakeWordOpensVoiceChatAndStopsListeningLocally()
    {
        var w = new WakeRig();
        await w.Rig.Feature.ReconcileWakeAsync();
        Assert.True(w.Spotter.Running);
        Assert.Equal("zh-CN", w.Spotter.Language);

        w.Spotter.Say("你好小飞");
        var wake = await w.Rig.WaitFor("voice.wake");
        Assert.Equal("你好小飞", wake.GetProperty("phrase").GetString());
        Assert.Equal(1, w.Woken);
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (w.Spotter.Running && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
        Assert.False(w.Spotter.Running);

        // 浮层开着：不听唤醒词
        await w.Rig.Call("voice.session", new { conversationId = "c1", active = true });
        await w.Rig.Feature.ReconcileWakeAsync();
        Assert.False(w.Spotter.Running);
        // 浮层关了：接着听
        await w.Rig.Call("voice.session", new { conversationId = "c1", active = false });
        Assert.True(w.Spotter.Running);

        // 刚打开浮层、还没有对话（没发第一句）：也不听
        await w.Rig.Call("voice.session", new { active = true });
        Assert.False(w.Spotter.Running);
        await w.Rig.Call("voice.session", new { active = false });
        Assert.True(w.Spotter.Running);
    }

    [Fact]
    public async Task WakeWordNeedsItAllowedTheEmployeeOptInAndAFreeMic()
    {
        var off = new WakeRig { Allowed = false };
        await off.Rig.Feature.ReconcileWakeAsync();
        Assert.Equal(0, off.Spotter.Starts);
        Assert.False((await off.Rig.Call("voice.status")).GetProperty("prefs").GetProperty("wakeAllowed").GetBoolean());

        var optOut = new WakeRig { Prefs = new VoicePrefs(false, true) };
        await optOut.Rig.Feature.ReconcileWakeAsync();
        Assert.Equal(0, optOut.Spotter.Starts);
        // 员工打开开关：马上开始听
        var prefs = await optOut.Rig.Call("voice.prefs", new { wake = true, bargeIn = true });
        Assert.True(prefs.GetProperty("wake").GetBoolean());
        Assert.True(optOut.Spotter.Running);
        // IT 关掉：下次核对时停
        optOut.Allowed = false;
        await optOut.Rig.Feature.ReconcileWakeAsync();
        Assert.False(optOut.Spotter.Running);

        var meeting = new WakeRig();
        meeting.Rig.Busy = "正在录音纪要";
        await meeting.Rig.Feature.ReconcileWakeAsync();
        Assert.Equal(0, meeting.Spotter.Starts);
    }

    [Fact]
    public async Task WakeWordProblemIsReportedOnceNotRetriedInALoop()
    {
        var w = new WakeRig();
        w.Spotter.Problem = "这台电脑没有装中文语音识别";
        await w.Rig.Feature.ReconcileWakeAsync();
        await w.Rig.Feature.ReconcileWakeAsync();
        Assert.Equal(1, w.Spotter.Starts);
        var status = await w.Rig.Call("voice.status");
        Assert.Equal("这台电脑没有装中文语音识别", status.GetProperty("prefs").GetProperty("wakeProblem").GetString());
        // 员工关了再开：再试一次
        await w.Rig.Call("voice.prefs", new { wake = false, bargeIn = true });
        await w.Rig.Call("voice.prefs", new { wake = true, bargeIn = true });
        Assert.Equal(2, w.Spotter.Starts);
    }
}
