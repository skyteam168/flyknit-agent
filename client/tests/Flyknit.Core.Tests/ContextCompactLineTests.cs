using Flyknit.Core.Agent;
using Flyknit.Core.Chat;
using Flyknit.Core.Context;
using Flyknit.Core.Gateway;
using Flyknit.Core.Security;
using Flyknit.Core.Tools;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>
/// 省 token：压缩线可选（不再只按模型上下文长度的 75% 算）、新一轮开始时收短较早的过程、
/// 压缩后员工原话和最近用到的文件原样留着。
/// </summary>
public class ContextCompactLineTests
{
    private sealed class Gateway : IChatGateway
    {
        private readonly Func<ChatRequest, ChatTurn> _reply;
        public List<ChatRequest> Requests { get; } = new();
        public Gateway(Func<ChatRequest, ChatTurn>? reply = null) =>
            _reply = reply ?? (_ => new ChatTurn { Content = "摘要：员工在核对 6# 区域的考勤", Usage = new TokenUsage(100, 20) });

        public Task<ChatTurn> CompleteAsync(ChatRequest request, IStreamSink? sink, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(_reply(request));
        }
    }

    private sealed class Observer : IAgentObserver
    {
        public void OnContent(string delta) { }
        public void OnReasoning(string delta) { }
        public void OnAssistantMessage(ChatMessage message) { }
        public void OnToolStarted(ToolCall call, string summary, PolicyDecision decision) { }
        public void OnToolFinished(ToolCall call, ToolResult result, string decision) { }
        public void OnToolMessage(ChatMessage message) { }
        public void OnPlanUpdated(IReadOnlyList<PlanItem> plan) { }
    }

    private sealed class Reject : IConfirmationHandler
    {
        public Task<ConfirmChoice> ConfirmAsync(ConfirmRequest request, CancellationToken ct) => Task.FromResult(ConfirmChoice.Reject);
    }

    private static ContextManager Manager(int contextLength, int compactAt = 0, IChatGateway? gateway = null) =>
        new(gateway ?? new Gateway(), "系统提示", contextLength: contextLength,
            options: new ContextOptions { CompactAtTokens = compactAt }, enableSessionMemory: false);

    // ---------- 压缩线怎么算 ----------

    [Theory]
    [InlineData(0, 20, 80, 200_000)]   // 自动 = IT 定的
    [InlineData(40, 20, 80, 400_000)]  // 员工选的
    [InlineData(80, 20, 60, 600_000)]  // 员工选的超过上限：按上限
    [InlineData(40, 20, 0, 200_000)]   // IT 不让员工选：一律自动
    [InlineData(0, 0, 0, 0)]           // IT 填 0：按模型上下文长度的比例（老办法）
    [InlineData(0, 0, 60, 600_000)]    // 自动按模型算，但不超过上限
    [InlineData(0, 30, 10, 100_000)]   // 自动也不超过上限
    public void TheCompactLineFollowsTheEmployeeWithinItsLimits(int chosen, int auto, int max, int expected) =>
        Assert.Equal(expected, CompactLine.Resolve(chosen, auto, max));

    [Fact]
    public void EmployeesOnlySeeChoicesUnderTheLimit()
    {
        Assert.Equal(new[] { 0, 10, 20, 40 }, CompactLine.Allowed(40));
        Assert.Equal(new[] { 0 }, CompactLine.Allowed(0));
        Assert.Equal(CompactLine.Choices, CompactLine.Allowed(100));
    }

    [Fact]
    public void AMillionTokenModelNoLongerWaitsForThreeQuartersOfAMillion()
    {
        // 老办法：1M 的模型约 78 万才压缩
        Assert.True(Manager(1_048_576).CompactThreshold > 700_000);

        // 设了压缩线：到 20 万就压，裁剪门槛跟着缩小
        var limited = Manager(1_048_576, 200_000);
        Assert.InRange(limited.CompactThreshold, 199_000, 200_000);
        Assert.True(limited.Budget < limited.ModelBudget);
        Assert.Equal(limited.CompactThreshold, ContextManager.CompactThresholdFor(new ContextOptions { CompactAtTokens = 200_000 }, 1_048_576));
    }

