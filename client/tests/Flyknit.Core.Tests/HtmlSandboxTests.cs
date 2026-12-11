using System.Text.Json;
using Flyknit.Core.Images;
using Xunit;

namespace Flyknit.Core.Tests;

public class HtmlSandboxTests
{
    [Fact]
    public void PolicyGoesAfterDoctypeSoPageStaysInStandardsMode()
    {
        var html = HtmlSandbox.WithPolicy("  <!DOCTYPE html>\n<html><body>hi</body></html>");
        Assert.StartsWith("  <!DOCTYPE html><meta http-equiv=\"Content-Security-Policy\"", html);
        Assert.EndsWith("\n<html><body>hi</body></html>", html);
    }

    [Fact]
    public void PolicyGoesFirstWithoutDoctype()
    {
        var html = HtmlSandbox.WithPolicy("<div>x</div>");
        Assert.StartsWith("<meta http-equiv=\"Content-Security-Policy\"", html);
        Assert.EndsWith("<div>x</div>", html);
        Assert.StartsWith("<meta", HtmlSandbox.WithPolicy(""));
    }

    [Fact]
    public void PolicyAllowsNoNetwork()
    {
        Assert.Contains("default-src 'none'", HtmlSandbox.Policy);
        Assert.DoesNotContain("http", HtmlSandbox.Policy);
        Assert.DoesNotContain("connect-src", HtmlSandbox.Policy); // 不写就按 default-src 'none'
        Assert.DoesNotContain("*", HtmlSandbox.Policy);
    }

    [Fact]
    public void BlockRulesAreValidJsonBlockingEverythingButAboutAndData()
    {
        using var doc = JsonDocument.Parse(HtmlSandbox.BlockAllRules);
        var rules = doc.RootElement.EnumerateArray().ToList();
        Assert.Equal(".*", rules[0].GetProperty("trigger").GetProperty("url-filter").GetString());
        Assert.Equal("block", rules[0].GetProperty("action").GetProperty("type").GetString());
        Assert.All(rules.Skip(1), r => Assert.Equal("ignore-previous-rules", r.GetProperty("action").GetProperty("type").GetString()));
        Assert.Equal(new[] { "^about:", "^data:" }, rules.Skip(1).Select(r => r.GetProperty("trigger").GetProperty("url-filter").GetString()));
    }
}
