using System.Text.Json;
using Flyknit.Core.Agent;
using Flyknit.Core.Security;
using Flyknit.Core.Storage;
using Flyknit.Core.Tools;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>
/// calculate：长任务评测 A 题「数错了还报完成」的修复。模型统计几百个数字时用它算，不心算。
/// </summary>
public class CalculateToolTests
{
    private static async Task<ToolResult> Run(string expression, string label = "")
    {
        var json = JsonSerializer.Serialize(new { expression, label });
        using var doc = JsonDocument.Parse(json);
        return await new CalculateTool().ExecuteAsync(doc.RootElement.Clone(), null!, CancellationToken.None);
    }

    [Theory]
    [InlineData("736+704+899", "2339")]
    [InlineData("1+2*3", "7")]
    [InlineData("(1+2)*3", "9")]
    [InlineData("10-4-3", "3")]
    [InlineData("-5+2", "-3")]
    [InlineData("100/8", "12.5")]
    [InlineData("228 + 136", "364")]
    [InlineData("round(900/20217*100, 2)", "4.45")]
    [InlineData("round(2.345, 2)", "2.35")] // 四舍五入，不是银行家舍入（那样是 2.34）
    [InlineData("round(2.5)", "3")]
    [InlineData("round(900/20217*100,2)", "4.45")] // 评测里模型这样写（逗号后没空格），以前被当成千位逗号拒掉，连错 12 次被停
    [InlineData("round(1+round(2.25,1),1)", "3.3")]
    [InlineData("０.１＋０.２", "0.3")] // 全角数字和符号；decimal 没有 0.30000000000000004 的问题
    [InlineData("（3＋4）×2÷7", "2")]
    public void EvaluatesArithmetic(string expr, string expected)
    {
        var (value, _) = CalculateTool.Evaluate(expr);
        Assert.Equal(expected, CalculateTool.Format(value));
    }

    [Fact]
    public async Task SumsHundredsOfNumbersExactlyAndCountsTerms()
    {
        // 评测 A 题那样：一台机器 72 天、每天几百双，几百个数相加
        var rng = new Random(7);
        var nums = Enumerable.Range(0, 300).Select(_ => rng.Next(300, 900)).ToList();
        var r = await Run(string.Join("+", nums), "01 号机总产量");
        Assert.True(r.Ok);
        Assert.Equal($"01 号机总产量 = {nums.Sum()}（式子里共 300 个数）", r.Output);
    }

    [Theory]
    [InlineData("20,217+1", "千位逗号")]
    [InlineData("5%", "%")]
    [InlineData("1+", "没写完")]
    [InlineData("2*(3+4", "缺「)」")]
    [InlineData("1.2.3+1", "不是一个数")]
    [InlineData("abs(3)", "看不懂")]
    [InlineData("", "空的")]
    [InlineData("round(1.5, 2.5)", "整数")]
    [InlineData("round(20,217/3, 2)", "整数")] // round 里真写了千位逗号：报错，不悄悄算错
    [InlineData("1+round(2,1)+20,217", "千位逗号")]
    public async Task RejectsWhatItCannotReadWithAPlainReason(string expr, string reason)
    {
        var r = await Run(expr);
        Assert.False(r.Ok);
        Assert.Contains(reason, r.Output);
    }

    [Fact]
    public async Task DivideByZeroAndDeepNestingAndHugeInputFailSafely()
    {
        Assert.Contains("除数是 0", (await Run("1/(2-2)")).Output);
        Assert.Contains("太深", (await Run(new string('(', 5000) + "1" + new string(')', 5000))).Output);
        Assert.Contains("太长", (await Run(string.Join("+", Enumerable.Repeat("123", 6000)))).Output);
        Assert.Contains("太大", (await Run("79228162514264337593543950335*10")).Output);
    }

    [Fact]
    public void NeverAsksForConfirmationAndIsRegisteredForDesktopAndCli()
    {
        using var doc = JsonDocument.Parse("""{"expression":"1+1"}""");
        Assert.Equal(RiskLevel.Auto, new CalculateTool().Assess(doc.RootElement, null!).Level);
        Assert.NotNull(ToolRegistry.CreateDefault().Get("calculate"));
        // 计划模式（只读一轮）只去掉写类工具，计算留着
        Assert.NotNull(PlanMode.Filter(ToolRegistry.CreateDefault()).Get("calculate"));
        Assert.DoesNotContain("calculate", Flyknit.Core.Headless.HeadlessSession.Excluded);
    }

    [Fact]
    public void AgentPromptAsksToTallyInNotesAndCheckBeforeFinishing()
    {
        var agent = new PromptBuilder(null, null).Build(new PromptContext { Mode = ConversationMode.Agent });
        Assert.Contains("calculate", agent);
        Assert.Contains("不要心算", agent);
        Assert.Contains("没有重复记", agent);
        // 对话模式没有工具，不放这条
        var chat = new PromptBuilder(null, null).Build(new PromptContext { Mode = ConversationMode.Chat });
        Assert.DoesNotContain("calculate", chat);
    }
}
