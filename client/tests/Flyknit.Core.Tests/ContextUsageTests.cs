using System.Text.Json.Nodes;
using Flyknit.Core.Agent;
using Flyknit.Core.Chat;
using Flyknit.Core.Context;
using Flyknit.Core.Gateway;
using Flyknit.Core.Mcp;
using Flyknit.Core.Security;
using Flyknit.Core.Tools;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>「会话信息」面板：上下文用量的拆分和手动整理对话。</summary>
public class ContextUsageTests
{
    private sealed class SummaryGateway : IChatGateway
    {
        public int Calls;
        public ChatRequest? Last;
        public Task<ChatTurn> CompleteAsync(ChatRequest request, IStreamSink? sink, CancellationToken ct)
        {
            Calls++;
            Last = request;
            return Task.FromResult(new ChatTurn { Content = "摘要：员工在核对 6# 区域的考勤", Usage = new TokenUsage(100, 20) });
        }
    }

    [Fact]
    public void PromptSectionsAddUpToTheWholePrompt()
    {
        var builder = new PromptBuilder(null, null);
        var prompt = builder.Build(new PromptContext
        {
            Mode = ConversationMode.Agent,
            Workspace = Path.GetTempPath(),
            McpServers = new List<McpPromptInfo> { new("mes", "MES", 3, "查询生产数据") },
        });

        Assert.Equal(prompt, string.Concat(builder.Sections.Select(s => s.Text)).TrimEnd());
        var keys = builder.Sections.Select(s => s.Key).ToList();
        Assert.Equal("base", keys[0]);
        Assert.Contains("guide", keys);
        Assert.Contains("mcp", keys);
        Assert.Contains("<已连接的外部服务>", builder.Sections.Single(s => s.Key == "mcp").Text);

        var translate = new PromptBuilder(null, null);
        var t = translate.Build(new PromptContext { Mode = ConversationMode.Translate, TranslateTo = "vi" });
        Assert.Equal(t, Assert.Single(translate.Sections).Text);
    }

    [Fact]
    public void ToolsAreGroupedIntoBuiltInAndOneGroupPerConnector()
    {
        McpTool Mcp(string server, string name, int words) => new(server, server.ToUpperInvariant(),
            new McpToolInfo(name, "", string.Join(" ", Enumerable.Repeat("说明", words)), new JsonObject { ["type"] = "object" }, false, false),
            (_, _, _) => Task.FromResult(new McpCallResult(true, "")));
        var tools = new ToolRegistry().Add(new ReadFileTool()).Add(new UpdatePlanTool())
            .Add(Mcp("mes", "query", 200)).Add(Mcp("mes", "export", 10)).Add(Mcp("erp", "order", 50));
        var conversation = new List<ChatMessage>
        {
            ChatMessage.User("6# 区域今天缺勤几人？"),
            ChatMessage.ToolResult(new ToolCall("c1", "read_file", "{}"), new string('字', 3000)),
            ChatMessage.Assistant("4 人。"),
        };

        var report = ContextUsage.Measure(new[] { ("base", "你是助手"), ("memory", new string('记', 600)) }, tools.All, conversation,
            contextLength: 131072, compactAt: 92000, reserveOutput: 8192, lastPromptTokens: 5400);

        var toolPart = report.Parts.Single(p => p.Key == ContextUsage.Tools);
        Assert.Equal(new[] { "builtin", "mcp:mes", "mcp:erp" }, toolPart.Items.Select(i => i.Key));
        var mes = toolPart.Items.Single(i => i.Key == "mcp:mes");
        Assert.Equal("MES", mes.Label);
        Assert.Equal(new[] { "query", "export" }, mes.Items.Select(i => i.Label)); // 按占用从大到小
        Assert.Equal(mes.Items.Sum(i => i.Tokens), mes.Tokens);
        Assert.Equal(toolPart.Items.Sum(i => i.Tokens), toolPart.Tokens);

        var system = report.Parts.Single(p => p.Key == ContextUsage.SystemPrompt);
        Assert.Equal("记忆", system.Items[0].Label); // 大的在前
        Assert.True(report.Parts.Single(p => p.Key == ContextUsage.ToolOutputs).Tokens > report.Parts.Single(p => p.Key == ContextUsage.Messages).Tokens);
        Assert.Equal(report.Parts.Sum(p => p.Tokens), report.Used);
        Assert.Equal(5400, report.LastPromptTokens);

        // 压缩之后只换对话部分
        var after = report.WithConversation(new[] { ChatMessage.User("继续") });
        Assert.Equal(toolPart.Tokens, after.Parts.Single(p => p.Key == ContextUsage.Tools).Tokens);
        Assert.Equal(0, after.Parts.Single(p => p.Key == ContextUsage.ToolOutputs).Tokens);
        Assert.Equal(5400, after.LastPromptTokens);
    }

