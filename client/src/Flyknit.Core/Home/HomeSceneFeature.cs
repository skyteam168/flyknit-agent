using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Flyknit.Core.Hosting;

namespace Flyknit.Core.Home;

/// <summary>卡片上某一种语言的文字（服务端 i18n 里的 vi / en）。</summary>
public sealed class HomeSceneText
{
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("prompt")] public string Prompt { get; set; } = "";
    [JsonPropertyName("needs")] public string Needs { get; set; } = "";
}

/// <summary>首页一张场景卡片（服务端 /api/v1/client/home/scenes）。只是一段提示词和展示信息，不带任何权限。</summary>
public sealed class HomeScene
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("category")] public string Category { get; set; } = "other";
    [JsonPropertyName("kind")] public string Kind { get; set; } = "prompt";
    /// <summary>点卡片直接进这位专家的新对话（服务端只在这台电脑看得到这位已发布专家时才给，否则空）。</summary>
    [JsonPropertyName("expert_id")] public string ExpertId { get; set; } = "";
    [JsonPropertyName("icon")] public string Icon { get; set; } = "doc";
    [JsonPropertyName("tone")] public string Tone { get; set; } = "indigo";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("prompt")] public string Prompt { get; set; } = "";
    [JsonPropertyName("needs")] public string Needs { get; set; } = "";
    [JsonPropertyName("i18n")] public Dictionary<string, HomeSceneText> I18n { get; set; } = new();
    [JsonPropertyName("quick")] public bool Quick { get; set; }
    [JsonPropertyName("is_new")] public bool IsNew { get; set; }
    [JsonPropertyName("department_users")] public int DepartmentUsers { get; set; }
}

public sealed class HomeSceneList
{
    /// <summary>IT 的总开关（默认关）。关着时界面照旧显示原来的「试试这些」。</summary>
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    [JsonPropertyName("scenes")] public List<HomeScene> Scenes { get; set; } = new();

    /// <summary>个人周报（首页卡片）。和首页卡片总开关分开，默认关。</summary>
    [JsonPropertyName("weekly_report")] public bool WeeklyReport { get; set; }

    /// <summary>做完一件事后提示「存成快捷指令 / 每周自动做」。默认关。</summary>
    [JsonPropertyName("workflow_hints")] public bool WorkflowHints { get; set; }

    /// <summary>「我的」页面、存为我的模板（docs/personal-assets.md）。默认关。</summary>
    [JsonPropertyName("personal_assets")] public bool PersonalAssets { get; set; }
}

/// <summary>首页场景卡片的服务端接口（由 <see cref="Gateway.FlyknitServerClient"/> 实现；范围、开关都在服务端）。</summary>
public interface IHomeSceneService
{
    /// <summary>这台电脑能看到的卡片。老服务端没有这个接口时返回 null。</summary>
    Task<HomeSceneList?> GetHomeScenesAsync(CancellationToken ct);

    /// <summary>员工点了一张卡片：服务端只记「哪台电脑哪天用过」，用来算「本部门 N 人在用」。</summary>
    Task ReportHomeSceneUseAsync(string id, CancellationToken ct);
}

/// <summary>
/// 首页场景卡片（docs/home-scenes.md）：界面桥模块。
///
/// - homeScenes.list：拉卡片。老服务端、断网、出错都当成「没开」，界面退回原来的首页，不报错；
/// - homeScenes.use：点卡片后报一次，失败只记日志（不能因为统计挡住员工办事）；
/// - 宿主拉配置时（IT 改了卡片服务端会推「配置变了」）调 <see cref="NotifyChanged"/>，界面重新拉。
/// </summary>
public sealed class HomeSceneFeature : IBridgeModule
{
    private static readonly Regex SceneId = new("^[a-z0-9][a-z0-9_-]{1,39}$", RegexOptions.Compiled);
    private static readonly Regex ExpertId = new("^[a-z][a-z0-9_-]{1,39}$", RegexOptions.Compiled);

    private readonly IHomeSceneService _server;
    private readonly Action<object> _post;
    private readonly Action<string> _warn;

    public HomeSceneFeature(IHomeSceneService server, Action<object> post, Action<string> warn)
    {
        _server = server;
        _post = post;
        _warn = warn;
    }

    public IReadOnlyCollection<string> Methods { get; } = new[] { "homeScenes.list", "homeScenes.use" };

    public async Task<object?> HandleAsync(string method, BridgeArgs args, CancellationToken ct)
    {
        switch (method)
        {
            case "homeScenes.list":
                return await ListAsync(ct);
            case "homeScenes.use":
            {
                var id = args.Str("id");
                if (!SceneId.IsMatch(id))
                {
                    return false; // ID 不像样就不往服务端发
                }
                try
                {
                    await _server.ReportHomeSceneUseAsync(id, ct);
                    return true;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _warn($"上报首页场景使用失败：{ex.Message}");
                    return false;
                }
            }
            default:
                return null;
        }
    }

    /// <summary>最近一次从服务端拿到的开关（个人周报、流程提示用）；还没拉过、拉失败都算关。</summary>
    public HomeSceneList Last { get; private set; } = new();

    public async Task<HomeSceneList> ListAsync(CancellationToken ct)
    {
        var list = await FetchAsync(ct);
        Last = new HomeSceneList { Enabled = list.Enabled, WeeklyReport = list.WeeklyReport, WorkflowHints = list.WorkflowHints, PersonalAssets = list.PersonalAssets };
        return list;
    }

    private async Task<HomeSceneList> FetchAsync(CancellationToken ct)
    {
        try
        {
            var list = await _server.GetHomeScenesAsync(ct);
            if (list is null)
            {
                return new HomeSceneList(); // 老服务端：界面照旧
            }
            if (!list.Enabled)
            {
                // 卡片没开：不给卡片，但周报、流程提示这两个开关是分开的
                return new HomeSceneList { WeeklyReport = list.WeeklyReport, WorkflowHints = list.WorkflowHints, PersonalAssets = list.PersonalAssets };
            }
            list.Scenes.RemoveAll(s => !SceneId.IsMatch(s.Id) || string.IsNullOrWhiteSpace(s.Prompt));
            foreach (var s in list.Scenes.Where(s => s.ExpertId.Length > 0 && !ExpertId.IsMatch(s.ExpertId)))
            {
                s.ExpertId = ""; // 编号不像样：当普通卡片
            }
            return list;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _warn($"拉取首页场景失败：{ex.Message}");
            return new HomeSceneList();
        }
    }

    /// <summary>服务端推了「配置变了」：让界面重新拉一次卡片。</summary>
    public void NotifyChanged() => _post(new { type = "homeScenes.changed" });
}