    [Fact]
    public void ALineAboveTheModelsOwnLimitFallsBackToTheModel()
    {
        var plain = Manager(131_072);
        var high = Manager(131_072, 800_000);
        Assert.Equal(plain.CompactThreshold, high.CompactThreshold);
    }

    [Fact]
    public async Task ALongConversationOnABigModelIsCompactedAtTheChosenLine()
    {
        // 约 30 万 token 的对话：1M 模型按老办法不压，按 20 万的压缩线要压
        List<ChatMessage> History()
        {
            var list = new List<ChatMessage> { ChatMessage.System("系统提示") };
            for (var i = 0; i < 30; i++)
            {
                list.Add(ChatMessage.User($"第 {i} 个问题：" + new string('问', 4000)));
                list.Add(ChatMessage.Assistant($"第 {i} 个回答：" + new string('答', 8000)));
            }
            list.Add(ChatMessage.User("现在把汇总表发我"));
            return list;
        }

        var oldWay = new Gateway();
        var a = History();
        Assert.Null(await Manager(1_048_576, 0, oldWay).PrepareAsync(a, CancellationToken.None));
        Assert.Empty(oldWay.Requests);

        var gateway = new Gateway();
        var b = History();
        var info = await Manager(1_048_576, 200_000, gateway).PrepareAsync(b, CancellationToken.None);
        Assert.NotNull(info);
        Assert.Single(gateway.Requests);
        Assert.Equal(Purposes.Compact, gateway.Requests[0].Purpose);
        Assert.True(info!.TokensAfter < info.TokensBefore);
        Assert.Equal("现在把汇总表发我", b[^1].Content); // 当前这句原样在最后
    }

    // ---------- 较早几轮的资料和思考整批去掉 ----------

    /// <summary>n 句话的对话（最后一句是当前这句），每句都带参考资料，每个回答都带思考和一次工具调用。</summary>
    private static List<ChatMessage> Turns(int n)
    {
        var history = new List<ChatMessage> { ChatMessage.System("系统提示") };
        for (var i = 0; i < n; i++)
        {
            var user = ChatMessage.User($"第 {i} 句：整理 {i}# 区域的考勤");
            user.TurnContext = $"相关技能（第 {i} 句的）：考勤汇总……";
            history.Add(user);
            if (i == n - 1)
            {
                break;
            }
            var call = new ToolCall($"c{i}", "read_file", $"{{\"path\":\"D:/kq/{i}.csv\"}}");
            history.Add(ChatMessage.Assistant("", new[] { call }, reasoning: $"先读第 {i} 个文件"));
            history.Add(ChatMessage.ToolResult(call, $"文件{i}的内容"));
            history.Add(ChatMessage.Assistant($"第 {i} 句做完了", reasoning: "检查一遍"));
        }
        return history;
    }

    private static string Fingerprint(IEnumerable<ChatMessage> messages) =>
        string.Join("\n", messages.Select(m => $"{m.Role}|{m.Content}|{m.TurnContext}|{m.Reasoning}"));

    [Fact]
    public void TheFirstFewTurnsAreLeftAloneSoTheCacheKeepsHitting()
    {
        for (var n = 1; n <= 8; n++)
        {
            var history = Turns(n);
            Assert.Equal(0, Manager(131_072).TrimEarlierRuns(history));
            Assert.All(history.Where(m => m.Role == ChatRole.User), m => Assert.NotNull(m.TurnContext));
        }
    }

    [Fact]
    public void EveryEightTurnsTheOlderReferenceBlocksAndThinkingAreDroppedInOneBatch()
    {
        var history = Turns(9); // 当前是第 9 句：前 8 句整批收
        var originals = history.ToList();

        var changed = Manager(131_072).TrimEarlierRuns(history);

        Assert.True(changed > 0);
        var users = history.Where(m => m.Role == ChatRole.User).ToList();
        Assert.All(users.Take(8), m => Assert.Null(m.TurnContext));
        Assert.Equal("相关技能（第 8 句的）：考勤汇总……", users[^1].TurnContext); // 当前这句的留着
        // 带工具调用的回答留占位（字段一直在，缓存前缀稳定），最终回答的思考直接去掉（本来就不回传）
        Assert.All(history.Where(m => m.Role == ChatRole.Assistant), m =>
            Assert.Equal(m.ToolCalls.Count > 0 ? ContextManager.TrimmedReasoning : null, m.Reasoning));
        // 工具调用、结果、回答原样：只去掉附带的东西
        Assert.Equal(originals.Select(m => m.Content), history.Select(m => m.Content));
        Assert.Equal(originals.Select(m => m.Id), history.Select(m => m.Id));
        // 原来的消息对象没被改：对话记录里照样完整
        Assert.NotNull(originals[1].TurnContext);
        Assert.NotNull(originals[2].Reasoning);
    }