    [Fact]
    public void MessagesAndToolResultsShowWhatTakesTheMostRoom()
    {
        var read = new ToolCall("c1", "read_file", "{}");
        var shell1 = new ToolCall("c2", "run_shell", "{}");
        var shell2 = new ToolCall("c3", "run_shell", "{}");
        var conversation = new List<ChatMessage>
        {
            ChatMessage.User("把 D 盘日报汇总一下"),
            new() { Role = ChatRole.Assistant, Content = "", ToolCalls = { read, shell1, shell2 } },
            ChatMessage.ToolResult(read, "日报第一行\n" + new string('字', 4000)),
            ChatMessage.ToolResult(shell1, "退出码：0\n" + new string('x', 300)),
            ChatMessage.ToolResult(shell2, "退出码：0"),
            // 老消息里没存工具名的：按 assistant 的 tool call 认出来
            new() { Role = ChatRole.Tool, ToolCallId = "c2", Content = "旧格式" },
            ChatMessage.Assistant("汇总好了。"),
        };

        var report = ContextUsage.Measure(Array.Empty<(string, string)>(), Array.Empty<ITool>(), conversation, 131072, 92000, 8192);

        var messages = report.Parts.Single(p => p.Key == ContextUsage.Messages);
        Assert.Equal(new[] { "user", "assistant" }.OrderBy(x => x), messages.Items.Select(i => i.Key).OrderBy(x => x));
        Assert.Equal(messages.Items.Sum(i => i.Tokens), messages.Tokens);

        var outputs = report.Parts.Single(p => p.Key == ContextUsage.ToolOutputs);
        Assert.Equal(new[] { "read_file", "run_shell" }, outputs.Items.Select(i => i.Key)); // 大的在前
        Assert.Equal(outputs.Items.Sum(i => i.Tokens), outputs.Tokens);
        var shell = outputs.Items.Single(i => i.Key == "run_shell");
        Assert.Equal(3, shell.Items.Count);
        Assert.StartsWith("退出码：0", shell.Items[0].Label);                    // 最大的一次在前，开头一句认得出
        Assert.EndsWith("…", outputs.Items[0].Items[0].Label);
        Assert.True(shell.Items[0].Tokens >= shell.Items[1].Tokens);
    }

    [Fact]
    public void OnlyTheLargestFewResultsOfEachToolAreListed()
    {
        var conversation = Enumerable.Range(0, 9)
            .Select(i => ChatMessage.ToolResult(new ToolCall("c" + i, "read_file", "{}"), new string('字', 100 * (i + 1))))
            .ToList();

        var outputs = ContextUsage.Measure(Array.Empty<(string, string)>(), Array.Empty<ITool>(), conversation, 131072, 92000, 8192)
            .Parts.Single(p => p.Key == ContextUsage.ToolOutputs);

        var group = Assert.Single(outputs.Items);
        Assert.Equal(ContextUsage.LargestOutputs, group.Items.Count);
        Assert.Equal("c8", group.Items[0].Key);
        Assert.Equal(conversation.Sum(TokenEstimator.Estimate), group.Tokens); // 组的合计算全部，不只是列出来的几次
    }

    [Fact]
    public async Task CompactingNowKeepsTheLatestExchangeAndSummarizesTheRest()
    {
        var gateway = new SummaryGateway();
        var context = new ContextManager(gateway, "系统提示", enableSessionMemory: false);
        CompactionInfo? compacted = null;
        context.Compacted += i => compacted = i;
        var history = new List<ChatMessage>
        {
            ChatMessage.System(context.SystemPrompt),
            ChatMessage.User("第一个问题"),
            ChatMessage.Assistant("第一个回答"),
            ChatMessage.User("第二个问题"),
            ChatMessage.Assistant("第二个回答"),
        };
        var keep = history[3].Id;

        var info = await context.CompactNowAsync(history, CancellationToken.None);

        Assert.NotNull(info);
        Assert.Same(info, compacted);
        Assert.Equal(1, gateway.Calls);
        Assert.Equal(keep, history[1].Id); // 留下的是最近一问一答
        Assert.Contains("摘要：员工在核对", history[0].Content);
        Assert.Equal(3, history.Count); // 系统提示 + 最近一问一答
    }

