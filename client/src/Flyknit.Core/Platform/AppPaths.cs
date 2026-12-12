namespace Flyknit.Core.Platform;

/// <summary>
/// 本机数据放在哪。Windows 和以前完全一样（%APPDATA%\Flyknit、C:\ProgramData\FlyknitBuddy）；
/// Mac 按苹果的约定放「应用程序支持」：.NET 在 Mac 上给的 ApplicationData 是 ~/.config、
/// CommonApplicationData 是 /usr/share（系统卷，只读），都不是 Mac 程序该放东西的地方。
/// </summary>
public static class AppPaths
{
    /// <summary>员工自己的数据：Windows %APPDATA%\Flyknit；Mac ~/Library/Application Support/Flyknit。</summary>
    public static string UserData => OperatingSystem.IsMacOS()
        ? Path.Combine(Home, "Library", "Application Support", "Flyknit")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Flyknit");

    /// <summary>IT 统一下发、员工只读的数据（机器级技能、指令文件、语言服务）：Windows C:\ProgramData\FlyknitBuddy；Mac /Library/Application Support/FlyknitBuddy。</summary>
    public static string MachineData => OperatingSystem.IsMacOS()
        ? "/Library/Application Support/FlyknitBuddy"
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FlyknitBuddy");

    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
}
