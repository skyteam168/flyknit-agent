using Flyknit.Core.Agent;
using Flyknit.Core.Security;
using Flyknit.Core.Tasks;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>
/// 审计 R-03：各入口的 AgentOptions 收拢到 RunAssembly。这里把收拢前各入口自己写的公式原样抄下来当「对照」，
/// 对一批输入逐个比较，锁定收拢没有改变任何一个入口算出来的值。
/// </summary>
public class RunAssemblyTests
{
    private static SecuritySettings Security(int? budgetWan = null, bool plan = true, bool verify = true)
    {
        var items = new Dictionary<string, SecurityItem>
        {
            [SecuritySettings.PlanGuidance] = new() { Value = plan },
            [SecuritySettings.VerifyOutputs] = new() { Value = verify },
        };
        if (budgetWan is { } wan)
        {
            items[SecuritySettings.RunTokenBudget] = new() { Value = wan, Kind = "int" };
        }
        return new SecuritySettings(items);
    }

    private static readonly int?[] Budgets = { null, 0, 50, 200, 1000 };

    // ---------- 收拢前的公式（照抄，只用来对照） ----------

    /// <summary>收拢前 AgentHost.RunTokenLimit。</summary>
    private static long OldDesktopRunTokenLimit(SecuritySettings security, bool longMode)
    {
        var wan = security.Number(SecuritySettings.RunTokenBudget, (int)(AgentOptions.DefaultMaxRunTokens / 10_000));
        if (wan <= 0)
        {
            return 0;
        }
        var limit = wan * 10_000L;
        return longMode ? limit * 5 : limit;
    }

    /// <summary>收拢前 HeadlessSession.RunTokenLimit（不含长任务倍数，倍数在外面乘）。</summary>
    private static long OldCliRunTokenLimit(SecuritySettings security)
    {
        var wan = security.Number(SecuritySettings.RunTokenBudget, (int)(AgentOptions.DefaultMaxRunTokens / 10_000));
        return wan <= 0 ? 0 : wan * 10_000L;
    }

    [Fact]
    public void DesktopOptionsMatchTheOldFormula()
    {
        foreach (var budget in Budgets)
        foreach (var longMode in new[] { false, true })
        foreach (var baseSteps in new[] { 50, 100, 400 })
        foreach (var remaining in new long?[] { null, 0, 30_000, 50_000_000 })
        foreach (var runTokens in new long?[] { null, 0, 800_000 })
        foreach (var flags in new[] { (true, true), (false, true), (true, false) })
        {
            var security = Security(budget, flags.Item1, flags.Item2);
            var got = RunAssembly.ForMainRun(new RunAssembly.MainRun
            {
                Security = security,
                BaseMaxSteps = baseSteps,
                LongTask = longMode,
                RunTokens = runTokens,
                TaskRemaining = remaining,
                AutoContinues = longMode,
                InlineToolImages = longMode,
                ToolOutputDir = "D:/tmp/c1",
            });

            // 收拢前的 AgentHost.AgentOptionsFor
            Assert.Equal(longMode ? Math.Max(baseSteps, 300) : baseSteps, got.MaxSteps);
            Assert.Equal(TaskLedger.CapRunTokens(runTokens ?? OldDesktopRunTokenLimit(security, longMode), remaining), got.MaxRunTokens);
            Assert.Equal(longMode, got.AutoContinues);
            Assert.Equal(longMode, got.InlineToolImages);
            Assert.Equal(flags.Item1, got.PlanGuidance);
            Assert.Equal(flags.Item2, got.VerifyOutputs);
            Assert.Equal("D:/tmp/c1", got.ToolOutputDir);
        }
    }

