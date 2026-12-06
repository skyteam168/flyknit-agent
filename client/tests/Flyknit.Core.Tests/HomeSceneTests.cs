using System.Text.Json;
using Flyknit.Core.Home;
using Flyknit.Core.Hosting;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>首页场景卡片（docs/home-scenes.md）：老服务端 / 没开 / 出错都退回原首页，坏 ID 不外发，统计失败不报错。</summary>
public class HomeSceneTests
{
    private sealed class FakeServer : IHomeSceneService
    {
        public HomeSceneList? List = new();
        public Exception? ListError;
        public Exception? UseError;
        public readonly List<string> Uses = new();

        public Task<HomeSceneList?> GetHomeScenesAsync(CancellationToken ct) =>
            ListError is null ? Task.FromResult(List) : Task.FromException<HomeSceneList?>(ListError);

        public Task ReportHomeSceneUseAsync(string id, CancellationToken ct)
        {
            Uses.Add(id);
            return UseError is null ? Task.CompletedTask : Task.FromException(UseError);
        }
    }

    private static BridgeArgs Args(object value) => new(JsonSerializer.SerializeToElement(value));

    private static (HomeSceneFeature Feature, List<string> Warnings, List<object> Posts) Make(FakeServer server)
    {
        var warnings = new List<string>();
        var posts = new List<object>();
        return (new HomeSceneFeature(server, posts.Add, warnings.Add), warnings, posts);
    }

    [Fact]
    public async Task OldServerDisabledOrFailingAllFallBackToTheOldHome()
    {
        foreach (var server in new[]
        {
            new FakeServer { List = null },
            new FakeServer { List = new HomeSceneList { Enabled = false, Scenes = { new HomeScene { Id = "hs_1", Prompt = "x" } } } },
            new FakeServer { ListError = new HttpRequestException("断网") },
        })
        {
            var (feature, _, _) = Make(server);
            var list = (HomeSceneList)(await feature.HandleAsync("homeScenes.list", Args(new { }), default))!;
            Assert.False(list.Enabled);
            Assert.Empty(list.Scenes);
        }
    }

    [Fact]
    public async Task ListDropsMalformedScenes()
    {
        var server = new FakeServer
        {
            List = new HomeSceneList
            {
                Enabled = true,
                Scenes =
                {
                    new HomeScene { Id = "hs_ok", Prompt = "写周报" },
                    new HomeScene { Id = "../evil", Prompt = "x" },
                    new HomeScene { Id = "hs_empty", Prompt = "  " },
                },
            },
        };
        var (feature, _, _) = Make(server);
        var list = await feature.ListAsync(default);
        Assert.True(list.Enabled);
        Assert.Equal(new[] { "hs_ok" }, list.Scenes.Select(s => s.Id));
    }

    [Fact]
    public void ParsesServerJson()
    {
        const string json = """
            {"enabled":true,"scenes":[{"id":"hs_a","category":"office","kind":"skill","icon":"chart","tone":"teal",
             "title":"分析表格","description":"d","prompt":"p","needs":"Excel","quick":true,"is_new":true,"department_users":3,
             "i18n":{"vi":{"title":"Phân tích","description":"","prompt":"pv","needs":""}}}]}
            """;
        var list = JsonSerializer.Deserialize<HomeSceneList>(json)!;
        var s = Assert.Single(list.Scenes);
        Assert.Equal(("skill", 3, true, true), (s.Kind, s.DepartmentUsers, s.Quick, s.IsNew));
        Assert.Equal("pv", s.I18n["vi"].Prompt);
        Assert.Equal("", s.ExpertId); // 老服务端没有这个字段
    }

    [Fact]
    public async Task KeepsWellFormedExpertLinksOnly()
    {
        var server = new FakeServer
        {
            List = new HomeSceneList
            {
                Enabled = true,
                Scenes =
                {
                    new HomeScene { Id = "hs_a", Prompt = "p", Kind = "expert", ExpertId = "trade-sales" },
                    new HomeScene { Id = "hs_b", Prompt = "p", Kind = "expert", ExpertId = "../x" },
                },
            },
        };
        var (feature, _, _) = Make(server);
        var list = await feature.ListAsync(default);
        Assert.Equal(new[] { "trade-sales", "" }, list.Scenes.Select(s => s.ExpertId));
    }

    [Fact]
    public async Task UseValidatesIdAndSwallowsFailures()
    {
        var server = new FakeServer();
        var (feature, warnings, _) = Make(server);
        Assert.Equal(false, await feature.HandleAsync("homeScenes.use", Args(new { id = "../../admin" }), default));
        Assert.Empty(server.Uses);

        Assert.Equal(true, await feature.HandleAsync("homeScenes.use", Args(new { id = "hs_abc123" }), default));
        server.UseError = new HttpRequestException("断网");
        Assert.Equal(false, await feature.HandleAsync("homeScenes.use", Args(new { id = "hs_abc123" }), default));
        Assert.Equal(new[] { "hs_abc123", "hs_abc123" }, server.Uses);
        Assert.Single(warnings);
    }

    [Fact]
    public void NotifyChangedPostsEvent()
    {
        var (feature, _, posts) = Make(new FakeServer());
        feature.NotifyChanged();
        Assert.Contains("homeScenes.changed", JsonSerializer.Serialize(Assert.Single(posts)));
    }
}
