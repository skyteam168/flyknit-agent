namespace Flyknit.Core.Demonstrations;

/// <summary>
/// Mac 桌面程序演示录制的判断规则（宿主 Mac/Services/MacDesktopDriver.Demo.cs 用辅助功能接口读到控件后交给这里）：
/// 员工点到的控件算哪一步、哪些程序不录、输入框什么时候报。放在 Core 是为了能在 Linux 上测。
/// 和 Windows 的 UiaDemoCapture 记出来的步骤一样（click / select / input / open，role 用同一套名字），整理和过滤敏感输入都在 DemoRecorder。
/// </summary>
public static class AxDemoRules
{
    /// <summary>最多往上找几层（点到按钮里的文字、图标时，算点了按钮）。</summary>
    public const int MaxClimb = 4;

    /// <summary>
    /// 系统界面不录（对应 Windows 不录桌面和任务栏）：点程序坞、菜单栏右边的图标、控制中心、通知、聚焦搜索
    /// 只是「去打开 / 切到某个程序」，随后切到那个程序时会记「切到 XX」。
    /// </summary>
    private static readonly HashSet<string> SystemApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "Dock", "SystemUIServer", "ControlCenter", "NotificationCenter", "Spotlight", "loginwindow", "WindowManager",
        "TextInputMenuAgent", "TextInputSwitcher", "universalAccessAuthWarn", "CoreServicesUIAgent", "UserNotificationCenter",
    };

    public static bool IgnoredApp(string processName) => processName.Length == 0 || SystemApps.Contains(processName);

    /// <summary>输入框（焦点在上面时跟踪内容，离开时内容变了才报）。</summary>
    public static bool IsEdit(string role) => role is "AXTextField" or "AXTextArea" or "AXSearchField" or "AXComboBox";

    /// <summary>密码框：只报「填了」，不读内容。</summary>
    public static bool IsPassword(string role, string subrole) => subrole == "AXSecureTextField" || role == "AXSecureTextField";

    /// <summary>
    /// 点到的控件（从最里层往外：自己、父亲、爷爷……）→ 记成哪一步。找不到能点的控件（点了空白处、正文文字）返回 null，不记。
    /// 点到输入框也不记（焦点进了输入框，离开时按填了什么记）。
    /// </summary>
    public static AxClick? Click(IReadOnlyList<AxNode> chain)
    {
        for (var i = 0; i < chain.Count && i <= MaxClimb; i++)
        {
            var node = chain[i];
            if (IsEdit(node.Role) || IsPassword(node.Role, node.Subrole))
            {
                return null;
            }
            var role = RoleOf(node.Role, node.Subrole);
            if (role is null)
            {
                continue;
            }
            // 列表 / 表格里的一行、下拉菜单里的一项：「在 XX 里选 YY」，XX 是外面那个列表 / 下拉框
            if (role is "listitem" or "treeitem" or "menuitem")
            {
                var container = Container(chain, i + 1, role == "menuitem");
                if (container is not null || role != "menuitem")
                {
                    var label = container?.Name ?? "";
                    return new AxClick("select", label.Length > 0 ? label : node.Name, node.Name, role, i);
                }
            }
            return new AxClick("click", node.Name, null, role, i);
        }
        return null;
    }

    /// <summary>行 / 菜单项外面那个有名字的容器：行找表格、列表、大纲；菜单项只找下拉框（菜单栏里的菜单项就是普通点击）。</summary>
    private static AxNode? Container(IReadOnlyList<AxNode> chain, int from, bool menu)
    {
        for (var j = from; j < chain.Count && j <= from + MaxClimb + 2; j++)
        {
            var r = chain[j].Role;
            if (menu)
            {
                if (r is "AXPopUpButton" or "AXComboBox")
                {
                    return chain[j];
                }
                if (r is "AXMenuBar" or "AXMenuBarItem" or "AXWindow")
                {
                    return null;
                }
            }
            else if (r is "AXTable" or "AXOutline" or "AXList" or "AXBrowser" or "AXScrollArea")
            {
                if (chain[j].Name.Length > 0 || r != "AXScrollArea")
                {
                    return chain[j];
                }
            }
        }
        return null;
    }

    /// <summary>AX 的控件类型 → 步骤里的 role（和 Windows UiaDemoCapture 的名字一样）。不算「能点的控件」返回 null。</summary>
    public static string? RoleOf(string role, string subrole) => role switch
    {
        "AXButton" or "AXDisclosureTriangle" or "AXMenuButton" => "button",
        "AXCheckBox" => "checkbox",
        "AXRadioButton" when subrole == "AXTabButton" => "tab",
        "AXRadioButton" => "radiobutton",
        "AXPopUpButton" => "combobox",
        "AXMenuItem" or "AXMenuBarItem" => "menuitem",
        "AXRow" when subrole == "AXOutlineRow" => "treeitem",
        "AXRow" or "AXCell" => "listitem",
        "AXLink" => "link",
        "AXTab" => "tab",
        "AXSlider" => "slider",
        "AXIncrementor" => "spinner",
        _ => null,
    };

    /// <summary>离开输入框时要不要报：密码框只要碰过就报（不带内容）；普通输入框内容变了才报。</summary>
    public static bool ReportInput(bool password, string before, string after) => password || before != after;
}

/// <summary>控件链上的一个节点（宿主从辅助功能接口读出来的）。</summary>
public sealed record AxNode(string Role, string Subrole, string Name);

/// <summary>点击记成的一步：Kind 是 click / select；Depth 是链上第几个节点（宿主拿它的位置闪一下）。</summary>
public sealed record AxClick(string Kind, string Label, string? Value, string Role, int Depth);
