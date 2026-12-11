using System.Linq;
namespace Flyknit.Core.Platform;

/// <summary>
/// 快捷键写法（Shortcuts.Normalize 之后的 "Meta+Shift+Space"）→ Mac 注册全局热键用的虚拟键码和修饰键（Carbon RegisterEventHotKey）。
/// 修饰键按字面对应：Ctrl = Control、Alt = Option、Shift = Shift、Meta = Command。
/// 认不出的键返回 null（不注册，日志里记一句）。
/// </summary>
public static class MacKeys
{
    public const uint Command = 0x0100;
    public const uint Shift = 0x0200;
    public const uint Option = 0x0800;
    public const uint Control = 0x1000;

    private static readonly Dictionary<string, uint> Codes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["A"] = 0x00, ["S"] = 0x01, ["D"] = 0x02, ["F"] = 0x03, ["H"] = 0x04, ["G"] = 0x05, ["Z"] = 0x06, ["X"] = 0x07,
        ["C"] = 0x08, ["V"] = 0x09, ["B"] = 0x0B, ["Q"] = 0x0C, ["W"] = 0x0D, ["E"] = 0x0E, ["R"] = 0x0F, ["Y"] = 0x10,
        ["T"] = 0x11, ["1"] = 0x12, ["2"] = 0x13, ["3"] = 0x14, ["4"] = 0x15, ["6"] = 0x16, ["5"] = 0x17, ["="] = 0x18,
        ["9"] = 0x19, ["7"] = 0x1A, ["-"] = 0x1B, ["8"] = 0x1C, ["0"] = 0x1D, ["]"] = 0x1E, ["O"] = 0x1F, ["U"] = 0x20,
        ["["] = 0x21, ["I"] = 0x22, ["P"] = 0x23, ["Enter"] = 0x24, ["L"] = 0x25, ["J"] = 0x26, ["'"] = 0x27, ["K"] = 0x28,
        [";"] = 0x29, ["\\"] = 0x2A, [","] = 0x2B, ["/"] = 0x2C, ["N"] = 0x2D, ["M"] = 0x2E, ["."] = 0x2F, ["Tab"] = 0x30,
        ["Space"] = 0x31, ["`"] = 0x32, ["Backspace"] = 0x33, ["Escape"] = 0x35, ["Delete"] = 0x75,
        ["F1"] = 0x7A, ["F2"] = 0x78, ["F3"] = 0x63, ["F4"] = 0x76, ["F5"] = 0x60, ["F6"] = 0x61, ["F7"] = 0x62,
        ["F8"] = 0x64, ["F9"] = 0x65, ["F10"] = 0x6D, ["F11"] = 0x67, ["F12"] = 0x6F,
        ["Left"] = 0x7B, ["Right"] = 0x7C, ["Down"] = 0x7D, ["Up"] = 0x7E,
    };

    /// <summary>
    /// 菜单里显示的样子：「Ctrl+Alt+T」→「⌃⌥T」，修饰键按 Mac 的习惯顺序（⌃⌥⇧⌘）。空的返回空串。
    /// </summary>
    public static string Display(string? binding)
    {
        if (string.IsNullOrWhiteSpace(binding))
        {
            return "";
        }
        var parts = binding.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var mods = "";
        foreach (var (name, symbol) in new[] { ("Ctrl", "⌃"), ("Alt", "⌥"), ("Shift", "⇧"), ("Meta", "⌘") })
        {
            if (parts.Any(p => p.Equals(name, StringComparison.OrdinalIgnoreCase)))
            {
                mods += symbol;
            }
        }
        var key = parts.LastOrDefault(p => p.ToLowerInvariant() is not ("ctrl" or "alt" or "shift" or "meta")) ?? "";
        key = key.ToLowerInvariant() switch
        {
            "space" => "Space",
            "enter" => "↩",
            "backspace" => "⌫",
            "delete" => "⌦",
            "escape" => "Esc",
            "tab" => "⇥",
            "up" => "↑",
            "down" => "↓",
            "left" => "←",
            "right" => "→",
            _ => key.Length == 1 ? key.ToUpperInvariant() : key,
        };
        return mods + key;
    }

    public static (uint KeyCode, uint Modifiers)? Parse(string? binding)
    {
        var normalized = Settings.Shortcuts.Normalize(binding);
        if (normalized.Length == 0)
        {
            return null;
        }
        var parts = normalized.Split('+');
        uint modifiers = 0;
        foreach (var mod in parts[..^1])
        {
            modifiers |= mod switch
            {
                "Ctrl" => Control,
                "Alt" => Option,
                "Shift" => Shift,
                "Meta" => Command,
                _ => 0,
            };
        }
        // 全局热键不带修饰键会把正常打字吃掉
        if (modifiers == 0 || !Codes.TryGetValue(parts[^1], out var code))
        {
            return null;
        }
        return (code, modifiers);
    }
}
