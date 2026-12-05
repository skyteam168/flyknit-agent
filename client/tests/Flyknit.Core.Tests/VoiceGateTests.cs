using Flyknit.Core.Voice;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>语音控制层（docs/voice-chat.md「回声与打断」）：AI 自己的声音不能当成员工说的话。</summary>
public partial class VoiceTests
{
    private const string Answer = "三号线今天的产量是一千二百件，比昨天多了百分之五。";

    // ---------- 纯逻辑 ----------

    [Fact]
    public void EchoTextToleratesAFewMisheardCharacters()
    {
        var spoken = EchoText.Normalize(Answer);
        Assert.Equal(0, EchoText.NovelChars(EchoText.Normalize("今天的产量是一千二百件"), spoken));
        // 回声识别错了一个同音字（「产量」→「产亮」）：只多出一两个找不到出处的字
        Assert.InRange(EchoText.NovelChars(EchoText.Normalize("今天的产亮是一千二百件"), spoken), 1, 2);
        // 员工自己的话
        Assert.True(EchoText.NovelChars(EchoText.Normalize("等一下我问的是二号线"), spoken) >= 6);
        Assert.Equal("ok3line", EchoText.Normalize("OK, 3 line!"));
        Assert.Equal(2, EchoText.MinNovel("等一下"));
        Assert.Equal(4, EchoText.MinNovel("wait"));
    }

    [Fact]
    public void MicIsClosedWhileSpeakingAndForTheTail()
    {
        var gate = new VoiceGate(new VoiceGateTiming { TailMuteMs = 400 });
        Assert.True(gate.MicOpen(0));
        gate.Spoken(Answer);
        Assert.False(gate.MicOpen(1000));        // 在念
        gate.Quiet(2000);
        Assert.False(gate.MicOpen(2300));        // 念完了，扬声器里还有余音
        Assert.True(gate.MicOpen(2400));
    }

    [Fact]
    public void EchoOfTheLastAnswerIsRecognizedOnlyShortlyAfter()
    {
        var gate = new VoiceGate(new VoiceGateTiming { EchoWindowMs = 5000 });
        gate.Spoken(Answer);
        Assert.True(gate.IsEcho("比昨天多了百分之五", 100));          // 还在念
        gate.Quiet(1000);
        Assert.True(gate.IsEcho("今天的产亮是一千二百件", 2000));     // 尾巴，错了一个字也认
        Assert.False(gate.IsEcho("帮我把报表发给班长", 2000));       // 员工的话
        Assert.False(gate.IsEcho("好的", 2000));                     // 太短：员工常这么说，不吞
        Assert.False(gate.IsEcho("比昨天多了百分之五", 7000));        // 过了好一会儿：员工在复述
    }

    [Fact]
    public void InterruptionNeedsRealWordsThatAreNotEcho()
    {
        var gate = new VoiceGate(new VoiceGateTiming { FalseInterruptionMs = 2000 });
        gate.Spoken(Answer);
        // 只听到 AI 自己的话：先等，等够了算误打断
        Assert.Equal(InterruptVerdict.Pending, gate.JudgeInterruption("一千二百件", 500, finished: false));
        Assert.Equal(InterruptVerdict.False, gate.JudgeInterruption("一千二百件", 2100, finished: false));
        Assert.Equal(InterruptVerdict.False, gate.JudgeInterruption("", 800, finished: true));
        // 咳嗽、「嗯」：一个字不够
        Assert.Equal(InterruptVerdict.Pending, gate.JudgeInterruption("嗯", 500, finished: false));
        // 前面混着 AI 的声音，后面是员工的话
        Assert.Equal(InterruptVerdict.Confirmed, gate.JudgeInterruption("一千二百件等一下", 600, finished: false));
        Assert.Equal(InterruptVerdict.Confirmed, gate.JudgeInterruption("wait stop", 600, finished: false));
    }

    // ---------- 宿主：声音和识别结果怎么走 ----------

