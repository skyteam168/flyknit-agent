using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Flyknit.Core.Demonstrations;

/// <summary>
/// 录制时捕获到的一个原始动作（浏览器里的录制脚本、桌面程序的 UI 自动化事件）。
/// 捕获端尽量不带敏感值（密码框不取值），<see cref="DemoPrivacy"/> 在这里再过一遍。
/// </summary>
public sealed record DemoEvent
{
    /// <summary>open（打开网页 / 切到程序）、click、input、select、submit、key。</summary>
    [JsonPropertyName("kind")] public string Kind { get; init; } = "";
    /// <summary>browser / desktop。</summary>
    [JsonPropertyName("source")] public string Source { get; init; } = "";
    /// <summary>员工看得懂的目标：按钮上的字、输入框的标签、菜单项……</summary>
    [JsonPropertyName("label")] public string Label { get; init; } = "";
    /// <summary>控件类型：button / link / textbox / combobox / checkbox / menuitem / tab ……</summary>
    [JsonPropertyName("role")] public string Role { get; init; } = "";
    /// <summary>输入框的 type（浏览器）。password 一律不取值。</summary>
    [JsonPropertyName("inputType")] public string InputType { get; init; } = "";
    /// <summary>name / id / autocomplete 之类，只用来判断是不是敏感字段，不写进草稿。</summary>
    [JsonPropertyName("hints")] public string Hints { get; init; } = "";
    [JsonPropertyName("value")] public string? Value { get; init; }
    /// <summary>捕获端已经认定是密码框（type=password、UIA IsPassword）。</summary>
    [JsonPropertyName("password")] public bool Password { get; init; }
    [JsonPropertyName("url")] public string Url { get; init; } = "";
    /// <summary>网页标题 / 程序窗口标题。</summary>
    [JsonPropertyName("title")] public string Title { get; init; } = "";
    /// <summary>桌面程序的进程名（excel、sap……）。</summary>
    [JsonPropertyName("app")] public string App { get; init; } = "";

    /// <summary>
    /// 操作的控件在屏幕上的位置（物理像素），只给录制时的框线提示用（「这一步记下了」闪一下），不进步骤和草稿。
    /// 只由宿主的 UI 自动化填；网页发来的消息里带了也不认（JsonIgnore）。
    /// </summary>
    [JsonIgnore] public DemoBounds? Bounds { get; init; }
}

/// <summary>屏幕上的一块区域（物理像素）。</summary>
public readonly record struct DemoBounds(int X, int Y, int Width, int Height)
{
    public bool IsEmpty => Width <= 0 || Height <= 0;
}

/// <summary>录下来的一步（给员工审阅的草稿里的一行）。</summary>
public sealed record DemoStep
{
    [JsonPropertyName("id")] public int Id { get; init; }
    [JsonPropertyName("kind")] public string Kind { get; init; } = "";
    [JsonPropertyName("source")] public string Source { get; init; } = "";
    [JsonPropertyName("label")] public string Label { get; init; } = "";
    [JsonPropertyName("role")] public string Role { get; init; } = "";
    /// <summary>输入的内容；敏感的为 null（<see cref="Sensitive"/> = true）。</summary>
    [JsonPropertyName("value")] public string? Value { get; init; }
    [JsonPropertyName("sensitive")] public bool Sensitive { get; init; }
    [JsonPropertyName("url")] public string Url { get; init; } = "";
    [JsonPropertyName("title")] public string Title { get; init; } = "";
    [JsonPropertyName("app")] public string App { get; init; } = "";
}

