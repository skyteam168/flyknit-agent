namespace Flyknit.Core.Settings;

/// <summary>一条快捷键命令。界面上的名字按 Id 到 i18n 里取，这里不放任何界面文案。</summary>
/// <param name="Id">命令标识，同时是 i18n 的 key。</param>
/// <param name="Group">分组：task / chat / view / window。</param>
/// <param name="Default">默认按键，例如 "Ctrl+N"。</param>
/// <param name="Global">true 表示全局热键（程序不在前台也生效），由 WPF 注册。</param>
/// <param name="Fixed">true 表示不允许改，例如 Enter 发送。</param>
public sealed record ShortcutCommand(string Id, string Group, string Default, bool Global = false, bool Fixed = false);

/// <summary>
/// 快捷键注册表。
///
/// 命令、默认按键、分组都在这张表里；界面按表渲染，按键处理也按表分派。
/// 加一条快捷键 = 在表里加一行并在界面接上处理函数，不用改设置面板，三种语言的名字各加一条就行。
///
/// 用户改过的按键只存「和默认不一样的那些」（AppSettings.Shortcuts）。
/// 这样以后调整默认值，没自定义过的用户会自动跟上新默认值。
/// </summary>
public static class Shortcuts
{
    /// <summary>
    /// 生效的命令表。Mac 上默认按键按 Mac 习惯换（见 <see cref="MacDefault"/>）；Windows 就是下面这张表本身。
    /// 存的、比较的都是字面按键（"Meta+N" 就是 Command+N），员工改过的照用。
    /// </summary>
    // 第一次用到时才算：静态字段按书写顺序初始化，这时 Table、修饰键表都已经好了
    public static IReadOnlyList<ShortcutCommand> All => _all ??= ForPlatform(OperatingSystem.IsMacOS());

    private static IReadOnlyList<ShortcutCommand>? _all;

    private static readonly ShortcutCommand[] Table =
    {
        // 任务
        new ShortcutCommand("conversation.new", "task", "Ctrl+N"),
        new ShortcutCommand("conversation.prev", "task", "Ctrl+["),
        new ShortcutCommand("conversation.next", "task", "Ctrl+]"),
        new ShortcutCommand("conversation.rename", "task", "F2"),
        new ShortcutCommand("conversation.delete", "task", "Ctrl+Delete"),

        // 对话
        new ShortcutCommand("chat.send", "chat", "Enter", Fixed: true),
        new ShortcutCommand("chat.newline", "chat", "Shift+Enter", Fixed: true),
        new ShortcutCommand("chat.stop", "chat", "Escape"),
        new ShortcutCommand("chat.search", "chat", "Ctrl+F"),
        new ShortcutCommand("chat.regenerate", "chat", "Ctrl+R"),
        new ShortcutCommand("chat.focusInput", "chat", "Ctrl+L"),

        // 视图
        new ShortcutCommand("sidebar.toggle", "view", "Ctrl+B"),
        new ShortcutCommand("preview.toggle", "view", "Ctrl+Shift+B"),
        new ShortcutCommand("font.increase", "view", "Ctrl+="),
        new ShortcutCommand("font.decrease", "view", "Ctrl+-"),
        new ShortcutCommand("font.reset", "view", "Ctrl+0"),

        // 面板
        new ShortcutCommand("search.open", "panel", "Ctrl+K"),
        new ShortcutCommand("settings.open", "panel", "Ctrl+,"),
        new ShortcutCommand("skills.open", "panel", "Ctrl+Shift+S"),
        new ShortcutCommand("memory.open", "panel", "Ctrl+Shift+M"),
        new ShortcutCommand("schedules.open", "panel", "Ctrl+Shift+T"),
        new ShortcutCommand("usage.open", "panel", "Ctrl+Shift+U"),

        // 侧面板：显示 / 隐藏、直接打开某个标签、展开；Ctrl+P 在工作区里找文件
        // 浏览器用 Ctrl+Shift+O，因为 Ctrl+Shift+B 早给了「预览」
        new ShortcutCommand("panel.toggle", "panel", "Ctrl+."),
        new ShortcutCommand("panel.activity", "panel", "Ctrl+Shift+A"),
        // 活动浮层：环境、连接器、输出内容、更改一眼看全（task.md B6）
        new ShortcutCommand("panel.overview", "panel", "Ctrl+Shift+E"),
        new ShortcutCommand("panel.changes", "panel", "Ctrl+Shift+D"),
        new ShortcutCommand("panel.browser", "panel", "Ctrl+Shift+O"),
        new ShortcutCommand("panel.files", "panel", "Ctrl+Shift+F"),
        new ShortcutCommand("panel.terminal", "panel", "Ctrl+`"),
        new ShortcutCommand("panel.sideChat", "panel", "Ctrl+;"),
        new ShortcutCommand("panel.expand", "panel", "Ctrl+Shift+\\"),
        new ShortcutCommand("files.goto", "panel", "Ctrl+P"),

        // 窗口
        new ShortcutCommand("window.fullscreen", "window", "F11"),
        new ShortcutCommand("window.toggle", "window", "Ctrl+Alt+Space", Global: true),

        // 划词翻译：在任何程序里选中文字后按下，就地弹出译文
        new ShortcutCommand("selection.translate", "window", "Ctrl+Alt+T", Global: true),

        // 截图提问：框选屏幕的一块，作为附件开一个新对话
        new ShortcutCommand("screenshot.ask", "window", "Ctrl+Alt+S", Global: true),

        // 录音纪要：没在录时打开录音纪要页，在录时暂停 / 继续
        new ShortcutCommand("meeting.toggle", "window", "Ctrl+Alt+R", Global: true),

        // 语音对话：打开语音对话浮层；开着时按下 = 结束（docs/voice-chat.md）
        new ShortcutCommand("voice.toggle", "window", "Ctrl+Alt+V", Global: true),
    };

