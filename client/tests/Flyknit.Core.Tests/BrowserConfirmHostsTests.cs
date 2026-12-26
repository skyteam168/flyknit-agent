using Flyknit.Core.Browser;
using Flyknit.Core.Security;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>审计 S-05：IT 列的敏感地址，AI 浏览器打开前每次都要员工确认，内网也一样。</summary>
public class BrowserConfirmHostsTests
{
    private static readonly string[] Hosts = { "hr.corp", "*.finance.corp", ".mes", "10.8.0.0/16", "192.168.1.20" };

    [Theory]
    [InlineData("http://hr.corp/admin")]
    [InlineData("http://HR.corp:8080/")]
    [InlineData("https://pay.finance.corp/")]
    [InlineData("https://finance.corp/")]
    [InlineData("http://line3.mes/")]
    [InlineData("http://10.8.200.1/")]
    [InlineData("http://192.168.1.20/report")]
    public void ListedAddressesAlwaysAskEvenOnTheIntranet(string url)
    {
        var d = BrowserRisk.Open(url, null, PermissionMode.Full, new HashSet<string> { "hr.corp", "pay.finance.corp" }, confirmHosts: Hosts);
        Assert.Equal(RiskLevel.Confirm, d.Level);
        Assert.True(d.AlwaysAsk);          // 不能「本任务内不再询问」、不交给 AI 审核员
        Assert.Null(d.Rule);               // 不能记成「以后不再问」
    }

    [Fact]
    public void AlreadyOnTheSiteStillAsks()
    {
        var page = new BrowserPage { Url = "http://hr.corp/home" };
        Assert.Equal(RiskLevel.Confirm, BrowserRisk.Open("http://hr.corp/salary", page, confirmHosts: Hosts).Level);
    }

    [Theory]
    [InlineData("http://erp.corp/")]
    [InlineData("http://hrcorp/")]
    [InlineData("http://evilhr.corp/")]
    [InlineData("http://10.9.0.1/")]
    [InlineData("http://192.168.1.21/")]
    public void OtherIntranetAddressesBehaveAsBefore(string url)
    {
        Assert.Equal(RiskLevel.Auto, BrowserRisk.Open(url, null, confirmHosts: Hosts).Level);
    }

    [Fact]
    public void EmptyListChangesNothing()
    {
        Assert.Equal(RiskLevel.Auto, BrowserRisk.Open("http://hr.corp/", null, confirmHosts: Array.Empty<string>()).Level);
        Assert.Equal(RiskLevel.Auto, BrowserRisk.Open("http://hr.corp/", null).Level);
        Assert.Empty(PolicyConfig.LoadDefault().BrowserConfirmHosts);
    }

    [Fact]
    public void BadEntriesAreIgnored()
    {
        Assert.False(BrowserRisk.MatchesAny("10.0.0.1", new[] { "10.0.0.0/40", "x/y", "" }));
        Assert.False(BrowserRisk.MatchesAny("hr.corp", new[] { "*.", "." }));
    }
}
