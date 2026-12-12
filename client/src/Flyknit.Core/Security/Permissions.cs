using System.Text.RegularExpressions;

namespace Flyknit.Core.Security;

/// <summary>
/// 用户为任务选择的权限模式。无论哪种模式，管理员下发的禁止规则（rm -rf、format、修改系统目录等）始终生效。
/// </summary>
public enum PermissionMode
{
    /// <summary>仅可查看：只能读取文件、执行查询类命令，任何修改都会被阻止。</summary>
    ReadOnly,

    /// <summary>工作区内修改（默认）：只能在工作区内创建、修改文件；执行命令需要确认，同样的命令确认一次后自动通过。</summary>
    Workspace,

    /// <summary>完全权限：可以修改工作区外的文件，普通命令无需确认（危险命令仍被阻止，删除工作区外的文件仍需确认）。</summary>
    Full,
}

public static class PermissionModes
{
    public static string ToText(PermissionMode mode) => mode switch
    {
        PermissionMode.ReadOnly => "readonly",
        PermissionMode.Full => "full",
        _ => "workspace",
    };

    public static PermissionMode Parse(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "readonly" or "read_only" or "read-only" => PermissionMode.ReadOnly,
        "full" => PermissionMode.Full,
        _ => PermissionMode.Workspace,
    };

    /// <summary>给模型看的权限说明。</summary>
    public static string Describe(PermissionMode mode, string? workspace) => mode switch
    {
        PermissionMode.ReadOnly =>
            "仅可查看：只能读取文件、查看目录和执行查询类命令，不能创建、修改、删除文件，也不能执行会修改电脑的命令。需要修改时请告诉用户切换权限。",
        PermissionMode.Full =>
            $"完全权限：可以修改工作区以外的文件，普通命令直接执行。删除、覆盖工作区外的数据仍会请用户确认。仍然优先把产出文件放在工作区 {workspace} 内。",
        _ =>
            $"工作区内修改：只能在工作区 {workspace} 内创建和修改文件；工作区外的文件只能读取。\n"
            + "查询类命令和在工作区内生成文件的命令（mkdir、npm install、构建等）会直接执行，不打扰用户；"
            + "删除、覆盖、改注册表 / 服务 / 账号、装卸软件这类命令每次都会请用户确认。"
            + "所以不用为了省确认把多条命令拼成一条——拼在一起只会让整条都按最危险的那段处理。",
    };
}

/// <summary>
/// 把权限模式、工作区和命令策略结合起来，给出每个操作的最终判定。
/// 判定顺序：管理员禁止规则 → 权限模式 → 工作区范围。
/// </summary>
public static class PermissionRules
{
    // 命令中出现的绝对路径：C:\xxx、D:/xxx、\\server\share\xxx
    private static readonly Regex AbsolutePath = new(
        @"(?<![\w])(?:[A-Za-z]:[\\/][^\s""'|;&<>,()]*|\\\\[^\s""'|;&<>,()\\]+\\[^\s""'|;&<>,()]*)",
        RegexOptions.Compiled);

    /// <summary>写入或删除路径。</summary>
    /// <param name="trusted">工作区是员工标的 AI 专用文件夹（而且 IT 允许）：工作区里面的删除不再确认，见 <see cref="TrustedFolders"/>。</param>
    public static PolicyDecision ForWrite(CommandPolicy policy, PermissionMode mode, string? workspace, string fullPath, bool delete, bool trusted = false)
    {
        var baseline = policy.EvaluateWrite(fullPath);
        if (baseline.Level == RiskLevel.Blocked)
        {
            return baseline;
        }

        var inWorkspace = IsInWorkspace(fullPath, workspace);
        switch (mode)
        {
            case PermissionMode.ReadOnly:
                return PolicyDecision.Blocked("当前是“仅可查看”权限，不能创建、修改或删除文件。需要修改时，请在输入框下方把权限切换为“工作区内修改”");

            case PermissionMode.Workspace:
                if (!inWorkspace)
                {
                    return PolicyDecision.Blocked(
                        $"当前是“工作区内修改”权限，只能修改工作区 {workspace} 内的文件。请把文件放在工作区内，或让用户切换到“完全权限”");
                }
                return !delete ? PolicyDecision.Auto("工作区内的文件")
                    : trusted ? PolicyDecision.Auto("AI 专用文件夹里的文件（会移入回收站）")
                    : PolicyDecision.Confirm("删除文件需要确认（会移入回收站）");

            default: // Full
                if (delete && !inWorkspace)
                {
                    return PolicyDecision.Confirm("删除工作区外的文件需要确认（会移入回收站）");
                }
                return PolicyDecision.Auto(inWorkspace ? "工作区内的文件" : "完全权限");
        }
    }

