namespace Flyknit.Client.Services;

// 自动更新的状态和结果：Windows（UpdateService.cs）和 Mac（Flyknit.Mac/Mac/Services/UpdateService.cs）共用，界面只认这些

/// <summary>更新到了哪一步。界面照这个显示。</summary>
public enum UpdateStage
{
    /// <summary>没有新版本，或还没查过。</summary>
    None,
    Downloading,
    /// <summary>下好了、校验过了、解开了，等用户点「重启升级」或者等他退出程序。</summary>
    Ready,
    /// <summary>这台电脑装不上（装在 Program Files 而当前用户没有写权限之类）。</summary>
    NeedsIt,
}

/// <summary>用户点「检查更新」的结果。</summary>
public enum UpdateCheckOutcome
{
    UpToDate,
    /// <summary>有新版本，正在后台下载（可能是这次发现的，也可能之前就在下）。</summary>
    Downloading,
    /// <summary>新版本已下好，点「重启升级」就能装。</summary>
    Ready,
    /// <summary>新版本有，但这台电脑装不上，要 IT 协助。</summary>
    NeedsIt,
    /// <summary>连不上服务器之类。Message 里是原因。</summary>
    Failed,
    /// <summary>这一份程序不自动升级（Mac 版不是从 .app 里跑的，比如开发时直接运行），新版本找 IT 装。</summary>
    Manual,
}

public sealed record UpdateCheckResult(UpdateCheckOutcome Outcome, string Version, string Message);

public sealed record UpdateState(UpdateStage Stage, string Version, string Notes, double Progress, string Message)
{
    public static readonly UpdateState Idle = new(UpdateStage.None, "", "", 0, "");
}
