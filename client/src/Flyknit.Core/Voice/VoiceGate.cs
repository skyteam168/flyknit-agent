using System.Globalization;
using System.Text;

namespace Flyknit.Core.Voice;

/// <summary>语音控制层的参数（毫秒）。参照 LiveKit Agents / Pipecat 的默认值，测试里调小。</summary>
public sealed record VoiceGateTiming
{
    /// <summary>
    /// AI 念完以后这么久里麦克风的声音不送去识别：声卡输出有延迟、房间有余音，念完那一刻扬声器里其实还在响。
    /// </summary>
    public int TailMuteMs { get; init; } = 400;

    /// <summary>AI 念完以后这么久里听到的话，和 AI 刚念的内容对得上就当回声丢掉。</summary>
    public int EchoWindowMs { get; init; } = 5000;

    /// <summary>
    /// 疑似打断以后这么久还没识别出不是回声的字：当成误打断，接着念（LiveKit 的 false_interruption_timeout 默认 2 秒）。
    /// </summary>
    public int FalseInterruptionMs { get; init; } = 2000;

    /// <summary>AI 念过的话最多记这么多字（够盖住最近几句就行）。</summary>
    public int SpokenMaxChars { get; init; } = 1200;
}

/// <summary>疑似打断现在怎么算。</summary>
public enum InterruptVerdict
{
    /// <summary>还不知道：接着等识别结果（AI 先停着别念）。</summary>
    Pending,

    /// <summary>员工真的在说话：停掉 AI，听员工的。</summary>
    Confirmed,

    /// <summary>不是员工（回声、咳嗽、关门）：接着念。</summary>
    False,
}

/// <summary>
/// 语音控制层（docs/voice-chat.md「回声与打断」）：在麦克风和语音识别之间，决定哪些声音、哪些识别结果能当成员工说的话。
///
/// 参照的做法：
/// - AI 念的时候麦克风照样开着，但没判断过的声音不送去识别、不发给 AI（ChatGPT 语音、Pipecat 的 user mute）；
/// - 「疑似打断」先让 AI 停下来，识别出足够的、不是 AI 自己刚念过的字才算真打断；
///   等一会儿还没有就当误打断，接着念（LiveKit Agents 的 min_interruption_words + resume_false_interruption）；
/// - AI 念完后短时间里不收声，之后听到的话和 AI 刚念的对得上也丢掉（回声的尾巴）。
///
/// 回声消除（宿主能用 Windows 的语音采集 DSP 时）在这之前做，这里是不管有没有回声消除都要有的一层。纯逻辑，时间由调用方给。
/// </summary>
public sealed class VoiceGate
{
    private readonly VoiceGateTiming _timing;
    private readonly object _lock = new();
    private readonly StringBuilder _spoken = new();
    private bool _speaking;
    private long _quietAt = long.MinValue / 4;

    public VoiceGate(VoiceGateTiming? timing = null)
    {
        _timing = timing ?? new VoiceGateTiming();
    }

    public VoiceGateTiming Timing => _timing;

    /// <summary>AI 开始念一句（界面交给播放器时告诉宿主）。</summary>
    public void Spoken(string text)
    {
        var norm = EchoText.Normalize(text);
        lock (_lock)
        {
            _speaking = true;
            if (norm.Length == 0)
            {
                return;
            }
            _spoken.Append(norm);
            if (_spoken.Length > _timing.SpokenMaxChars)
            {
                _spoken.Remove(0, _spoken.Length - _timing.SpokenMaxChars);
            }
        }
    }

    /// <summary>AI 念完了（或被停掉）。</summary>
    public void Quiet(long now)
    {
        lock (_lock)
        {
            if (_speaking)
            {
                _quietAt = now;
            }
            _speaking = false;
        }
    }

    /// <summary>AI 正在念（含暂停着等判断打断的时候）。</summary>
    public bool Speaking
    {
        get
        {
            lock (_lock)
            {
                return _speaking;
            }
        }
    }

