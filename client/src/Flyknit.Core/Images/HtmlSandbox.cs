using System.Text.RegularExpressions;

namespace Flyknit.Core.Images;

/// <summary>
/// 排版成图（render_image）要画的 HTML 是 AI 写的：页面不能借渲染把东西发出去，也不能去拉外网资源。
/// Windows 在 WebView2 里把请求一律拦掉；Mac 用 WebKit 的内容拦截规则拦（<see cref="BlockAllRules"/>），
/// 再在页面最前面加一条内容安全策略（<see cref="WithPolicy"/>）兜底：只许用写在页面里的样式、脚本和 data: 图片字体。
/// </summary>
public static class HtmlSandbox
{
    /// <summary>只许页面自己里面的东西：不连网（connect-src 没写，按 default-src 'none'），不提交表单、不跳转到别处。</summary>
    public const string Policy =
        "default-src 'none'; img-src data: blob:; media-src data: blob:; font-src data:; " +
        "style-src 'unsafe-inline' data:; script-src 'unsafe-inline' 'unsafe-eval'; form-action 'none'; base-uri 'none'";

    /// <summary>WebKit 内容拦截规则：所有地址都拦，只放过 about: 和 data:。</summary>
    public const string BlockAllRules =
        "[{\"trigger\":{\"url-filter\":\".*\"},\"action\":{\"type\":\"block\"}}," +
        "{\"trigger\":{\"url-filter\":\"^about:\"},\"action\":{\"type\":\"ignore-previous-rules\"}}," +
        "{\"trigger\":{\"url-filter\":\"^data:\"},\"action\":{\"type\":\"ignore-previous-rules\"}}]";

    private static readonly Regex Doctype = new(@"\A\s*<!doctype[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// 在页面最前面加上 &lt;meta http-equiv="Content-Security-Policy"&gt;。有 &lt;!DOCTYPE&gt; 的放在它后面
    /// （放到前面页面会变成怪异模式，排版走样）。页面自己再写一条更松的也没用：多条策略同时生效，按最严的算。
    /// </summary>
    public static string WithPolicy(string html)
    {
        var meta = $"<meta http-equiv=\"Content-Security-Policy\" content=\"{Policy}\">";
        var m = Doctype.Match(html ?? "");
        return m.Success ? html![..m.Length] + meta + html[m.Length..] : meta + html;
    }
}
