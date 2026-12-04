namespace Flyknit.Core.Voice;

/// <summary>断句的几个时间（毫秒）。默认值按普通话口语调过：句中停顿一般不到 0.7 秒。</summary>
public sealed record VoiceTiming
{
    /// <summary>识别出的文字这么久没变、麦克风也安静了：这句说完了。</summary>
    public int QuietEndMs { get; init; } = 800;

    /// <summary>文字这么久没变就算说完（周围吵、麦克风一直有声音时靠这一条）。</summary>
    public int TextEndMs { get; init; } = 1500;

    /// <summary>开始听之后这么久一个字都没识别出来：没人说话，收起。</summary>
    public int NoSpeechMs { get; init; } = 8000;

    /// <summary>一句话最长这么久（防止吵杂环境一直不收尾）。</summary>
    public int MaxUtteranceMs { get; init; } = 60_000;

    /// <summary>响度（<see cref="Speech.LevelMeter.Measure"/>）高于这个算有人在说话。</summary>
    public double LoudLevel { get; init; } = 0.12;
}

public enum UtteranceDecision
{
    /// <summary>接着听。</summary>
    Continue,

    /// <summary>这句说完了，交给 AI。</summary>
    End,

    /// <summary>一直没人说话，结束这次聆听。</summary>
    Timeout,
}

/// <summary>
/// 判断员工这句话说完了没有（语音对话第一期是「你说完、我再说」的半双工）。纯逻辑，时间由调用方给，方便单测。
///
/// 不能只看音量：车间、办公室的底噪会让麦克风一直「有声音」。所以主要看识别出的文字还在不在变：
/// 文字停了 + 麦克风安静 → 很快收尾；文字停了但一直有声音 → 稍等久一点也收尾。
/// </summary>
public sealed class UtteranceDetector
{
    private readonly VoiceTiming _timing;
    private readonly long _start;
    private long _lastLoud;
    private long? _lastText;
    private string _text = "";

    public UtteranceDetector(VoiceTiming timing, long nowMs)
    {
        _timing = timing;
        _start = nowMs;
        _lastLoud = nowMs;
    }

    /// <summary>已经识别出文字了。</summary>
    public bool Heard => _lastText is not null;

    public void OnLevel(double level, long nowMs)
    {
        if (level >= _timing.LoudLevel)
        {
            _lastLoud = nowMs;
        }
    }

    /// <summary>识别出的整句文字（临时结果或定稿都行）；和上次一样不算「还在说」。</summary>
    public void OnText(string text, long nowMs)
    {
        text = text.Trim();
        if (text.Length == 0 || text == _text)
        {
            return;
        }
        _text = text;
        _lastText = nowMs;
    }

    public UtteranceDecision Check(long nowMs)
    {
        if (_lastText is not { } lastText)
        {
            return nowMs - _start >= _timing.NoSpeechMs ? UtteranceDecision.Timeout : UtteranceDecision.Continue;
        }
        var sinceText = nowMs - lastText;
        if (sinceText >= _timing.TextEndMs)
        {
            return UtteranceDecision.End;
        }
        if (sinceText >= _timing.QuietEndMs && nowMs - _lastLoud >= _timing.QuietEndMs)
        {
            return UtteranceDecision.End;
        }
        return nowMs - _start >= _timing.MaxUtteranceMs ? UtteranceDecision.End : UtteranceDecision.Continue;
    }
}
