using Flyknit.Core.Demonstrations;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>Mac 桌面程序演示录制：点到的控件记成哪一步、哪些不录、密码框不带内容（docs/demonstrations.md、docs/macos.md）。</summary>
public class AxDemoRulesTests
{
    private static AxNode N(string role, string name = "", string subrole = "") => new(role, subrole, name);

    [Fact]
    public void ClickOnButtonTextCountsAsTheButton()
    {
        // 点到按钮里的文字：往外找到按钮，名字用按钮的
        var click = AxDemoRules.Click(new[] { N("AXStaticText", "保存"), N("AXButton", "保存"), N("AXGroup"), N("AXWindow", "订单") });
        Assert.NotNull(click);
        Assert.Equal("click", click!.Kind);
        Assert.Equal("button", click.Role);
        Assert.Equal("保存", click.Label);
        Assert.Equal(1, click.Depth);
    }

    [Fact]
    public void BlankAreasAndPlainTextAreNotSteps()
    {
        Assert.Null(AxDemoRules.Click(new[] { N("AXStaticText", "合计：120"), N("AXGroup"), N("AXWindow", "订单") }));
        Assert.Null(AxDemoRules.Click(new[] { N("AXWindow", "订单") }));
        Assert.Null(AxDemoRules.Click(System.Array.Empty<AxNode>()));
    }

    [Fact]
    public void ButtonTooFarUpIsNotGuessed()
    {
        // 往外最多找 MaxClimb 层：再外面的按钮不算（多半是整块面板）
        var chain = new[] { N("AXImage"), N("AXGroup"), N("AXGroup"), N("AXGroup"), N("AXGroup"), N("AXButton", "很远的按钮") };
        Assert.Null(AxDemoRules.Click(chain));
    }

    [Fact]
    public void ClickingIntoTextFieldIsLeftToTheInputStep()
    {
        Assert.Null(AxDemoRules.Click(new[] { N("AXTextField", "客户"), N("AXWindow") }));
        Assert.Null(AxDemoRules.Click(new[] { N("AXTextField", "", "AXSecureTextField"), N("AXButton", "登录") }));
    }

    [Fact]
    public void TableRowIsSelectInTheTable()
    {
        var click = AxDemoRules.Click(new[] { N("AXStaticText", "PO-1001"), N("AXCell", "PO-1001"), N("AXRow"), N("AXTable", "订单列表"), N("AXScrollArea") });
        Assert.NotNull(click);
        Assert.Equal("select", click!.Kind);
        Assert.Equal("订单列表", click.Label);
        Assert.Equal("PO-1001", click.Value);
        Assert.Equal("listitem", click.Role);
    }

    [Fact]
    public void PopUpMenuItemIsSelectInThePopUp()
    {
        var click = AxDemoRules.Click(new[] { N("AXMenuItem", "已发货"), N("AXMenu"), N("AXPopUpButton", "状态"), N("AXWindow") });
        Assert.Equal(new AxClick("select", "状态", "已发货", "menuitem", 0), click);
    }

    [Fact]
    public void MenuBarItemIsPlainClick()
    {
        var click = AxDemoRules.Click(new[] { N("AXMenuItem", "导出…"), N("AXMenu"), N("AXMenuBarItem", "文件"), N("AXMenuBar"), N("AXApplication") });
        Assert.Equal(new AxClick("click", "导出…", null, "menuitem", 0), click);
    }

    [Theory]
    [InlineData("AXCheckBox", "", "checkbox")]
    [InlineData("AXRadioButton", "AXTabButton", "tab")]
    [InlineData("AXRadioButton", "", "radiobutton")]
    [InlineData("AXPopUpButton", "", "combobox")]
    [InlineData("AXLink", "", "link")]
    [InlineData("AXRow", "AXOutlineRow", "treeitem")]
    public void RolesUseTheSameNamesAsWindows(string role, string subrole, string expected) =>
        Assert.Equal(expected, AxDemoRules.RoleOf(role, subrole));

    [Theory]
    [InlineData("Dock")]
    [InlineData("SystemUIServer")]
    [InlineData("ControlCenter")]
    [InlineData("")]
    public void SystemUiIsNotRecorded(string app) => Assert.True(AxDemoRules.IgnoredApp(app));

    [Fact]
    public void NormalAppsAreRecorded()
    {
        Assert.False(AxDemoRules.IgnoredApp("Microsoft Excel"));
        Assert.False(AxDemoRules.IgnoredApp("WeChat"));
    }

    [Fact]
    public void PasswordFieldsAreDetectedAndAlwaysReportedWithoutValue()
    {
        Assert.True(AxDemoRules.IsPassword("AXTextField", "AXSecureTextField"));
        Assert.False(AxDemoRules.IsPassword("AXTextField", ""));
        // 密码框内容读不到（前后都是空），碰过也要报「员工自己填」
        Assert.True(AxDemoRules.ReportInput(password: true, "", ""));
        Assert.False(AxDemoRules.ReportInput(password: false, "abc", "abc"));
        Assert.True(AxDemoRules.ReportInput(password: false, "", "张三"));
    }

    [Fact]
    public void MacPasswordInputBecomesAStepWithoutValue()
    {
        // 宿主报上来的密码框一步（不带内容）：整理后也不带内容
        var r = new DemoRecorder();
        r.Start("desktop");
        var step = r.Add(new DemoEvent { Kind = "input", Source = "desktop", Label = "密码", Role = "textbox", Password = true, App = "ERP" });
        Assert.NotNull(step);
        Assert.True(string.IsNullOrEmpty(step!.Value));
    }
}
