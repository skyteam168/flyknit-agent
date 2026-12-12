using Flyknit.Core.Platform;
using Flyknit.Core.Settings;
using System.Linq;
using Xunit;

namespace Flyknit.Core.Tests;

public class MacKeysTests
{
    [Fact]
    public void ParsesTheMacDefault()
    {
        Assert.Equal((0x31u, MacKeys.Command | MacKeys.Shift), MacKeys.Parse("Meta+Shift+Space"));
    }

    [Theory]
    [InlineData("Ctrl+Alt+Space", 0x31u, MacKeys.Control | MacKeys.Option)]
    [InlineData("cmd+option+k", 0x28u, MacKeys.Command | MacKeys.Option)]
    [InlineData("Ctrl+Shift+F5", 0x60u, MacKeys.Control | MacKeys.Shift)]
    [InlineData("Alt+Up", 0x7Eu, MacKeys.Option)]
    public void MapsModifiersLiterally(string binding, uint key, uint modifiers)
    {
        Assert.Equal((key, modifiers), MacKeys.Parse(binding));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("Space")] // 没有修饰键：会吃掉正常打字
    [InlineData("Ctrl+Alt")]
    [InlineData("Ctrl+Alt+Pause")] // 认不出的键
    public void RejectsWhatCannotBeRegistered(string? binding)
    {
        Assert.Null(MacKeys.Parse(binding));
    }

    [Fact]
    public void TheMacWindowToggleDefaultCanBeRegistered()
    {
        var toggle = Shortcuts.ForPlatform(isMac: true).Single(c => c.Id == "window.toggle");
        Assert.Equal((0x31u, MacKeys.Command | MacKeys.Shift), MacKeys.Parse(toggle.Default));
    }

    [Theory]
    [InlineData("Ctrl+Alt+T", "⌃⌥T")]
    [InlineData("Shift+Meta+Space", "⇧⌘Space")]
    [InlineData("Meta+Backspace", "⌘⌫")]
    [InlineData("Meta+,", "⌘,")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void DisplaysBindingsTheMacWay(string? binding, string expected)
    {
        Assert.Equal(expected, MacKeys.Display(binding));
    }
}
