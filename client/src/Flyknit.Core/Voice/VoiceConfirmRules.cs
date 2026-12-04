using Flyknit.Core.Agent;
using Flyknit.Core.Security;

namespace Flyknit.Core.Voice;

/// <summary>
/// 哪些确认可以用嘴说「确认」（docs/voice-chat.md 第二期）。语音识别会听错、旁边的人也会说话，所以只放最轻的一类：
/// - 只读、普通写入（<see cref="CommandEffect.Read"/> / <see cref="CommandEffect.Write"/>）；
/// - 高危（删除、覆盖、改注册表、装卸软件、连接器声明会删改数据的……）、认不出的命令都不行；
/// - IT 规定每次必须点的、读到疑似注入内容之后的（<see cref="PolicyDecision.AlwaysAsk"/>）不行；
/// - 派遣专家时的一次授权（一次放行一批工具）不行；
/// - 发到电脑外面的操作（连接器 mcp__*、网页上的点击填写 browser_*、操作别的程序 desktop_*）不行：发出去收不回来，要看着屏幕点。
/// 语音只能「允许这一次」或「拒绝」，记不成「本任务内不再询问」「以后自动执行」。
/// </summary>
public static class VoiceConfirmRules
{
    private static readonly string[] OutsidePrefixes = { "mcp__", "browser_", "desktop_" };

    public static bool Eligible(ConfirmRequest request) =>
        request.Decision.Level == RiskLevel.Confirm
        && !OutsidePrefixes.Any(p => request.Call.Name.StartsWith(p, StringComparison.Ordinal))
        && request.Decision.Effect is CommandEffect.Read or CommandEffect.Write
        && !request.Decision.AlwaysAsk
        && request.Bundle is null or { Count: 0 };

    /// <summary>说出来的话换成确认结果；认不出返回 null（再问一遍，或者让员工去点）。</summary>
    public static ConfirmChoice? ChoiceFor(VoiceAnswer answer) => answer switch
    {
        VoiceAnswer.Yes => ConfirmChoice.AllowOnce,
        VoiceAnswer.No => ConfirmChoice.Reject,
        _ => null,
    };
}