    [Fact]
    public void BetweenBatchesThePrefixStaysExactlyTheSame()
    {
        // 第 10～16 句：收的边界都停在第 8 句，前面发出去的内容一字不差，提示词缓存照常命中
        var manager = Manager(131_072);
        var at10 = Turns(10);
        manager.TrimEarlierRuns(at10);
        for (var n = 11; n <= 16; n++)
        {
            var later = Turns(n);
            manager.TrimEarlierRuns(later);
            Assert.Equal(Fingerprint(at10.Take(at10.Count - 1)), Fingerprint(later.Take(at10.Count - 1)));
        }
        // 第 8 句以后的资料还在（这一批还没到）
        Assert.NotNull(at10.Where(m => m.Role == ChatRole.User).ElementAt(8).TurnContext);
        // 再收一次不会再变
        var once = Fingerprint(at10);
        manager.TrimEarlierRuns(at10);
        Assert.Equal(once, Fingerprint(at10));
    }

    [Fact]
    public void TrimmingCanBeTurnedOff()
    {
        var history = Turns(9);
        var manager = new ContextManager(new Gateway(), "系统提示", options: new ContextOptions { TrimEarlierRuns = false }, enableSessionMemory: false);
        Assert.Equal(0, manager.TrimEarlierRuns(history));
        Assert.NotNull(history[1].TurnContext);
    }

    [Fact]
    public async Task TheAgentLoopSendsTheTrimmedHistory()
    {
        var gateway = new Gateway(_ => new ChatTurn { Content = "好的，列出来了。" });
        var history = Turns(9);
        var manager = Manager(131_072, gateway: gateway);
        var dir = Directory.CreateTempSubdirectory("flyknit-trim").FullName;
        try
        {
            var ctx = new ToolContext
            {
                Policy = CommandPolicy.Default(),
                ConversationId = "c1",
                Workspace = dir,
                Permission = PermissionMode.Workspace,
                Security = new SecuritySettings(new Dictionary<string, SecurityItem>
                {
                    [SecuritySettings.Sandbox] = new() { Value = false, Locked = true },
                }),
            };
            await new AgentLoop(gateway, ToolRegistry.CreateDefault(), new Reject())
                .RunAsync(history, Scenes.Agent, ctx, new Observer(), true, CancellationToken.None, context: manager);
        }
        finally
        {
            Directory.Delete(dir, true);
        }

        // 请求里带的就是这份 history（之后追加了回答）：看当前这句之前的部分
        var sent = gateway.Requests[0].Messages.ToList();
        var current = sent.FindLastIndex(m => m.Role == ChatRole.User);
        Assert.StartsWith("第 8 句", sent[current].Content);
        Assert.DoesNotContain(sent.Take(current), m => !string.IsNullOrEmpty(m.TurnContext));
        Assert.NotNull(sent[current].TurnContext);
        Assert.DoesNotContain(sent.Take(current), m => !string.IsNullOrEmpty(m.Reasoning) && m.Reasoning != ContextManager.TrimmedReasoning);
    }

    [Fact]
    public void ThePrefixDoesNotChangeOnceTheModelStartsThinkingAgain()
    {
        // 第 9 句收完以后，这一轮第一步（还没有新的思考）和第二步（模型带着思考回答了一次）发出去的开头要一样
        var history = Turns(9);
        Manager(131_072).TrimEarlierRuns(history);
        var step1 = OpenAiSerializer.ToMessages(history).Select(m => m!.ToJsonString()).ToList();

        var call = new ToolCall("now", "read_file", "{\"path\":\"D:/kq/late.csv\"}");
        history.Add(ChatMessage.Assistant("", new[] { call }, reasoning: "先读迟到名单"));
        history.Add(ChatMessage.ToolResult(call, "名单"));
        var step2 = OpenAiSerializer.ToMessages(history).Select(m => m!.ToJsonString()).ToList();

        Assert.Equal(step1, step2.Take(step1.Count));
    }

