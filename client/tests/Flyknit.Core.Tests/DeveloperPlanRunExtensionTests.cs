using Flyknit.Core.Agent;
using Flyknit.Core.Agent.Extensions;
using Flyknit.Core.Experts;
using Flyknit.Core.Git;
using Flyknit.Core.Security;
using Flyknit.Core.Storage;
using Flyknit.Core.Tools;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>
/// 审计 P1-02（C2 做法 A）：开发者工具、计划模式 / 预演的说明从 AgentHost.RunAsync 的分支搬成功能模块，
/// 对照原来的条件和加的东西（工具、说明原文）。
/// </summary>
public class DeveloperPlanRunExtensionTests
{
    private sealed class Allow : IConfirmationHandler
    {
        public Task<ConfirmChoice> ConfirmAsync(ConfirmRequest request, CancellationToken ct) => Task.FromResult(ConfirmChoice.AllowOnce);
    }

    private static RunScope Scope(ConversationMode mode = ConversationMode.Agent, Expert? expert = null, bool readOnly = false) => new()
    {
        Conversation = new Conversation { Id = "c1", Mode = mode },
        Expert = expert,
        Query = "改一下登录页",
        RunId = "r1",
        Scene = "code",
        ReadOnlyRun = readOnly,
        Confirm = new Allow(),
    };

    private static SecuritySettings Dev(bool on) => new(new Dictionary<string, SecurityItem>
    {
        [SecuritySettings.DeveloperTools] = new() { Value = on },
    });

    private static IReadOnlyList<ITool> Pr() => PullRequestToolSet.Create(null);

    // ---------- 开发者工具 ----------

    [Fact]
    public async Task DeveloperToolsAddTheSameToolsAndGuideAsBefore()
    {
        var c = await new DeveloperToolsRunExtension(() => Dev(true), Pr).PrepareAsync(Scope(), CancellationToken.None);

        // 原来：DeveloperToolSet 的 6 个 + PR 工具 3 个
        Assert.Equal(DeveloperToolSet.All.Select(t => t.Name).Concat(Pr().Select(t => t.Name)), c!.Tools.Select(t => t.Name));
        // 说明原文和原来 PromptBuilder 里那段一样（只是位置挪到系统提示词末尾）
        var before = new PromptBuilder(null, null).Build(new PromptContext { Mode = ConversationMode.Agent, DeveloperTools = true });
        Assert.Equal(PromptBuilder.DeveloperGuide.Trim(), c.SystemPrompt);
        Assert.Contains(c.SystemPrompt, before);
    }

    [Theory]
    [InlineData(false, ConversationMode.Agent)]   // IT 没打开「开发者工具」（默认关）
    [InlineData(true, ConversationMode.Chat)]     // 对话模式没有工具（不变量 4）
    [InlineData(true, ConversationMode.Translate)]
    public async Task DeveloperToolsOtherwiseStayOut(bool on, ConversationMode mode)
    {
        Assert.Null(await new DeveloperToolsRunExtension(() => Dev(on), Pr).PrepareAsync(Scope(mode), CancellationToken.None));
        Assert.Empty(DeveloperToolsRunExtension.ToolsFor(Dev(on), mode, null, Pr()));
    }

    [Fact]
    public async Task AnExpertNarrowsDeveloperToolsAndBlockingAllOfThemKeepsItOut()
    {
        // 专家只做减法：禁了 grep，其余照给
        var noGrep = new Expert { Id = "e1", Name = "前端", DisallowedTools = new() { "grep" } };
        var c = await new DeveloperToolsRunExtension(() => Dev(true), Pr).PrepareAsync(Scope(expert: noGrep), CancellationToken.None);
        Assert.DoesNotContain(c!.Tools, t => t.Name == "grep");
        Assert.Contains(c.Tools, t => t.Name == "git_diff");

        // 6 个开发者工具都禁了：和原来一样，连 PR 工具和说明都不给、不走 code 场景
        var none = new Expert { Id = "e2", Name = "只看", DisallowedTools = DeveloperToolSet.All.Select(t => t.Name).ToList() };
        Assert.Null(await new DeveloperToolsRunExtension(() => Dev(true), Pr).PrepareAsync(Scope(expert: none), CancellationToken.None));
        Assert.Empty(DeveloperToolsRunExtension.ToolsFor(Dev(true), ConversationMode.Agent, none, Pr()));
    }

    // ---------- 计划模式 / 预演 ----------

    [Fact]
    public async Task ReadOnlyRunsGetThePlanOrRehearsalGuideAsBefore()
    {
        var plan = await new PlanModeRunExtension(_ => false).PrepareAsync(Scope(readOnly: true), CancellationToken.None);
        var planBefore = new PromptBuilder(null, null).Build(new PromptContext { Mode = ConversationMode.Agent, PlanMode = true });
        Assert.Equal(PlanMode.Guide.Trim(), plan!.SystemPrompt);
        Assert.Contains(plan.SystemPrompt, planBefore);

        // 预演优先（原来 PromptBuilder 里也是先看预演）
        var rehearsal = await new PlanModeRunExtension(_ => true).PrepareAsync(Scope(readOnly: true), CancellationToken.None);
        var rehearsalBefore = new PromptBuilder(null, null).Build(new PromptContext { Mode = ConversationMode.Agent, PlanMode = true, Rehearsal = true });
        Assert.Equal(PlanMode.RehearsalGuide.Trim(), rehearsal!.SystemPrompt);
        Assert.Contains(rehearsal.SystemPrompt, rehearsalBefore);

        // 只放说明：权限封顶、只读工具过滤由宿主按 ReadOnlyRun 做，不靠这个扩展
        Assert.Empty(plan.Tools);
        Assert.Null(plan.AllowTool);
        Assert.Null(plan.CapPermission);
    }

    [Theory]
    [InlineData(false, ConversationMode.Agent)]
    [InlineData(true, ConversationMode.Chat)]
    public async Task OrdinaryRunsGetNoPlanGuide(bool readOnly, ConversationMode mode)
    {
        Assert.Null(await new PlanModeRunExtension(_ => true).PrepareAsync(Scope(mode, readOnly: readOnly), CancellationToken.None));
    }
}
