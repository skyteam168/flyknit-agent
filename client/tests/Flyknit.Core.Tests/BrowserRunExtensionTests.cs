using Flyknit.Core.Agent;
using Flyknit.Core.Agent.Extensions;
using Flyknit.Core.Browser;
using Flyknit.Core.Experts;
using Flyknit.Core.Security;
using Flyknit.Core.Storage;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>审计 P1-02：AI 浏览器从 AgentHost.RunAsync 的分支搬成功能模块，对照原来的条件和加的东西。</summary>
public class BrowserRunExtensionTests
{
    private sealed class Allow : IConfirmationHandler
    {
        public Task<ConfirmChoice> ConfirmAsync(ConfirmRequest request, CancellationToken ct) => Task.FromResult(ConfirmChoice.AllowOnce);
    }

    private static RunScope Scope(ConversationMode mode = ConversationMode.Agent, Expert? expert = null) => new()
    {
        Conversation = new Conversation { Id = "c1", Mode = mode },
        Expert = expert,
        Query = "打开 ERP 查库存",
        RunId = "r1",
        Scene = "agent",
        Confirm = new Allow(),
    };

    [Fact]
    public async Task WithABrowserItAddsTheSameGuideAndToolsAsBefore()
    {
        var c = await new BrowserRunExtension(_ => true).PrepareAsync(Scope(), CancellationToken.None);

        Assert.Equal(BrowserToolSet.All.Select(t => t.Name), c!.Tools.Select(t => t.Name));
        var before = new PromptBuilder(null, null).Build(new PromptContext { Mode = ConversationMode.Agent, BrowserAvailable = true });
        Assert.Equal(PromptBuilder.BrowserGuide.Trim(), c.SystemPrompt);
        Assert.Contains(c.SystemPrompt, before);
    }

    [Theory]
    [InlineData(false, ConversationMode.Agent)]   // 开关关着或界面没就绪：宿主给不出浏览器
    [InlineData(true, ConversationMode.Chat)]
    [InlineData(true, ConversationMode.Translate)]
    public async Task OtherwiseItStaysOut(bool available, ConversationMode mode)
    {
        Assert.Null(await new BrowserRunExtension(_ => available).PrepareAsync(Scope(mode), CancellationToken.None));
    }

    [Fact]
    public async Task AnExpertWithoutBrowserOpenGetsNoGuide()
    {
        // 和原来一样：专家禁了 browser_open 就不放说明；工具由宿主按专家的限制逐个筛（专家只做减法）
        var expert = new Expert { Id = "e", Name = "只读", DisallowedTools = new() { "browser_open" } };
        var c = await new BrowserRunExtension(_ => true).PrepareAsync(Scope(expert: expert), CancellationToken.None);
        Assert.Equal("", c!.SystemPrompt);
        Assert.DoesNotContain(c.Tools.Where(t => ExpertRuntime.Allows(expert, t)), t => t.Name == "browser_open");
    }
}
