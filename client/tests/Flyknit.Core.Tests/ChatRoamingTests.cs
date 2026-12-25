using System.Security.Cryptography;
using System.Text;
using Flyknit.Core.Agent;
using Flyknit.Core.Chat;
using Flyknit.Core.Roaming;
using Flyknit.Core.Security;
using Flyknit.Core.Storage;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>跨电脑同步第三期：对话记录（docs/roaming.md「对话记录」）。两台电脑各一个本机库 + 一个和服务端一样带 base 检查的假服务端。</summary>
public class ChatRoamingTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("flyknit-chat-roaming").FullName;

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, true);
    }

    /// <summary>和服务端一样：一个对话一份，删除留墓碑，写回 base 对不上就冲突。</summary>
    private sealed class FakeServer : IChatRoamingServer
    {
        public bool Enabled { get; set; } = true;
        public Dictionary<string, (string Data, string Digest, bool Deleted)> Chats { get; } = new();
        public int Puts { get; private set; }

        public Task<ChatIndex> GetChatIndexAsync(CancellationToken ct) => Task.FromResult(Enabled
            ? new ChatIndex { Enabled = true, Items = Chats.Select(kv => new ChatIndexItem { Id = kv.Key, Digest = kv.Value.Digest, Deleted = kv.Value.Deleted }).ToList() }
            : new ChatIndex());

        public Task<(string Data, bool Deleted)?> GetChatAsync(string id, CancellationToken ct) =>
            Task.FromResult<(string, bool)?>(Chats.TryGetValue(id, out var c) ? (c.Data, c.Deleted) : null);

        public Task<string> PutChatAsync(string id, string data, string baseDigest, CancellationToken ct)
        {
            var current = Chats.TryGetValue(id, out var c) && !c.Deleted ? c.Digest : "";
            if (current != baseDigest)
            {
                throw new ChatConflictException();
            }
            var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(data))).ToLowerInvariant();
            Chats[id] = (data, digest, false);
            Puts++;
            return Task.FromResult(digest);
        }

        public Task DeleteChatAsync(string id, CancellationToken ct)
        {
            if (Chats.ContainsKey(id))
            {
                Chats[id] = ("", "", true);
            }
            return Task.CompletedTask;
        }
    }

    private ConversationStore NewStore(string name) => new(Path.Combine(_dir, name + ".db"));

    private ChatRoamingSync Sync(FakeServer server, ConversationStore store, string name, Func<string, bool>? busy = null) =>
        new(server, store, Path.Combine(_dir, name + "-chat-state.json"), busy);

    private static void Say(ConversationStore store, string id, params (ChatRole Role, string Text)[] messages) =>
        store.AddMessages(id, messages.Select(m => new ChatMessage { Role = m.Role, Content = m.Text }));

    private static string[] Texts(ConversationStore store, string id) => store.GetMessages(id).Select(m => m.Content).ToArray();

    [Fact]
    public async Task ConversationsFollowThePersonWithoutSecuritySettings()
    {
        var server = new FakeServer();
        var desk = NewStore("desk");
        var laptop = NewStore("laptop");
        var conv = desk.Create(ConversationMode.Agent, "月报", workspace: @"D:\报表", permission: PermissionMode.Full);
        desk.SetPinned(conv.Id, true);
        Say(desk, conv.Id, (ChatRole.User, "整理九月日报"), (ChatRole.Assistant, "好的，已经整理好了"));
        var syncDesk = Sync(server, desk, "desk");
        var syncLaptop = Sync(server, laptop, "laptop");

        var up = await syncDesk.SyncAsync(default);
        Assert.Equal(1, up.Uploaded);
        var down = await syncLaptop.SyncAsync(default);
        Assert.Equal(1, down.Downloaded);
        Assert.Equal(new[] { conv.Id }, down.Changed);

        var got = laptop.Get(conv.Id)!;
        Assert.Equal("月报", got.Title);
        Assert.True(got.Pinned);
        Assert.Equal(new[] { "整理九月日报", "好的，已经整理好了" }, Texts(laptop, conv.Id));
        // 权限、工作区不跟着对话走：另一台电脑上是默认的「工作区内」、没有工作区
        Assert.Equal(PermissionMode.Workspace, got.Permission);
        Assert.Null(got.Workspace);

        // 来回再同步：什么都不传、不拿
        foreach (var s in new[] { syncDesk, syncLaptop, syncDesk })
        {
            var again = await s.SyncAsync(default);
            Assert.Equal(0, again.Uploaded + again.Downloaded + again.Removed + again.Failed);
        }
    }

    [Fact]
    public async Task BothComputersContinuingKeepsEveryMessage()
    {
        var server = new FakeServer();
        var desk = NewStore("desk");
        var laptop = NewStore("laptop");
        var conv = desk.Create(ConversationMode.Chat, "问答");
        Say(desk, conv.Id, (ChatRole.User, "第一句"));
        var syncDesk = Sync(server, desk, "desk");
        var syncLaptop = Sync(server, laptop, "laptop");
        await syncDesk.SyncAsync(default);
        await syncLaptop.SyncAsync(default);

        // 两台电脑都接着聊了（还没同步）
        Say(desk, conv.Id, (ChatRole.User, "台式机上问的"), (ChatRole.Assistant, "台式机上的回答"));
        Say(laptop, conv.Id, (ChatRole.User, "笔记本上问的"));
        await syncDesk.SyncAsync(default);
        var merged = await syncLaptop.SyncAsync(default);
        Assert.Equal(0, merged.Failed);
        await syncDesk.SyncAsync(default);

        var expected = new[] { "第一句", "台式机上问的", "台式机上的回答", "笔记本上问的" };
        Assert.Equal(expected, Texts(laptop, conv.Id));
        Assert.Equal(expected, Texts(desk, conv.Id));
        // 合并完不再来回
        Assert.Equal(0, (await syncLaptop.SyncAsync(default)).Uploaded);
        Assert.Equal(0, (await syncDesk.SyncAsync(default)).Downloaded);
    }

    [Fact]
    public async Task TrashFollowsButIsNotPurgedAndEditsWinOverDeletes()
    {
        var server = new FakeServer();
        var desk = NewStore("desk");
        var laptop = NewStore("laptop");
        var conv = desk.Create(ConversationMode.Agent, "旧对话");
        Say(desk, conv.Id, (ChatRole.User, "你好"));
        var syncDesk = Sync(server, desk, "desk");
        var syncLaptop = Sync(server, laptop, "laptop");
        await syncDesk.SyncAsync(default);
        await syncLaptop.SyncAsync(default);

        // 笔记本放进回收站：台式机也放进回收站（还能恢复），不彻底删
        laptop.Delete(conv.Id);
        Assert.Equal(1, (await syncLaptop.SyncAsync(default)).Removed);
        Assert.True(server.Chats[conv.Id].Deleted);
        await syncDesk.SyncAsync(default);
        Assert.NotNull(desk.Get(conv.Id)!.DeletedAt);
        Assert.Single(desk.GetMessages(conv.Id));

        // 台式机恢复并接着聊：笔记本那边也回来了
        desk.Restore(conv.Id);
        Say(desk, conv.Id, (ChatRole.User, "还要用"));
        Assert.Equal(1, (await syncDesk.SyncAsync(default)).Uploaded);
        await syncLaptop.SyncAsync(default);
        Assert.Null(laptop.Get(conv.Id)!.DeletedAt);
        Assert.Equal(new[] { "你好", "还要用" }, Texts(laptop, conv.Id));
    }

    [Fact]
    public async Task RunningConversationsLongToolOutputsAndBatches()
    {
        var server = new FakeServer();
        var desk = NewStore("desk");
        var running = desk.Create(ConversationMode.Agent, "正在跑");
        Say(desk, running.Id, (ChatRole.User, "跑一下"));
        var big = desk.Create(ConversationMode.Agent, "大文件");
        desk.AddMessages(big.Id, new[]
        {
            new ChatMessage { Role = ChatRole.User, Content = "读一下" },
            new ChatMessage { Role = ChatRole.Tool, Content = new string('x', ConversationStore.SyncFieldLimit + 500), ToolCallId = "c1", ToolName = "read_file" },
        });
        for (var i = 0; i < ChatRoamingSync.Batch + 3; i++)
        {
            Say(desk, desk.Create(ConversationMode.Chat, $"对话{i}").Id, (ChatRole.User, $"第 {i} 个"));
        }

        var sync = Sync(server, desk, "desk", busy: id => id == running.Id);
        var first = await sync.SyncAsync(default);
        Assert.True(first.More);
        Assert.Equal(ChatRoamingSync.Batch, first.Uploaded);
        while ((await sync.SyncAsync(default)).More)
        {
        }
        // 正在跑的不碰；过长的工具输出截短再传
        Assert.False(server.Chats.ContainsKey(running.Id));
        var snapshot = ConversationStore.ParseSnapshot(server.Chats[big.Id].Data)!;
        var tool = snapshot.Messages.Single(m => m.Role == "tool");
        Assert.EndsWith(ConversationStore.SyncTruncatedNote, tool.Content);
        Assert.True(tool.Content.Length < ConversationStore.SyncFieldLimit + 100);
        Assert.Equal(ChatRoamingSync.Batch + 4, server.Chats.Count);
    }

    [Fact]
    public async Task NothingHappensWhenTheServerSaysNo()
    {
        var server = new FakeServer { Enabled = false };
        var desk = NewStore("desk");
        Say(desk, desk.Create(ConversationMode.Chat, "x").Id, (ChatRole.User, "你好"));
        var result = await Sync(server, desk, "desk").SyncAsync(default);
        Assert.False(result.Enabled);
        Assert.Equal(0, server.Puts);
    }

    [Fact]
    public async Task EmployeeCanOptOutAndItControlsTheSwitch()
    {
        var server = new FakeServer();
        var desk = NewStore("desk");
        Say(desk, desk.Create(ConversationMode.Chat, "x").Id, (ChatRole.User, "你好"));
        var itAllows = false;
        var feature = new RoamingFeature(
            new RoamingSync(new NoAssets(), Array.Empty<IRoamingSource>(), Path.Combine(_dir, "assets.json")),
            () => true, null, Path.Combine(_dir, "choice.json"),
            Sync(server, desk, "desk"), () => itAllows);

        await feature.SyncNowAsync(default);
        Assert.Empty(server.Chats); // IT 没打开
        itAllows = true;
        Assert.True(feature.ChatsOn); // IT 打开后默认同步
        feature.ChooseChats(false);
        await feature.SyncNowAsync(default);
        Assert.Empty(server.Chats); // 员工取消了
        await feature.HandleAsync("roaming.chats", new Flyknit.Core.Hosting.BridgeArgs(System.Text.Json.JsonDocument.Parse("{\"on\":true}").RootElement), default);
        Assert.Single(server.Chats);
        // 两个选择互不影响
        feature.ChooseMemory(true);
        Assert.True(feature.ChatsChosen);
    }

    private sealed class NoAssets : IRoamingServer
    {
        public Task<RoamingState> GetRoamingAsync(CancellationToken ct) => Task.FromResult(new RoamingState { Enabled = true });
        public Task PutRoamingAsync(string kind, string name, string data, CancellationToken ct) => Task.CompletedTask;
        public Task DeleteRoamingAsync(string kind, string name, CancellationToken ct) => Task.CompletedTask;
    }
}