    /// <summary>
    /// 执行 Shell 命令。判定顺序：禁止规则 → 副作用分级 → 权限模式 → 工作区范围。
    ///
    /// 核心是「只有真正会动数据或系统的命令才打断用户」：
    /// 只读命令任何模式都自动跑；在工作区里新建、写文件、跑构建这类也自动跑；
    /// 删除、覆盖、改注册表 / 服务 / 账号、装卸软件永远要人确认，而且不能被规则放行。
    /// </summary>
    /// <param name="trusted">
    /// 工作区是员工标的 AI 专用文件夹（而且 IT 允许）：只动这个文件夹的命令——包括认不出的（python 脚本）和高危的（删除、覆盖）——
    /// 和完全权限一样自动执行；碰到文件夹外的路径照样按权限档走。禁止规则、命令里的动态执行照样拦 / 问（在这之前就判了）。
    /// </param>
    public static PolicyDecision ForCommand(CommandPolicy policy, PermissionMode mode, string? workspace, string command, string workingDirectory, string shell = "powershell", bool trusted = false)
    {
        var baseline = policy.EvaluateCommand(command, workingDirectory);
        if (baseline.Level == RiskLevel.Blocked)
        {
            return baseline;
        }

        var effect = baseline.Effect;
        var outside = OutsidePaths(command, workspace, workingDirectory);
        // 动态执行（& $cmd、管道给 iex、Base64 编码命令、下载即执行）：实际跑什么看不出来，任何权限档、AI 专用文件夹都要人点。
        // 以前这里只看了副作用分级，完全权限下会直接跑
        var indirect = baseline.Level == RiskLevel.Confirm && CommandAnalyzer.Analyze(command).HasIndirection;

        if (mode == PermissionMode.ReadOnly)
        {
            return effect == CommandEffect.Read
                ? baseline
                : PolicyDecision.Blocked("当前是“仅可查看”权限，只能执行查询类命令。需要执行这条命令时，请让用户切换权限");
        }

        if (effect == CommandEffect.Read && !indirect)
        {
            return PolicyDecision.Auto(baseline.Reason) with { Effect = effect };
        }

        if (mode == PermissionMode.Workspace && !IsInWorkspace(workingDirectory, workspace))
        {
            return PolicyDecision.Blocked($"当前是“工作区内修改”权限，命令只能在工作区 {workspace} 内执行");
        }

        // 高危命令：删除、覆盖、改系统。任何模式、任何规则都不能跳过确认
        if (indirect)
        {
            return PolicyDecision.Confirm(baseline.Reason) with { Effect = effect };
        }

        var insideTrusted = trusted && mode != PermissionMode.ReadOnly && outside.Count == 0 && IsInWorkspace(workingDirectory, workspace);
        if (insideTrusted && effect is CommandEffect.Destructive or CommandEffect.Unknown)
        {
            return PolicyDecision.Auto($"AI 专用文件夹，只影响文件夹里面：{baseline.Reason}") with { Effect = effect };
        }

        if (effect == CommandEffect.Destructive)
        {
            var where = outside.Count > 0 ? $"，涉及工作区外的路径：{string.Join("、", outside.Take(3))}" : "";
            if (mode == PermissionMode.Full && outside.Count == 0 && IsInWorkspace(workingDirectory, workspace))
            {
                return PolicyDecision.Auto($"完全权限，且只影响工作区内：{baseline.Reason}") with { Effect = effect };
            }
            return PolicyDecision.Confirm($"{baseline.Reason}{where}") with { Effect = effect };
        }

        // 认不出来的命令：保守确认，但允许用户把它变成规则（规则下次仍要重新过一遍分级）
        if (effect == CommandEffect.Unknown)
        {
            if (mode == PermissionMode.Full && outside.Count == 0)
            {
                return PolicyDecision.Auto("完全权限") with { Effect = effect };
            }
            // 完全权限本来就能改工作区外的文件（write_file 直接放行），命令里提到工作区外的路径也一样：
            // 比如 python -c 里读 ~\Documents\Flyknit\output 的结果。
            // 路径解析不出来（变量、通配符），或者落在系统目录、磁盘根目录这些受保护的地方，照样问
            if (mode == PermissionMode.Full && OutsideAllOrdinary(policy, command, workspace, workingDirectory))
            {
                return PolicyDecision.Auto("完全权限（涉及的工作区外路径都是普通文件夹）") with { Effect = effect };
            }
            // 完全权限下还要问，原因是路径（看不出位置的变量、受保护的目录）而不是命令本身：照实说，员工和 AI 才知道怎么改
            var reason = mode == PermissionMode.Full && outside.Count > 0
                ? $"命令里有看不出位置或受保护的路径：{string.Join("、", outside.Take(3))}（{baseline.Reason}）"
                : baseline.Reason;
            return PolicyDecision.Confirm(reason)
                with { Effect = effect, Rule = Candidate(policy, shell, command, workspace, baseline) };
        }

        // 写入类：工作区内自动，碰到工作区外的路径才问
        if (outside.Count > 0 && mode != PermissionMode.Full)
        {
            return PolicyDecision.Confirm($"命令会写到工作区外：{string.Join("、", outside.Take(3))}")
                with { Effect = effect, Rule = Candidate(policy, shell, command, workspace, baseline) };
        }
        return PolicyDecision.Auto(baseline.Reason) with { Effect = effect };
    }

