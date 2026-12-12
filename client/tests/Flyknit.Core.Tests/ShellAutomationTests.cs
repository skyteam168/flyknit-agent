using Flyknit.Core.Security;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>
/// 操作程序窗口的脚本命令（技能脚本 + 句柄 + 剪贴板 + 截图存到临时文件夹）：完全权限下不该再因为路径写法、赋值写法弹窗，
/// 同时看不出位置的路径、危险的 .NET 调用照样要问。
/// </summary>
public class ShellAutomationTests : IDisposable
{
    private static readonly CommandPolicy Policy = CommandPolicy.Default();
    private readonly string _ws = Directory.CreateTempSubdirectory("aiwork").FullName;
    private readonly string _temp = Directory.CreateTempSubdirectory("flyknit-temp").FullName;
    private readonly string? _oldTemp = Environment.GetEnvironmentVariable("FLYKNIT_TEST_TEMP");

    // 这些都是 PowerShell 写法：在 Mac / Linux 上跑测试时也按 Windows 的命令规则判
    private readonly IDisposable _dialect = CommandAnalyzer.UseDialect(unix: false);

    public ShellAutomationTests() => Environment.SetEnvironmentVariable("FLYKNIT_TEST_TEMP", _temp);

    public void Dispose()
    {
        _dialect.Dispose();
        Environment.SetEnvironmentVariable("FLYKNIT_TEST_TEMP", _oldTemp);
        Directory.Delete(_ws, true);
        Directory.Delete(_temp, true);
    }

    private string Script => Path.Combine(_ws, "skills", "erp", "scripts", "win_shot.ps1");

    [Fact]
    public void PowerShellEnvPathsAreResolved()
    {
        var r = PathResolver.Resolve("$env:FLYKNIT_TEST_TEMP/bt2.png", _ws);
        Assert.Equal(PathCertainty.Resolved, r.Certainty);
        Assert.StartsWith(PathResolver.RealPath(_temp), r.Full);
        // $env 前缀不区分大小写，和 PowerShell 一样（变量名本身在 Windows 上也不区分，Linux 上区分）
        Assert.Equal(PathCertainty.Resolved, PathResolver.Resolve("$ENV:FLYKNIT_TEST_TEMP/x.txt", _ws).Certainty);
    }

    [Fact]
    public void UndefinedOrBracedEnvStaysUnknown()
    {
        Assert.Equal(PathCertainty.Unresolvable, PathResolver.Resolve("$env:FLYKNIT_NOT_DEFINED_X/a.txt", _ws).Certainty);
        Assert.Equal(PathCertainty.Unresolvable, PathResolver.Resolve("${env:FLYKNIT_TEST_TEMP}/a.txt", _ws).Certainty);
        Assert.Equal(PathCertainty.Unresolvable, PathResolver.Resolve("$out/a.txt", _ws).Certainty);
    }

    [Fact]
    public void ScreenshotToTempRunsInFullPermission()
    {
        // 截图里那条：句柄赋值 + 技能脚本 + 输出到 $env:TEMP + 读回结果
        var command = $"$bt=[Convert]::ToInt64('0x1C12EA',16); powershell -File {Script} -Handle $bt -Scale 2 -OutPng \"$env:FLYKNIT_TEST_TEMP/bt2.png\" -OutTxt \"$env:FLYKNIT_TEST_TEMP/bt2.txt\" | Out-Null; Get-Content \"$env:FLYKNIT_TEST_TEMP/bt2.txt\" | Select-Object -Skip 8 -First 14";
        var d = PermissionRules.ForCommand(Policy, PermissionMode.Full, _ws, command, _ws);
        Assert.Equal(RiskLevel.Auto, d.Level);
    }

    [Fact]
    public void UnclearPathInFullPermissionStillAsksAndSaysWhy()
    {
        var command = $"powershell -File {Script} -OutPng \"$env:FLYKNIT_NOT_DEFINED_X/bt2.png\"";
        var d = PermissionRules.ForCommand(Policy, PermissionMode.Full, _ws, command, _ws);
        Assert.Equal(RiskLevel.Confirm, d.Level);
        Assert.StartsWith("命令里有看不出位置或受保护的路径：", d.Reason);
        Assert.Contains("$env:FLYKNIT_NOT_DEFINED_X", d.Reason);
    }

    [Theory]
    [InlineData("$oa=[Convert]::ToInt64('0x6142A',16)")]
    [InlineData("$n = 3")]
    [InlineData("$name='PCN'")]
    [InlineData("$x=[Math]::Max(1, 2)")]
    public void PureAssignmentsAreJustAssignments(string command) =>
        Assert.Equal(CommandEffect.Read, CommandAnalyzer.Analyze(command).Segments.Single().Effect);

    [Theory]
    [InlineData("$x=[IO.File]::Delete('C:/data/a.csv')")]
    [InlineData("$x=[Convert]::ToInt64($y,16)")]
    [InlineData("$x=$(Remove-Item a.txt)")]
    [InlineData("$x=\"$(whoami)\"")]
    [InlineData("$env:Path=$evil")]
    public void AssignmentsThatCouldDoThingsAreNot(string command) =>
        Assert.NotEqual(CommandEffect.Read, CommandAnalyzer.Analyze(command).Segments.Single().Effect);

    [Fact]
    public void ClipboardAndOutNull()
    {
        Assert.Equal(CommandEffect.Read, CommandAnalyzer.Analyze("Get-Clipboard -Raw").Segments.Single().Effect);
        Assert.Equal(CommandEffect.Read, CommandAnalyzer.Analyze("Out-Null").Segments.Single().Effect);
        Assert.Equal(CommandEffect.Write, CommandAnalyzer.Analyze("Set-Clipboard -Value '计划员26120036'").Segments.Single().Effect);
    }

    [Fact]
    public void WorkspaceModeClipboardStepRunsWithoutAsking()
    {
        // 「工作区内修改」：赋值 + 改剪贴板 + 等一下，都不该问（脚本本身才是认不出的那段）
        var d = PermissionRules.ForCommand(Policy, PermissionMode.Workspace, _ws, "$oa=[Convert]::ToInt64('0x6142A',16); Set-Clipboard -Value '计划员26120036'; Start-Sleep -Milliseconds 500", _ws);
        Assert.Equal(RiskLevel.Auto, d.Level);
    }

    [Fact]
    public void DestructiveStillNeverAutomatic()
    {
        var d = PermissionRules.ForCommand(Policy, PermissionMode.Full, _ws, "$t=\"$env:FLYKNIT_TEST_TEMP\"; Remove-Item -Recurse -Force C:/Users/someone/Documents", _ws);
        Assert.Equal(RiskLevel.Confirm, d.Level);
    }
}
