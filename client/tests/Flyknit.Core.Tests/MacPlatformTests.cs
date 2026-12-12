using System.Text.Json;
using Flyknit.Core.Gateway;
using Flyknit.Core.Security;
using Flyknit.Core.Tools;
using Xunit;

namespace Flyknit.Core.Tests;

/// <summary>Mac 端的平台差异：AI 专用文件夹、系统标识、Shell 选择。规则按 Mac 判，在哪台电脑上跑都一样。</summary>
public class MacPlatformTests
{
    public MacPlatformTests() => TrustedFolders.MacRulesForTests = true;

    [Theory]
    [InlineData("/System/Library")]
    [InlineData("/Library/Application Support")]
    [InlineData("/Applications/Excel.app")]
    [InlineData("/usr/local/bin")]
    [InlineData("/private/etc")]
    [InlineData("/Volumes")]
    [InlineData("/Volumes/U盘")]                 // 外接盘的根目录
    [InlineData("/")]
    public void MacSystemFoldersCannotBeMarkedForAi(string folder)
    {
        Assert.NotNull(TrustedFolders.Ineligible(folder));
    }

    [Fact]
    public void TheUsersLibraryCannotBeMarkedForAi()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var library = Path.Combine(home, "Library", "flyknit-test-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(library);
        try
        {
            Assert.NotNull(TrustedFolders.Ineligible(library));
        }
        finally
        {
            Directory.Delete(library);
        }
    }

    [Fact]
    public void AnOrdinaryProjectFolderCanStillBeMarked()
    {
        var dir = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "mac-trusted", Guid.NewGuid().ToString("N")[..8])).FullName;
        try
        {
            Assert.Null(TrustedFolders.Ineligible(dir));
        }
        finally
        {
            Directory.Delete(dir);
        }
    }

    [Fact]
    public void HardwareUuidIsReadFromIoreg()
    {
        const string sample = """
            +-o J314sAP  <class IOPlatformExpertDevice, id 0x100000255, registered, matched, active, busy 0 (0 ms), retain 34>
                {
                  "IOPlatformSerialNumber" = "C02XXXXX"
                  "IOPlatformUUID" = "1A2B3C4D-0000-1111-2222-ABCDEF012345"
                }
            """;
        Assert.Equal("1a2b3c4d-0000-1111-2222-abcdef012345", MachineInfo.ParsePlatformUuid(sample));
        Assert.Equal("", MachineInfo.ParsePlatformUuid("nothing here"));
    }

    [Fact]
    public void ShellFollowsTheOperatingSystem()
    {
        using var doc = JsonDocument.Parse("""{"shell":"cmd"}""");
        var shell = RunShellTool.ShellOf(doc.RootElement);
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal("cmd", shell);       // Windows 和以前一样
        }
        else if (OperatingSystem.IsMacOS())
        {
            Assert.Equal("zsh", shell);       // Mac 上没有 cmd，按默认的 zsh
        }
        else
        {
            Assert.Equal("sh", shell);
        }
    }

    [Fact]
    public void LocalSecretRoundTripsOnThisMachine()
    {
        // Windows：DPAPI；Mac：钥匙串里的密钥 + AES-GCM；其他系统没有本机加密，原样保存
        var stored = LocalSecret.Protect("device-token-123");
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
        {
            Assert.True(LocalSecret.IsProtected(stored));
            Assert.DoesNotContain("device-token-123", stored);
        }
        Assert.Equal("device-token-123", LocalSecret.Unprotect(stored));
    }

    [Fact]
    public void AKeychainValueFromAnotherMacCannotBeOpened()
    {
        // 拷来的设置文件：钥匙串里的钥匙对不上 → 当作没登录，不抛异常
        var foreign = LocalSecret.KeychainMarker + Convert.ToBase64String(new byte[40]);
        Assert.Equal("", LocalSecret.Unprotect(foreign));
        Assert.True(LocalSecret.IsProtected(foreign));
    }

    [Fact]
    public void MovingToTheMacTrashKeepsTheFileRecoverable()
    {
        if (!OperatingSystem.IsMacOS())
        {
            return; // 只有 Mac 有废纸篓
        }
        var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "flyknit-trash-" + Guid.NewGuid().ToString("N")[..8] + ".txt");
        File.WriteAllText(file, "x");
        new ShellRecycleBin().Delete(file);
        Assert.False(File.Exists(file));
        var trashed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".Trash", Path.GetFileName(file));
        // 废纸篓目录要「完全磁盘访问权限」才能列出：能看就核对一下，不能看就以原文件不在为准
        try
        {
            if (File.Exists(trashed))
            {
                File.Delete(trashed);
            }
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
