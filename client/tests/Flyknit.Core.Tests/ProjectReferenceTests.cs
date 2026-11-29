using System.Text.Json;
using Flyknit.Core.Agent;
using Flyknit.Core.Agent.Extensions;
using Flyknit.Core.Projects;
using Flyknit.Core.Security;
using Flyknit.Core.Storage;
using Flyknit.Core.Tools;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>
/// 项目的参考文件夹（参照 WorkBuddy 分组的「关联电脑上的文件夹」）：加、去掉、设主要；AI 进项目时知道去哪看、主要的优先；
/// 参考文件夹只读——写文件、删除拦下，会改东西的命令至少要确认。
/// </summary>
public sealed class ProjectReferenceTests : IDisposable
{
    // 不放系统临时目录：Windows 上它在 AppData 下面，而 AppData 不能当参考文件夹
    private readonly string _root = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "project-ref-tests", Guid.NewGuid().ToString("N")[..8])).FullName;
    private readonly ProjectFeature _feature;
    private readonly string _project;
    private readonly string _web;
    private readonly string _samples;

    public ProjectReferenceTests()
    {
        _feature = new ProjectFeature(new ProjectStore(Path.Combine(_root, "data", "projects.json")), _ => { });
        _project = Directory.CreateDirectory(Path.Combine(_root, "图传面板")).FullName;
        _web = Directory.CreateDirectory(Path.Combine(_root, "Web 开发规范")).FullName;
        _samples = Directory.CreateDirectory(Path.Combine(_root, "教师工作台")).FullName;
        _feature.Create("图传面板", "做一套图传面板", "", _project, "");
    }

    public void Dispose() => Directory.Delete(_root, true);

    private static T Prop<T>(object o, string name) => (T)o.GetType().GetProperty(name)!.GetValue(o)!;

    private Project P => _feature.Store.All()[0];

    [Fact]
    public void FoldersAreAddedTheFirstIsMainAndMainCanMove()
    {
        Assert.True(Prop<bool>(_feature.AddReference(P.Id, _web), "ok"));
        Assert.True(Prop<bool>(_feature.AddReference(P.Id, _samples), "ok"));
        Assert.Equal(new[] { true, false }, P.References.Select(r => r.Primary));

        _feature.SetPrimaryReference(P.Id, _samples);
        Assert.Equal(_samples, P.References.Single(r => r.Primary).Path);

        // 去掉主要的：剩下的第一个当主要的
        _feature.RemoveReference(P.Id, _samples);
        Assert.Equal(_web, P.References.Single().Path);
        Assert.True(P.References.Single().Primary);
        Assert.True(Directory.Exists(_samples)); // 只是从清单里去掉，不删文件夹

        // 存下来了
        Assert.Single(new ProjectStore(Path.Combine(_root, "data", "projects.json")).All()[0].References);
    }

    [Fact]
    public void BadFoldersAreRefused()
    {
        string Why(string? folder) => Prop<string>(_feature.AddReference(P.Id, folder), "message");
        Assert.Equal("", Why(null)); // 取消了选文件夹：不提示
        Assert.Contains("项目里面", Why(Directory.CreateDirectory(Path.Combine(_project, "docs")).FullName));
        Assert.Contains("包含了项目", Why(_root));
        Assert.NotEmpty(Why(Path.GetPathRoot(_root)!));
        Assert.NotEmpty(Why(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
        Assert.NotEmpty(Why(Path.Combine(_root, "不存在")));
        _feature.AddReference(P.Id, _web);
        Assert.Contains("加过了", Why(_web + Path.DirectorySeparatorChar));
        Assert.Contains("项目不存在", Prop<string>(_feature.AddReference("nope", _web), "message"));
    }

    [Fact]
    public void AtMostSixteenFolders()
    {
        for (var i = 0; i < ProjectStore.MaxReferences; i++)
        {
            Assert.True(Prop<bool>(_feature.AddReference(P.Id, Directory.CreateDirectory(Path.Combine(_root, $"ref{i}")).FullName), "ok"));
        }
        Assert.Contains("最多", Prop<string>(_feature.AddReference(P.Id, Directory.CreateDirectory(Path.Combine(_root, "one-more")).FullName), "message"));
    }

    [Fact]
    public void OldProjectFilesWithoutReferencesStillLoad()
    {
        var file = Path.Combine(_root, "old.json");
        File.WriteAllText(file, JsonSerializer.Serialize(new[] { new { id = "pj_1", name = "老项目", path = _project, goal = "", notes = "" } }));
        Assert.Empty(new ProjectStore(file).All()[0].References);
    }

    private static RunScope Scope(string id, string workspace) => new()
    {
        Conversation = new Conversation { Id = id, Workspace = workspace, Mode = ConversationMode.Agent },
        Query = "做图传面板",
        RunId = "r1",
        Scene = "agent",
        NewUserMessage = true,
        Confirm = new Allow(),
    };

    private sealed class Allow : IConfirmationHandler
    {
        public Task<ConfirmChoice> ConfirmAsync(ConfirmRequest request, CancellationToken ct) => Task.FromResult(ConfirmChoice.AllowOnce);
    }

    [Fact]
    public async Task TheAiIsToldWhereToLookMainFirst()
    {
        // 没写目标和说明、只有参考文件夹的项目也要告诉 AI
        _feature.Update(P.Id, null, "", null);
        _feature.AddReference(P.Id, _samples);
        _feature.AddReference(P.Id, _web);
        _feature.SetPrimaryReference(P.Id, _web);
        var ext = new ProjectRunExtension(_feature.Store);
        var text = (await ext.PrepareAsync(Scope("c1", _project), CancellationToken.None))!.TurnContext;
        Assert.Contains("参考文件夹", text);
        Assert.Contains("只读", text);
        Assert.True(text.IndexOf(_web, StringComparison.Ordinal) < text.IndexOf(_samples, StringComparison.Ordinal)); // 主要的在前
        Assert.Contains(_web + "（主要）", text);

        // 换了参考文件夹：再给一次
        Assert.Null(await ext.PrepareAsync(Scope("c1", _project), CancellationToken.None));
        _feature.RemoveReference(P.Id, _samples);
        Assert.NotNull(await ext.PrepareAsync(Scope("c1", _project), CancellationToken.None));
    }

    // ---------- 只读 ----------

    private ToolContext Ctx(PermissionMode mode) => new()
    {
        Policy = CommandPolicy.Default(),
        ConversationId = "c1",
        Workspace = _project,
        Permission = mode,
        ReadOnlyFolders = new[] { _web },
        Security = new SecuritySettings(new Dictionary<string, SecurityItem> { [SecuritySettings.Sandbox] = new() { Value = false, Locked = true } }),
    };

    [Theory]
    [InlineData(PermissionMode.Workspace)]
    [InlineData(PermissionMode.Full)]
    public void ReferenceFoldersCannotBeWrittenOrDeletedInAnyMode(PermissionMode mode)
    {
        var ctx = Ctx(mode);
        var inRef = Path.Combine(_web, "规范.md");
        Assert.Equal(RiskLevel.Blocked, ctx.AssessWrite(inRef).Level);
        Assert.Equal(RiskLevel.Blocked, ctx.AssessWrite(inRef, delete: true).Level);
        // 项目里照常
        Assert.Equal(RiskLevel.Auto, ctx.AssessWrite(Path.Combine(_project, "panel.vue")).Level);
        // 子代理、专家也一样
        Assert.Equal(RiskLevel.Blocked, ctx.ForChild("r", mode).AssessWrite(inRef).Level);
    }

    [Fact]
    public void CommandsThatMayChangeAReferenceFolderAsk()
    {
        // 命令里的路径按 Windows 写法解析（单测在 Linux 上也跑），参考文件夹也用 Windows 写法
        var ctx = new ToolContext
        {
            Policy = CommandPolicy.Default(),
            ConversationId = "c1",
            Workspace = _project,
            Permission = PermissionMode.Full,
            ReadOnlyFolders = new[] { @"C:\设计\Web 开发规范", @"C:\设计\tokens" },
            Security = new SecuritySettings(new Dictionary<string, SecurityItem> { [SecuritySettings.Sandbox] = new() { Value = false, Locked = true } }),
        };
        var shell = new RunShellTool();
        PolicyDecision Assess(string command) =>
            shell.Assess(JsonDocument.Parse(JsonSerializer.Serialize(new { command })).RootElement.Clone(), ctx);
        // 完全权限下本来自动跑的脚本，提到了参考文件夹：要员工确认，也不能记成「以后自动」
        var d = Assess(@"python build.py C:\设计\tokens\colors.json");
        Assert.Equal(RiskLevel.Confirm, d.Level);
        Assert.False(d.Rememberable);
        // 带空格的路径加了引号也认得出
        Assert.Equal(RiskLevel.Confirm, Assess("python build.py \"C:\\设计\\Web 开发规范\\button.html\"").Level);
        // 不提参考文件夹的照常
        Assert.Equal(RiskLevel.Auto, Assess("python build.py").Level);
        Assert.Equal(RiskLevel.Auto, Assess(@"python build.py C:\data\other.json").Level);
    }
}
