using Flyknit.Core.Agent;
using Flyknit.Core.Gateway;
using Flyknit.Core.Meetings;

namespace Flyknit.Core.Voice;

/// <summary>
/// 本机唤醒词识别（docs/voice-chat.md 第二期）。宿主用 Windows 自带的离线语音识别，只认几个固定的短语：
/// 声音不离开这台电脑、不经过服务端、不花转写额度；认到了才打开语音对话（那之后才开始经服务端转写）。
/// </summary>
public interface IWakeWordSpotter : IAsyncDisposable
{
    /// <summary>认到唤醒词（参数是认到的短语）。可能在任意线程上触发。</summary>
    event Action<string>? Heard;

    /// <summary>开始听；成功返回 null，用不了返回原因（这台电脑没装这种语言的语音识别、系统不让桌面程序用麦克风……）。</summary>
    Task<string?> StartAsync(string language, IReadOnlyDictionary<string, string[]> phrases, CancellationToken ct);

    Task StopAsync();
}

/// <summary>唤醒词。中文、英文各几个；越南语 Windows 没有离线识别，越南语界面用英文唤醒词。</summary>
public static class WakePhrases
{
    public static readonly IReadOnlyDictionary<string, string[]> All = new Dictionary<string, string[]>
    {
        ["zh-CN"] = new[] { "你好小飞", "小飞小飞", "嘿小飞" },
        ["en-US"] = new[] { "hey flyknit", "hi flyknit", "hello flyknit" },
    };

    /// <summary>界面上提示员工说哪一句。</summary>
    public static string Hint(string language) =>
        language.StartsWith("zh", StringComparison.OrdinalIgnoreCase) ? "你好小飞" : "Hey Flyknit";

    /// <summary>
    /// 一段识别出来的文字里有没有唤醒词，有就返回是哪一句（Mac 的系统识别给的是自由文字，不像 Windows 只认列表里的短语）。
    /// 比较前去掉空格、标点、大小写（「Fly knit」「hey, Flyknit!」都算），中文把常见的同音字认成「小飞」（晓菲、小菲……）。
    /// 只认整句唤醒词，光说「小飞」不算，免得聊天里提到名字就被叫醒。
    /// </summary>
    public static string? Match(string? transcript, IEnumerable<string> phrases)
    {
        var text = Normalize(transcript);
        if (text.Length == 0)
        {
            return null;
        }
        foreach (var phrase in phrases)
        {
            var p = Normalize(phrase);
            if (p.Length > 0 && text.Contains(p, StringComparison.Ordinal))
            {
                return phrase;
            }
        }
        return null;
    }

    private static string Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "";
        }
        var sb = new System.Text.StringBuilder(value.Length);
        foreach (var ch in value.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(ch switch
                {
                    '晓' or '筱' => '小',
                    '菲' or '非' or '妃' or '霏' or '飛' => '飞',
                    _ => ch,
                });
            }
        }
        return sb.ToString();
    }
}

/// <summary>员工自己的语音对话偏好（存在宿主设置里）。</summary>
public sealed record VoicePrefs(bool Wake, bool BargeIn);

/// <summary>一个正在等员工确认的操作（宿主从界面那边的确认请求里找出来）。</summary>
public sealed record VoiceConfirmTarget(string ConversationId, ConfirmRequest Request, Action<ConfirmChoice> Resolve);

/// <summary>语音对话第二期要用的宿主能力。都可选：没给的功能就不开（第一期的用法不受影响）。</summary>
public sealed class VoiceExtras
{
    /// <summary>录扬声器正在放的声音（系统环回），用来分辨麦克风里是员工在说话还是电脑自己的回声。没有就不支持说话打断。</summary>
    public Func<IAudioSource?>? Loopback { get; init; }

    /// <summary>本机唤醒词识别；没有就不支持唤醒词。</summary>
    public Func<IWakeWordSpotter?>? WakeSpotter { get; init; }

    /// <summary>IT 允许唤醒词（安全中心 voice_chat + voice_wake_word）。</summary>
    public Func<bool> WakeAllowed { get; init; } = () => false;

    /// <summary>IT 允许语音确认（安全中心 voice_confirm）。</summary>
    public Func<bool> ConfirmAllowed { get; init; } = () => false;

    /// <summary>按界面上确认卡片的 requestId 找到那个确认。</summary>
    public Func<string, VoiceConfirmTarget?> FindConfirm { get; init; } = _ => null;

    public Action<AuditEntry>? Audit { get; init; }

    public Func<VoicePrefs> Prefs { get; init; } = () => new VoicePrefs(false, true);

    public Action<VoicePrefs>? SavePrefs { get; init; }

    /// <summary>唤醒词用哪种语言（界面语言）。</summary>
    public Func<string> Language { get; init; } = () => "zh-CN";

    /// <summary>认到唤醒词：宿主把窗口叫出来。</summary>
    public Action? OnWake { get; init; }

    /// <summary>唤醒词开始听 / 用不了的原因写进日志（员工说「喊了没反应」时看得出卡在哪）。</summary>
    public Action<string>? Log { get; init; }
}
