using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace Flyknit.Core.Storage;

/// <summary>
/// 跨电脑同步的一个对话（docs/roaming.md「对话记录」）：标题这类少数字段 + 全部消息。
/// **不带**权限、工作区、模型、沙箱、长任务、运行状态、文件改动、用量统计（每台电脑自己定 / 自己算，安全相关的不跟着走）。
/// 嵌套的 JSON（工具调用、附件、产出）原样带字符串，两台电脑来回不重新序列化，摘要才稳定。
/// </summary>
public sealed class ChatSnapshot
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("title_source")] public string TitleSource { get; set; } = "auto";
    [JsonPropertyName("mode")] public string Mode { get; set; } = "agent";
    [JsonPropertyName("pinned")] public bool Pinned { get; set; }
    [JsonPropertyName("translate_from")] public string TranslateFrom { get; set; } = "auto";
    [JsonPropertyName("translate_to")] public string TranslateTo { get; set; } = "vi";
    [JsonPropertyName("expert_id")] public string? ExpertId { get; set; }
    [JsonPropertyName("summary")] public string? Summary { get; set; }
    [JsonPropertyName("summary_upto")] public string? SummaryUpto { get; set; }
    [JsonPropertyName("created_at")] public string CreatedAt { get; set; } = "";
    [JsonPropertyName("updated_at")] public string UpdatedAt { get; set; } = "";
    [JsonPropertyName("messages")] public List<ChatSnapshotMessage> Messages { get; set; } = new();
}

public sealed class ChatSnapshotMessage
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("role")] public string Role { get; set; } = "";
    [JsonPropertyName("content")] public string Content { get; set; } = "";
    [JsonPropertyName("reasoning")] public string? Reasoning { get; set; }
    [JsonPropertyName("tool_calls")] public string? ToolCalls { get; set; }
    [JsonPropertyName("tool_call_id")] public string? ToolCallId { get; set; }
    [JsonPropertyName("tool_name")] public string? ToolName { get; set; }
    [JsonPropertyName("attachments")] public string? Attachments { get; set; }
    [JsonPropertyName("created_at")] public string CreatedAt { get; set; } = "";
    [JsonPropertyName("feedback")] public long? Feedback { get; set; }
    [JsonPropertyName("model")] public string? Model { get; set; }
    [JsonPropertyName("prompt_tokens")] public long? PromptTokens { get; set; }
    [JsonPropertyName("completion_tokens")] public long? CompletionTokens { get; set; }
    [JsonPropertyName("outputs")] public string? Outputs { get; set; }
    [JsonPropertyName("turn_context")] public string? TurnContext { get; set; }
}

/// <summary>本机一个对话现在的样子（只用来判断「上次同步后本机改没改过」，不出本机）。</summary>
public sealed record ChatSyncMarker(string Marker, bool Deleted);

public sealed partial class ConversationStore
{
    /// <summary>工具输出、思考过程超过这么长就截短再同步（大段文件内容没必要每台电脑一份）。</summary>
    public const int SyncFieldLimit = 32 * 1024;
    public const string SyncTruncatedNote = "\n…（内容太长，跨电脑同步时截短了）";

    private static readonly JsonSerializerOptions SyncJson = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string SerializeSnapshot(ChatSnapshot snapshot) => JsonSerializer.Serialize(snapshot, SyncJson);