    /// <summary>这一刻麦克风的声音能不能送去识别（普通的一句；打断那一句另算）。</summary>
    public bool MicOpen(long now)
    {
        lock (_lock)
        {
            return !_speaking && now - _quietAt >= _timing.TailMuteMs;
        }
    }

    /// <summary>
    /// 普通的一句听完了：是不是 AI 自己的声音（AI 在念、或刚念完不久，而且字基本都在 AI 刚念的话里）。
    /// 太短的不算（「好的」「对」这类员工常说的短句不能被当成回声吞掉）。
    /// </summary>
    public bool IsEcho(string heard, long now)
    {
        lock (_lock)
        {
            if (!_speaking && now - _quietAt > _timing.EchoWindowMs)
            {
                return false;
            }
            var norm = EchoText.Normalize(heard);
            return norm.Length >= 4 && EchoText.NovelChars(norm, _spoken.ToString()) <= Math.Max(1, norm.Length / 5);
        }
    }

    /// <summary>
    /// 疑似打断以后，到现在识别出来的字（含打断前那一下的录音，所以可能混着 AI 自己的声音）算不算员工真在说话：
    /// 除去能在 AI 刚念的话里找到的部分，还剩够多的字（中文 2 个，越南语、英语 4 个字母）才算。
    /// </summary>
    public InterruptVerdict JudgeInterruption(string heard, long sinceCandidateMs, bool finished)
    {
        var norm = EchoText.Normalize(heard);
        string spoken;
        lock (_lock)
        {
            spoken = _spoken.ToString();
        }
        var novel = EchoText.NovelChars(norm, spoken);
        if (novel >= EchoText.MinNovel(norm))
        {
            return InterruptVerdict.Confirmed;
        }
        return finished || sinceCandidateMs >= _timing.FalseInterruptionMs ? InterruptVerdict.False : InterruptVerdict.Pending;
    }

    /// <summary>新开一次语音对话：忘掉上次念过的话。</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _spoken.Clear();
            _speaking = false;
            _quietAt = long.MinValue / 4;
        }
    }
}

/// <summary>识别结果和 AI 念过的话比对（回声的识别结果一般和原文很接近，只有少量同音字）。</summary>
public static class EchoText
{
    /// <summary>只留字母和数字，转小写（标点、空格、语气符号都不算）。</summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text.Normalize(NormalizationForm.FormC))
        {
            var cat = char.GetUnicodeCategory(ch);
            if (cat is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter or UnicodeCategory.OtherLetter
                or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.NonSpacingMark)
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// heard 里有几个字在 spoken 里「找不到出处」：一个字和它前一个或后一个字组成的两字片段在 spoken 里出现过，就算有出处。
    /// 回声识别错一两个同音字时，错字两边的字照样有出处，只多出一两个。
    /// </summary>
    public static int NovelChars(string heard, string spoken)
    {
        if (heard.Length == 0)
        {
            return 0;
        }
        if (spoken.Length < 2)
        {
            return heard.Length;
        }
        if (heard.Length == 1)
        {
            return spoken.Contains(heard[0]) ? 0 : 1;
        }
        var pairs = new HashSet<(char, char)>();
        for (var i = 0; i + 1 < spoken.Length; i++)
        {
            pairs.Add((spoken[i], spoken[i + 1]));
        }
        var novel = 0;
        for (var i = 0; i < heard.Length; i++)
        {
            var withPrev = i > 0 && pairs.Contains((heard[i - 1], heard[i]));
            var withNext = i + 1 < heard.Length && pairs.Contains((heard[i], heard[i + 1]));
            if (!withPrev && !withNext)
            {
                novel++;
            }
        }
        return novel;
    }

    /// <summary>打断至少要有这么多「找不到出处」的字：中文、日文 2 个字，拼音文字 4 个字母（约一个词）。</summary>
    public static int MinNovel(string normalized) => normalized.Any(IsCjk) ? 2 : 4;

    private static bool IsCjk(char c) => c is >= '぀' and <= 'ヿ' or >= '㐀' and <= '鿿' or >= '豈' and <= '﫿';
}
