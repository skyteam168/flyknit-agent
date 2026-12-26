using Flyknit.Core.Agent;
using Flyknit.Core.Agent.Extensions;
using Flyknit.Core.Experts;
using Flyknit.Core.Security;
using Flyknit.Core.Storage;
using Flyknit.Core.Terminal;
using Flyknit.Core.Tools;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>
/// 审计 P1-02：后台命令从 AgentHost.RunAsync 的分支搬成功能模块。对照拆之前的条件（办事模式 + 开关 + 有 run_shell + 专家没禁），
/// 出场时加的提示词和工具与原来一样，缺席时两样都没有。
/// </summary>
public class TerminalRunExtensionTests
{
    private sealed class Allow : IConfirmationHandler
    {
        public Task<ConfirmChoice> ConfirmAsync(ConfirmRequest request, CancellationToken ct) => Task.FromResult(ConfirmChoice.AllowOnce);
    }

    private static RunScope Scope(ConversationMode mode = ConversationMode.Agent, Expert? expert = null) => new()
    {
        Conversation = new Conversation { Id = "c1", Mode = mode },
        Expert = expert,
        Query = "启动开发服务器",
        RunId = "r1",
        Scene = "agent",
        Confirm = new Allow(),
    };

    private static readonly ITool Shell = new RunShellTool();

    [Fact]
    public async Task WhenOnItAddsTheSameGuideAndToolsAsBefore()
    {
        var c = await new TerminalRunExtension(() => true, () => Shell).PrepareAsync(Scope(), CancellationToken.None);

        Assert.NotNull(c);
        Assert.Equal(new[] { "shell_output", "shell_stop" }, c!.Tools.Select(t => t.Name));
        Assert.Equal(PromptBuilder.TerminalGuide.Trim(), c.SystemPrompt);
        // 和以前 PromptBuilder 里 BackgroundCommands = true 加的那段是同一段字
        var before = new PromptBuilder(null, null).Build(new PromptContext { Mode = ConversationMode.Agent, BackgroundCommands = true });
        Assert.Contains(c.SystemPrompt, before);
        Assert.Null(c.ModelId);
        Assert.Null(c.CapPermission);
    }

    [Theory]
    [InlineData(false, true, ConversationMode.Agent)]   // 安全中心开关关着
    [InlineData(true, false, ConversationMode.Agent)]   // 这台电脑没有 run_shell
    [InlineData(true, true, ConversationMode.Chat)]     // 对话模式没有工具
    [InlineData(true, true, ConversationMode.Translate)]
    public async Task OtherwiseItStaysOut(bool on, bool hasShell, ConversationMode mode)
    {
        var c = await new TerminalRunExtension(() => on, () => hasShell ? Shell : null).PrepareAsync(Scope(mode), CancellationToken.None);
        Assert.Null(c);
    }

    [Fact]
    public async Task AnExpertWithoutRunShellDoesNotGetIt()
    {
        var noShell = new Expert { Id = "e", Name = "只看文件", DisallowedTools = new() { "run_shell" } };
        Assert.Null(await new TerminalRunExtension(() => true, () => Shell).PrepareAsync(Scope(expert: noShell), CancellationToken.None));

        var withShell = new Expert { Id = "e2", Name = "运维" };
        Assert.NotNull(await new TerminalRunExtension(() => true, () => Shell).PrepareAsync(Scope(expert: withShell), CancellationToken.None));
    }

    [Fact]
    public void ItDoesNotJoinChatRounds()
    {
        IRunExtension<RunScope> ext = new TerminalRunExtension(() => true, () => Shell);
        Assert.False(ext.InChat);
        Assert.Empty(ext.Excludes);
    }
}
