using System.Text.RegularExpressions;
using Flyknit.Core.Browser;
using Flyknit.Core.Desktop;

namespace Flyknit.Core.Credentials;

/// <summary>刚用保管箱代填过密码的登录界面。Kind 是 desktop（Target = 窗口句柄）或 browser（Target = 主机名）。</summary>
public sealed record LoginMark(string Kind, string Target, string Credential, DateTimeOffset At);

/// <summary>
/// 「代填完密码点登录」不再单独问（docs/password-vault.md）。以前密码能代填，登录按钮（确定 / OK / 回车）却照样弹窗，
/// 员工不在电脑前任务就停在登录这一步。放行要同时满足：
/// 1. 几分钟内用保管箱往<b>这个窗口 / 这个网站</b>填过密码（员工勾了「以后直接用」，或这次代填员工点过允许）；
/// 2. 当前界面里<b>还有密码框</b>——说明还停在登录界面，登录以后的界面（下单、审批）不在此列；
/// 3. 按钮不是删除、支付、转账、退出这类。
/// 只放行「点登录 / 回车」这一下；个人信息、密码以外的验证码照样按原规则。
/// </summary>
public static partial class LoginSubmit
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(5);

    [GeneratedRegex(@"登录|登陆|登入|进入|确定|确认|提交|继续|下一步|ok\b|log ?in|sign ?in|submit|continue|next|đăng nhập|tiếp tục", RegexOptions.IgnoreCase)]
    private static partial Regex LoginLike();

    [GeneratedRegex(@"删除|支付|付款|转账|作废|注销|退出|取消|delete|remove|pay|transfer|sign ?out|log ?out|cancel", RegexOptions.IgnoreCase)]
    private static partial Regex NotLogin();

    public static LoginMark Desktop(DesktopWindow window, string credential, DateTimeOffset? now = null) =>
        new("desktop", window.Handle.ToString(System.Globalization.CultureInfo.InvariantCulture), credential, now ?? DateTimeOffset.Now);

    public static LoginMark Browser(string host, string credential, DateTimeOffset? now = null) =>
        new("browser", (host ?? "").ToLowerInvariant(), credential, now ?? DateTimeOffset.Now);

    private static bool Fresh(LoginMark? mark, string kind, string target, DateTimeOffset now) =>
        mark is not null && mark.Kind == kind && mark.Target.Length > 0
        && string.Equals(mark.Target, target, StringComparison.OrdinalIgnoreCase)
        && now - mark.At >= TimeSpan.Zero && now - mark.At <= Window;

    /// <summary>按钮文字像「登录」而不像删除 / 支付 / 退出。</summary>
    public static bool LooksLikeLogin(string text) => LoginLike().IsMatch(text ?? "") && !NotLogin().IsMatch(text ?? "");

    /// <summary>桌面：这个窗口刚代填过密码、还停在登录界面。<paramref name="label"/> 为空表示按回车（不看按钮文字）。</summary>
    public static bool DesktopAllows(LoginMark? mark, DesktopSnapshot? snap, string? label, DateTimeOffset? now = null)
    {
        if (snap is null || !snap.Elements.Any(e => e.IsPassword))
        {
            return false;
        }
        var target = snap.Window.Handle.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (!Fresh(mark, "desktop", target, now ?? DateTimeOffset.Now))
        {
            return false;
        }
        return label is null || LooksLikeLogin(label);
    }

    /// <summary>网页：这个网站刚代填过密码、页面上还有密码框。<paramref name="label"/> 为空表示填完回车。</summary>
    public static bool BrowserAllows(LoginMark? mark, BrowserPage? page, string host, string? label, DateTimeOffset? now = null)
    {
        if (page is null || !page.Elements.Any(e => e.Type == "password"))
        {
            return false;
        }
        if (!Fresh(mark, "browser", host ?? "", now ?? DateTimeOffset.Now))
        {
            return false;
        }
        return label is null || LooksLikeLogin(label);
    }

    public static string Reason(LoginMark mark) => $"刚用保管箱里的「{mark.Credential}」代填了密码，接着登录";
}
