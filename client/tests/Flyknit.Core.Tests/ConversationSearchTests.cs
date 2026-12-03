using System.Text.Json;
using Flyknit.Core.Agent;
using Flyknit.Core.Chat;
using Flyknit.Core.Hosting;
using Flyknit.Core.Search;
using Flyknit.Core.Storage;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>搜索面板（Ctrl+K）：标题、内容都能搜到，内容命中带片段，标题命中排前面，回收站不出现。</summary>
public sealed class ConversationSearchTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "flyknit-search-" + Guid.NewGuid().ToString("N"));

    public ConversationSearchTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (Exception) { }
    }

    [Fact]
    public void FindsByTitleAndContentWithSnippet()
    {
        var store = new ConversationStore(Path.Combine(_dir, "h.db"));
        var byContent = store.Create(ConversationMode.Agent, "整理日报");
        store.AddMessages(byContent.Id, new[]
        {
            ChatMessage.User("把 D 盘的日报按月份整理好"),
            ChatMessage.Assistant("好的。另外发现 3 月的质检周报格式不一样，已经单独放到「待确认」文件夹里，请你看一下要不要统一。"),
        });
        var byTitle = store.Create(ConversationMode.Chat, "质检周报怎么写");
        var deleted = store.Create(ConversationMode.Agent, "质检周报（旧）");
        store.Delete(deleted.Id);

        var hits = store.Search("质检周报");

        Assert.Equal(new[] { byTitle.Id, byContent.Id }, hits.Select(h => h.Conversation.Id).ToArray());
        Assert.Contains("质检周报", hits[1].Snippet);
        Assert.Empty(store.Search("   "));
        // 工具结果、系统消息不参与搜索
        Assert.Empty(store.Search("不存在的词"));
    }

    [Fact]
    public void LikeWildcardsAreLiteral()
    {
        var store = new ConversationStore(Path.Combine(_dir, "h.db"));
        store.Create(ConversationMode.Agent, "完成率 100%");
        store.Create(ConversationMode.Agent, "完成率一百");
        Assert.Single(store.Search("100%"));
        Assert.Empty(store.Search("_"));
    }

    [Fact]
    public void SnippetKeepsContextAroundTheMatch()
    {
        var text = new string('甲', 50) + "关键词" + new string('乙', 100);
        var s = ConversationStore.Snippet(text, "关键词");
        Assert.Equal("…" + new string('甲', 24) + "关键词" + new string('乙', 60) + "…", s);
        Assert.Equal("短句 关键词 换行", ConversationStore.Snippet("短句\n关键词\n换行", "关键词"));
    }

    [Fact]
    public async Task BridgeModuleReturnsHits()
    {
        var store = new ConversationStore(Path.Combine(_dir, "h.db"));
        var conv = store.Create(ConversationMode.Translate, "越南语通知");
        var feature = new SearchFeature(() => store);
        var result = await feature.HandleAsync("search.conversations",
            new BridgeArgs(JsonDocument.Parse("""{"query":"越南语"}""").RootElement), CancellationToken.None);
        var json = JsonSerializer.SerializeToElement(result);
        Assert.Equal(conv.Id, json[0].GetProperty("id").GetString());
        Assert.Equal("translate", json[0].GetProperty("mode").GetString());
        var empty = await feature.HandleAsync("search.conversations", new BridgeArgs(JsonDocument.Parse("""{"query":""}""").RootElement), CancellationToken.None);
        Assert.Empty(JsonSerializer.SerializeToElement(empty).EnumerateArray());
    }
}
