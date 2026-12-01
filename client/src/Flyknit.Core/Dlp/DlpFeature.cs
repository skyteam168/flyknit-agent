using System.Text.Json;
using Flyknit.Core.Hosting;
using Flyknit.Core.Sharing;

namespace Flyknit.Core.Dlp;

/// <summary>
/// 敏感保护（docs/data-protection.md「企业字典与检测规则」）的界面桥模块。
///
/// 真正的替换在服务端网关里做（企业字典、检测规则都只在服务器上，员工电脑拿不到），这里只有两件事：
/// 1. 发送前问一下服务端「这段话里有几处会被换掉」（只回类别和数量），界面据此提示员工；
///    问不到（断网、太频繁）就当没有，照常发送——网关照样会换，提示只是让员工心里有数。
/// 2. 「我的保护词」：员工自己加的词只对自己生效、只会让更多内容被换掉，关不掉企业的规则。
/// </summary>
public sealed class DlpFeature : IBridgeModule
{
    /// <summary>服务端单次检查最多收这么多字（和服务端 CheckIn 一致）；更长的只查前面这一段，提示里不准也没关系</summary>
    public const int MaxCheckChars = 50_000;

    private readonly Func<HttpMethod, string, object?, CancellationToken, Task<ShareResponse>> _send;

    /// <param name="send">带设备令牌的 JSON 请求（<see cref="Gateway.FlyknitServerClient.SendShareAsync"/>）</param>
    public DlpFeature(Func<HttpMethod, string, object?, CancellationToken, Task<ShareResponse>> send) => _send = send;

    public IReadOnlyCollection<string> Methods { get; } = new[] { "dlp.check", "dlp.myTerms", "dlp.addTerm", "dlp.removeTerm" };

    public async Task<object?> HandleAsync(string method, BridgeArgs args, CancellationToken ct)
    {
        switch (method)
        {
            case "dlp.check":
            {
                var text = args.Str("text");
                if (string.IsNullOrWhiteSpace(text))
                {
                    return new { ok = true, data = new { enabled = false, counts = new { } } };
                }
                if (text.Length > MaxCheckChars)
                {
                    text = text[..MaxCheckChars];
                }
                return await Call(HttpMethod.Post, "api/v1/dlp/check", new { text }, ct);
            }
            case "dlp.myTerms":
                return await Call(HttpMethod.Get, "api/v1/dlp/my-terms", null, ct);
            case "dlp.addTerm":
            {
                var value = args.Str("value").Trim();
                if (value.Length < 2 || value.Length > 200)
                {
                    return Fail("保护词要 2 到 200 个字");
                }
                return await Call(HttpMethod.Post, "api/v1/dlp/my-terms", new { value, label = args.Str("label").Trim() }, ct);
            }
            case "dlp.removeTerm":
                return args.Int("id") is { } id and > 0
                    ? await Call(HttpMethod.Delete, $"api/v1/dlp/my-terms/{id}", null, ct)
                    : Fail("没有这个保护词");
        }
        return null;
    }

    private async Task<object> Call(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        var r = await _send(method, path, body, ct);
        if (!r.Ok)
        {
            return new { ok = false, status = r.Status, message = r.Error };
        }
        return new { ok = true, data = r.Body };
    }

    private static object Fail(string message) => new { ok = false, status = 0, message };
}
