using System.Text.Json;
using Flyknit.Core.Agent;
using Flyknit.Core.Chat;
using Microsoft.Data.Sqlite;

namespace Flyknit.Core.Storage;

public sealed class Conversation
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "";

    /// <summary>auto：AI 生成；manual：用户改过，不再自动覆盖。</summary>
    public string TitleSource { get; set; } = "auto";

    public ConversationMode Mode { get; set; } = ConversationMode.Agent;
    public bool Pinned { get; set; }
    public string TranslateFrom { get; set; } = "auto";
    public string TranslateTo { get; set; } = "vi";

    /// <summary>用户为该会话选择的模型（服务端模型 ID），为空表示自动。</summary>
    public int? ModelId { get; set; }

    /// <summary>办事模式的工作区目录，为空时使用默认工作区。</summary>
    public string? Workspace { get; set; }

    public Security.PermissionMode Permission { get; set; } = Security.PermissionMode.Workspace;

    /// <summary>较早对话的压缩摘要，以及它覆盖到的最后一条消息 ID。</summary>
    public string? Summary { get; set; }
    public string? SummaryUpto { get; set; }

    /// <summary>update_plan 写下的任务计划（JSON），跟着对话保存：下一轮、压缩之后都还在。</summary>
    public string? Plan { get; set; }

    /// <summary>呼叫的专家（服务端专家 ID）。为空是普通助手。创建时定下，之后不变。</summary>
    public string? ExpertId { get; set; }

    /// <summary>团队任务的团队 ID（docs/team-mode.md）。为空是普通对话。创建时定下，之后不变。</summary>
    public string? TeamId { get; set; }

    /// <summary>侧栏「手动排序」时的位置（小的在前）。为空表示没拖过，排在拖过的前面、按更新时间。</summary>
    public double? SortOrder { get; set; }

    /// <summary>长任务模式：步数上限放宽，到上限时自动接着做而不是停下来等人说「继续」。</summary>
    public bool LongMode { get; set; }

    /// <summary>沙箱任务：这个对话的开发工作在本机 Docker 的一次性容器里做（见 Sandbox/DockerSandbox）。</summary>
    public bool Sandbox { get; set; }

    /// <summary>这个对话的任务开始运行的时间；结束时清掉。程序启动时还有值，说明上次没跑完就被关了。</summary>
    public DateTimeOffset? RunStartedAt { get; set; }

    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.Now;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;
    public DateTimeOffset? DeletedAt { get; set; }
    public int MessageCount { get; set; }
}

/// <summary>一轮任务对文件的一次改动。TurnId 是引起这一轮的那条用户消息的 ID。</summary>
public sealed record StoredFileChange(long Id, string TurnId, Tools.FileChange Change, DateTimeOffset At, DateTimeOffset? RevertedAt);

/// <summary>最近跑完的一轮办事任务（任务中心「最近完成」用）。</summary>
public sealed record RecentRun(string ConversationId, string Title, string StopReason, int Steps, int ToolCalls, DateTimeOffset FinishedAt);

/// <summary>上次没跑完就被关掉（程序退出、崩溃、电脑重启）的任务。</summary>
/// <param name="Origin">ui 员工在界面上发起 / remote 钉钉、企业微信、手机 / headless 定时任务、后台指令。</param>
/// <param name="Stage">断点里记的当前阶段（计划里进行中的那一步），没有为空。</param>
public sealed record InterruptedRun(string ConversationId, string Title, DateTimeOffset StartedAt, string Origin, string Stage = "");

/// <summary>一条安全记录：被阻止的危险命令，或用户放行过的操作。</summary>
public sealed class SecurityEvent
{
    public long Id { get; set; }
    public string ConversationId { get; set; } = "";
    public string ConversationTitle { get; set; } = "";

    /// <summary>发生在哪种模式：agent / chat / translate。</summary>
    public string Scene { get; set; } = "";

    public string Tool { get; set; } = "";

    /// <summary>命令原文或操作对象。</summary>
    public string Detail { get; set; } = "";

    /// <summary>blocked 阻止 / approved 用户放行 / remembered 记住后自动放行 / rejected 用户拒绝。</summary>
    public string Decision { get; set; } = "";

    public string Reason { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
}

/// <summary>会话与消息的本地存储（SQLite）。删除为软删除，回收站保留 30 天。</summary>
/// <summary>一轮办事任务的结果（只有数字）。</summary>
public sealed record RunStatsRecord(string MessageId, string ConversationId, string StopReason, int Steps, int ToolCalls,
    int OutputProblems, int OutputProblemsAtEnd, bool PlanGuidance, bool VerifyOutputs, bool PlanNudged, DateTimeOffset? At = null,
    long PromptTokens = 0, long CompletionTokens = 0, int Replans = 0, int GuardNudges = 0, bool BudgetByTokens = false);

/// <summary>一组办事任务的效果（「用了记忆」或「没用」的那一组），见 <see cref="ConversationStore.MemoryEffect"/>。</summary>
public sealed record RunGroupStats(int Runs, int Completed, int Disliked, double AvgSteps, long AvgTokens)
{
    public double CompletionRate => Runs == 0 ? 0 : Math.Round((double)Completed / Runs, 2);
    public double DislikeRate => Runs == 0 ? 0 : Math.Round((double)Disliked / Runs, 2);
}

/// <summary>用了长期记忆的任务和没用的比一比。是观察数据、不是随机对照：两组的任务本身可能就不一样。</summary>
public sealed record MemoryEffectStats(int Days, RunGroupStats WithMemory, RunGroupStats WithoutMemory);

/// <summary>任务效果统计，见 <see cref="ConversationStore.RunStats"/>。</summary>
public sealed record RunStatsSummary(int Days, int Runs, int Completed, int Paused, int Cancelled, int Errors, double AvgSteps,
    int Disliked, int Liked, int RunsWithOutputProblems, int RunsWithProblemsAtEnd, int PlanNudges,
    long AvgTokens = 0, long MaxTokens = 0, int BudgetStops = 0, int StuckStops = 0, int RunsWithGuardNudges = 0,
    int BudgetTokenStops = 0, int BudgetStalledStops = 0)
{
    // BudgetStops = BudgetTokenStops + BudgetStalledStops + 老版本记下的（分不清是哪种）
    public double CompletionRate => Runs == 0 ? 0 : Math.Round((double)Completed / Runs, 2);
}

public sealed partial class ConversationStore : Experts.Delegation.ISubtaskStore
{
    public static readonly TimeSpan TrashRetention = TimeSpan.FromDays(30);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _connectionString;