    // ---------- 压缩后员工原话和最近用到的文件原样留着 ----------

    [Fact]
    public async Task CompactionKeepsTheEmployeesOwnWordsAndRecentFilesVerbatim()
    {
        var manager = Manager(131_072);
        var history = new List<ChatMessage>
        {
            ChatMessage.System(manager.SystemPrompt),
            ChatMessage.User("报表里金额保留两位小数，不要四舍五入到整数"),
            ChatMessage.Assistant("", new[] { new ToolCall("c1", "read_file", "{\"path\":\"D:/报表/三月.xlsx\"}") }),
            ChatMessage.ToolResult(new ToolCall("c1", "read_file", "{\"path\":\"D:/报表/三月.xlsx\"}"), "内容"),
            ChatMessage.Assistant("读好了"),
            ChatMessage.User("客户名称用全称"),
            ChatMessage.Assistant("好的"),
            ChatMessage.User("现在出四月的"),
            ChatMessage.Assistant("开始"),
        };

        await manager.CompactNowAsync(history, CancellationToken.None);

        var summary = manager.Summary!;
        Assert.StartsWith("摘要：员工在核对", summary);
        Assert.Contains(ContextManager.UserWordsHeader, summary);
        // 最近的在前，一字不差
        var words = summary[summary.IndexOf(ContextManager.UserWordsHeader, StringComparison.Ordinal)..];
        Assert.True(words.IndexOf("客户名称用全称", StringComparison.Ordinal) < words.IndexOf("报表里金额保留两位小数，不要四舍五入到整数", StringComparison.Ordinal));
        Assert.Contains(ContextManager.FilesHeader + "\n- D:/报表/三月.xlsx", summary);
        Assert.Contains("报表里金额保留两位小数", history[0].Content); // 跟着系统提示词发给模型
    }

    [Fact]
    public void KeptWordsCarryOverToTheNextCompactionAndRespectTheCap()
    {
        var first = ContextManager.WithKeptFacts("第一次摘要", null,
            new[] { ChatMessage.User("A：用公司模板"), ChatMessage.User("B：发给王经理\n抄送财务") }, 10_000);
        var second = ContextManager.WithKeptFacts("第二次摘要", first,
            new[] { ChatMessage.User("C：改成横版") }, 10_000);

        var (body, words, _) = ContextManager.SplitKept(second);
        Assert.Equal("第二次摘要", body);
        Assert.Equal(new[] { "C：改成横版", "B：发给王经理\n抄送财务", "A：用公司模板" }, words);

        // 上限很小时只留最近的
        var capped = ContextManager.WithKeptFacts("摘要", first, new[] { ChatMessage.User("C：改成横版") }, 8);
        Assert.Equal(new[] { "C：改成横版" }, ContextManager.SplitKept(capped).Words);

        // 模型照抄了标题也不会重复
        var echoed = ContextManager.WithKeptFacts("摘要\n\n" + ContextManager.UserWordsHeader + "\n- 乱写的", null,
            new[] { ChatMessage.User("D") }, 10_000);
        Assert.Single(ContextManager.SplitKept(echoed).Words);
        Assert.DoesNotContain("乱写的", echoed);
    }
    private static ChatMessage Call(string tool, string json) =>
        ChatMessage.Assistant("", new[] { new ToolCall("c" + Guid.NewGuid().ToString("N")[..6], tool, json) });

    [Fact]
    public void FilesTheModelWroteAreKeptInTheirOwnSectionAndNotCrowdedOutByReads()
    {
        // 先建了笔记，然后读了二十份原文：笔记不能被挤出去
        var compacted = new List<ChatMessage>
        {
            Call("write_file", "{\"path\":\"D:/work/notes.md\",\"content\":\"# 笔记\"}"),
        };
        for (var i = 1; i <= 20; i++)
        {
            compacted.Add(Call("read_file", $"{{\"path\":\"D:/work/reports/day{i:00}.md\"}}"));
        }

        var summary = ContextManager.WithKeptFacts("摘要", null, compacted, 10_000);

        Assert.Equal(new[] { "D:/work/notes.md" }, ContextManager.Section(summary, ContextManager.WrittenHeader));
        var (body, _, files) = ContextManager.SplitKept(summary);
        Assert.Equal("摘要", body);
        Assert.Equal(ContextManager.KeptFiles, files.Count);
        Assert.Equal("D:/work/reports/day20.md", files[0]);              // 最近读的在前
        Assert.DoesNotContain("D:/work/notes.md", files);                // 写过的不在「最近用到的」里重复
        Assert.Contains("先读这些", ContextManager.WrittenHeader);
    }

