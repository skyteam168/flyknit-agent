namespace Flyknit.Core.Platform;

/// <summary>
/// 给员工、给模型看的系统名。Windows（以及跑单测的 Linux）上和以前的文字完全一样，只有 Mac 换说法。
/// </summary>
public static class OsText
{
    /// <summary>Windows / Mac。</summary>
    public static string Name => OperatingSystem.IsMacOS() ? "Mac" : "Windows";

    /// <summary>「Windows 办公电脑」/「Mac 办公电脑」。</summary>
    public static string Computer => OperatingSystem.IsMacOS() ? "Mac 办公电脑" : "Windows 办公电脑";
}
