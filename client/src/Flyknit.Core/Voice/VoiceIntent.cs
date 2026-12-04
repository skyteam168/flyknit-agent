using System.Globalization;
using System.Text;

namespace Flyknit.Core.Voice;

/// <summary>员工这一句短话是什么意思（语音确认、结束语音对话用）。</summary>
public enum VoiceAnswer
{
    /// <summary>不是下面几种：照普通的话处理（确认时当没听清）。</summary>
    None,

    /// <summary>同意、确认。</summary>
    Yes,

    /// <summary>不同意、取消。</summary>
    No,

    /// <summary>结束语音对话。</summary>
    End,
}

/// <summary>
/// 认短句（docs/voice-chat.md 第二期）。宁可认不出，也不能认错：
/// 去掉标点、语气词后整句必须正好是表里的一个词，「不确认」「确认一下删哪个」「好像不行」都认不出（None），确认时会再问一遍。
/// </summary>
public static class VoiceIntent
{
    private static readonly string[] Yes =
    {
        // 中文
        "确认", "确定", "可以", "好的", "好", "同意", "允许", "是", "是的", "对", "对的", "执行", "行", "没问题", "继续", "确认执行", "可以执行",
        // 越南语
        "đồng ý", "được", "xác nhận", "ok", "có", "tiếp tục", "cho phép", "vâng", "dạ", "đúng",
        // 英语
        "yes", "yeah", "yep", "okay", "confirm", "go ahead", "allow", "sure", "do it", "proceed",
    };

    private static readonly string[] No =
    {
        "不", "不要", "取消", "拒绝", "算了", "不行", "不用", "不可以", "不同意", "别", "停", "不要执行", "先不要",
        "không", "hủy", "từ chối", "thôi", "dừng", "không được", "không đồng ý",
        "no", "nope", "cancel", "reject", "stop", "don't", "do not", "deny",
    };

    private static readonly string[] End =
    {
        "结束", "再见", "退出", "拜拜", "结束对话", "结束语音对话", "关掉", "关闭",
        "kết thúc", "tạm biệt", "thoát",
        "bye", "goodbye", "bye bye", "exit", "end", "end chat",
    };

    // 句首、句尾可以去掉的语气词（只去掉一个开头、一串结尾）
    private static readonly string[] Leading = { "嗯", "呃", "那", "那就", "就", "请", "麻烦", "ừ", "ờ", "thì", "uh", "um", "please", "then" };
    private static readonly string[] Trailing = { "吧", "啊", "呀", "了", "的", "哦", "嘛", "呢", "啦", "nhé", "nha", "ạ", "please", "thanks", "thank you" };

    public static VoiceAnswer Parse(string? text)
    {
        var s = Normalize(text);
        if (s.Length == 0 || s.Length > 24)
        {
            return VoiceAnswer.None;
        }
        foreach (var candidate in Candidates(s))
        {
            // 先认「不」：「不」字开头的词不会出现在 Yes 表里，顺序只是保险
            if (No.Contains(candidate))
            {
                return VoiceAnswer.No;
            }
            if (Yes.Contains(candidate))
            {
                return VoiceAnswer.Yes;
            }
            if (End.Contains(candidate))
            {
                return VoiceAnswer.End;
            }
        }
        return VoiceAnswer.None;
    }

    /// <summary>原句、去掉开头语气词、去掉结尾语气词、两头都去掉。</summary>
    private static IEnumerable<string> Candidates(string s)
    {
        yield return s;
        var head = StripLeading(s);
        var tail = StripTrailing(s);
        yield return head;
        yield return tail;
        yield return StripTrailing(head);
    }

    private static string StripLeading(string s)
    {
        foreach (var w in Leading.OrderByDescending(x => x.Length))
        {
            if (s.Length > w.Length && s.StartsWith(w, StringComparison.Ordinal))
            {
                return s[w.Length..].Trim();
            }
        }
        return s;
    }

    private static string StripTrailing(string s)
    {
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var w in Trailing.OrderByDescending(x => x.Length))
            {
                if (s.Length > w.Length && s.EndsWith(w, StringComparison.Ordinal))
                {
                    s = s[..^w.Length].Trim();
                    changed = true;
                    break;
                }
            }
        }
        return s;
    }

    /// <summary>小写、去标点；中文字之间的空格去掉，拉丁字母的词之间留一个空格。</summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "";
        }
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text.Normalize(NormalizationForm.FormC).ToLowerInvariant())
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (char.IsLetterOrDigit(ch) || cat == UnicodeCategory.NonSpacingMark || ch == '\'')
            {
                sb.Append(ch);
            }
            else
            {
                sb.Append(' ');
            }
        }
        var words = sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var outp = new StringBuilder();
        for (var i = 0; i < words.Length; i++)
        {
            if (i > 0 && !(IsCjk(words[i - 1][^1]) || IsCjk(words[i][0])))
            {
                outp.Append(' ');
            }
            outp.Append(words[i]);
        }
        return outp.ToString();
    }

    private static bool IsCjk(char c) => c >= '㐀' && c <= '鿿';
}