    public static ChatSnapshot? ParseSnapshot(string data)
    {
        try
        {
            return JsonSerializer.Deserialize<ChatSnapshot>(data, SyncJson);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 每个对话（含回收站里的）的「指纹」：标题等字段、消息条数、顺序、长度、评价、产出。任何一样变了指纹就变。
    /// 一条 SQL 算完，几百个对话也很快。
    /// </summary>
    public Dictionary<string, ChatSyncMarker> SyncMarkers()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT c.id, c.deleted_at IS NOT NULL,
                   c.title || '|' || c.title_source || '|' || c.mode || '|' || c.pinned || '|' || c.translate_from || '|' || c.translate_to
                     || '|' || COALESCE(c.expert_id, '') || '|' || COALESCE(c.summary_upto, '') || '|' || COALESCE(c.deleted_at, ''),
                   (SELECT COUNT(*) || ':' || COALESCE(SUM(LENGTH(m.content)), 0) || ':' || COALESCE(SUM(COALESCE(m.feedback, 0) + 2), 0)
                           || ':' || COALESCE(SUM(LENGTH(COALESCE(m.outputs, ''))), 0) || ':' || COALESCE(SUM(LENGTH(COALESCE(m.tool_calls, ''))), 0)
                    FROM messages m WHERE m.conversation_id = c.id),
                   (SELECT GROUP_CONCAT(id, ',') FROM (SELECT id FROM messages WHERE conversation_id = c.id ORDER BY seq))
            FROM conversations c
            """;
        using var r = cmd.ExecuteReader();
        var result = new Dictionary<string, ChatSyncMarker>(StringComparer.Ordinal);
        while (r.Read())
        {
            var raw = $"{r.GetString(2)}#{(r.IsDBNull(3) ? "" : r.GetString(3))}#{(r.IsDBNull(4) ? "" : r.GetString(4))}";
            result[r.GetString(0)] = new ChatSyncMarker(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))), r.GetInt64(1) != 0);
        }
        return result;
    }

    /// <summary>导出一个对话的快照（回收站里的不导出）。过长的工具输出、思考过程截短。</summary>
    public ChatSnapshot? ExportSnapshot(string id)
    {
        using var c = Open();
        ChatSnapshot snapshot;
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                SELECT id, title, title_source, mode, pinned, translate_from, translate_to, expert_id, summary, summary_upto, created_at, updated_at
                FROM conversations WHERE id = $id AND deleted_at IS NULL
                """;
            cmd.Parameters.AddWithValue("$id", id);
            using var r = cmd.ExecuteReader();
            if (!r.Read())
            {
                return null;
            }
            snapshot = new ChatSnapshot
            {
                Id = r.GetString(0),
                Title = r.GetString(1),
                TitleSource = r.GetString(2),
                Mode = r.GetString(3),
                Pinned = r.GetInt64(4) != 0,
                TranslateFrom = r.GetString(5),
                TranslateTo = r.GetString(6),
                ExpertId = r.IsDBNull(7) ? null : r.GetString(7),
                Summary = r.IsDBNull(8) ? null : r.GetString(8),
                SummaryUpto = r.IsDBNull(9) ? null : r.GetString(9),
                CreatedAt = r.GetString(10),
                UpdatedAt = r.GetString(11),
            };
        }
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = """
                SELECT id, role, content, reasoning, tool_calls, tool_call_id, tool_name, attachments, created_at, feedback,
                       model, prompt_tokens, completion_tokens, outputs, turn_context
                FROM messages WHERE conversation_id = $id ORDER BY seq
                """;
            cmd.Parameters.AddWithValue("$id", id);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var role = r.GetString(1);
                var content = r.GetString(2);
                snapshot.Messages.Add(new ChatSnapshotMessage
                {
                    Id = r.GetString(0),
                    Role = role,
                    // 员工说的话、AI 的回答原样；工具输出可能是整个文件，截短
                    Content = role == "tool" ? Shorten(content) : content,
                    Reasoning = r.IsDBNull(3) ? null : Shorten(r.GetString(3)),
                    ToolCalls = r.IsDBNull(4) ? null : r.GetString(4),
                    ToolCallId = r.IsDBNull(5) ? null : r.GetString(5),
                    ToolName = r.IsDBNull(6) ? null : r.GetString(6),
                    Attachments = r.IsDBNull(7) ? null : r.GetString(7),
                    CreatedAt = r.GetString(8),
                    Feedback = r.IsDBNull(9) ? null : r.GetInt64(9),
                    Model = r.IsDBNull(10) ? null : r.GetString(10),
                    PromptTokens = r.IsDBNull(11) ? null : r.GetInt64(11),
                    CompletionTokens = r.IsDBNull(12) ? null : r.GetInt64(12),
                    Outputs = r.IsDBNull(13) ? null : r.GetString(13),
                    TurnContext = r.IsDBNull(14) ? null : r.GetString(14),
                });
            }
        }
        return snapshot;
    }

    private static string Shorten(string text) =>
        text.Length > SyncFieldLimit && !text.EndsWith(SyncTruncatedNote, StringComparison.Ordinal) ? text[..SyncFieldLimit] + SyncTruncatedNote : text;

    /// <summary>
    /// 按另一台电脑同步来的快照改本机：没有就新建（权限用默认的「工作区内」、没有工作区）；有就改标题等字段、从回收站拿出来，
    /// 消息照快照来（快照里没有的删掉，有的按快照的顺序和内容写；本机自己的链路、文件改动记录不动）。
    /// </summary>
    public void ApplySnapshot(ChatSnapshot s)
    {
        if (string.IsNullOrWhiteSpace(s.Id) || s.Id.Length > 64)
        {
            throw new ArgumentException("对话 ID 不对");
        }
        using var c = Open();
        using var tx = c.BeginTransaction();
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO conversations (id, title, title_source, mode, pinned, translate_from, translate_to, expert_id, summary, summary_upto, created_at, updated_at, deleted_at)
                VALUES ($id, $title, $ts, $mode, $pinned, $from, $to, $expert, $summary, $upto, $created, $updated, NULL)
                ON CONFLICT(id) DO UPDATE SET
                    title = excluded.title, title_source = excluded.title_source, mode = excluded.mode, pinned = excluded.pinned,
                    translate_from = excluded.translate_from, translate_to = excluded.translate_to, expert_id = excluded.expert_id,
                    summary = excluded.summary, summary_upto = excluded.summary_upto, updated_at = excluded.updated_at, deleted_at = NULL
                """;
            cmd.Parameters.AddWithValue("$id", s.Id);
            cmd.Parameters.AddWithValue("$title", Trim(s.Title, 100));
            cmd.Parameters.AddWithValue("$ts", s.TitleSource is "manual" ? "manual" : "auto");
            cmd.Parameters.AddWithValue("$mode", ModeToText(TextToMode(s.Mode)));
            cmd.Parameters.AddWithValue("$pinned", s.Pinned ? 1 : 0);
            cmd.Parameters.AddWithValue("$from", s.TranslateFrom ?? "auto");
            cmd.Parameters.AddWithValue("$to", s.TranslateTo ?? "vi");
            cmd.Parameters.AddWithValue("$expert", (object?)s.ExpertId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$summary", (object?)s.Summary ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$upto", (object?)s.SummaryUpto ?? DBNull.Value);
            var now = DateTimeOffset.Now.ToString("O");
            cmd.Parameters.AddWithValue("$created", string.IsNullOrEmpty(s.CreatedAt) ? now : s.CreatedAt);
            cmd.Parameters.AddWithValue("$updated", string.IsNullOrEmpty(s.UpdatedAt) ? now : s.UpdatedAt);
            cmd.ExecuteNonQuery();
        }
        using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM messages WHERE conversation_id = $id AND id NOT IN (SELECT value FROM json_each($ids))";
            cmd.Parameters.AddWithValue("$id", s.Id);
            cmd.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(s.Messages.Select(m => m.Id)));
            cmd.ExecuteNonQuery();
        }
        var seq = 0;
        foreach (var m in s.Messages)
        {
            if (m.Role is not ("user" or "assistant" or "tool") || string.IsNullOrWhiteSpace(m.Id))
            {
                continue; // 系统提示词本来就不存；认不出的角色不写
            }
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO messages (id, conversation_id, seq, role, content, reasoning, tool_calls, tool_call_id, tool_name, attachments, created_at, feedback, model, prompt_tokens, completion_tokens, outputs, turn_context)
                VALUES ($id, $conv, $seq, $role, $content, $reasoning, $calls, $callId, $toolName, $attachments, $created, $feedback, $model, $pt, $ct, $outputs, $turnContext)
                ON CONFLICT(id) DO UPDATE SET
                    conversation_id = excluded.conversation_id, seq = excluded.seq, role = excluded.role, content = excluded.content,
                    reasoning = excluded.reasoning, tool_calls = excluded.tool_calls, tool_call_id = excluded.tool_call_id, tool_name = excluded.tool_name,
                    attachments = excluded.attachments, created_at = excluded.created_at, feedback = excluded.feedback, model = excluded.model,
                    prompt_tokens = excluded.prompt_tokens, completion_tokens = excluded.completion_tokens, outputs = excluded.outputs,
                    turn_context = excluded.turn_context
                """;
            cmd.Parameters.AddWithValue("$id", m.Id);
            cmd.Parameters.AddWithValue("$conv", s.Id);
            cmd.Parameters.AddWithValue("$seq", ++seq);
            cmd.Parameters.AddWithValue("$role", m.Role);
            cmd.Parameters.AddWithValue("$content", m.Content ?? "");
            cmd.Parameters.AddWithValue("$reasoning", (object?)m.Reasoning ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$calls", (object?)m.ToolCalls ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$callId", (object?)m.ToolCallId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$toolName", (object?)m.ToolName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$attachments", (object?)m.Attachments ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$created", string.IsNullOrEmpty(m.CreatedAt) ? DateTimeOffset.Now.ToString("O") : m.CreatedAt);
            cmd.Parameters.AddWithValue("$feedback", (object?)m.Feedback ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$model", (object?)m.Model ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$pt", (object?)m.PromptTokens ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ct", (object?)m.CompletionTokens ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$outputs", (object?)m.Outputs ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$turnContext", (object?)m.TurnContext ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>另一台电脑把这个对话放进了回收站：本机也放进回收站（30 天内能恢复），不彻底删。</summary>
    public void TrashFromSync(string id)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE conversations SET deleted_at = $now WHERE id = $id AND deleted_at IS NULL";
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.Now.ToString("O"));
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }
}
