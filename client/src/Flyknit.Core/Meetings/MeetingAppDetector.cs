namespace Flyknit.Core.Meetings;

/// <summary>
/// 开会提醒（docs/meeting-minutes.md 第二期）：认出「正在用麦克风的是不是会议软件」。
///
/// Windows 把每个程序用麦克风的情况记在
/// HKCU\Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone 下：
/// 普通程序在 NonPackaged\{路径，反斜杠换成 #}，商店程序直接是包名；LastUsedTimeStop 为 0 表示此刻正在用。
/// Mac（14 起）问系统音频「哪些进程在录音」，交过来的是可执行文件的完整路径（Flyknit.Mac 的 MeetingReminderWatcher）。
/// 读注册表 / 系统音频在外壳里，这里只放认名字和「要不要提醒」的逻辑，方便单测。
/// 只看「哪个程序在用麦克风」，不录音、不读会议内容。
/// </summary>
public static class MeetingAppDetector
{
    /// <summary>可执行文件名（小写）→ 显示名</summary>
    private static readonly Dictionary<string, string> Executables = new(StringComparer.OrdinalIgnoreCase)
    {
        ["wemeetapp.exe"] = "腾讯会议",
        ["voovmeetingapp.exe"] = "VooV Meeting",
        ["dingtalk.exe"] = "钉钉",
        ["teams.exe"] = "Microsoft Teams",
        ["ms-teams.exe"] = "Microsoft Teams",
        ["zoom.exe"] = "Zoom",
        ["feishu.exe"] = "飞书",
        ["lark.exe"] = "Lark",
        ["wxwork.exe"] = "企业微信",
    };

    /// <summary>
    /// Mac：程序包（.app 文件夹）名 → 显示名。看的是最外层的 .app，会议软件里用麦克风的常是包里的辅助进程
    /// （「Feishu.app/…/Feishu Helper.app/…」），算在外面那个程序头上。中英文包名都收。
    /// </summary>
    private static readonly Dictionary<string, string> MacApps = new(StringComparer.OrdinalIgnoreCase)
    {
        ["TencentMeeting"] = "腾讯会议",
        ["腾讯会议"] = "腾讯会议",
        ["VooV Meeting"] = "VooV Meeting",
        ["DingTalk"] = "钉钉",
        ["钉钉"] = "钉钉",
        ["Microsoft Teams"] = "Microsoft Teams",
        ["Microsoft Teams (work or school)"] = "Microsoft Teams",
        ["Microsoft Teams classic"] = "Microsoft Teams",
        ["zoom.us"] = "Zoom",
        ["Feishu"] = "飞书",
        ["飞书"] = "飞书",
        ["Lark"] = "Lark",
        ["企业微信"] = "企业微信",
        ["WeCom"] = "企业微信",
        ["WeWork"] = "企业微信",
    };

    /// <summary>商店程序的包名前缀 → 显示名</summary>
    private static readonly (string Prefix, string Name)[] Packages =
    {
        ("MSTeams_", "Microsoft Teams"),
        ("MicrosoftTeams_", "Microsoft Teams"),
    };

    /// <summary>
    /// 注册表里的一项（NonPackaged 下的子键名，或商店包名）是哪个会议软件；不是会议软件返回 null。
    /// </summary>
    public static string? Recognize(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }
        // Mac 传的是可执行文件的完整路径：/Applications/zoom.us.app/Contents/MacOS/zoom.us
        if (key.StartsWith('/'))
        {
            return MacApp(key) is { } app && MacApps.TryGetValue(app, out var mac) ? mac : null;
        }
        // NonPackaged 的键名是完整路径，反斜杠换成了 #：C:#Program Files#Tencent#WeMeet#wemeetapp.exe
        var file = key.Replace('#', '\\');
        var slash = file.LastIndexOf('\\');
        var exe = slash >= 0 ? file[(slash + 1)..] : file;
        if (Executables.TryGetValue(exe, out var name))
        {
            return name;
        }
        foreach (var (prefix, pkg) in Packages)
        {
            if (key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return pkg;
            }
        }
        return null;
    }

    /// <summary>路径里最外层 .app 的名字（不带 .app）；不在程序包里返回 null。</summary>
    private static string? MacApp(string path)
    {
        foreach (var part in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.Length > 4 && part.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
            {
                return part[..^4];
            }
        }
        return null;
    }
}

/// <summary>
/// 决定什么时候弹提醒：某个会议软件「刚开始」用麦克风时提醒一次；
/// 一直开着不重复提醒，同一个软件 30 分钟内最多提醒一次，正在录音时不提醒。
/// </summary>
public sealed class MeetingReminderGate
{
    public static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(30);

    private readonly HashSet<string> _active = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _last = new(StringComparer.Ordinal);

    /// <summary>
    /// 这一轮看到的在用麦克风的项（注册表键名）。返回要提醒的会议软件名，不用提醒返回 null。
    /// </summary>
    public string? Observe(IEnumerable<string> inUse, DateTimeOffset now, bool recording)
    {
        var apps = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in inUse)
        {
            if (MeetingAppDetector.Recognize(key) is { } name)
            {
                apps.Add(name);
            }
        }
        string? remind = null;
        foreach (var app in apps)
        {
            if (_active.Contains(app) || recording || remind is not null)
            {
                continue;
            }
            if (_last.TryGetValue(app, out var at) && now - at < Cooldown)
            {
                continue;
            }
            _last[app] = now;
            remind = app;
        }
        _active.Clear();
        _active.UnionWith(apps);
        return remind;
    }
}