    internal static IReadOnlyList<ShortcutCommand> ForPlatform(bool isMac) =>
        isMac ? Table.Select(c => c with { Default = MacDefault(c) }).ToArray() : Table;

    /// <summary>
    /// Mac 上的默认按键：
    /// - 界面里的命令把 Ctrl 换成 Command（Mac 上 Ctrl+字母是终端 / 输入法的键，员工按惯了 Command）；
    /// - 删除对话：Mac 键盘上的「删除」是退格键 → Command+退格；全屏：F11 在 Mac 上是「显示桌面」→ Control+Command+F；
    /// - 切换主窗口：Control+Option+空格是系统「切换到下一个输入法」，中文 / 越南语员工天天要用 → Command+Shift+空格；
    /// - 其他全局热键（划词、截图、录音、语音）Mac 上还没有，保持原样；固定的（Enter 发送）不动。
    /// </summary>
    internal static string MacDefault(ShortcutCommand c) => c.Id switch
    {
        _ when c.Fixed => c.Default,
        "window.toggle" => "Shift+Meta+Space",
        "conversation.delete" => "Meta+Backspace",
        "window.fullscreen" => "Ctrl+Meta+F",
        // Command+` 是系统「切换同一程序的窗口」，到不了网页；终端用 Control+`（和 VS Code 在 Mac 上一样）
        "panel.terminal" => "Ctrl+`",
        _ when c.Global => c.Default,
        _ => Normalize(string.Join("+", c.Default.Split('+').Select(p => p == "Ctrl" ? "Meta" : p))),
    };

    /// <summary>修饰键的固定顺序，保证 "Shift+Ctrl+B" 和 "Ctrl+Shift+B" 算同一个键。</summary>
    private static readonly string[] ModifierOrder = { "Ctrl", "Alt", "Shift", "Meta" };