    public ConversationStore(string databasePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);
        // 不使用共享缓存：多线程同时读写时共享缓存会出现表锁等待；WAL 模式本身支持并发读写
        _connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath, DefaultTimeout = 5 }.ToString();
        Migrate();
    }

    /// <summary>定时任务与会话共用同一个数据库文件。</summary>
    public Scheduling.ScheduledTaskStore Schedules => _schedules ??= new Scheduling.ScheduledTaskStore(Open);

    private Security.TaskGrantStore? _grants;

    public Security.TaskGrantStore Grants => _grants ??= new Security.TaskGrantStore(Open);

    private Git.PrWatchStore? _prWatches;

    /// <summary>盯着的 PR。</summary>
    public Git.PrWatchStore PrWatches => _prWatches ??= new Git.PrWatchStore(Open);

    private Git.WorktreeStore? _worktrees;

    /// <summary>拆分子任务的独立工作副本登记（docs/c4-parallel-writes.md）。</summary>
    public Git.WorktreeStore Worktrees => _worktrees ??= new Git.WorktreeStore(Open);

    private Flyknit.Core.Tasks.TaskStore? _tasks;
    private Flyknit.Core.Tasks.ThreadSubscriptionStore? _subscriptions;

    /// <summary>任务账本（VNext 第 1 期，docs/c1-unified-tasks.md）。</summary>
    public Flyknit.Core.Tasks.TaskStore Tasks => _tasks ??= new Flyknit.Core.Tasks.TaskStore(Open);

    /// <summary>对话订阅的外部事件（盯着的 PR）。</summary>
    public Flyknit.Core.Tasks.ThreadSubscriptionStore Subscriptions => _subscriptions ??= new Flyknit.Core.Tasks.ThreadSubscriptionStore(Open);

    private Scheduling.ScheduledTaskStore? _schedules;

    /// <summary>
    /// 功能模块自己的表用的连接（docs/extension-architecture.md）：和会话同一个库；表名带功能前缀，
    /// 表由模块自己建、迁移只加不删。拿到的连接用完要释放。
    /// </summary>
    public Func<SqliteConnection> ConnectionFactory => Open;

    private SqliteConnection Open()
    {
        var c = new SqliteConnection(_connectionString);
        c.Open();
        using var pragma = c.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON; PRAGMA journal_mode = WAL;";
        pragma.ExecuteNonQuery();
        return c;
    }

    private void Migrate()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS conversations (
                id TEXT PRIMARY KEY,
                title TEXT NOT NULL DEFAULT '',
                title_source TEXT NOT NULL DEFAULT 'auto',
                mode TEXT NOT NULL DEFAULT 'agent',
                pinned INTEGER NOT NULL DEFAULT 0,
                translate_from TEXT NOT NULL DEFAULT 'auto',
                translate_to TEXT NOT NULL DEFAULT 'vi',
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                deleted_at TEXT NULL
            );
            CREATE TABLE IF NOT EXISTS messages (
                id TEXT PRIMARY KEY,
                conversation_id TEXT NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
                seq INTEGER NOT NULL,
                role TEXT NOT NULL,
                content TEXT NOT NULL DEFAULT '',
                reasoning TEXT NULL,
                tool_calls TEXT NULL,
                tool_call_id TEXT NULL,
                tool_name TEXT NULL,
                attachments TEXT NULL,
                created_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_messages_conv ON messages(conversation_id, seq);
            CREATE INDEX IF NOT EXISTS ix_conv_updated ON conversations(updated_at);
            """;
        cmd.ExecuteNonQuery();

        // v0.2：会话记录所选模型；v0.3：工作区、权限、回答评价
        AddColumn(c, "conversations", "model_id", "INTEGER NULL");
        AddColumn(c, "conversations", "workspace", "TEXT NULL");
        AddColumn(c, "conversations", "permission", "TEXT NOT NULL DEFAULT 'workspace'");
        AddColumn(c, "messages", "feedback", "INTEGER NULL");
        // v0.4：上下文压缩摘要、模型与 token 用量
        AddColumn(c, "conversations", "summary", "TEXT NULL");
        AddColumn(c, "conversations", "summary_upto", "TEXT NULL");
        AddColumn(c, "conversations", "plan", "TEXT NULL");
        AddColumn(c, "conversations", "expert_id", "TEXT NULL");
        AddColumn(c, "conversations", "sort_order", "REAL NULL");
        // 「会话信息」面板：最近一次回答时上下文的用量拆分（JSON）
        AddColumn(c, "conversations", "context_usage", "TEXT NULL");
        AddColumn(c, "messages", "model", "TEXT NULL");
        AddColumn(c, "messages", "prompt_tokens", "INTEGER NULL");
        AddColumn(c, "messages", "completion_tokens", "INTEGER NULL");
        AddColumn(c, "messages", "outputs", "TEXT NULL");
        AddColumn(c, "messages", "trace", "TEXT NULL");
        AddColumn(c, "messages", "turn_context", "TEXT NULL");
        // v0.9：每一轮任务对文件的改动（改了哪些、能不能还原）
        using (var fc = c.CreateCommand())
        {
            fc.CommandText = """
                CREATE TABLE IF NOT EXISTS file_changes (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    conversation_id TEXT NOT NULL,
                    turn_id TEXT NOT NULL,
                    path TEXT NOT NULL,
                    kind TEXT NOT NULL,
                    backup TEXT NULL,
                    empty_before INTEGER NOT NULL DEFAULT 0,
                    source TEXT NOT NULL DEFAULT '',
                    created_at TEXT NOT NULL,
                    reverted_at TEXT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_file_changes_conv ON file_changes(conversation_id, id);
                """;
            fc.ExecuteNonQuery();
        }

        // v0.8：长任务——运行状态（中断后能接着做）、长任务模式
        AddColumn(c, "conversations", "run_started_at", "TEXT NULL");
        AddColumn(c, "conversations", "run_origin", "TEXT NULL");
        AddColumn(c, "conversations", "long_mode", "INTEGER NOT NULL DEFAULT 0");
        // v0.12：沙箱任务（这个对话的开发工作在 Docker 容器里做）
        AddColumn(c, "conversations", "sandbox", "INTEGER NOT NULL DEFAULT 0");
        // 团队任务的团队 ID（docs/team-mode.md）；老对话为空 = 普通对话
        AddColumn(c, "conversations", "team_id", "TEXT NULL");
        // v0.11：运行中的断点（RunCheckpoint JSON：阶段、计划、计数、最后一个调用），任务结束时清掉
        AddColumn(c, "conversations", "run_state", "TEXT NULL");

        // v0.5：安全记录（危险命令拦截与放行）
        using var sec = c.CreateCommand();
        sec.CommandText = """
            CREATE TABLE IF NOT EXISTS security_events (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                conversation_id TEXT NOT NULL DEFAULT '',
                scene TEXT NOT NULL DEFAULT '',
                tool TEXT NOT NULL DEFAULT '',
                detail TEXT NOT NULL DEFAULT '',
                decision TEXT NOT NULL DEFAULT '',
                reason TEXT NOT NULL DEFAULT '',
                created_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_security_created ON security_events(created_at);
            """;
        sec.ExecuteNonQuery();

        // v0.6：定时任务
        Scheduling.ScheduledTaskStore.Migrate(c);
        // 任务授权记录（远程 / 定时 / 事件任务的「谁让做、做到哪」，只插入）
        Security.TaskGrantStore.Migrate(c);
        // 盯着的 PR（定时查 CI、冲突、评审）
        Git.PrWatchStore.Migrate(c);
        Git.WorktreeStore.Migrate(c);
        // VNext 第 1 期：任务、运行记录、对话订阅（只加表）
        Flyknit.Core.Tasks.TaskStore.Migrate(c);
        Flyknit.Core.Tasks.ThreadSubscriptionStore.Migrate(c);

        // v0.7：每轮任务的结果（任务效果统计：完成率、步数、产出文件问题，打开/关闭规划提醒和产出检查前后对比用）
        using var runs = c.CreateCommand();
        runs.CommandText = """
            CREATE TABLE IF NOT EXISTS run_stats (
                message_id TEXT PRIMARY KEY,
                conversation_id TEXT NOT NULL,
                stop_reason TEXT NOT NULL,
                steps INTEGER NOT NULL,
                tool_calls INTEGER NOT NULL,
                output_problems INTEGER NOT NULL DEFAULT 0,
                output_problems_at_end INTEGER NOT NULL DEFAULT 0,
                plan_guidance INTEGER NOT NULL DEFAULT 0,
                verify_outputs INTEGER NOT NULL DEFAULT 0,
                plan_nudged INTEGER NOT NULL DEFAULT 0,
                created_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_run_stats_created ON run_stats(created_at);
            """;
        runs.ExecuteNonQuery();
        // v0.9：每轮用了多少 token、改了几次计划、空转/预算提醒了几次——优化 token 用量前后对比用
        AddColumn(c, "run_stats", "prompt_tokens", "INTEGER NOT NULL DEFAULT 0");
        // 「预算」停下的是 token 用完（1）还是连续几轮没进展（0）；-1 = 加这一列之前记的，分不清（审计 R-06）
        AddColumn(c, "run_stats", "budget_by_tokens", "INTEGER NOT NULL DEFAULT -1");
        AddColumn(c, "run_stats", "completion_tokens", "INTEGER NOT NULL DEFAULT 0");
        AddColumn(c, "run_stats", "replans", "INTEGER NOT NULL DEFAULT 0");
        AddColumn(c, "run_stats", "guard_nudges", "INTEGER NOT NULL DEFAULT 0");

        // v0.10：派遣专家的子任务。整份记录存成 JSON，查询要用的几列单独存；执行记录另存一列，列表时不读。
        // 跟着对话删除（本机的对话数据）；服务端另有一份派遣记录，按审计保留期保存
        using var subtasks = c.CreateCommand();
        subtasks.CommandText = """
            CREATE TABLE IF NOT EXISTS subtasks (
                id TEXT PRIMARY KEY,
                conversation_id TEXT NOT NULL REFERENCES conversations(id) ON DELETE CASCADE,
                run_id TEXT NOT NULL,
                call_id TEXT NOT NULL,
                expert_id TEXT NOT NULL,
                expert_version INTEGER NOT NULL,
                status TEXT NOT NULL,
                record_json TEXT NOT NULL,
                trace_json TEXT NULL,
                started_at TEXT NOT NULL,
                finished_at TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_subtasks_conversation ON subtasks(conversation_id, started_at);
            CREATE INDEX IF NOT EXISTS ix_subtasks_status ON subtasks(status);
            """;
        subtasks.ExecuteNonQuery();
    }

    // ---------- 子任务（派遣专家） ----------

    private static readonly System.Text.Json.JsonSerializerOptions SubtaskJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>新建或更新一个子任务。终态的记录不会被改回非终态（迟到的保存不会让结束的任务「复活」）。</summary>
    public void SaveSubtask(Experts.Delegation.SubtaskRecord record)
    {
        var trace = record.Trace;
        record.Trace = null;
        string json;
        try
        {
            json = System.Text.Json.JsonSerializer.Serialize(record, SubtaskJson);
        }
        finally
        {
            record.Trace = trace;
        }
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO subtasks(id, conversation_id, run_id, call_id, expert_id, expert_version, status, record_json, trace_json, started_at, finished_at)
            VALUES ($id, $c, $run, $call, $e, $v, $st, $json, $trace, $start, $end)
            ON CONFLICT(id) DO UPDATE SET status = $st, record_json = $json,
                trace_json = COALESCE($trace, trace_json), finished_at = $end
            WHERE subtasks.status NOT IN ('completed', 'partial', 'needs_input', 'failed', 'cancelled', 'timed_out')
            """;
        cmd.Parameters.AddWithValue("$id", record.Id);
        cmd.Parameters.AddWithValue("$c", record.ConversationId);
        cmd.Parameters.AddWithValue("$run", record.RunId);
        cmd.Parameters.AddWithValue("$call", record.CallId);
        cmd.Parameters.AddWithValue("$e", record.ExpertId);
        cmd.Parameters.AddWithValue("$v", record.ExpertVersion);
        cmd.Parameters.AddWithValue("$st", record.Status);
        cmd.Parameters.AddWithValue("$json", json);
        cmd.Parameters.AddWithValue("$trace", (object?)trace ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$start", record.StartedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$end", (object?)record.FinishedAt?.ToString("O") ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    /// <summary>一个子任务的完整记录（含执行记录）。</summary>
    public Experts.Delegation.SubtaskRecord? GetSubtask(string id)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT record_json, trace_json FROM subtasks WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        if (!r.Read())
        {
            return null;
        }
        var record = System.Text.Json.JsonSerializer.Deserialize<Experts.Delegation.SubtaskRecord>(r.GetString(0), SubtaskJson);
        if (record is not null && !r.IsDBNull(1))
        {
            record.Trace = r.GetString(1);
        }
        return record;
    }

    /// <summary>一个对话里的子任务（不含执行记录），按开始时间排。</summary>
    public IReadOnlyList<Experts.Delegation.SubtaskRecord> SubtasksOf(string conversationId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT record_json FROM subtasks WHERE conversation_id = $c ORDER BY started_at";
        cmd.Parameters.AddWithValue("$c", conversationId);
        using var r = cmd.ExecuteReader();
        var list = new List<Experts.Delegation.SubtaskRecord>();
        while (r.Read())
        {
            if (System.Text.Json.JsonSerializer.Deserialize<Experts.Delegation.SubtaskRecord>(r.GetString(0), SubtaskJson) is { } record)
            {
                list.Add(record);
            }
        }
        return list;
    }

    /// <summary>上次退出时还没结束的子任务：标成失败（interrupted），返回给调用方去通知服务端。</summary>
    public IReadOnlyList<Experts.Delegation.SubtaskRecord> MarkInterruptedSubtasks()
    {
        var open = new List<Experts.Delegation.SubtaskRecord>();
        using (var c = Open())
        using (var cmd = c.CreateCommand())
        {
            cmd.CommandText = "SELECT record_json FROM subtasks WHERE status IN ('queued', 'running', 'waiting_confirmation')";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (System.Text.Json.JsonSerializer.Deserialize<Experts.Delegation.SubtaskRecord>(r.GetString(0), SubtaskJson) is { } record)
                {
                    open.Add(record);
                }
            }
        }
        foreach (var record in open)
        {
            record.Status = "failed";
            record.ErrorCode = "interrupted";
            record.Error = "程序在专家执行期间退出了，这个子任务没有完成，状态无法恢复";
            record.FinishedAt ??= DateTimeOffset.Now;
            SaveSubtask(record);
        }
        return open;
    }

    /// <summary>记一轮办事任务的结果。只记数字，不记内容。</summary>
    public void AddRunStats(RunStatsRecord r)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT OR REPLACE INTO run_stats(message_id, conversation_id, stop_reason, steps, tool_calls, output_problems,
                output_problems_at_end, plan_guidance, verify_outputs, plan_nudged, created_at,
                prompt_tokens, completion_tokens, replans, guard_nudges, budget_by_tokens)
            VALUES ($m, $c, $r, $s, $t, $p, $pe, $pg, $vo, $pn, $at, $ptk, $ctk, $rp, $gn, $bt)
            """;
        cmd.Parameters.AddWithValue("$bt", r.BudgetByTokens ? 1 : 0);
        cmd.Parameters.AddWithValue("$ptk", r.PromptTokens);
        cmd.Parameters.AddWithValue("$ctk", r.CompletionTokens);
        cmd.Parameters.AddWithValue("$rp", r.Replans);
        cmd.Parameters.AddWithValue("$gn", r.GuardNudges);
        cmd.Parameters.AddWithValue("$m", r.MessageId);
        cmd.Parameters.AddWithValue("$c", r.ConversationId);
        cmd.Parameters.AddWithValue("$r", r.StopReason);
        cmd.Parameters.AddWithValue("$s", r.Steps);
        cmd.Parameters.AddWithValue("$t", r.ToolCalls);
        cmd.Parameters.AddWithValue("$p", r.OutputProblems);
        cmd.Parameters.AddWithValue("$pe", r.OutputProblemsAtEnd);
        cmd.Parameters.AddWithValue("$pg", r.PlanGuidance ? 1 : 0);
        cmd.Parameters.AddWithValue("$vo", r.VerifyOutputs ? 1 : 0);
        cmd.Parameters.AddWithValue("$pn", r.PlanNudged ? 1 : 0);
        cmd.Parameters.AddWithValue("$at", (r.At ?? DateTimeOffset.Now).ToString("O"));
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// 最近 <paramref name="days"/> 天办事任务的效果：完成、被暂停（步数用完、连续失败、空转）、被用户停止的次数，
    /// 平均步数，被点踩的次数，产出文件检查发现的问题。
    /// </summary>
    public RunStatsSummary RunStats(int days = 30)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*),
                   COALESCE(SUM(CASE WHEN r.stop_reason = 'Completed' THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(CASE WHEN r.stop_reason IN ('MaxSteps', 'TooManyFailures', 'Stuck', 'Budget') THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(CASE WHEN r.stop_reason = 'Cancelled' THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(CASE WHEN r.stop_reason = 'Failed' THEN 1 ELSE 0 END), 0),
                   COALESCE(AVG(r.steps), 0),
                   COALESCE(SUM(CASE WHEN m.feedback < 0 THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(CASE WHEN m.feedback > 0 THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(CASE WHEN r.output_problems > 0 THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(CASE WHEN r.output_problems_at_end > 0 THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(r.plan_nudged), 0),
                   COALESCE(AVG(r.prompt_tokens + r.completion_tokens), 0),
                   COALESCE(MAX(r.prompt_tokens + r.completion_tokens), 0),
                   COALESCE(SUM(CASE WHEN r.stop_reason = 'Budget' THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(CASE WHEN r.stop_reason = 'Stuck' THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(CASE WHEN r.guard_nudges > 0 THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(CASE WHEN r.stop_reason = 'Budget' AND r.budget_by_tokens = 1 THEN 1 ELSE 0 END), 0),
                   COALESCE(SUM(CASE WHEN r.stop_reason = 'Budget' AND r.budget_by_tokens = 0 THEN 1 ELSE 0 END), 0)
            FROM run_stats r LEFT JOIN messages m ON m.id = r.message_id
            WHERE r.created_at >= $since
            """;
        cmd.Parameters.AddWithValue("$since", DateTimeOffset.Now.AddDays(-days).ToString("O"));
        using var x = cmd.ExecuteReader();
        x.Read();
        return new RunStatsSummary(days, x.GetInt32(0), x.GetInt32(1), x.GetInt32(2), x.GetInt32(3), x.GetInt32(4),
            Math.Round(x.GetDouble(5), 1), x.GetInt32(6), x.GetInt32(7), x.GetInt32(8), x.GetInt32(9), x.GetInt32(10),
            (long)Math.Round(x.GetDouble(11)), x.GetInt64(12), x.GetInt32(13), x.GetInt32(14), x.GetInt32(15),
            x.GetInt32(16), x.GetInt32(17));
    }

    /// <summary>
    /// 最近 <paramref name="days"/> 天的办事任务按「这一轮放没放记忆」分两组比：完成率、点踩率、平均步数和 token（审计 M-05）。
    /// <paramref name="withMemory"/> 来自 <see cref="Memory.MemoryStore.AnswersWithMemory"/>（记忆库是另一个文件，没法在 SQL 里联查）。
    /// </summary>
    public MemoryEffectStats MemoryEffect(IReadOnlySet<string> withMemory, int days = 30)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT r.message_id, r.stop_reason, r.steps, r.prompt_tokens + r.completion_tokens, COALESCE(m.feedback, 0)
            FROM run_stats r LEFT JOIN messages m ON m.id = r.message_id
            WHERE r.created_at >= $since
            """;
        cmd.Parameters.AddWithValue("$since", DateTimeOffset.Now.AddDays(-days).ToString("O"));
        var groups = new[] { new List<(bool Done, bool Down, int Steps, long Tokens)>(), new List<(bool, bool, int, long)>() };
        using (var x = cmd.ExecuteReader())
        {
            while (x.Read())
            {
                groups[withMemory.Contains(x.GetString(0)) ? 0 : 1].Add(
                    (x.GetString(1) == "Completed", x.GetInt32(4) < 0, x.GetInt32(2), x.GetInt64(3)));
            }
        }
        static RunGroupStats Of(List<(bool Done, bool Down, int Steps, long Tokens)> g) => g.Count == 0
            ? new RunGroupStats(0, 0, 0, 0, 0)
            : new RunGroupStats(g.Count, g.Count(r => r.Done), g.Count(r => r.Down),
                Math.Round(g.Average(r => r.Steps), 1), (long)Math.Round(g.Average(r => r.Tokens)));
        return new MemoryEffectStats(days, Of(groups[0]), Of(groups[1]));
    }

    private static void AddColumn(SqliteConnection c, string table, string column, string definition)
    {
        using var info = c.CreateCommand();
        info.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = '{column}'";
        if (Convert.ToInt64(info.ExecuteScalar()) == 0)
        {
            using var alter = c.CreateCommand();
            alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition}";
            alter.ExecuteNonQuery();
        }
    }

    public Conversation Create(
        ConversationMode mode,
        string title = "",
        int? modelId = null,
        string? workspace = null,
        Security.PermissionMode permission = Security.PermissionMode.Workspace,
        string? expertId = null,
        string? teamId = null)
    {
        var conv = new Conversation { Mode = mode, Title = title, ModelId = modelId, Workspace = workspace, Permission = permission, ExpertId = expertId, TeamId = teamId };
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO conversations (id, title, title_source, mode, pinned, translate_from, translate_to, model_id, workspace, permission, created_at, updated_at, expert_id, team_id)
            VALUES ($id, $title, 'auto', $mode, 0, $from, $to, $model, $ws, $perm, $created, $updated, $expert, $team)
            """;
        cmd.Parameters.AddWithValue("$expert", (object?)expertId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$team", (object?)teamId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$model", (object?)modelId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ws", (object?)workspace ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$perm", Security.PermissionModes.ToText(permission));
        cmd.Parameters.AddWithValue("$id", conv.Id);
        cmd.Parameters.AddWithValue("$title", conv.Title);
        cmd.Parameters.AddWithValue("$mode", ModeToText(mode));
        cmd.Parameters.AddWithValue("$from", conv.TranslateFrom);
        cmd.Parameters.AddWithValue("$to", conv.TranslateTo);
        cmd.Parameters.AddWithValue("$created", conv.CreatedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$updated", conv.UpdatedAt.ToString("O"));
        cmd.ExecuteNonQuery();
        return conv;
    }

    public Conversation? Get(string id)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = SelectConversation + " WHERE c.id = $id GROUP BY c.id";
        cmd.Parameters.AddWithValue("$id", id);
        using var r = cmd.ExecuteReader();
        return r.Read() ? ReadConversation(r) : null;
    }

    /// <summary>会话列表：置顶在前，其余按更新时间倒序。query 不为空时按标题和内容搜索。</summary>
    public IReadOnlyList<Conversation> List(string? query = null, bool trash = false, int limit = 500)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        var where = trash ? "c.deleted_at IS NOT NULL" : "c.deleted_at IS NULL";
        if (!string.IsNullOrWhiteSpace(query))
        {
            where += """
                 AND (c.title LIKE $q ESCAPE '\' OR EXISTS (
                    SELECT 1 FROM messages s WHERE s.conversation_id = c.id AND s.role IN ('user','assistant')
                    AND s.content LIKE $q ESCAPE '\'))
                """;
            cmd.Parameters.AddWithValue("$q", "%" + EscapeLike(query.Trim()) + "%");
        }
        cmd.CommandText = $"{SelectConversation} WHERE {where} GROUP BY c.id ORDER BY c.pinned DESC, c.updated_at DESC LIMIT $limit";
        cmd.Parameters.AddWithValue("$limit", limit);
        using var r = cmd.ExecuteReader();
        var list = new List<Conversation>();
        while (r.Read())
        {
            list.Add(ReadConversation(r));
        }
        return list;
    }

    /// <summary>
    /// 搜索面板（Ctrl+K）用：按标题和内容找，内容命中的带上命中那段话（前后各留一点）。
    /// 标题命中的排在前面，同一档按更新时间倒序；回收站里的不出现。
    /// </summary>
    public IReadOnlyList<ConversationHit> Search(string query, int limit = 30)
    {
        var q = (query ?? "").Trim();
        if (q.Length == 0)
        {
            return Array.Empty<ConversationHit>();
        }
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"""
            {SelectConversation}
            WHERE c.deleted_at IS NULL AND (c.title LIKE $q ESCAPE '\' OR EXISTS (
                SELECT 1 FROM messages s WHERE s.conversation_id = c.id AND s.role IN ('user','assistant')
                AND s.content LIKE $q ESCAPE '\'))
            GROUP BY c.id
            ORDER BY (c.title LIKE $q ESCAPE '\') DESC, c.updated_at DESC LIMIT $limit
            """;
        cmd.Parameters.AddWithValue("$q", "%" + EscapeLike(q) + "%");
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 100));
        var found = new List<Conversation>();
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                found.Add(ReadConversation(r));
            }
        }
        var hits = new List<ConversationHit>(found.Count);
        using var snip = c.CreateCommand();
        snip.CommandText = """
            SELECT content FROM messages WHERE conversation_id = $id AND role IN ('user','assistant')
            AND content LIKE $q ESCAPE '\' ORDER BY rowid DESC LIMIT 1
            """;
        var idParam = snip.Parameters.Add("$id", SqliteType.Text);
        snip.Parameters.AddWithValue("$q", "%" + EscapeLike(q) + "%");
        foreach (var conv in found)
        {
            idParam.Value = conv.Id;
            var content = snip.ExecuteScalar() as string;
            hits.Add(new ConversationHit(conv, content is null ? "" : Snippet(content, q)));
        }
        return hits;
    }

    /// <summary>命中那段话：前面留 24 个字、后面留 60 个字，换行压成空格。</summary>
    public static string Snippet(string content, string query, int before = 24, int after = 60)
    {
        var text = System.Text.RegularExpressions.Regex.Replace(content, @"\s+", " ").Trim();
        var at = text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
        if (at < 0)
        {
            return text.Length <= before + after ? text : text[..(before + after)] + "…";
        }
        var start = Math.Max(0, at - before);
        var end = Math.Min(text.Length, at + query.Length + after);
        return (start > 0 ? "…" : "") + text[start..end] + (end < text.Length ? "…" : "");
    }

    /// <summary>侧栏手动排序：按给出的顺序写位置（0、1、2…）。不在列表里的不动。</summary>
    public void Reorder(IReadOnlyList<string> ids)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE conversations SET sort_order = $o WHERE id = $id";
        var order = cmd.Parameters.Add("$o", SqliteType.Real);
        var id = cmd.Parameters.Add("$id", SqliteType.Text);
        for (var i = 0; i < ids.Count; i++)
        {
            order.Value = (double)i;
            id.Value = ids[i];
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>用户手动改名，之后不再自动生成标题。</summary>
    public void Rename(string id, string title) => Update(id, "title = $v, title_source = 'manual'", Trim(title, 100));

    /// <summary>AI 生成的标题；用户改过名的会话不会被覆盖。</summary>
    public bool SetAutoTitle(string id, string title)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE conversations SET title = $v WHERE id = $id AND title_source = 'auto'";
        cmd.Parameters.AddWithValue("$v", Trim(title, 100));
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteNonQuery() > 0;
    }

    public void SetPinned(string id, bool pinned) => Update(id, "pinned = $v", pinned ? 1 : 0);

    public void SetMode(string id, ConversationMode mode) => Update(id, "mode = $v", ModeToText(mode));

    public void SetModel(string id, int? modelId) => Update(id, "model_id = $v", (object?)modelId ?? DBNull.Value);

    public void SetWorkspace(string id, string? workspace) => Update(id, "workspace = $v", (object?)workspace ?? DBNull.Value);

    /// <summary>保存上下文压缩的摘要；summary 为 null 时清除。</summary>
    public void SetSummary(string id, string? summary, string? uptoMessageId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE conversations SET summary = $s, summary_upto = $u WHERE id = $id";
        cmd.Parameters.AddWithValue("$s", (object?)summary ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$u", (object?)uptoMessageId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    /// <summary>保存任务计划（JSON）；null 时清除。</summary>
    /// <summary>最近一次回答时上下文的用量拆分（ContextUsageReport 的 JSON）。会话已删除时静默忽略。</summary>
    public void SetContextUsage(string id, string json)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE conversations SET context_usage = $v WHERE id = $id";
        cmd.Parameters.AddWithValue("$v", json);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    public string? GetContextUsage(string id)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT context_usage FROM conversations WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteScalar() as string;
    }

    public void SetPlan(string id, string? planJson) => Update(id, "plan = $v", (object?)planJson ?? DBNull.Value);

    public void SetLongMode(string id, bool on) => Update(id, "long_mode = $v", on ? 1 : 0);

    public void SetSandbox(string id, bool on) => Update(id, "sandbox = $v", on ? 1 : 0);

    /// <summary>任务开始运行：记下时间和来源。正常结束时 <see cref="MarkRunEnded"/> 清掉。</summary>
    public void MarkRunStarted(string id, string origin)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE conversations SET run_started_at = $at, run_origin = $o, run_state = NULL WHERE id = $id";
        cmd.Parameters.AddWithValue("$at", DateTimeOffset.Now.ToString("O"));
        cmd.Parameters.AddWithValue("$o", origin);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    /// <summary>任务结束（做完、停止、出错都算），或者员工对中断的任务选了「继续」「不用了」。</summary>
    public void MarkRunEnded(string id)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE conversations SET run_started_at = NULL, run_origin = NULL, run_state = NULL WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    /// <summary>运行中的断点（见 <see cref="Agent.RunCheckpoint"/>）。</summary>
    public void SetRunState(string id, string json) => Update(id, "run_state = $v", json);

    public string? GetRunState(string id)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT run_state FROM conversations WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteScalar() as string;
    }

    public void AddFileChange(string conversationId, string turnId, Tools.FileChange change)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO file_changes (conversation_id, turn_id, path, kind, backup, empty_before, source, created_at)
            VALUES ($conv, $turn, $path, $kind, $backup, $empty, $source, $at)
            """;
        cmd.Parameters.AddWithValue("$conv", conversationId);
        cmd.Parameters.AddWithValue("$turn", turnId);
        cmd.Parameters.AddWithValue("$path", change.Path);
        cmd.Parameters.AddWithValue("$kind", change.Kind);
        cmd.Parameters.AddWithValue("$backup", (object?)change.BackupPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$empty", change.EmptyBefore ? 1 : 0);
        cmd.Parameters.AddWithValue("$source", change.Source);
        cmd.Parameters.AddWithValue("$at", DateTimeOffset.Now.ToString("O"));
        cmd.ExecuteNonQuery();
    }

    /// <summary>一个对话里所有的文件改动，按发生顺序。</summary>
    public IReadOnlyList<StoredFileChange> FileChanges(string conversationId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT id, turn_id, path, kind, backup, empty_before, source, created_at, reverted_at
            FROM file_changes WHERE conversation_id = $conv ORDER BY id
            """;
        cmd.Parameters.AddWithValue("$conv", conversationId);
        using var r = cmd.ExecuteReader();
        var list = new List<StoredFileChange>();
        while (r.Read())
        {
            list.Add(new StoredFileChange(
                r.GetInt64(0),
                r.GetString(1),
                new Tools.FileChange(r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4), r.GetString(6), r.GetInt64(5) != 0),
                DateTimeOffset.Parse(r.GetString(7)),
                r.IsDBNull(8) ? null : DateTimeOffset.Parse(r.GetString(8))));
        }
        return list;
    }

    /// <summary>这些改动已经还原了（按路径标，同一轮里同一个文件的几次改动一起标）。</summary>
    public void MarkChangesReverted(string conversationId, string turnId, IEnumerable<string> paths)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        foreach (var path in paths)
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE file_changes SET reverted_at = $at
                WHERE conversation_id = $conv AND turn_id = $turn AND path = $path COLLATE NOCASE AND reverted_at IS NULL
                """;
            cmd.Parameters.AddWithValue("$at", DateTimeOffset.Now.ToString("O"));
            cmd.Parameters.AddWithValue("$conv", conversationId);
            cmd.Parameters.AddWithValue("$turn", turnId);
            cmd.Parameters.AddWithValue("$path", path);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>最近跑完的办事任务（每轮一条，不含回收站里的对话），最近的在前。</summary>
    public IReadOnlyList<RecentRun> RecentRuns(int limit = 30)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT r.conversation_id, c.title, r.stop_reason, r.steps, r.tool_calls, r.created_at
            FROM run_stats r JOIN conversations c ON c.id = r.conversation_id
            WHERE c.deleted_at IS NULL
            ORDER BY r.created_at DESC LIMIT $limit
            """;
        cmd.Parameters.AddWithValue("$limit", limit);
        using var r = cmd.ExecuteReader();
        var list = new List<RecentRun>();
        while (r.Read())
        {
            list.Add(new RecentRun(r.GetString(0), r.GetString(1), r.GetString(2), (int)r.GetInt64(3), (int)r.GetInt64(4), DateTimeOffset.Parse(r.GetString(5))));
        }
        return list;
    }

    /// <summary>上次没跑完的任务（不含回收站里的），最近开始的在前。</summary>
    public IReadOnlyList<InterruptedRun> InterruptedRuns()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT id, title, run_started_at, COALESCE(run_origin, 'ui'), run_state FROM conversations
            WHERE run_started_at IS NOT NULL AND deleted_at IS NULL
            ORDER BY run_started_at DESC
            """;
        using var r = cmd.ExecuteReader();
        var list = new List<InterruptedRun>();
        while (r.Read())
        {
            var stage = Agent.RunCheckpoint.Parse(r.IsDBNull(4) ? null : r.GetString(4))?.Stage ?? "";
            list.Add(new InterruptedRun(r.GetString(0), r.GetString(1), DateTimeOffset.Parse(r.GetString(2)), r.GetString(3), stage));
        }
        return list;
    }

    public void SetPermission(string id, Security.PermissionMode mode) => Update(id, "permission = $v", Security.PermissionModes.ToText(mode));

    /// <summary>给回答点赞（1）、踩（-1）或取消（null）。</summary>
    /// <summary>把本轮产出的文件记到某条回答上，重新打开会话时卡片还在。</summary>
    public void SetOutputs(string messageId, IReadOnlyList<string> paths)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE messages SET outputs = $outputs WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", messageId);
        cmd.Parameters.AddWithValue("$outputs", paths.Count > 0 ? JsonSerializer.Serialize(paths, Json) : (object)DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public void SetFeedback(string messageId, int? value)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE messages SET feedback = $v WHERE id = $id";
        cmd.Parameters.AddWithValue("$v", value is null ? DBNull.Value : Math.Sign(value.Value));
        cmd.Parameters.AddWithValue("$id", messageId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// 删除某条消息之后的所有消息（inclusive 为 true 时连同这条消息一起删除），用于重新生成和编辑后重发。
    /// 返回删除的条数；消息不存在时返回 -1。
    /// </summary>
    public int DeleteMessagesFrom(string conversationId, string messageId, bool inclusive)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        long seq;
        using (var q = c.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = "SELECT seq FROM messages WHERE conversation_id = $conv AND id = $id";
            q.Parameters.AddWithValue("$conv", conversationId);
            q.Parameters.AddWithValue("$id", messageId);
            var found = q.ExecuteScalar();
            if (found is null)
            {
                return -1;
            }
            seq = Convert.ToInt64(found);
        }
        int removed;
        using (var d = c.CreateCommand())
        {
            d.Transaction = tx;
            d.CommandText = $"DELETE FROM messages WHERE conversation_id = $conv AND seq {(inclusive ? ">=" : ">")} $seq";
            d.Parameters.AddWithValue("$conv", conversationId);
            d.Parameters.AddWithValue("$seq", seq);
            removed = d.ExecuteNonQuery();
        }
        using (var u = c.CreateCommand())
        {
            // 摘要覆盖的消息被删掉后，摘要也失效
            u.Transaction = tx;
            u.CommandText = """
                UPDATE conversations SET summary = NULL, summary_upto = NULL
                WHERE id = $conv AND summary_upto IS NOT NULL
                  AND summary_upto NOT IN (SELECT id FROM messages WHERE conversation_id = $conv)
                """;
            u.Parameters.AddWithValue("$conv", conversationId);
            u.ExecuteNonQuery();
        }
        tx.Commit();
        return removed;
    }

    public void SetTranslateLanguages(string id, string from, string to)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE conversations SET translate_from = $f, translate_to = $t WHERE id = $id";
        cmd.Parameters.AddWithValue("$f", from);
        cmd.Parameters.AddWithValue("$t", to);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    /// <summary>移入回收站。</summary>
    public void Delete(string id) => Update(id, "deleted_at = $v", DateTimeOffset.Now.ToString("O"));

    public void Restore(string id) => Update(id, "deleted_at = $v", DBNull.Value);

    /// <summary>彻底删除（含消息）。</summary>
    public void Purge(string id)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM conversations WHERE id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    /// <summary>清理回收站中超过保留期的会话。</summary>
    public int PurgeExpired()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM conversations WHERE deleted_at IS NOT NULL AND deleted_at < $cutoff";
        cmd.Parameters.AddWithValue("$cutoff", (DateTimeOffset.Now - TrashRetention).ToString("O"));
        return cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// 保存消息。已经存过的（同一个 ID）就地更新内容、链路、产出，位置不变：
    /// 运行中每一步先存一次，整轮结束时再存一次最终版本（补上链路、提醒等后来改动的内容）。
    /// </summary>
    /// <summary>
    /// 从某条消息分叉出一个新对话（同 Claude Code 的 rewind / fork）：复制到这条为止的消息，模式、工作区、权限、模型、专家照旧，
    /// 原对话不动。停在一次工具调用中间时把它的结果一起带上，新对话的上下文是完整的。文件不复制（两个对话改的是同一批文件）。
    /// 找不到对话或消息返回 null。
    /// </summary>
    public Conversation? Fork(string conversationId, string uptoMessageId, string title)
    {
        var source = Get(conversationId);
        if (source is null)
        {
            return null;
        }
        var messages = GetMessages(conversationId);
        var cut = messages.FindIndex(m => m.Id == uptoMessageId);
        if (cut < 0)
        {
            return null;
        }
        var end = cut + 1;
        while (end < messages.Count && messages[end].Role == ChatRole.Tool)
        {
            end++;
        }
        var fork = Create(source.Mode, title, source.ModelId, source.Workspace, source.Permission, source.ExpertId);
        if (source.Mode == ConversationMode.Translate)
        {
            SetTranslateLanguages(fork.Id, source.TranslateFrom, source.TranslateTo);
        }
        Rename(fork.Id, title);
        AddMessages(fork.Id, messages.Take(end).Select(m => new ChatMessage
        {
            Role = m.Role,
            Content = m.Content,
            Reasoning = m.Reasoning,
            ToolCalls = m.ToolCalls.ToList(),
            ToolCallId = m.ToolCallId,
            ToolName = m.ToolName,
            Attachments = m.Attachments.ToList(),
            CreatedAt = m.CreatedAt,
            ModelName = m.ModelName,
            PromptTokens = m.PromptTokens,
            CompletionTokens = m.CompletionTokens,
            Outputs = m.Outputs.ToList(),
            TurnContext = m.TurnContext,
        }));
        return Get(fork.Id);
    }

    public void AddMessages(string conversationId, IEnumerable<ChatMessage> messages)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        long seq;
        using (var q = c.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = "SELECT COALESCE(MAX(seq), 0) FROM messages WHERE conversation_id = $id";
            q.Parameters.AddWithValue("$id", conversationId);
            seq = Convert.ToInt64(q.ExecuteScalar());
        }
        foreach (var m in messages)
        {
            if (m.Role == ChatRole.System)
            {
                continue; // 系统提示词每次动态生成，不保存
            }
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO messages (id, conversation_id, seq, role, content, reasoning, tool_calls, tool_call_id, tool_name, attachments, created_at, model, prompt_tokens, completion_tokens, outputs, trace, turn_context)
                VALUES ($id, $conv, $seq, $role, $content, $reasoning, $calls, $callId, $toolName, $attachments, $created, $model, $pt, $ct, $outputs, $trace, $turnContext)
                ON CONFLICT(id) DO UPDATE SET
                    content = excluded.content,
                    reasoning = excluded.reasoning,
                    tool_calls = excluded.tool_calls,
                    model = COALESCE(excluded.model, messages.model),
                    prompt_tokens = COALESCE(excluded.prompt_tokens, messages.prompt_tokens),
                    completion_tokens = COALESCE(excluded.completion_tokens, messages.completion_tokens),
                    outputs = COALESCE(excluded.outputs, messages.outputs),
                    trace = COALESCE(excluded.trace, messages.trace),
                    turn_context = COALESCE(excluded.turn_context, messages.turn_context)
                """;
            cmd.Parameters.AddWithValue("$id", m.Id);
            cmd.Parameters.AddWithValue("$conv", conversationId);
            cmd.Parameters.AddWithValue("$seq", ++seq);
            cmd.Parameters.AddWithValue("$role", m.Role.ToString().ToLowerInvariant());
            cmd.Parameters.AddWithValue("$content", m.Content);
            cmd.Parameters.AddWithValue("$reasoning", (object?)m.Reasoning ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$calls", m.ToolCalls.Count > 0 ? JsonSerializer.Serialize(m.ToolCalls, Json) : DBNull.Value);
            cmd.Parameters.AddWithValue("$callId", (object?)m.ToolCallId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$toolName", (object?)m.ToolName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$attachments", m.Attachments.Count > 0 ? JsonSerializer.Serialize(m.Attachments, Json) : DBNull.Value);
            cmd.Parameters.AddWithValue("$created", m.CreatedAt.ToString("O"));
            cmd.Parameters.AddWithValue("$outputs", m.Outputs.Count > 0 ? JsonSerializer.Serialize(m.Outputs, Json) : DBNull.Value);
            cmd.Parameters.AddWithValue("$trace", (object?)m.TraceJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$turnContext", (object?)m.TurnContext ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$model", (object?)m.ModelName ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$pt", (object?)m.PromptTokens ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ct", (object?)m.CompletionTokens ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
        using (var u = c.CreateCommand())
        {
            u.Transaction = tx;
            u.CommandText = "UPDATE conversations SET updated_at = $now WHERE id = $id";
            u.Parameters.AddWithValue("$now", DateTimeOffset.Now.ToString("O"));
            u.Parameters.AddWithValue("$id", conversationId);
            u.ExecuteNonQuery();
        }
        tx.Commit();
    }

    /// <summary>
    /// 所有对话里出现过的文件：用户上传的附件和 AI 产出的文件（不含回收站里的对话）。资料库升级后补登历史时用。
    /// </summary>
    public List<(string Path, string Source, string ConversationId, DateTimeOffset At)> FileReferences()
    {
        var list = new List<(string, string, string, DateTimeOffset)>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT m.conversation_id, m.created_at, m.attachments, m.outputs
            FROM messages m JOIN conversations v ON v.id = m.conversation_id
            WHERE v.deleted_at IS NULL AND (m.attachments IS NOT NULL OR m.outputs IS NOT NULL)
            ORDER BY m.created_at
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var conv = r.GetString(0);
            var at = DateTimeOffset.TryParse(r.GetString(1), out var t) ? t : DateTimeOffset.Now;
            if (!r.IsDBNull(2))
            {
                try
                {
                    foreach (var a in JsonSerializer.Deserialize<List<Attachment>>(r.GetString(2), Json) ?? new())
                    {
                        list.Add((a.LocalPath, "upload", conv, at));
                    }
                }
                catch (JsonException)
                {
                }
            }
            if (!r.IsDBNull(3))
            {
                try
                {
                    foreach (var path in JsonSerializer.Deserialize<List<string>>(r.GetString(3), Json) ?? new())
                    {
                        list.Add((path, "output", conv, at));
                    }
                }
                catch (JsonException)
                {
                }
            }
        }
        return list;
    }

    public List<ChatMessage> GetMessages(string conversationId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT id, role, content, reasoning, tool_calls, tool_call_id, tool_name, attachments, created_at, feedback,
                   model, prompt_tokens, completion_tokens, outputs, trace, turn_context
            FROM messages WHERE conversation_id = $id ORDER BY seq
            """;
        cmd.Parameters.AddWithValue("$id", conversationId);
        using var r = cmd.ExecuteReader();
        var list = new List<ChatMessage>();
        while (r.Read())
        {
            list.Add(new ChatMessage
            {
                Id = r.GetString(0),
                Role = Enum.Parse<ChatRole>(r.GetString(1), ignoreCase: true),
                Content = r.GetString(2),
                Reasoning = r.IsDBNull(3) ? null : r.GetString(3),
                ToolCalls = r.IsDBNull(4) ? new() : JsonSerializer.Deserialize<List<ToolCall>>(r.GetString(4), Json) ?? new(),
                ToolCallId = r.IsDBNull(5) ? null : r.GetString(5),
                ToolName = r.IsDBNull(6) ? null : r.GetString(6),
                Attachments = r.IsDBNull(7) ? new() : JsonSerializer.Deserialize<List<Attachment>>(r.GetString(7), Json) ?? new(),
                CreatedAt = DateTimeOffset.Parse(r.GetString(8)),
                Feedback = r.IsDBNull(9) ? null : (int)r.GetInt64(9),
                ModelName = r.IsDBNull(10) ? null : r.GetString(10),
                PromptTokens = r.IsDBNull(11) ? null : (int)r.GetInt64(11),
                CompletionTokens = r.IsDBNull(12) ? null : (int)r.GetInt64(12),
                Outputs = r.IsDBNull(13) ? new() : JsonSerializer.Deserialize<List<string>>(r.GetString(13), Json) ?? new(),
                TraceJson = r.IsDBNull(14) ? null : r.GetString(14),
                TurnContext = r.IsDBNull(15) ? null : r.GetString(15),
            });
        }
        return list;
    }

    /// <summary>给一条消息记下这一轮的参考资料（见 ChatMessage.TurnContext）。只在还没有的时候写：同一轮重试、续跑沿用第一次的，历史才不变。</summary>
    public void SetTurnContext(string messageId, string context)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "UPDATE messages SET turn_context = $ctx WHERE id = $id AND turn_context IS NULL";
        cmd.Parameters.AddWithValue("$id", messageId);
        cmd.Parameters.AddWithValue("$ctx", context);
        cmd.ExecuteNonQuery();
    }

    /// <summary>清空会话内的消息，保留会话本身。</summary>
    public void ClearMessages(string conversationId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM messages WHERE conversation_id = $id";
        cmd.Parameters.AddWithValue("$id", conversationId);
        cmd.ExecuteNonQuery();
    }

    /// <summary>保留最近这么多条安全记录。</summary>
    public const int SecurityEventLimit = 500;

    public void AddSecurityEvent(SecurityEvent e)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO security_events (conversation_id, scene, tool, detail, decision, reason, created_at)
            VALUES ($conv, $scene, $tool, $detail, $decision, $reason, $created);
            DELETE FROM security_events WHERE id <= (SELECT MAX(id) FROM security_events) - $limit;
            """;
        cmd.Parameters.AddWithValue("$conv", e.ConversationId);
        cmd.Parameters.AddWithValue("$scene", e.Scene);
        cmd.Parameters.AddWithValue("$tool", e.Tool);
        cmd.Parameters.AddWithValue("$detail", Trim(e.Detail, 1000));
        cmd.Parameters.AddWithValue("$decision", e.Decision);
        cmd.Parameters.AddWithValue("$reason", Trim(e.Reason, 500));
        cmd.Parameters.AddWithValue("$created", e.CreatedAt.ToString("O"));
        cmd.Parameters.AddWithValue("$limit", SecurityEventLimit);
        cmd.ExecuteNonQuery();
    }

    /// <summary>安全记录，最新的在前。decision 为空表示全部。</summary>
    public List<SecurityEvent> ListSecurityEvents(string? decision = null, int limit = 200)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        var where = string.IsNullOrEmpty(decision) ? "" : " WHERE e.decision = $d";
        cmd.CommandText = $"""
            SELECT e.id, e.conversation_id, e.scene, e.tool, e.detail, e.decision, e.reason, e.created_at,
                   COALESCE(c.title, '')
            FROM security_events e LEFT JOIN conversations c ON c.id = e.conversation_id
            {where}
            ORDER BY e.id DESC LIMIT $limit
            """;
        if (!string.IsNullOrEmpty(decision))
        {
            cmd.Parameters.AddWithValue("$d", decision);
        }
        cmd.Parameters.AddWithValue("$limit", limit);
        using var r = cmd.ExecuteReader();
        var list = new List<SecurityEvent>();
        while (r.Read())
        {
            list.Add(new SecurityEvent
            {
                Id = r.GetInt64(0),
                ConversationId = r.GetString(1),
                Scene = r.GetString(2),
                Tool = r.GetString(3),
                Detail = r.GetString(4),
                Decision = r.GetString(5),
                Reason = r.GetString(6),
                CreatedAt = DateTimeOffset.Parse(r.GetString(7)),
                ConversationTitle = r.GetString(8),
            });
        }
        return list;
    }

    /// <summary>
    /// 把安全记录写成 CSV。带 BOM 的 UTF-8，Excel 双击打开中文不乱码；
    /// 以 = + - @ 开头的单元格前面加单引号，免得 Excel 把命令原文当公式执行。
    /// </summary>
    public static void WriteSecurityEventsCsv(IEnumerable<SecurityEvent> events, TextWriter writer)
    {
        static string Cell(string value)
        {
            if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
            {
                value = "'" + value;
            }
            return value.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0
                ? "\"" + value.Replace("\"", "\"\"") + "\""
                : value;
        }

        writer.Write('\uFEFF');
        writer.Write("时间,判定,模式,工具,命令或操作对象,原因,所属任务\r\n");
        foreach (var e in events)
        {
            var row = new[]
            {
                e.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                e.Decision, e.Scene, e.Tool, e.Detail, e.Reason, e.ConversationTitle,
            };
            writer.Write(string.Join(",", row.Select(Cell)));
            writer.Write("\r\n");
        }
    }

    public void ClearSecurityEvents()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM security_events";
        cmd.ExecuteNonQuery();
    }

    private const string SelectConversation = """
        SELECT c.id, c.title, c.title_source, c.mode, c.pinned, c.translate_from, c.translate_to,
               c.created_at, c.updated_at, c.deleted_at, COUNT(m.id), c.model_id, c.workspace, c.permission, c.summary, c.summary_upto, c.plan, c.expert_id, c.sort_order, c.long_mode, c.run_started_at, c.sandbox, c.team_id
        FROM conversations c LEFT JOIN messages m ON m.conversation_id = c.id AND m.role IN ('user','assistant')
        """;

    private static Conversation ReadConversation(SqliteDataReader r) => new()
    {
        Id = r.GetString(0),
        Title = r.GetString(1),
        TitleSource = r.GetString(2),
        Mode = TextToMode(r.GetString(3)),
        Pinned = r.GetInt64(4) != 0,
        TranslateFrom = r.GetString(5),
        TranslateTo = r.GetString(6),
        CreatedAt = DateTimeOffset.Parse(r.GetString(7)),
        UpdatedAt = DateTimeOffset.Parse(r.GetString(8)),
        DeletedAt = r.IsDBNull(9) ? null : DateTimeOffset.Parse(r.GetString(9)),
        MessageCount = (int)r.GetInt64(10),
        ModelId = r.IsDBNull(11) ? null : (int)r.GetInt64(11),
        Workspace = r.IsDBNull(12) ? null : r.GetString(12),
        Permission = Security.PermissionModes.Parse(r.IsDBNull(13) ? null : r.GetString(13)),
        Summary = r.IsDBNull(14) ? null : r.GetString(14),
        SummaryUpto = r.IsDBNull(15) ? null : r.GetString(15),
        Plan = r.IsDBNull(16) ? null : r.GetString(16),
        ExpertId = r.IsDBNull(17) ? null : r.GetString(17),
        SortOrder = r.IsDBNull(18) ? null : r.GetDouble(18),
        LongMode = !r.IsDBNull(19) && r.GetInt64(19) != 0,
        RunStartedAt = r.IsDBNull(20) ? null : DateTimeOffset.Parse(r.GetString(20)),
        Sandbox = !r.IsDBNull(21) && r.GetInt64(21) != 0,
        TeamId = r.IsDBNull(22) ? null : r.GetString(22),
    };

    private void Update(string id, string set, object value)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = $"UPDATE conversations SET {set} WHERE id = $id";
        cmd.Parameters.AddWithValue("$v", value);
        cmd.Parameters.AddWithValue("$id", id);
        if (cmd.ExecuteNonQuery() == 0)
        {
            throw new KeyNotFoundException($"会话不存在：{id}");
        }
    }

    public static string ModeToText(ConversationMode mode) => mode.ToString().ToLowerInvariant();

    public static ConversationMode TextToMode(string text) =>
        Enum.TryParse<ConversationMode>(text, ignoreCase: true, out var m) ? m : ConversationMode.Agent;

    private static string EscapeLike(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static string Trim(string s, int max)
    {
        s = s.Replace('\n', ' ').Trim();
        return s.Length > max ? s[..max] : s;
    }
}

/// <summary>搜索结果：会话 + 内容命中的那段话（只是标题命中时为空）。</summary>
public sealed record ConversationHit(Conversation Conversation, string Snippet);