    [Fact]
    public void WrittenFilesCarryOverEveryCompactionMostRecentFirst()
    {
        var first = ContextManager.WithKeptFacts("一", null, new[]
        {
            Call("write_file", "{\"path\":\"notes.md\",\"content\":\"a\"}"),
            Call("read_file", "{\"path\":\"r1.md\"}"),
        }, 10_000);
        // 第二段里没再写笔记，只写了结果、改了一份表
        var second = ContextManager.WithKeptFacts("二", first, new[]
        {
            Call("read_file", "{\"path\":\"r2.md\"}"),
            Call("edit_file", "{\"path\":\"report.csv\",\"old_text\":\"x\",\"new_text\":\"y\"}"),
            Call("multi_edit", "{\"path\":\"表.md\",\"edits\":[]}"),
            Call("memory_write", "{\"path\":\"不是文件写入.md\"}"),
        }, 10_000);

        Assert.Equal(new[] { "表.md", "report.csv", "notes.md" }, ContextManager.Section(second, ContextManager.WrittenHeader));
        Assert.Equal("二", ContextManager.SplitKept(second).Body);
        Assert.Equal(new[] { "不是文件写入.md", "r2.md", "r1.md" }, ContextManager.SplitKept(second).Files);

        // 模型照抄了标题也不会重复
        var echoed = ContextManager.WithKeptFacts("摘要\n\n" + ContextManager.WrittenHeader + "\n- 乱写的.md", second, Array.Empty<ChatMessage>(), 10_000);
        Assert.DoesNotContain("乱写的", echoed);
        Assert.Equal(3, ContextManager.Section(echoed, ContextManager.WrittenHeader).Count);
    }

    [Fact]
    public void OldSummariesWithoutTheWrittenSectionStillSplit()
    {
        var old = "旧摘要\n\n" + ContextManager.UserWordsHeader + "\n- 用公司模板\n\n" + ContextManager.FilesHeader + "\n- a.xlsx";
        var (body, words, files) = ContextManager.SplitKept(old);
        Assert.Equal("旧摘要", body);
        Assert.Equal(new[] { "用公司模板" }, words);
        Assert.Equal(new[] { "a.xlsx" }, files);
        Assert.Empty(ContextManager.Section(old, ContextManager.WrittenHeader));
    }
    // ---------- 比压缩轻的整理：要让员工看得到 ----------

    [Fact]
    public async Task TrimmingOldToolOutputsIsReportedWithoutCallingTheModel()
    {
        // 20 万压缩线：读过 10 个大文件，旧工具输出攒够一批就裁，不到压缩线不压
        var history = new List<ChatMessage> { ChatMessage.System("系统提示"), ChatMessage.User("整理这些文件") };
        for (var i = 0; i < 10; i++)
        {
            var call = new ToolCall("c" + i, "read_file", "{}");
            history.Add(ChatMessage.Assistant("", new[] { call }));
            history.Add(ChatMessage.ToolResult(call, new string('料', 9000)));
        }
        var gateway = new Gateway();
        var manager = Manager(1_048_576, 200_000, gateway);

        Assert.Null(await manager.PrepareAsync(history, CancellationToken.None));
        Assert.Empty(gateway.Requests);
        var trim = Assert.IsType<ContextTrim>(manager.LastTrim);
        Assert.Equal(ContextTrim.ToolOutputs, trim.Kind);
        Assert.Equal(6, trim.Count); // 最近 4 条不裁
        Assert.True(trim.TokensAfter < trim.TokensBefore);
        Assert.Contains("只留开头", trim.Describe());

        // 下一次没什么可裁的：不再报
        Assert.Null(await manager.PrepareAsync(history, CancellationToken.None));
        Assert.Null(manager.LastTrim);
    }
}