    private static async Task Settle(Func<bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (!done() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task MicAudioIsNotTranscribedWhileTheAnswerIsPlaying()
    {
        var rig = new Rig();
        await rig.Call("voice.session", new { conversationId = "c1", active = true });
        await rig.Call("voice.speech", new { state = "say", text = Answer });
        await rig.Call("voice.listen", new { language = "zh-CN" });
        for (var i = 0; i < 5; i++)
        {
            rig.Mic!.Emit(9000);
        }
        await Task.Delay(100);
        Assert.Equal(0, Volatile.Read(ref rig.Asr.SentBytes));   // AI 在念：一点都不送

        await rig.Call("voice.speech", new { state = "quiet" });
        Interlocked.Add(ref rig.Now, 200);
        rig.Mic!.Emit(9000);
        await Task.Delay(100);
        Assert.Equal(0, Volatile.Read(ref rig.Asr.SentBytes));   // 刚念完，余音还在

        Interlocked.Add(ref rig.Now, 300);
        rig.Mic.Emit(9000);
        await Settle(() => Volatile.Read(ref rig.Asr.SentBytes) > 0);
        Assert.True(Volatile.Read(ref rig.Asr.SentBytes) > 0);
    }

    [Fact]
    public async Task HearingTheAnswerAgainIsDroppedNotSent()
    {
        var rig = new Rig();
        await rig.Call("voice.session", new { conversationId = "c1", active = true });
        await rig.Call("voice.speech", new { state = "say", text = Answer });
        await rig.Call("voice.speech", new { state = "quiet" });
        Interlocked.Add(ref rig.Now, 600);
        await rig.Call("voice.listen", new { language = "zh-CN" });
        rig.Asr.Say("final", "比昨天多了百分之五");
        await rig.Call("voice.commit");
        await rig.WaitFor("voice.echo");
        Assert.Empty(rig.Of("voice.utterance"));
        Assert.Empty(rig.Of("voice.partial"));   // 回声也不显示

        // 员工自己的话照常发
        await rig.Call("voice.listen", new { language = "zh-CN" });
        rig.Asr.Say("final", "帮我查一下二号线");
        await rig.Call("voice.commit");
        Assert.Equal("帮我查一下二号线", (await rig.WaitFor("voice.utterance")).GetProperty("text").GetString());
    }

    private static async Task<(Rig Rig, FakeMic Speaker)> BargeIn()
    {
        var speaker = new FakeMic();
        var rig = new Rig(new VoiceExtras { Loopback = () => speaker, Prefs = () => new VoicePrefs(false, true) });
        await rig.Call("voice.session", new { conversationId = "c1", active = true });
        await rig.Call("voice.speech", new { state = "say", text = Answer });
        Assert.True((await rig.Call("voice.monitor", new { on = true, language = "zh-CN" })).GetProperty("ok").GetBoolean());
        for (var i = 0; i < 10; i++)
        {
            Interlocked.Add(ref rig.Now, 100);
            speaker.Emit(6000);
            rig.Mic!.Emit(2000);
        }
        for (var i = 0; i < 8 && rig.Of("voice.bargein").Count == 0; i++)
        {
            Interlocked.Add(ref rig.Now, 100);
            speaker.Emit(6000);
            rig.Mic!.Emit(20000);
            await Task.Delay(30);
        }
        var barge = await rig.WaitFor("voice.bargein");
        Assert.True(barge.GetProperty("candidate").GetBoolean());   // 先只是疑似
        await rig.WaitFor("voice.listening");
        return (rig, speaker);
    }

    [Fact]
    public async Task EchoThatLooksLikeAnInterruptionResumesTheAnswer()
    {
        var (rig, _) = await BargeIn();
        // 识别出来的全是 AI 自己刚念的
        rig.Asr.Say("partial", "今天的产量是一千二百件");
        await Task.Delay(150);
        Assert.Empty(rig.Of("voice.partial"));          // 不显示、不发
        Assert.Empty(rig.Of("voice.bargein.confirm"));
        Interlocked.Add(ref rig.Now, 2100);
        await rig.WaitFor("voice.bargein.false");       // 误打断：界面接着念
        Assert.Empty(rig.Of("voice.utterance"));
    }

    [Fact]
    public async Task RealWordsConfirmTheInterruption()
    {
        var (rig, _) = await BargeIn();
        rig.Asr.Say("partial", "一千二百件等一下");
        await rig.WaitFor("voice.bargein.confirm");
        await rig.WaitFor("voice.partial");
        rig.Asr.Say("final", "一千二百件等一下我问的是二号线");
        await rig.Call("voice.commit");
        Assert.Equal("一千二百件等一下我问的是二号线", (await rig.WaitFor("voice.utterance")).GetProperty("text").GetString());
        Assert.Empty(rig.Of("voice.bargein.false"));
    }
}
