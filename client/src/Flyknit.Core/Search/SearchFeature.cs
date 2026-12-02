using Flyknit.Core.Hosting;
using Flyknit.Core.Storage;

namespace Flyknit.Core.Search;

/// <summary>
/// 搜索面板（Ctrl+K，参照 Claude 桌面端）：界面桥模块 search.conversations。
/// 在本机会话库里按标题和内容找，内容命中的带上那段话；项目、定时任务、操作这些在界面里就地过滤。
/// 只读，不经过服务端。
/// </summary>
public sealed class SearchFeature : IBridgeModule
{
    private readonly Func<ConversationStore> _store;

    public SearchFeature(Func<ConversationStore> store) => _store = store;

    public IReadOnlyCollection<string> Methods { get; } = new[] { "search.conversations" };

    public async Task<object?> HandleAsync(string method, BridgeArgs args, CancellationToken ct)
    {
        var query = args.Str("query").Trim();
        if (query.Length == 0)
        {
            return Array.Empty<object>();
        }
        if (query.Length > 200)
        {
            query = query[..200];
        }
        var limit = Math.Clamp(args.Int("limit") ?? 30, 1, 100);
        var hits = await Task.Run(() => _store().Search(query, limit), ct);
        return hits.Select(h => new
        {
            id = h.Conversation.Id,
            title = h.Conversation.Title,
            mode = ConversationStore.ModeToText(h.Conversation.Mode),
            workspace = h.Conversation.Workspace,
            expertId = h.Conversation.ExpertId,
            updatedAt = h.Conversation.UpdatedAt,
            snippet = h.Snippet,
        }).ToList();
    }
}
