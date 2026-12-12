using Flyknit.Core.Security;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>Mac 上 open_app 的启动规则：打开就会执行代码 / 装东西的要确认，普通文件和装好的程序直接开。</summary>
public class MacLaunchRiskTests
{
    private static readonly CommandPolicy Policy = new(new PolicyConfig());

    [Theory]
    [InlineData("/Users/a/Documents/报价单.xlsx")]
    [InlineData("/Users/a/Desktop/图片.png")]
    [InlineData("/Users/a/Documents/方案.key")]
    [InlineData("/Users/a/Projects")]
    public void OrdinaryFilesOpenDirectly(string path)
    {
        Assert.Equal(RiskLevel.Auto, MacLaunchRisk.ForFile(Policy, PermissionMode.Workspace, path).Level);
    }

    [Theory]
    [InlineData("/Users/a/Downloads/run.command")]   // 双击就在终端里跑
    [InlineData("/Users/a/Downloads/setup.tool")]
    [InlineData("/Users/a/Downloads/clean.sh")]
    [InlineData("/Users/a/Downloads/auto.scpt")]
    [InlineData("/Users/a/Downloads/批处理.workflow")]
    public void ScriptsNeedConfirmationLikeWindowsScripts(string path)
    {
        Assert.Equal(RiskLevel.Confirm, MacLaunchRisk.ForFile(Policy, PermissionMode.Workspace, path).Level);
        Assert.Equal(RiskLevel.Blocked, MacLaunchRisk.ForFile(Policy, PermissionMode.ReadOnly, path).Level);
    }

    [Theory]
    [InlineData("/Users/a/Downloads/Setup.pkg")]
    [InlineData("/Users/a/Downloads/wifi.mobileconfig")]
    [InlineData("/Users/a/Downloads/App.dmg")]
    public void InstallersAlwaysAskEvenWithFullPermission(string path)
    {
        var d = MacLaunchRisk.ForFile(Policy, PermissionMode.Full, path);
        Assert.Equal(RiskLevel.Confirm, d.Level);
        Assert.False(d.Rememberable); // 不能记成「以后自动」
    }

    [Theory]
    [InlineData("/Applications/Microsoft Excel.app")]
    [InlineData("/System/Applications/Notes.app")]
    [InlineData("/Applications/Keynote.app")]
    [InlineData("/Users/a/Applications/WeChat.app")]
    public void InstalledAppsOpenDirectly(string app)
    {
        Assert.Equal(RiskLevel.Auto, MacLaunchRisk.ForApp(app, "/Users/a").Level);
    }

    [Theory]
    [InlineData("/System/Applications/Utilities/Terminal.app")]
    [InlineData("/System/Applications/Utilities/Script Editor.app")]
    [InlineData("/System/Applications/System Settings.app")]
    [InlineData("/Applications/iTerm.app")]
    [InlineData("/Applications/TeamViewer.app")]
    public void SensitiveAppsNeedConfirmation(string app)
    {
        var d = MacLaunchRisk.ForApp(app, "/Users/a");
        Assert.Equal(RiskLevel.Confirm, d.Level);
        Assert.False(d.Rememberable);
    }

    [Theory]
    [InlineData("/Users/a/Downloads/Tool.app")]
    [InlineData("/Applications/../Users/a/Downloads/Tool.app")]   // 用 .. 绕出「应用程序」文件夹
    [InlineData("Applications/Tool.app")]                          // 不是绝对路径
    [InlineData("/Volumes/U盘/App.app")]
    [InlineData("/Applications-fake/Evil.app")]   // 前缀相同但不是「应用程序」文件夹
    public void AppsOutsideApplicationsFolderNeedConfirmation(string app)
    {
        Assert.Equal(RiskLevel.Confirm, MacLaunchRisk.ForApp(app, "/Users/a").Level);
    }

    [Theory]
    [InlineData("Script Editor.app", "script editor")]
    [InlineData("/Applications/Microsoft Excel.app/", "microsoft excel")]
    [InlineData("  WeChat ", "wechat")]
    public void AppKeyNormalizes(string input, string expected)
    {
        Assert.Equal(expected, MacLaunchRisk.AppKey(input));
    }
}
