using System.Text.Json;
using Flyknit.Core.Agent;
using Flyknit.Core.Agent.Extensions;
using Flyknit.Core.Agent.SubAgents;
using Flyknit.Core.Projects;
using Flyknit.Core.Security;
using Flyknit.Core.Storage;
using Flyknit.Core.Tools;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>项目记忆（审计 M-03）：开关默认关、和长期记忆同样的闸门、记下的跟着项目给 AI、员工能删、子代理拿不到。</summary>
public sealed class ProjectMemoryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("fk-projmem-").FullName;
    private readonly ProjectFeature _feature;
    private readonly string _folder;

    public ProjectMemoryTests()
    {
        _feature = new ProjectFeature(new ProjectStore(Path.Combine(_root, "data", "projects.json")), _ => { });
        _feature.Create("月报", "每月 3 号前出车间月报", "", "", _root);
        _folder = Path.Combine(_root, "月报");
    }

    public void Dispose() => Directory.Delete(_root, true);

    private Project P => _feature.Store.All()[0];

    private static SecuritySettings Security(bool projectMemory, bool learnFacts = true) => new(new Dictionary<string, SecurityItem>
    {
        [SecuritySettings.ProjectMemory] = new() { Value = projectMemory, Locked = true },
        [SecuritySettings.LearnFacts] = new() { Value = learnFacts, Locked = true },
    });

    private static RunScope Scope(string id, string workspace, bool readOnly = false, ConversationMode mode = ConversationMode.Agent) => new()
    {
        Conversation = new Conversation { Id = id, Workspace = workspace, Mode = mode },
        Query = "接着做",
        RunId = "r1",
        Scene = "agent",
        NewUserMessage = true,
        ReadOnlyRun = readOnly,
        Confirm = new Allow(),
    };

    private sealed class Allow : IConfirmationHandler
    {
        public Task<ConfirmChoice> ConfirmAsync(ConfirmRequest request, CancellationToken ct) => Task.FromResult(ConfirmChoice.AllowOnce);
    }

    private static ToolContext Ctx(SecuritySettings security, string userSaid = "") => new()
    {
        Policy = CommandPolicy.Default(),
        ConversationId = "c1",
        Security = security,
        UserRequest = userSaid,
    };

    private static Task<ToolResult> Remember(ITool tool, ToolContext ctx, string fact, string evidence = "") =>
        tool.ExecuteAsync(JsonSerializer.SerializeToElement(new { fact, evidence }), ctx, CancellationToken.None);

    [Fact]
    public async Task OffByDefaultNoToolAndNothingInjected()
    {
        _feature.Store.AddMemory(P.Id, "月报模板在 模板/月报.xlsx", "inferred");
        foreach (var ext in new[] { new ProjectRunExtension(_feature.Store), new ProjectRunExtension(_feature.Store, Security(false)) })
        {
            var c = (await ext.PrepareAsync(Scope("c1", _folder), CancellationToken.None))!;
            Assert.Empty(c.Tools);
            Assert.DoesNotContain("模板/月报.xlsx", c.TurnContext); // 关着时记下的也不给 AI
            Assert.Contains("每月 3 号", c.TurnContext);
        }
    }

    [Fact]
    public async Task WhenOnTheToolSavesAndLaterTasksSeeIt()
    {
        var security = Security(true);
        var ext = new ProjectRunExtension(_feature.Store, security);
        var tool = Assert.Single((await ext.PrepareAsync(Scope("c1", _folder), CancellationToken.None))!.Tools);
        Assert.Equal(ProjectRememberTool.ToolName, tool.Name);

        Assert.True((await Remember(tool, Ctx(security, "这个项目以后都用横版 A4"), "报表一律横版 A4", "这个项目以后都用横版 A4")).Ok);
        Assert.True((await Remember(tool, Ctx(security), "月报模板在 模板/月报.xlsx", "员工说的（其实是文件里写的）")).Ok);
        Assert.True((await Remember(tool, Ctx(security), "报表一律横版 A4")).Ok); // 重复的不再记
        var memories = P.Memories;
        Assert.Equal(2, memories.Count);
        Assert.Equal("user_said", memories.Single(m => m.Text.Contains("A4")).Origin);
        Assert.Equal("inferred", memories.Single(m => m.Text.Contains("模板")).Origin); // 原话不在员工这一轮的话里

        var next = (await ext.PrepareAsync(Scope("c2", Path.Combine(_folder, "sub")), CancellationToken.None))!.TurnContext;
        Assert.Contains("项目记忆", next);
        Assert.Contains("报表一律横版 A4（员工说的）", next);
        Assert.Contains("月报模板在 模板/月报.xlsx", next);
        Assert.DoesNotContain("月报.xlsx（员工说的）", next);
    }

    [Fact]
    public async Task SameGatesAsLongTermMemory()
    {
        var security = Security(true);
        var tool = new ProjectRememberTool(_feature.Store, P);
        var secret = await Remember(tool, Ctx(security), "ERP 登录密码是 Abc123456!");
        Assert.False(secret.Ok);
        Assert.Contains("不能记", secret.Output);

        var noLearning = await Remember(tool, Ctx(Security(true, learnFacts: false)), "月报发给王经理");
        Assert.False(noLearning.Ok);
        Assert.Empty(P.Memories);
    }

    [Fact]
    public async Task NoToolInReadOnlyRunsChatOrOutsideProjectsAndSubAgentsNeverGetIt()
    {
        var ext = new ProjectRunExtension(_feature.Store, Security(true));
        Assert.Empty((await ext.PrepareAsync(Scope("c1", _folder, readOnly: true), CancellationToken.None))?.Tools ?? Array.Empty<ITool>());
        Assert.Empty((await ext.PrepareAsync(Scope("c2", _folder, mode: ConversationMode.Chat), CancellationToken.None))?.Tools ?? Array.Empty<ITool>());
        Assert.Null(await ext.PrepareAsync(Scope("c3", _root), CancellationToken.None));
        Assert.True(SubAgentRunner.IsBanned(new ProjectRememberTool(_feature.Store, P)));
    }

    [Fact]
    public void FullListDropsOldestGuessFirstAndEmployeeCanDelete()
    {
        var store = _feature.Store;
        for (var i = 0; i < ProjectStore.MaxMemories; i++)
        {
            Assert.True(store.AddMemory(P.Id, $"第 {i} 条", i == 0 ? "inferred" : "user_said").Ok);
        }
        Assert.True(store.AddMemory(P.Id, "新的一条", "inferred").Ok);
        Assert.DoesNotContain(P.Memories, m => m.Text == "第 0 条"); // 挤掉的是 AI 自己总结的
        Assert.Equal(ProjectStore.MaxMemories, P.Memories.Count);
        store.RemoveMemory(P.Id, P.Memories.Single(m => m.Text == "新的一条").Id);
        Assert.True(store.AddMemory(P.Id, "再来一条", "user_said").Ok);
        Assert.False(store.AddMemory(P.Id, "满了", "inferred").Ok); // 全是员工原话就不挤

        // 界面：列表里带记忆，删除走 project.removeMemory
        var list = (System.Collections.IEnumerable)_feature.List();
        var json = JsonSerializer.Serialize(list, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        Assert.Contains("再来一条", json);
        var id = P.Memories[0].Id;
        var result = _feature.HandleAsync("project.removeMemory",
            new Flyknit.Core.Hosting.BridgeArgs(JsonSerializer.SerializeToElement(new { id = P.Id, memoryId = id })), CancellationToken.None).Result!;
        Assert.Contains("true", JsonSerializer.Serialize(result));
        Assert.DoesNotContain(P.Memories, m => m.Id == id);
    }
}