    private static readonly Dictionary<string, string> KeyAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["control"] = "Ctrl", ["ctrl"] = "Ctrl",
        ["alt"] = "Alt", ["option"] = "Alt",
        ["shift"] = "Shift",
        ["meta"] = "Meta", ["win"] = "Meta", ["cmd"] = "Meta",
        ["esc"] = "Escape", ["escape"] = "Escape",
        ["del"] = "Delete", ["delete"] = "Delete",
        ["space"] = "Space", [" "] = "Space",
        ["plus"] = "=", ["add"] = "=",
        ["minus"] = "-", ["subtract"] = "-",
        ["arrowup"] = "Up", ["arrowdown"] = "Down", ["arrowleft"] = "Left", ["arrowright"] = "Right",
    };

    public static ShortcutCommand? Find(string id) => All.FirstOrDefault(c => c.Id == id);

    /// <summary>
    /// 把按键写法统一成一个形式，便于比较和存储。
    /// "shift+ctrl+b" / "Ctrl+Shift+B" / "CTRL + SHIFT + b" 都变成 "Ctrl+Shift+B"。
    /// </summary>
    public static string Normalize(string? binding)
    {
        if (string.IsNullOrWhiteSpace(binding))
        {
            return "";
        }
        var parts = binding.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var mods = new List<string>();
        string key = "";
        foreach (var raw in parts)
        {
            var token = KeyAliases.TryGetValue(raw, out var alias) ? alias : raw;
            if (ModifierOrder.Contains(token, StringComparer.OrdinalIgnoreCase))
            {
                var canonical = ModifierOrder.First(m => m.Equals(token, StringComparison.OrdinalIgnoreCase));
                if (!mods.Contains(canonical))
                {
                    mods.Add(canonical);
                }
            }
            else
            {
                // 单个字母统一成大写；F11、Escape 这类保持原样
                key = token.Length == 1 ? token.ToUpperInvariant() : Capitalize(token);
            }
        }
        if (key.Length == 0)
        {
            return ""; // 只有修饰键不算一个快捷键
        }
        mods.Sort((a, b) => Array.IndexOf(ModifierOrder, a).CompareTo(Array.IndexOf(ModifierOrder, b)));
        return mods.Count > 0 ? string.Join("+", mods) + "+" + key : key;
    }

    private static string Capitalize(string s) =>
        s.Length switch
        {
            0 => s,
            1 => s.ToUpperInvariant(),
            _ when s.Length == 2 && s[0] is 'f' or 'F' && char.IsDigit(s[1]) => "F" + s[1],
            _ when s.Length == 3 && s[0] is 'f' or 'F' && char.IsDigit(s[1]) && char.IsDigit(s[2]) => "F" + s[1..],
            _ => char.ToUpperInvariant(s[0]) + s[1..].ToLowerInvariant(),
        };

    /// <summary>默认值 + 用户改动，得到最终生效的绑定表。</summary>
    public static Dictionary<string, string> Resolve(IReadOnlyDictionary<string, string>? overrides)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var cmd in All)
        {
            var custom = overrides is not null && overrides.TryGetValue(cmd.Id, out var v) ? Normalize(v) : "";
            // 固定的命令不接受改动；改动为空字符串表示用户把这条禁用了
            map[cmd.Id] = cmd.Fixed ? Normalize(cmd.Default)
                : overrides is not null && overrides.ContainsKey(cmd.Id) ? custom
                : Normalize(cmd.Default);
        }
        return map;
    }

    /// <summary>这个按键能不能用作快捷键。</summary>
    public static (bool Ok, string Reason) Validate(string? binding) => Validate(binding, OperatingSystem.IsMacOS());

    internal static (bool Ok, string Reason) Validate(string? binding, bool isMac)
    {
        var normalized = Normalize(binding);
        if (normalized.Length == 0)
        {
            return (false, "empty");
        }
        var parts = normalized.Split('+');
        var key = parts[^1];
        var hasModifier = parts.Length > 1;

        // 单个可打印字符不带修饰键会把正常打字也吃掉
        if (!hasModifier && key.Length == 1)
        {
            return (false, "needsModifier");
        }
        // 这几个键系统或界面另有用途，让出来
        if (normalized is "Ctrl+C" or "Ctrl+V" or "Ctrl+X" or "Ctrl+A" or "Ctrl+Z" or "Alt+F4" or "Ctrl+Alt+Delete")
        {
            return (false, "reserved");
        }
        // Mac：复制粘贴、退出、关窗、隐藏、最小化、切换程序、聚焦搜索都是系统的
        if (isMac && normalized is "Meta+C" or "Meta+V" or "Meta+X" or "Meta+A" or "Meta+Z" or "Shift+Meta+Z"
            or "Meta+Q" or "Meta+W" or "Meta+H" or "Meta+M" or "Meta+Tab" or "Meta+Space" or "Alt+Meta+Escape")
        {
            return (false, "reserved");
        }
        return (true, "");
    }

    /// <summary>这个按键是不是已经被别的命令占了，是的话返回那条命令的 id。</summary>
    public static string? Conflict(string id, string binding, IReadOnlyDictionary<string, string> resolved)
    {
        var normalized = Normalize(binding);
        if (normalized.Length == 0)
        {
            return null;
        }
        foreach (var (otherId, other) in resolved)
        {
            if (otherId != id && other.Equals(normalized, StringComparison.OrdinalIgnoreCase))
            {
                return otherId;
            }
        }
        return null;
    }
}

/// <summary>界面字号的几档倍率。只给固定档位，避免用户拖出一个看不清或撑破布局的值。</summary>
public static class FontScales
{
    public static readonly IReadOnlyList<double> All = new[] { 0.85, 0.925, 1.0, 1.1, 1.25 };

    public const double Default = 1.0;

    /// <summary>把任意输入吸附到最近的档位。</summary>
    public static double Nearest(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return Default;
        }
        var best = Default;
        var bestGap = double.MaxValue;
        foreach (var step in All)
        {
            var gap = Math.Abs(step - value);
            if (gap < bestGap)
            {
                bestGap = gap;
                best = step;
            }
        }
        return best;
    }

    /// <summary>往上 / 往下挪一档（Ctrl+= / Ctrl+-）。</summary>
    public static double Step(double current, int direction)
    {
        var index = All.ToList().IndexOf(Nearest(current));
        return All[Math.Clamp(index + direction, 0, All.Count - 1)];
    }
}
