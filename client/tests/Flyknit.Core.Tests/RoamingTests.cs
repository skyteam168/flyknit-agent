using Flyknit.Core.Commands;
using Flyknit.Core.Roaming;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>跨电脑同步（docs/roaming.md）：三方合并、两台电脑来回不打架、外来内容照迁移包的规则校验。</summary>
public class RoamingTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("flyknit-roaming").FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private static RoamingRemoteItem R(string kind, string name, string digest, bool deleted = false) =>
        new() { Kind = kind, Name = name, Digest = digest, Deleted = deleted };

    [Fact]
    public void PlanFollowsWhicheverSideChanged()
    {
        var k = RoamingSync.Key("command", "日报");
        Dictionary<string, string> D(params (string, string)[] p) => p.ToDictionary(x => x.Item1, x => x.Item2);
        var none = new Dictionary<string, string>();

        // 新加的：本机有、服务端没有、没同步过 → 传；反过来 → 拿
        Assert.Equal(new[] { k }, RoamingSync.Plan(D((k, "a")), Array.Empty<RoamingRemoteItem>(), none).Push);
        Assert.Equal(new[] { k }, RoamingSync.Plan(none, new[] { R("command", "日报", "a") }, none).Pull);
        // 只有本机改了 → 传；只有服务端改了 → 拿；两边都改了 → 以服务端为准
        Assert.Equal(new[] { k }, RoamingSync.Plan(D((k, "b")), new[] { R("command", "日报", "a") }, D((k, "a"))).Push);
        Assert.Equal(new[] { k }, RoamingSync.Plan(D((k, "a")), new[] { R("command", "日报", "b") }, D((k, "a"))).Pull);
        Assert.Equal(new[] { k }, RoamingSync.Plan(D((k, "b")), new[] { R("command", "日报", "c") }, D((k, "a"))).Pull);
        // 一样的什么都不做
        Assert.True(RoamingSync.Plan(D((k, "a")), new[] { R("command", "日报", "a") }, none).Empty);
        // 本机删了、服务端还是上次那份 → 删服务端；另一台删了、本机没动过 → 删本机
        Assert.Equal(new[] { k }, RoamingSync.Plan(none, new[] { R("command", "日报", "a") }, D((k, "a"))).DeleteRemote);
        Assert.Equal(new[] { k }, RoamingSync.Plan(D((k, "a")), new[] { R("command", "日报", "", deleted: true) }, D((k, "a"))).DeleteLocal);
        // 另一台删了、本机却又改过 → 传回去（不丢员工刚改的）；本机删了、另一台又改过 → 拿下来
        Assert.Equal(new[] { k }, RoamingSync.Plan(D((k, "b")), new[] { R("command", "日报", "", deleted: true) }, D((k, "a"))).Push);
        Assert.Equal(new[] { k }, RoamingSync.Plan(none, new[] { R("command", "日报", "b") }, D((k, "a"))).Pull);
        // 墓碑、本机也没有：什么都不做
        Assert.True(RoamingSync.Plan(none, new[] { R("command", "日报", "", deleted: true) }, D((k, "a"))).Empty);
    }

    /// <summary>和服务端一样存：同一个 (kind, name) 一份，删除留墓碑，摘要是 SHA-256。可以设成关着。</summary>
    private sealed class FakeServer : IRoamingServer
    {
        public bool Enabled { get; set; } = true;
        public Dictionary<string, RoamingRemoteItem> Items { get; } = new();
        public int Puts { get; private set; }
        public Func<string, string, bool> Reject { get; set; } = (_, _) => false;

        public Task<RoamingState> GetRoamingAsync(CancellationToken ct) => Task.FromResult(Enabled
            ? new RoamingState { Enabled = true, Devices = new() { new() { Id = 2, MachineName = "LAPTOP" } },
                Items = Items.Values.Select(i => new RoamingRemoteItem { Kind = i.Kind, Name = i.Name, Data = i.Data, Digest = i.Digest, Deleted = i.Deleted }).ToList() }
            : new RoamingState());

        public Task PutRoamingAsync(string kind, string name, string data, CancellationToken ct)
        {
            if (Reject(kind, data))
            {
                throw new InvalidOperationException("拒收");
            }
            Puts++;
            Items[RoamingSync.Key(kind, name)] = new() { Kind = kind, Name = name, Data = data, Digest = RoamingSync.Digest(data) };
            return Task.CompletedTask;
        }

        public Task DeleteRoamingAsync(string kind, string name, CancellationToken ct)
        {
            if (Items.TryGetValue(RoamingSync.Key(kind, name), out var i))
            {
                i.Deleted = true;
                i.Data = "";
                i.Digest = "";
            }
            return Task.CompletedTask;
        }
    }

    private sealed record Machine(SlashCommandStore Commands, string Learned, RoamingSync Sync);

    private Machine Make(string name, FakeServer server)
    {
        var root = Path.Combine(_dir, name);
        var commands = new SlashCommandStore(Path.Combine(root, "commands.json"));
        var learned = Path.Combine(root, "learned");
        var sync = new RoamingSync(server, new IRoamingSource[] { new CommandRoamingSource(commands), new LearnedSkillRoamingSource(learned) },
            Path.Combine(root, "roaming-state.json"));
        return new Machine(commands, learned, sync);
    }

    private static void Learn(string learnedDir, string name, string body, string status = "candidate")
    {
        Directory.CreateDirectory(Path.Combine(learnedDir, name));
        File.WriteAllText(Path.Combine(learnedDir, name, "SKILL.md"),
            $"---\nname: {name}\ndescription: 月底对账\nsource: learned\nstatus: {status}\n---\n{body}\n");
    }

    [Fact]
    public async Task TwoComputersConvergeAndDeletionsFollow()
    {
        var server = new FakeServer();
        var desk = Make("desk", server);
        var lap = Make("lap", server);
        Assert.Null(desk.Commands.Save(new[] { new SlashCommand { Name = "日报", Template = "汇总今天的工作" } }));
        Learn(desk.Learned, "month-end", "先导出再汇总", status: "active");

        var first = await desk.Sync.SyncAsync(CancellationToken.None);
        Assert.True(first.Enabled);
        Assert.Equal(2, first.Uploaded);
        Assert.Equal(new[] { "LAPTOP" }, first.Devices);

        var got = await lap.Sync.SyncAsync(CancellationToken.None);
        Assert.Equal(2, got.Downloaded);
        Assert.Equal("汇总今天的工作", Assert.Single(lap.Commands.Load()).Template);
        var skill = File.ReadAllText(Path.Combine(lap.Learned, "month-end", "SKILL.md"));
        Assert.Contains("status: candidate", skill); // 在笔记本上从「试用中」开始
        Assert.Contains("先导出再汇总", skill);

        // 再同步几轮：状态不同（台式机已启用、笔记本试用中）也不会来回传
        var puts = server.Puts;
        for (var i = 0; i < 2; i++)
        {
            Assert.Equal(0, (await desk.Sync.SyncAsync(CancellationToken.None)).Uploaded);
            Assert.Equal(0, (await lap.Sync.SyncAsync(CancellationToken.None)).Uploaded);
        }
        Assert.Equal(puts, server.Puts);

        // 笔记本上改了 → 台式机拿到
        Assert.Null(lap.Commands.Save(new[] { new SlashCommand { Name = "日报", Template = "汇总今天的工作和明天的计划" } }));
        Assert.Equal(1, (await lap.Sync.SyncAsync(CancellationToken.None)).Uploaded);
        Assert.Equal(1, (await desk.Sync.SyncAsync(CancellationToken.None)).Downloaded);
        Assert.Equal("汇总今天的工作和明天的计划", Assert.Single(desk.Commands.Load()).Template);

        // 台式机删了 → 笔记本也删
        Assert.Null(desk.Commands.Save(Array.Empty<SlashCommand>()));
        Directory.Delete(Path.Combine(desk.Learned, "month-end"), true);
        Assert.Equal(2, (await desk.Sync.SyncAsync(CancellationToken.None)).Removed);
        Assert.Equal(2, (await lap.Sync.SyncAsync(CancellationToken.None)).Removed);
        Assert.Empty(lap.Commands.Load());
        Assert.False(Directory.Exists(Path.Combine(lap.Learned, "month-end")));
    }

    [Fact]
    public async Task ForeignContentIsCheckedLikeAMigrationPackage()
    {
        var server = new FakeServer();
        var lap = Make("lap", server);
        string Put(string kind, string name, string data)
        {
            server.Items[RoamingSync.Key(kind, name)] = new() { Kind = kind, Name = name, Data = data, Digest = RoamingSync.Digest(data) };
            return name;
        }
        Put("skill", "plain", System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { ["content"] = "---\nname: plain\n---\n普通技能" }));
        Put("skill", "../evil", System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string> { ["content"] = "---\nsource: learned\n---\nx" }));
        Put("command", "bad name", "{\"name\":\"bad name\",\"title\":\"\",\"description\":\"\",\"template\":\"x\"}");
        Put("command", "btw", "{\"name\":\"btw\",\"title\":\"\",\"description\":\"\",\"template\":\"x\"}"); // 自带的指令名
        Put("rules", "x", "{}"); // 本机不认得的类型：不碰

        var result = await lap.Sync.SyncAsync(CancellationToken.None);
        Assert.Equal(0, result.Downloaded);
        Assert.Equal(4, result.Failed);
        Assert.Empty(lap.Commands.Load());
        Assert.False(Directory.Exists(lap.Learned) && Directory.EnumerateDirectories(lap.Learned).Any());
        Assert.False(Directory.Exists(Path.Combine(_dir, "lap", "evil")));
    }

    [Fact]
    public async Task OffOrRejectedLeavesTheComputerAlone()
    {
        var server = new FakeServer { Enabled = false };
        var desk = Make("desk", server);
        Assert.Null(desk.Commands.Save(new[] { new SlashCommand { Name = "日报", Template = "x" } }));
        Assert.False((await desk.Sync.SyncAsync(CancellationToken.None)).Enabled);
        Assert.Empty(server.Items);

        // 服务端拒收：本机不动，下次再试
        server.Enabled = true;
        server.Reject = (kind, _) => kind == "command";
        var r = await desk.Sync.SyncAsync(CancellationToken.None);
        Assert.Equal(1, r.Failed);
        Assert.Single(desk.Commands.Load());
        server.Reject = (_, _) => false;
        Assert.Equal(1, (await desk.Sync.SyncAsync(CancellationToken.None)).Uploaded);
    }

    [Fact]
    public async Task FeatureOnlySyncsWhenTheSwitchIsOn()
    {
        var server = new FakeServer();
        var desk = Make("desk", server);
        Assert.Null(desk.Commands.Save(new[] { new SlashCommand { Name = "日报", Template = "x" } }));
        var on = false;
        var feature = new RoamingFeature(desk.Sync, () => on);
        await feature.SyncNowAsync(CancellationToken.None);
        Assert.Empty(server.Items);
        on = true;
        await feature.SyncNowAsync(CancellationToken.None);
        Assert.Single(server.Items);
    }

    [Fact]
    public void StatusLineIsIgnoredExactly()
    {
        var a = "---\nname: x\nsource: learned\nstatus: active\nversion: 2\n---\n正文\n";
        var b = "---\nname: x\nsource: learned\nversion: 2\nstatus: candidate\n---\n正文\n";
        Assert.Equal(LearnedSkillRoamingSource.StripStatus(a), LearnedSkillRoamingSource.StripStatus(b));
        Assert.DoesNotContain("status:", LearnedSkillRoamingSource.StripStatus(a));
        Assert.Equal("没有头", LearnedSkillRoamingSource.StripStatus("没有头"));
    }
}
