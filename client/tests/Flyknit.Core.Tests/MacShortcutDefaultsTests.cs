using System.Linq;
using Flyknit.Core.Settings;
using Xunit;

namespace Flyknit.Core.Tests;

public class MacShortcutDefaultsTests
{
    private static string DefaultOf(bool isMac, string id) => Shortcuts.ForPlatform(isMac).Single(c => c.Id == id).Default;

    [Theory]
    [InlineData("conversation.new", "Ctrl+N")]
    [InlineData("search.open", "Ctrl+K")]
    [InlineData("settings.open", "Ctrl+,")]
    [InlineData("conversation.delete", "Ctrl+Delete")]
    [InlineData("window.fullscreen", "F11")]
    [InlineData("window.toggle", "Ctrl+Alt+Space")]
    [InlineData("chat.send", "Enter")]
    public void WindowsDefaultsAreUnchanged(string id, string expected)
    {
        Assert.Equal(expected, DefaultOf(false, id));
    }

    [Theory]
    [InlineData("conversation.new", "Meta+N")]
    [InlineData("conversation.prev", "Meta+[")]
    [InlineData("search.open", "Meta+K")]
    [InlineData("settings.open", "Meta+,")]
    [InlineData("preview.toggle", "Shift+Meta+B")]
    [InlineData("panel.toggle", "Meta+.")]
    [InlineData("panel.terminal", "Ctrl+`")]       // Command+` 系统要用
    [InlineData("files.goto", "Meta+P")]
    [InlineData("font.increase", "Meta+=")]
    [InlineData("conversation.delete", "Meta+Backspace")]
    [InlineData("window.fullscreen", "Ctrl+Meta+F")]
    [InlineData("window.toggle", "Shift+Meta+Space")]
    [InlineData("conversation.rename", "F2")]
    [InlineData("chat.stop", "Escape")]
    [InlineData("chat.send", "Enter")]
    [InlineData("chat.newline", "Shift+Enter")]
    [InlineData("selection.translate", "Ctrl+Alt+T")] // Mac 上还没有的全局功能保持原样
    public void MacUsesCommandForInAppShortcuts(string id, string expected)
    {
        Assert.Equal(expected, DefaultOf(true, id));
    }

    [Fact]
    public void MacDefaultsDoNotCollideWithEachOtherOrWithSystemKeys()
    {
        var mac = Shortcuts.ForPlatform(isMac: true);
        var bindings = mac.Select(c => Shortcuts.Normalize(c.Default)).ToList();
        Assert.Equal(bindings.Count, bindings.Distinct().Count());
        foreach (var c in mac.Where(c => !c.Fixed))
        {
            Assert.True(Shortcuts.Validate(c.Default, isMac: true).Ok, $"{c.Id} = {c.Default}");
        }
    }

    [Theory]
    [InlineData("Meta+C")]
    [InlineData("Meta+Q")]
    [InlineData("cmd+w")]
    [InlineData("Meta+Space")]
    [InlineData("Shift+Meta+Z")]
    public void MacSystemKeysAreReservedOnlyOnMac(string binding)
    {
        Assert.Equal("reserved", Shortcuts.Validate(binding, isMac: true).Reason);
        Assert.True(Shortcuts.Validate(binding, isMac: false).Ok);
    }

    [Fact]
    public void TheLiveTableMatchesThisMachine()
    {
        Assert.Equal(DefaultOf(System.OperatingSystem.IsMacOS(), "conversation.new"), Shortcuts.Find("conversation.new")!.Default);
    }
}
