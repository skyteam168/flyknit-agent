using System.Text.Json;
using Flyknit.Core.Dlp;
using Flyknit.Core.Hosting;
using Flyknit.Core.Sharing;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>
/// 敏感保护（员工端这一半）：发送前检查只把文字交给服务端、太长的截断、空的不发请求；
/// 保护词的路径和参数校验；服务端出错原样带回说明（界面据此照常发送，替换在网关里做，见 server/tests/test_dlp_dictionary.py）。
/// </summary>
public sealed class DlpFeatureTests
{
    private readonly List<(HttpMethod Method, string Path, string Body)> _calls = new();
    private Func<string, ShareResponse> _reply = _ => new(200, JsonSerializer.SerializeToElement(new { enabled = true, counts = new Dictionary<string, int> { ["合约号"] = 1 } }), "");

    private DlpFeature Feature() => new((m, p, b, _) =>
    {
        _calls.Add((m, p, b is null ? "" : JsonSerializer.Serialize(b)));
        return Task.FromResult(_reply(p));
    });

    private static BridgeArgs Args(object o) => new(JsonSerializer.SerializeToElement(o));

    private static JsonElement Json(object? o) => JsonSerializer.SerializeToElement(o);

    [Fact]
    public async Task Check_sends_text_and_returns_counts()
    {
        var r = Json(await Feature().HandleAsync("dlp.check", Args(new { text = "合约号 HT-2026-00123 明天交货" }), default));
        Assert.True(r.GetProperty("ok").GetBoolean());
        Assert.Equal(1, r.GetProperty("data").GetProperty("counts").GetProperty("合约号").GetInt32());
        var call = Assert.Single(_calls);
        Assert.Equal(HttpMethod.Post, call.Method);
        Assert.Equal("api/v1/dlp/check", call.Path);
        Assert.Contains("HT-2026-00123", call.Body);
    }

    [Fact]
    public async Task Check_blank_text_makes_no_request_and_long_text_is_clipped()
    {
        var f = Feature();
        var blank = Json(await f.HandleAsync("dlp.check", Args(new { text = "   " }), default));
        Assert.False(blank.GetProperty("data").GetProperty("enabled").GetBoolean());
        Assert.Empty(_calls);

        await f.HandleAsync("dlp.check", Args(new { text = new string('a', DlpFeature.MaxCheckChars + 500) }), default);
        var sent = JsonDocument.Parse(Assert.Single(_calls).Body).RootElement.GetProperty("text").GetString()!;
        Assert.Equal(DlpFeature.MaxCheckChars, sent.Length);
    }

    [Fact]
    public async Task Server_error_is_returned_not_thrown()
    {
        _reply = _ => new(429, null, "检查得太频繁了，请稍后再试");
        var r = Json(await Feature().HandleAsync("dlp.check", Args(new { text = "张三" }), default));
        Assert.False(r.GetProperty("ok").GetBoolean());
        Assert.Equal(429, r.GetProperty("status").GetInt32());
        Assert.Contains("太频繁", r.GetProperty("message").GetString());
    }

    [Fact]
    public async Task My_terms_paths_and_validation()
    {
        _reply = _ => new(200, Json(Array.Empty<object>()), "");
        var f = Feature();
        await f.HandleAsync("dlp.myTerms", Args(new { }), default);
        await f.HandleAsync("dlp.addTerm", Args(new { value = "  新配方A7  ", label = "配方" }), default);
        await f.HandleAsync("dlp.removeTerm", Args(new { id = 42 }), default);
        Assert.Equal(new[] { "api/v1/dlp/my-terms", "api/v1/dlp/my-terms", "api/v1/dlp/my-terms/42" }, _calls.Select(c => c.Path));
        Assert.Equal(new[] { HttpMethod.Get, HttpMethod.Post, HttpMethod.Delete }, _calls.Select(c => c.Method));
        Assert.Contains("\"value\":\"新配方A7\"", JsonSerializer.Serialize(JsonDocument.Parse(_calls[1].Body).RootElement,
            new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));

        // 太短、编号不对：不发请求
        _calls.Clear();
        var shortTerm = Json(await f.HandleAsync("dlp.addTerm", Args(new { value = "a" }), default));
        var badId = Json(await f.HandleAsync("dlp.removeTerm", Args(new { id = "../x" }), default));
        Assert.False(shortTerm.GetProperty("ok").GetBoolean());
        Assert.False(badId.GetProperty("ok").GetBoolean());
        Assert.Empty(_calls);
    }

    [Fact]
    public void Methods_do_not_clash_with_other_modules()
    {
        var reg = new BridgeModuleRegistry().Register(Feature());
        Assert.True(reg.TryGet("dlp.check", out _));
    }
}
