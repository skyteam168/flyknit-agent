using System.Text.Json;
using Flyknit.Core.Agent;
using Flyknit.Core.Chat;
using Flyknit.Core.Hosting;
using Flyknit.Core.Insights;
using Flyknit.Core.Scheduling;
using Flyknit.Core.Storage;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>个人周报、做完后的流程提示（docs/personal-insights.md）：用真的会话库，不打桩。</summary>
public class InsightsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("flyknit-insights").FullName;
    private readonly ConversationStore _store;

    // 2026-11-25 是周三；那一周从 11-23（周一）到 11-29（周日）
    private static readonly DateTimeOffset Now = new(new DateTime(2026, 11, 25, 15, 0, 0, DateTimeKind.Local));
    private static readonly DateTime Monday = new(2026, 11, 23);

    public InsightsTests()
    {
        _store = new ConversationStore(Path.Combine(_dir, "history.db"));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, true);
    }

    private static DateTimeOffset At(DateTime local) => new(DateTime.SpecifyKind(local, DateTimeKind.Local));

    private static ToolCall Skill(string name) =>
        new("call_" + Guid.NewGuid().ToString("N")[..6], "load_skill", JsonSerializer.Serialize(new { name }));

    /// <summary>一轮办事：员工一句话 → 回答（可带产出文件、加载技能）→ 一条 run_stats</summary>
    private string AgentTask(string prompt, DateTime at, string[]? outputs = null, string? skill = null, string stop = "Completed", string? conversationId = null)
    {
        var id = conversationId ?? _store.Create(ConversationMode.Agent, prompt.Length > 10 ? prompt[..10] : prompt).Id;
        var answer = new ChatMessage
        {
            Role = ChatRole.Assistant,
            Content = "好了",
            ToolCalls = skill is null ? new() : new() { Skill(skill) },
            CreatedAt = At(at.AddMinutes(1)),
            Outputs = outputs?.ToList() ?? new(),
        };
        _store.AddMessages(id, new[]
        {
            new ChatMessage { Role = ChatRole.User, Content = prompt, CreatedAt = At(at) },
            answer,
        });
        _store.AddRunStats(new RunStatsRecord(answer.Id, id, stop, 3, 2, 0, 0, false, false, false, At(at.AddMinutes(2))));
        return id;
    }

    private void Say(ConversationMode mode, DateTime at, int times = 1)
    {
        var id = _store.Create(mode, "q").Id;
        for (var i = 0; i < times; i++)
        {
            _store.AddMessages(id, new[] { new ChatMessage { Role = ChatRole.User, Content = "问题" + i, CreatedAt = At(at.AddMinutes(i)) } });
        }
    }

    private static BridgeArgs Args(object o) => new(JsonSerializer.SerializeToElement(o));

    private InsightsFeature Feature(bool weekly = true, bool hints = true) =>
        new(_store.ConnectionFactory, () => new InsightsSwitches(weekly, hints), () => Now);

    // ---------- 周报 ----------

    [Fact]
    public void WeekStartsOnMonday()
    {
        Assert.Equal(Monday, WeeklyReports.WeekStartOf(new DateTime(2026, 11, 29, 23, 59, 0))); // 周日还算这一周
        Assert.Equal(Monday, WeeklyReports.WeekStartOf(Monday));
        Assert.Equal(new DateTime(2026, 11, 30), WeeklyReports.WeekStartOf(new DateTime(2026, 11, 30, 0, 1, 0)));
    }

    [Fact]
    public void WeeklyReportCountsTasksFilesSkillsAndEstimate()
    {
        AgentTask("写一份质检周报", Monday.AddHours(9), new[] { @"D:\out\周报.docx" }, "weekly-report");
        // 同一个文件改了两次只算一份
        AgentTask("再改一下周报", Monday.AddDays(1).AddHours(10), new[] { @"D:\out\周报.docx", @"D:\out\数据.xlsx" }, "weekly-report");
        AgentTask("整理桌面文件", Monday.AddDays(2).AddHours(11)); // 做完了、没出文件
        AgentTask("做个培训 PPT", Monday.AddDays(2).AddHours(14), new[] { @"D:\out\培训.pptx" }, stop: "Cancelled");
        Say(ConversationMode.Chat, Monday.AddDays(3).AddHours(9), 4);
        Say(ConversationMode.Translate, Monday.AddDays(4).AddHours(9), 2);
        // 别的周的不算
        AgentTask("上周的事", Monday.AddDays(-1).AddHours(23), new[] { @"D:\out\旧.docx" });
        AgentTask("下周的事", Monday.AddDays(7).AddHours(0.5), new[] { @"D:\out\新.docx" });

        using var c = _store.ConnectionFactory();
        var r = WeeklyReports.Build(c, Monday);

        Assert.Equal("2026-11-23", r.WeekStart);
        Assert.Equal("2026-11-29", r.WeekEnd);
        Assert.Equal(4, r.Tasks);
        Assert.Equal(3, r.Completed);
        Assert.Equal(4, r.Chats);
        Assert.Equal(2, r.Translations);
        Assert.Equal(new[] { 1, 1, 2, 0, 0, 0, 0 }, r.Days);
        Assert.Equal(3, r.Files);
        Assert.Equal(new[] { "document", "sheet", "slides" }, r.Outputs.Select(o => o.Kind));
        Assert.Equal("weekly-report", Assert.Single(r.Skills).Name);
        Assert.Equal(2, r.Skills[0].Count);
        // 文件：30 + 20 + 45（停掉的 PPT 也真出了文件，照算）；做完但没出文件的：3 个完成 - 3 条带文件的回答 = 0（近似，宁少不多）；
        // 问答 4 × 2；翻译 2 × 3
        Assert.Equal(30 + 20 + 45 + 8 + 6, r.EstimatedMinutes);
        Assert.False(r.Empty);
    }

    [Fact]
    public void EmptyWeekIsEmpty()
    {
        using var c = _store.ConnectionFactory();
        var r = WeeklyReports.Build(c, Monday);
        Assert.True(r.Empty);
        Assert.Equal(0, r.EstimatedMinutes);
    }

    [Fact]
    public void LoadedSkillsReadsOnlyLoadSkillCalls()
    {
        var json = JsonSerializer.Serialize(new[]
        {
            new ToolCall("1", "load_skill", """{"name":"excel-report"}"""),
            new ToolCall("2", "read_file", """{"name":"not-a-skill"}"""),
            new ToolCall("3", "load_skill", "not json"),
            new ToolCall("4", "load_skill", """{"name":"Excel-Report"}"""),
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(new[] { "excel-report" }, WeeklyReports.LoadedSkills(json));
        Assert.Empty(WeeklyReports.LoadedSkills("garbage"));
        Assert.Empty(WeeklyReports.LoadedSkills("{}"));
    }

    [Fact]
    public void FeatureGivesNothingWhenSwitchIsOff()
    {
        AgentTask("写一份质检周报", Monday.AddHours(9), new[] { @"D:\out\周报.docx" });
        var off = Feature(weekly: false, hints: false);
        Assert.Null(off.HandleAsync("insights.weekly", Args(new { offset = 0 }), default).Result);
        Assert.Equal(false, off.HandleAsync("insights.weeklySeen", Args(new { week = "2026-11-23" }), default).Result);
        Assert.Null(off.HandleAsync("insights.hint", Args(new { conversationId = "x" }), default).Result);
    }

    [Fact]
    public void WeeklySeenIsRememberedPerWeek()
    {
        AgentTask("写一份质检周报", Monday.AddHours(9), new[] { @"D:\out\周报.docx" });
        var f = Feature();
        string Seen(object? o) => JsonSerializer.Serialize(o);
        Assert.Contains("\"seen\":false", Seen(f.HandleAsync("insights.weekly", Args(new { offset = 0 }), default).Result));
        Assert.Equal(false, f.HandleAsync("insights.weeklySeen", Args(new { week = "../../etc" }), default).Result);
        Assert.Equal(true, f.HandleAsync("insights.weeklySeen", Args(new { week = "2026-11-23" }), default).Result);
        Assert.Contains("\"seen\":true", Seen(f.HandleAsync("insights.weekly", Args(new { offset = 0 }), default).Result));
        // 上一周还没看过
        Assert.Contains("\"seen\":false", Seen(f.HandleAsync("insights.weekly", Args(new { offset = -1 }), default).Result));
    }

    // ---------- 流程提示 ----------

    private WorkflowHint? Hint(string conversationId)
    {
        using var c = _store.ConnectionFactory();
        InsightsStore.Migrate(c);
        return WorkflowHints.Suggest(c, conversationId, Now);
    }

    [Fact]
    public void SameSkillTwiceSuggestsRepeat()
    {
        AgentTask("把出货明细做成汇总表", Now.LocalDateTime.AddDays(-7), new[] { @"D:\a.xlsx" }, "excel-report");
        var id = AgentTask("帮我统计一下这批订单", Now.LocalDateTime.AddHours(-1), new[] { @"D:\b.xlsx" }, "excel-report");

        var h = Assert.IsType<WorkflowHint>(Hint(id));
        Assert.Equal("repeat", h.Reason);
        Assert.Equal(2, h.Times);
        Assert.Equal("excel-report", h.Skill);
        Assert.Equal("帮我统计一下这批订单", h.Prompt);
        Assert.True(h.CanSchedule);
        // 每个对话只提示一次
        Assert.Null(Hint(id));
    }

    [Fact]
    public void SimilarWordingThreeTimesSuggestsRepeatEvenWithoutSkill()
    {
        AgentTask("整理 9 月 A 车间的产量表", Now.LocalDateTime.AddDays(-20), new[] { @"D:\9.xlsx" });
        AgentTask("整理 10 月 A 车间的产量表", Now.LocalDateTime.AddDays(-10), new[] { @"D:\10.xlsx" });
        var id = AgentTask("整理 11 月 A 车间的产量表", Now.LocalDateTime.AddHours(-1), new[] { @"D:\11.xlsx" });
        var h = Assert.IsType<WorkflowHint>(Hint(id));
        Assert.Equal("repeat", h.Reason);
        Assert.Equal(3, h.Times);
    }

    [Fact]
    public void PeriodicWordingWithAFileSuggestsSchedule()
    {
        var id = AgentTask("写本周的质检周报", Now.LocalDateTime.AddHours(-1), new[] { @"D:\周报.docx" });
        var h = Assert.IsType<WorkflowHint>(Hint(id));
        Assert.Equal("periodic", h.Reason);
        Assert.Equal("weekly", h.Cadence);
        Assert.Equal("daily", WorkflowHints.Cadence("每天下班前汇总产量"));
        Assert.Equal("monthly", WorkflowHints.Cadence("làm báo cáo tháng"));
        Assert.Null(WorkflowHints.Cadence("翻译这封邮件"));
    }

    [Fact]
    public void NoHintForOneOffUnfinishedChatOrFilelessTasks()
    {
        // 一次性的事：不提示
        var once = AgentTask("帮我写一封道歉信", Now.LocalDateTime.AddHours(-1), new[] { @"D:\信.docx" });
        Assert.Null(Hint(once));
        // 没做完：不提示
        var failed = AgentTask("写本周的质检周报", Now.LocalDateTime.AddHours(-1), new[] { @"D:\周报.docx" }, stop: "Failed");
        Assert.Null(Hint(failed));
        // 没出文件也没用技能：不提示
        var plain = AgentTask("每周看看磁盘还剩多少", Now.LocalDateTime.AddHours(-1));
        Assert.Null(Hint(plain));
        // 对话模式：不提示
        var chat = _store.Create(ConversationMode.Chat, "q").Id;
        _store.AddMessages(chat, new[] { ChatMessage.User("每周周报怎么写"), ChatMessage.Assistant("这样写") });
        Assert.Null(Hint(chat));
        // 失败的那个后来做完了：还能提示（没提示过不记「提示过」）
        AgentTask("写本周的质检周报", Now.LocalDateTime.AddMinutes(-5), new[] { @"D:\周报.docx" }, conversationId: failed);
        Assert.NotNull(Hint(failed));
    }

    [Fact]
    public void HintsOffStopsAllHints()
    {
        var id = AgentTask("写本周的质检周报", Now.LocalDateTime.AddHours(-1), new[] { @"D:\周报.docx" });
        var f = Feature();
        Assert.Equal(true, f.HandleAsync("insights.hintsOff", Args(new { }), default).Result);
        Assert.Null(f.HandleAsync("insights.hint", Args(new { conversationId = id }), default).Result);
    }

    [Fact]
    public void ExistingScheduleTurnsOffScheduleOption()
    {
        var id = AgentTask("写本周的质检周报", Now.LocalDateTime.AddHours(-1), new[] { @"D:\周报.docx" });
        new ScheduledTaskStore(_store.ConnectionFactory).Save(new ScheduledTask { Name = "周报", Instructions = "写本周的质检周报" });
        var h = Assert.IsType<WorkflowHint>(Hint(id));
        Assert.False(h.CanSchedule);
    }

    [Fact]
    public void HintSwitchOffGivesNothingAndDoesNotMarkHinted()
    {
        var id = AgentTask("写本周的质检周报", Now.LocalDateTime.AddHours(-1), new[] { @"D:\周报.docx" });
        Assert.Null(Feature(hints: false).HandleAsync("insights.hint", Args(new { conversationId = id }), default).Result);
        Assert.NotNull(Feature().HandleAsync("insights.hint", Args(new { conversationId = id }), default).Result);
    }

    [Fact]
    public void SimilarityIgnoresNumbersAndPunctuation()
    {
        var a = WorkflowHints.Bigrams("整理 9 月 A 车间的产量表");
        var b = WorkflowHints.Bigrams("整理10月A车间的产量表！");
        Assert.Equal(1.0, WorkflowHints.Similarity(a, b), 3);
        Assert.True(WorkflowHints.Similarity(a, WorkflowHints.Bigrams("翻译这封客户邮件")) < WorkflowHints.SimilarText);
        Assert.Equal(0, WorkflowHints.Similarity(a, new HashSet<string>()));
    }
}