    [Fact]
    public void CommandLineOptionsMatchTheOldFormula()
    {
        foreach (var budget in Budgets)
        foreach (var longTask in new[] { false, true })
        foreach (var left in new[] { false, true })
        {
            var security = Security(budget);
            var got = RunAssembly.ForMainRun(new RunAssembly.MainRun
            {
                Security = security,
                BaseMaxSteps = AgentOptions.DefaultMaxSteps,
                LongTask = longTask,
                AutoContinues = longTask && left,
                ToolOutputDir = null,
            });

            // 收拢前的 HeadlessSession 选项
            Assert.Equal(longTask ? Math.Max(AgentOptions.DefaultMaxSteps, LongTaskMode.Steps) : AgentOptions.DefaultMaxSteps, got.MaxSteps);
            Assert.Equal(longTask ? LongTaskMode.TokenLimit(OldCliRunTokenLimit(security)) : OldCliRunTokenLimit(security), got.MaxRunTokens);
            Assert.Equal(longTask && left, got.AutoContinues);
            Assert.False(got.InlineToolImages);
            Assert.Null(got.ToolOutputDir);
        }
    }

    [Fact]
    public void ExpertOptionsMatchTheOldFormula()
    {
        foreach (var (plan, verify) in new[] { (true, true), (false, false) })
        {
            var got = RunAssembly.ForExpert(Security(plan: plan, verify: verify), baseMaxSteps: 100, dispatchMaxSteps: 40, maxTokens: 300_000);
            // 收拢前的 AgentHost.Delegation.Options
            Assert.Equal(40, got.MaxSteps);
            Assert.Equal(300_000, got.MaxRunTokens);
            Assert.Equal(plan, got.PlanGuidance);
            Assert.Equal(verify, got.VerifyOutputs);
            // 没给落盘目录时和收拢前一样；识图不设
            Assert.Null(got.ToolOutputDir);
            Assert.False(got.InlineToolImages);
            Assert.False(got.AutoContinues);
        }
        Assert.Equal(30, RunAssembly.ForExpert(Security(), 30, 40, 1).MaxSteps);
        // 专家的长结果落盘（桌面端传 tool-outputs/experts）
        Assert.Equal("D:/tmp/experts", RunAssembly.ForExpert(Security(), 30, 40, 1, "D:/tmp/experts").ToolOutputDir);
    }

    [Fact]
    public void SubAgentOptionsMatchTheOldFormula()
    {
        var parent = new AgentOptions
        {
            MaxSteps = 120,
            MaxRunTokens = 9_000_000,
            PlanGuidance = true,
            VerifyOutputs = false,
            ToolOutputDir = "D:/tmp/c2",
            InlineToolImages = true,
            ToolTimeout = TimeSpan.FromSeconds(77),
            MaxToolOutputChars = 5555,
            AutoContinues = true,
        };

        var got = RunAssembly.ForSubAgent(parent, maxSteps: 30, maxTokens: 200_000);

        // 收拢前的 SubAgentRunner 选项
        Assert.Equal(30, got.MaxSteps);
        Assert.Equal(200_000, got.MaxRunTokens);
        Assert.False(got.PlanGuidance);
        Assert.False(got.VerifyOutputs);
        Assert.Equal("D:/tmp/c2", got.ToolOutputDir);
        Assert.True(got.InlineToolImages);
        Assert.Equal(TimeSpan.FromSeconds(77), got.ToolTimeout);
        Assert.Equal(5555, got.MaxToolOutputChars);
        Assert.False(got.AutoContinues); // 子代理不续跑（收拢前也没带过去）
        Assert.Equal(20, RunAssembly.ForSubAgent(new AgentOptions { MaxSteps = 20 }, 30, 1).MaxSteps);
    }

    [Fact]
    public void LongTaskTokenLimitKeepsUnlimitedUnlimited()
    {
        Assert.Equal(0, RunAssembly.RunTokenLimit(Security(0), longTask: true));
        Assert.Equal(AgentOptions.DefaultMaxRunTokens, RunAssembly.RunTokenLimit(Security(), longTask: false));
        Assert.Equal(AgentOptions.DefaultMaxRunTokens * LongTaskMode.TokenFactor, RunAssembly.RunTokenLimit(Security(), longTask: true));
    }
}
