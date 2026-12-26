using System.Text.Json;
using Flyknit.Core.Agent;
using Flyknit.Core.Chat;
using Flyknit.Core.Gateway;
using Flyknit.Core.Hosting;
using Flyknit.Core.Outcomes;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>效果排行（docs/run-outcomes.md）：开关关着不上报、只报数字、点踩原因只认服务端给的。</summary>
public class RunOutcomeTests
{
    private sealed class FakeServer : IRunOutcomeService
    {
        public RunOutcomeSettings? Settings { get; set; } = new() { Enabled = true, Reasons = new() { "wrong", "slow", "other" } };
        public List<RunOutcomeReport> Reports { get; } = new();
        public List<(string Id, int Rating, string Reason, string Comment)> Ratings { get; } = new();
        public bool Fail { get; set; }

        public Task<RunOutcomeSettings?> GetRunOutcomeSettingsAsync(CancellationToken ct) =>
            Fail ? throw new HttpRequestException("down") : Task.FromResult(Settings);

        public Task ReportRunOutcomeAsync(RunOutcomeReport report, CancellationToken ct)
        {
            if (Fail)
            {
                throw new HttpRequestException("down");
            }
            Reports.Add(report);
            return Task.CompletedTask;
        }

        public Task RateRunOutcomeAsync(string messageId, int rating, string reason, string comment, CancellationToken ct)
        {
            Ratings.Add((messageId, rating, reason, comment));
            return Task.CompletedTask;
        }
    }

    private static AgentRunResult Result(AgentStopReason stop = AgentStopReason.Completed, params ChatMessage[] messages) => new()
    {
        StopReason = stop,
        NewMessages = messages,
        Steps = 5,
        ToolCalls = 7,
        Usage = new TokenUsage(1000, 200),
    };

    private static ChatMessage LoadSkill(string name) =>
        ChatMessage.Assistant("", new[] { new ToolCall("c" + name, "load_skill", JsonSerializer.Serialize(new { name })) });

    private static BridgeArgs Args(object o) => new(JsonSerializer.SerializeToElement(o));

    [Fact]
    public async Task NothingIsSentUntilItTurnsItOn()
    {
        var server = new FakeServer { Settings = new RunOutcomeSettings() };
        var feature = new RunOutcomeFeature(server, _ => { });
        await feature.RefreshAsync();
        Assert.False(feature.Enabled);
        await feature.ReportAsync(RunOutcomeFeature.Build("m1", null, null, Array.Empty<string>(), Result()));
        await feature.RateAsync("m1", -1, "wrong", "x");
        Assert.Empty(server.Reports);
        Assert.Empty(server.Ratings);

        // 老服务端没有这个接口
        server.Settings = null;
        await feature.RefreshAsync();
        Assert.False(feature.Enabled);
    }

    [Fact]
    public async Task ReportsOnlyNumbersAndIds()
    {
        var server = new FakeServer();
        var feature = new RunOutcomeFeature(server, _ => { });
        await feature.RefreshAsync();
        var messages = new[] { LoadSkill("office-excel-report"), LoadSkill("Office-Excel-Report"), ChatMessage.Assistant("机密内容：工资表") };
        var skills = RunOutcomeFeature.SkillsUsed(messages, new[] { "weekly-report", " " });
        Assert.Equal(new[] { "office-excel-report", "weekly-report" }, skills);

        await feature.ReportAsync(RunOutcomeFeature.Build("m1", "excel_pro", null, skills, Result(AgentStopReason.MaxSteps, messages)));
        var report = Assert.Single(server.Reports);
        Assert.Equal(("m1", "excel_pro", "", "MaxSteps", 5, 7, 1200L),
            (report.MessageId, report.ExpertId, report.TeamId, report.StopReason, report.Steps, report.ToolCalls, report.Tokens));
        // 上报内容里没有对话正文
        var json = JsonSerializer.Serialize(report);
        Assert.DoesNotContain("工资", json);
        Assert.Contains("\"message_id\":\"m1\"", json);
    }

    [Fact]
    public void BudgetStopCarriesWhetherTokensRanOut()
    {
        // 审计 R-06：只有停在预算时带 budget_by_tokens；别的停止原因不带这个字段（老服务端看到的和以前一样）
        var byTokens = RunOutcomeFeature.Build("m1", null, null, Array.Empty<string>(), new AgentRunResult { NewMessages = Array.Empty<ChatMessage>(), StopReason = AgentStopReason.Budget, BudgetByTokens = true });
        var stalled = RunOutcomeFeature.Build("m2", null, null, Array.Empty<string>(), new AgentRunResult { NewMessages = Array.Empty<ChatMessage>(), StopReason = AgentStopReason.Budget });
        var done = RunOutcomeFeature.Build("m3", null, null, Array.Empty<string>(), new AgentRunResult { NewMessages = Array.Empty<ChatMessage>(), StopReason = AgentStopReason.Completed, BudgetByTokens = true });
        Assert.Contains("\"budget_by_tokens\":true", JsonSerializer.Serialize(byTokens));
        Assert.Contains("\"budget_by_tokens\":false", JsonSerializer.Serialize(stalled));
        Assert.DoesNotContain("budget_by_tokens", JsonSerializer.Serialize(done));
        Assert.Equal("Budget", byTokens.StopReason);
    }

    [Fact]
    public async Task ReasonOnlyFromTheServerListAndOnlyForThumbsDown()
    {
        var server = new FakeServer();
        var feature = new RunOutcomeFeature(server, _ => { });
        await feature.RefreshAsync();
        var status = JsonSerializer.Serialize(await feature.HandleAsync("outcomes.status", Args(new { }), default));
        Assert.Contains("\"enabled\":true", status);

        await feature.HandleAsync("outcomes.rate", Args(new { messageId = "m1", rating = -1, reason = "wrong", comment = "  表头\n错位 " }), default);
        await feature.HandleAsync("outcomes.rate", Args(new { messageId = "m1", rating = -1, reason = "rm -rf", comment = new string('x', 500) }), default);
        await feature.HandleAsync("outcomes.rate", Args(new { messageId = "m1", rating = 1, reason = "wrong", comment = "x" }), default);
        await feature.HandleAsync("outcomes.rate", Args(new { messageId = "", rating = -1 }), default);
        Assert.Equal(3, server.Ratings.Count);
        Assert.Equal(("m1", -1, "wrong", "表头 错位"), server.Ratings[0]);
        Assert.Equal("", server.Ratings[1].Reason);
        Assert.Equal(RunOutcomeFeature.MaxComment, server.Ratings[1].Comment.Length);
        Assert.Equal(("m1", 1, "", ""), server.Ratings[2]);
    }

    [Fact]
    public async Task ServerFailuresNeverBreakTheTask()
    {
        var warnings = new List<string>();
        var server = new FakeServer();
        var feature = new RunOutcomeFeature(server, warnings.Add);
        await feature.RefreshAsync();
        server.Fail = true;
        await feature.ReportAsync(RunOutcomeFeature.Build("m1", null, "t1", Array.Empty<string>(), Result()));
        await feature.RefreshAsync(); // 拉不到时保留上次的开关
        Assert.True(feature.Enabled);
        Assert.Equal(2, warnings.Count);
    }
}