    [Fact]
    public async Task CompactWithFocusTellsTheSummarizerWhatToKeep()
    {
        List<ChatMessage> History(ContextManager c) => new()
        {
            ChatMessage.System(c.SystemPrompt),
            ChatMessage.User("报价 12.5 元，交期 11 月 30 日"),
            ChatMessage.Assistant("记下了"),
            ChatMessage.User("下一个问题"),
            ChatMessage.Assistant("好的"),
        };

        // 输入框里「/compact 保留报价和交期」：重点接在摘要提示词后面
        var gateway = new SummaryGateway();
        var context = new ContextManager(gateway, "系统提示", enableSessionMemory: false);
        Assert.NotNull(await context.CompactNowAsync(History(context), CancellationToken.None, "  保留报价和交期  "));
        var system = gateway.Last!.Messages[0].Content!;
        Assert.EndsWith("保留报价和交期", system);
        Assert.Contains("重点", system);

        // 不带重点：提示词照旧
        var plain = new SummaryGateway();
        var context2 = new ContextManager(plain, "系统提示", enableSessionMemory: false);
        await context2.CompactNowAsync(History(context2), CancellationToken.None, "   ");
        Assert.DoesNotContain("特别交代", plain.Last!.Messages[0].Content!);
    }

    [Fact]
    public void FocusIsTrimmedAndCapped()
    {
        Assert.Null(ContextManager.CleanFocus(null));
        Assert.Null(ContextManager.CleanFocus(" \n "));
        Assert.Equal(ContextManager.MaxFocusChars, ContextManager.CleanFocus(new string('字', 5000))!.Length);
    }

    [Fact]
    public async Task CompactingNowDoesNothingWhenThereIsOnlyOneExchange()
    {
        var gateway = new SummaryGateway();
        var context = new ContextManager(gateway, "系统提示", enableSessionMemory: false);
        var history = new List<ChatMessage> { ChatMessage.System("系统提示"), ChatMessage.User("问题"), ChatMessage.Assistant("回答") };

        Assert.Null(await context.CompactNowAsync(history, CancellationToken.None));
        Assert.Equal(0, gateway.Calls);
        Assert.Equal(3, history.Count);
    }

    private static ContextUsageReport Empty() =>
        ContextUsage.Measure(Array.Empty<(string, string)>(), Array.Empty<ITool>(), new[] { ChatMessage.User("考勤") }, 1_048_576, 200_000, 8192);

    [Fact]
    public void TheLastRunCostIsRecordedWithCacheHits()
    {
        var report = Empty().WithRun(RunCost.Of(new TokenUsage(300_000, 2_000, 250_000), steps: 6), compacted: false, previous: null);

        Assert.Equal(new RunCost(6, 300_000, 250_000, 2_000), report.LastRun);
        Assert.Equal(0, report.Compactions);
        Assert.False(report.SuggestNewTask);
        // 没报用量（老服务端、出错）时不记，也不顶掉上一次的
        Assert.Null(RunCost.Of(null, 3));
        Assert.Equal(report.LastRun, Empty().WithRun(null, false, report).LastRun);
    }

    [Fact]
    public void ItSuggestsANewTaskAfterTwoAutomaticCompactions()
    {
        var first = Empty().WithRun(RunCost.Of(new TokenUsage(100_000, 500), 2), compacted: true, previous: null);
        Assert.Equal(1, first.Compactions);
        Assert.False(first.SuggestNewTask);

        // 对话部分换掉（手动整理、又聊了几句）时次数和花费跟着
        var reshaped = first.WithConversation(new[] { ChatMessage.User("继续") });
        Assert.Equal(1, reshaped.Compactions);
        Assert.Equal(first.LastRun, reshaped.LastRun);

        var second = Empty().WithRun(RunCost.Of(new TokenUsage(100_000, 500), 2), compacted: true, previous: reshaped);
        Assert.Equal(2, second.Compactions);
        Assert.True(second.SuggestNewTask);
    }

    [Fact]
    public void ItSuggestsANewTaskWhenOneAnswerSentAMillionTokens()
    {
        Assert.True(Empty().WithRun(RunCost.Of(new TokenUsage(1_200_000, 3_000, 1_000_000), 14), false, null).SuggestNewTask);
        Assert.False(Empty().WithRun(RunCost.Of(new TokenUsage(900_000, 3_000), 14), false, null).SuggestNewTask);
    }

    [Fact]
    public void TheHintAndCostSurviveTheRoundTripToTheInterface()
    {
        var report = Empty().WithRun(RunCost.Of(new TokenUsage(1_500_000, 1, 0), 9), true, null);
        var json = System.Text.Json.JsonSerializer.Serialize(report, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Assert.Contains("\"suggestNewTask\":true", json);
        Assert.Contains("\"lastRun\":{\"steps\":9,\"promptTokens\":1500000,\"cachedTokens\":0", json);
        var back = System.Text.Json.JsonSerializer.Deserialize<ContextUsageReport>(json, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        Assert.Equal(1, back.Compactions);
        Assert.Equal(report.LastRun, back.LastRun);
    }
}
