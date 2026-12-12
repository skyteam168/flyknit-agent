using System.Text.Json;
using System.Text.Json.Serialization;
using Flyknit.Core.Agent;

namespace Flyknit.Core.Scheduling;

/// <summary>
/// 定时任务的预先授权（docs/scheduled-preauthorization.md）：建任务时员工一次说清楚到点自动跑时可以做什么，
/// 到点在这个范围里自动执行，不再等人点「允许」；超出范围的立刻跳过（不再等 5 分钟），写进运行结果让员工回来看。
///
/// - <see cref="Workspace"/>：任务的工作区按「AI 专用文件夹」处理（只放宽工作区里面；还要 IT 打开 trusted_folders，
///   工作区本身也得是能标的位置，见 Security/TrustedFolders.cs）；
/// - <see cref="Sites"/>：可以操作的网站（主机名）。打开、点提交、填完提交不再问；个人信息照样问，密码照样不代填。
/// - <see cref="Apps"/>：可以操作的桌面程序（进程名，还得在 IT 的电脑操作允许名单里）。点击、填写、回车、保存不再问，
///   IT 的「每一步都确认」对它们也不生效；删除 / 支付 / 转账按钮、Delete 键、关窗口照样问，个人信息照样问，密码只能走保管箱。
///
/// 禁止规则、动态执行、工作区外的删除、IT 要求每次都确认的、读到疑似注入以后的操作，预先授权都放行不了（它们照样要人确认，
/// 无人值守时就是跳过）。
/// </summary>
public sealed class ScheduleAuthorization
{
    public const int MaxSites = 20;
    public const int MaxApps = 20;

    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("workspace")] public bool Workspace { get; set; }
    [JsonPropertyName("sites")] public List<string> Sites { get; set; } = new();
    [JsonPropertyName("apps")] public List<string> Apps { get; set; } = new();

    [JsonIgnore]
    public IReadOnlySet<string> SiteSet => Sites.ToHashSet(StringComparer.OrdinalIgnoreCase);

    [JsonIgnore]
    public IReadOnlySet<string> AppSet => Apps.ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>员工填的程序名（erp.exe、C:\ERP\erp.exe、ERP）→ 进程名（小写、不带 .exe）。带通配符、控制字符的不认（程序名中间的空格可以，Mac 上常见）；永远不能操作的程序（命令行、资源管理器、浏览器……）也不认。</summary>
    public static string? AppOf(string raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0 || text.Contains('*') || text.Contains('?'))
        {
            return null;
        }
        var name = Desktop.DesktopRisk.Normalize(text).ToLowerInvariant();
        // Mac 的程序名常带空格（Microsoft Excel、WPS Office），只拦换行、制表这类控制字符
        if (name.Length == 0 || name.Any(char.IsControl) || Desktop.DesktopRisk.NeverAllowed.Contains(name))
        {
            return null;
        }
        return name;
    }

    /// <summary>员工填的网址或域名 → 主机名（小写）。认不出来的（带空格、通配符、不是 http / https）返回 null。</summary>
    public static string? HostOf(string raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0 || text.Contains('*') || text.Any(char.IsWhiteSpace))
        {
            return null;
        }
        if (!text.Contains("://", StringComparison.Ordinal))
        {
            text = "https://" + text;
        }
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0)
        {
            return null;
        }
        return uri.Host.ToLowerInvariant();
    }

    /// <summary>规整：网址换成主机名、去重、最多 <see cref="MaxSites"/> 个；关着时其余项一并清空。</summary>
    public ScheduleAuthorization Normalized()
    {
        if (!Enabled)
        {
            return new ScheduleAuthorization();
        }
        return new ScheduleAuthorization
        {
            Enabled = true,
            Workspace = Workspace,
            Sites = Sites.Select(HostOf).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxSites).ToList(),
            Apps = (Apps ?? new()).Select(AppOf).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxApps).ToList(),
        };
    }

    public string Serialize() => Enabled ? JsonSerializer.Serialize(Normalized()) : "";

    public static ScheduleAuthorization Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new ScheduleAuthorization();
        }
        try
        {
            return (JsonSerializer.Deserialize<ScheduleAuthorization>(json) ?? new()).Normalized();
        }
        catch (JsonException)
        {
            return new ScheduleAuthorization(); // 读不懂就当没授权：最多是多问，不会多放
        }
    }
}

/// <summary>
/// 预先授权的定时任务到点自动跑时的确认：预授权范围里的已经在判定时放行了，走到这里的都是范围外的——
/// 不等人（员工设了预授权就是不在电脑前），立刻跳过，记下来写进这次运行的结果。
/// </summary>
public sealed class UnattendedConfirmation : IConfirmationHandler
{
    private readonly List<string> _skipped = new();

    public IReadOnlyList<string> Skipped
    {
        get
        {
            lock (_skipped)
            {
                return _skipped.ToList();
            }
        }
    }

    public Task<ConfirmChoice> ConfirmAsync(ConfirmRequest request, CancellationToken ct)
    {
        lock (_skipped)
        {
            if (_skipped.Count < 50)
            {
                _skipped.Add(request.Summary);
            }
        }
        return Task.FromResult(ConfirmChoice.Reject);
    }

    /// <summary>写进运行结果的一句话；没有跳过的返回空。</summary>
    public string Report()
    {
        var list = Skipped;
        if (list.Count == 0)
        {
            return "";
        }
        var shown = string.Join("；", list.Take(3).Select(s => s.Length > 60 ? s[..60] + "…" : s));
        return $"有 {list.Count} 个操作超出预先授权、需要你确认，已跳过：{shown}{(list.Count > 3 ? " 等" : "")}";
    }
}