    /// <summary>生成「以后自动执行」的规则候选。拿不到前缀（复合命令、解释器、高危）就返回 null。</summary>
    private static ApprovalCandidate? Candidate(CommandPolicy policy, string shell, string command, string? workspace, PolicyDecision baseline)
    {
        if (baseline.Effect == CommandEffect.Destructive)
        {
            return null;
        }
        var prefix = CommandAnalyzer.SuggestRulePrefix(command);
        if (prefix is null || prefix.Length == 0)
        {
            return null;
        }
        var scope = string.IsNullOrWhiteSpace(workspace) ? "*" : workspace;
        return new ApprovalCandidate(
            "run_shell",
            shell,
            command,
            prefix,
            scope,
            scope == "*" ? $"{prefix} *" : $"{prefix} *（在 {scope} 内）");
    }

    /// <summary>
    /// 在已有判定上叠加网络白名单的结论。只会更严，不会更松：
    /// 白名单外的网址直接阻止；看不出访问哪里的联网命令至少要人确认，而且不给「以后自动执行」——
    /// 同一个命令前缀下次访问的可能是另一个网站。
    /// </summary>
    public static PolicyDecision ForNetwork(PolicyDecision decision, PolicyDecision? network)
    {
        if (network is null || decision.Level == RiskLevel.Blocked)
        {
            return decision;
        }
        if (network.Level == RiskLevel.Blocked)
        {
            return network with { Effect = decision.Effect };
        }
        if (network.Level == RiskLevel.Confirm)
        {
            return decision.Level == RiskLevel.Confirm
                ? decision with { Reason = $"{decision.Reason}；{network.Reason}", Rule = null }
                : network with { Effect = decision.Effect };
        }
        return decision;
    }

    /// <summary>运行脚本或可执行文件（open_app 打开脚本时）。</summary>
    public static PolicyDecision ForScript(CommandPolicy policy, PermissionMode mode, string fullPath)
    {
        var script = policy.EvaluateScript(fullPath);
        if (script.Level == RiskLevel.Blocked)
        {
            return script;
        }
        return mode switch
        {
            PermissionMode.ReadOnly => PolicyDecision.Blocked("当前是“仅可查看”权限，不能运行脚本"),
            PermissionMode.Full => PolicyDecision.Auto("完全权限"),
            _ => PolicyDecision.Confirm("运行脚本需要确认"),
        };
    }

    public static bool IsInWorkspace(string fullPath, string? workspace)
    {
        // 走 PathResolver 而不是字符串前缀比较：工作区里放一个指向 C:\ 的
        // junction，前缀比较会认为它还在工作区内
        return !string.IsNullOrWhiteSpace(workspace) && PathResolver.IsUnder(fullPath, workspace);
    }

    /// <summary>
    /// 命令里出现的、不在工作区内的路径。
    ///
    /// 相对路径也要算——<c>..\..\secret</c> 和 <c>D:\secret</c> 指的是同一个地方，
    /// 原来只扫绝对路径等于把前者放过去了。
    /// </summary>
    private static bool IsDriveRoot(string full) =>
        System.Text.RegularExpressions.Regex.IsMatch(full.Trim(), @"^[A-Za-z]:[\\/]?$")
        || (Path.GetPathRoot(full) is { Length: > 0 } root && string.Equals(full.TrimEnd('\\', '/'), root.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase));

    /// <summary>命令里工作区外的路径是不是都解析得出来、而且都不是受保护的位置（系统目录、磁盘根目录）。</summary>
    private static bool OutsideAllOrdinary(CommandPolicy policy, string command, string? workspace, string workingDirectory)
    {
        foreach (var path in PathResolver.FromCommand(command, workingDirectory ?? workspace))
        {
            if (path.Known && IsInWorkspace(path.Full!, workspace))
            {
                continue;
            }
            if (!path.Known || IsDriveRoot(path.Full!) || policy.EvaluateWrite(path.Full!).Level == RiskLevel.Blocked)
            {
                return false;
            }
        }
        return true;
    }

    public static List<string> OutsidePaths(string command, string? workspace, string? workingDirectory = null)
    {
        var list = new List<string>();
        foreach (var path in PathResolver.FromCommand(command, workingDirectory ?? workspace))
        {
            // 解析不出来的（变量、通配符）当作「可能在外面」：证不了它安全就不能放行
            var display = path.Known ? path.Full! : path.Raw;
            if (path.Known && IsInWorkspace(path.Full!, workspace))
            {
                continue;
            }
            if (!list.Contains(display, StringComparer.OrdinalIgnoreCase))
            {
                list.Add(display);
            }
        }
        return list;
    }
}