/// <summary>敏感输入不录：密码框、验证码、卡号、密钥之类只记「这里要员工自己填」，不记内容；网址里的令牌去掉。</summary>
public static class DemoPrivacy
{
    private static readonly Regex SensitiveField = new(
        @"pass|pwd|密码|口令|mật\s*khẩu|otp|one-time|验证码|动态码|mã\s*xác|cvv|cvc|card|卡号|银行卡|pin\b|secret|token|密钥|api[-_ ]?key|身份证|cccd|cmnd",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SecretValue = new(
        @"^(?:eyJ[\w-]+\.[\w-]+\.[\w-]+|(?:sk|ghp|gho|xox[abp]|AKIA)[\w-]{10,}|[A-Za-z0-9+/_-]{32,}={0,2}|[0-9a-f]{32,})$|bearer\s+\S{10,}",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SensitiveQueryKey = new(
        @"^(?:.*(?:token|secret|pass|pwd|key|sig|signature|auth|session|sid|code|ticket|otp).*)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>这个输入要不要录内容。</summary>
    public static bool IsSensitive(DemoEvent e)
    {
        if (e.Password || e.InputType.Equals("password", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (SensitiveField.IsMatch(e.Hints) || SensitiveField.IsMatch(e.Label))
        {
            return true;
        }
        return e.Value is { } v && LooksSecret(v);
    }

    /// <summary>值本身像密钥、令牌、银行卡号。</summary>
    public static bool LooksSecret(string value)
    {
        var v = value.Trim();
        if (v.Length >= 20 && !v.Contains(' ') && SecretValue.IsMatch(v))
        {
            return true;
        }
        var digits = new string(v.Where(char.IsDigit).ToArray());
        return digits.Length is >= 13 and <= 19 && v.All(c => char.IsDigit(c) || c is ' ' or '-') && Luhn(digits);
    }

    private static bool Luhn(string digits)
    {
        var sum = 0;
        for (var i = 0; i < digits.Length; i++)
        {
            var d = digits[digits.Length - 1 - i] - '0';
            if (i % 2 == 1)
            {
                d *= 2;
                if (d > 9)
                {
                    d -= 9;
                }
            }
            sum += d;
        }
        return sum % 10 == 0;
    }

    /// <summary>网址：去掉账号密码、令牌类参数和 # 后面的部分；不是 http(s) 的不留。</summary>
    public static string CleanUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return "";
        }
        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => !SensitiveQueryKey.IsMatch(Uri.UnescapeDataString(p.Split('=')[0])))
            .ToList();
        var builder = new UriBuilder(uri) { UserName = "", Password = "", Fragment = "", Query = string.Join('&', query) };
        var text = builder.Uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.PathAndQuery, UriFormat.UriEscaped);
        return text.Length > 300 ? text[..300] : text;
    }
}

/// <summary>
/// 一次录制：把捕获到的动作整理成步骤。只整理、不执行——录下来的东西是给员工审阅的草稿。
/// 规则：连续在同一个框里打字只留最后的内容；同一个网址连着打开只记一次；敏感输入只记「这里要员工自己填」；
/// 最多 <see cref="MaxSteps"/> 步，超过的不再记（录制界面会提示）。
/// 暂停时什么都不记（员工去做不想录的事：查个私人消息、输一段不相干的东西）；
/// 「撤销上一步」去掉最后一步（点错了、走了弯路），员工审阅时也还能再删。
/// </summary>
public sealed class DemoRecorder
{
    public const int MaxSteps = 200;
    public const int MaxText = 200;
    private readonly object _gate = new();
    private readonly List<DemoStep> _steps = new();
    private int _nextId = 1;

    public bool Recording { get; private set; }

    /// <summary>暂停中：还在录制（没结束），但动作一律不记。</summary>
    public bool Paused { get; private set; }

    /// <summary>录制的来源：browser / desktop。</summary>
    public string Source { get; private set; } = "";

    /// <summary>步数到上限后丢掉的动作数。</summary>
    public int Dropped { get; private set; }

    public IReadOnlyList<DemoStep> Steps
    {
        get
        {
            lock (_gate)
            {
                return _steps.ToList();
            }
        }
    }

    public void Start(string source)
    {
        lock (_gate)
        {
            _steps.Clear();
            _nextId = 1;
            Dropped = 0;
            Source = source;
            Recording = true;
            Paused = false;
        }
    }

    /// <summary>暂停 / 继续。没在录时不变，返回是否真的变了。</summary>
    public bool SetPaused(bool paused)
    {
        lock (_gate)
        {
            if (!Recording || Paused == paused)
            {
                return false;
            }
            Paused = paused;
            return true;
        }
    }

    /// <summary>撤销上一步：去掉最后一步，返回它的编号；没有步骤时返回 null。</summary>
    public int? Undo()
    {
        lock (_gate)
        {
            if (_steps.Count == 0)
            {
                return null;
            }
            var last = _steps[^1];
            _steps.RemoveAt(_steps.Count - 1);
            return last.Id;
        }
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _steps.Count;
            }
        }
    }

    public IReadOnlyList<DemoStep> Stop()
    {
        lock (_gate)
        {
            Recording = false;
            Paused = false;
            return _steps.ToList();
        }
    }

    /// <summary>收一个动作。没在录、动作没意义时返回 null；返回整理后新增或更新的那一步。</summary>
    /// <summary>
    /// Windows 桌面、任务栏本身的事件不是员工要教的步骤：点桌面图标会报「在『桌面』里选 XX」「切到 Program Manager」，
    /// 双击打开的程序随后会报「切到 XX」，那一步才有用。资源管理器的文件夹窗口（标题是文件夹名）照常录。
    /// </summary>
    public static bool IsShellNoise(DemoEvent e)
    {
        if (e.Source != "desktop")
        {
            return false;
        }
        var title = OneLine(e.Title);
        var label = OneLine(e.Label);
        if (title is "Program Manager" || label is "Program Manager")
        {
            return true;
        }
        var shell = e.App.Equals("explorer", StringComparison.OrdinalIgnoreCase);
        return shell && ((title.Length > 0 && ShellNames.Contains(title)) || (label.Length > 0 && ShellNames.Contains(label) && e.Kind is "select" or "open"));
    }

    private static readonly HashSet<string> ShellNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "桌面", "Desktop", "Màn hình nền", "任务栏", "Taskbar", "Thanh tác vụ", "开始", "Start", "运行中的应用程序", "Running applications",
        "通知区域", "Notification Area", "系统托盘", "FolderView",
    };

    public DemoStep? Add(DemoEvent e)
    {
        lock (_gate)
        {
            if (!Recording || Paused)
            {
                return null;
            }
            var kind = e.Kind.Trim().ToLowerInvariant();
            if (IsShellNoise(e))
            {
                return null;
            }
            var label = Clip(OneLine(e.Label));
            var sensitive = kind is "input" or "select" && DemoPrivacy.IsSensitive(e);
            var value = kind is "input" or "select" && !sensitive ? Clip(e.Value ?? "") : null;
            var url = DemoPrivacy.CleanUrl(e.Url);
            var step = new DemoStep
            {
                Kind = kind,
                Source = e.Source,
                Label = label,
                Role = Clip(e.Role.ToLowerInvariant()),
                Value = value,
                Sensitive = sensitive,
                Url = url,
                Title = Clip(OneLine(e.Title)),
                App = Clip(e.App),
            };
            switch (kind)
            {
                case "open":
                    if (url.Length == 0 && step.App.Length == 0)
                    {
                        return null;
                    }
                    if (_steps.LastOrDefault() is { Kind: "open" } prev && prev.Url == url && prev.App == step.App)
                    {
                        return null; // 同一个网页 / 程序连着「打开」：刷新、页面内跳转
                    }
                    break;
                case "input":
                    // 同一个框连续打字：只留最后的内容
                    if (_steps.LastOrDefault() is { Kind: "input" } last && last.Label == label && last.Url == url && last.App == step.App)
                    {
                        var merged = step with { Id = last.Id };
                        _steps[^1] = merged;
                        return merged;
                    }
                    // 回车查询前已经报过一次同样的内容（回车后浏览器还会再报一次 change）
                    if (_steps.Count >= 2 && _steps[^2] is { Kind: "input" } before && _steps[^1].Kind == "key"
                        && before.Label == label && before.Url == url && before.Value == value && before.Sensitive == sensitive)
                    {
                        return null;
                    }
                    break;
                case "submit" when _steps.LastOrDefault() is { Kind: "click" } clicked && (label.Length == 0 || clicked.Label == label):
                    return null; // 点提交按钮已经记了，表单提交不再重复
                case "click" or "select" or "submit" or "key":
                    if (label.Length == 0 && kind != "submit")
                    {
                        return null; // 点在空白处、没有名字的控件：员工看不懂，AI 也照着做不了
                    }
                    break;
                default:
                    return null;
            }
            if (_steps.Count >= MaxSteps)
            {
                Dropped++;
                return null;
            }
            step = step with { Id = _nextId++ };
            _steps.Add(step);
            return step;
        }
    }

    private static string OneLine(string text) => Regex.Replace(text ?? "", @"\s+", " ").Trim();

    private static string Clip(string text) => text.Length > MaxText ? text[..MaxText] + "…" : text;
}
