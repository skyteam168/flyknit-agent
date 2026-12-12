using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Flyknit.Core.Security;
using Flyknit.Core.Tools;

namespace Flyknit.Client.Tools;

/// <summary>
/// Mac 版 open_app：打开装好的程序（按名字在「应用程序」文件夹里找），或用默认程序打开文件、文件夹、网址。
/// 工具名、参数和 Windows 一样，AI 不用分系统；启动规则在 Core 的 <see cref="MacLaunchRisk"/>（有单测）。
///
/// 和 Windows 不一样的地方：
/// - 启动参数不传：<c>open -a 终端 某个脚本</c> 就等于运行脚本，参数一传规则就管不住了。要用某个程序打开文件，name 直接填文件路径。
/// - 一律经系统的 <c>/usr/bin/open</c>（参数逐个传，不经过 shell），和员工在访达里双击一样。
/// </summary>
public sealed class MacOpenAppTool : ITool
{
    private readonly Func<IReadOnlyDictionary<string, string>> _aliases;
    private Dictionary<string, string>? _index;
    private DateTime _indexedAt;

    /// <summary>常说的中文名 → Mac 程序名（程序包名是英文，界面上显示的才是中文）。</summary>
    private static readonly Dictionary<string, string[]> CommonNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["微信"] = new[] { "wechat" },
        ["企业微信"] = new[] { "企业微信", "wecom", "wework" },
        ["钉钉"] = new[] { "dingtalk", "钉钉" },
        ["飞书"] = new[] { "feishu", "lark", "飞书" },
        ["qq"] = new[] { "qq" },
        ["腾讯会议"] = new[] { "tencentmeeting", "腾讯会议", "voov meeting" },
        ["邮件"] = new[] { "mail", "microsoft outlook" },
        ["outlook"] = new[] { "microsoft outlook" },
        ["excel"] = new[] { "microsoft excel" },
        ["word"] = new[] { "microsoft word" },
        ["ppt"] = new[] { "microsoft powerpoint" },
        ["powerpoint"] = new[] { "microsoft powerpoint" },
        ["讲演"] = new[] { "keynote" },
        ["keynote 讲演"] = new[] { "keynote" },
        ["文稿"] = new[] { "pages" },
        ["pages 文稿"] = new[] { "pages" },
        ["表格"] = new[] { "numbers" },
        ["numbers 表格"] = new[] { "numbers" },
        ["备忘录"] = new[] { "notes" },
        ["日历"] = new[] { "calendar" },
        ["提醒事项"] = new[] { "reminders" },
        ["通讯录"] = new[] { "contacts" },
        ["计算器"] = new[] { "calculator" },
        ["预览"] = new[] { "preview" },
        ["文本编辑"] = new[] { "textedit" },
        ["记事本"] = new[] { "textedit" },
        ["照片"] = new[] { "photos" },
        ["音乐"] = new[] { "music" },
        ["地图"] = new[] { "maps" },
        ["信息"] = new[] { "messages" },
        ["终端"] = new[] { "terminal" },
        ["系统设置"] = new[] { "system settings", "system preferences" },
        ["活动监视器"] = new[] { "activity monitor" },
    };

    public MacOpenAppTool(Func<IReadOnlyDictionary<string, string>> aliases)
    {
        _aliases = aliases;
    }

    public string Name => "open_app";

    public string Description =>
        "打开电脑上已安装的软件（如 Outlook、微信、Excel、Keynote 讲演、Pages 文稿、Numbers 表格、公司生产程序），或用默认程序打开文件、文件夹、网址。" +
        "name 填软件名称即可，不需要完整路径。找不到时会返回相近的软件名称供选择。" +
        "Mac 上不支持启动参数：要用某个软件打开文件，name 直接填文件路径。";

    public JsonObject Parameters => ToolArgs.Schema(
        ("name", "string", "软件名称，或文件 / 文件夹路径，或 http(s) 网址", true),
        ("arguments", "string", "启动参数（Mac 上不使用）", false));

    public PolicyDecision Assess(JsonElement args, ToolContext ctx)
    {
        var name = args.Str("name").Trim();
        if (ctx.NetworkAllowlist && IsUrl(name))
        {
            var network = ctx.Policy.Network.EvaluateUrl(name);
            if (network is { Level: RiskLevel.Blocked })
            {
                return network;
            }
        }
        return Resolve(name, ctx) switch
        {
            { Kind: TargetKind.Url } => PolicyDecision.Auto(),
            { Kind: TargetKind.App, Path: var app } => MacLaunchRisk.ForApp(app, Home),
            { Kind: TargetKind.File, Path: var file } => MacLaunchRisk.ForFile(ctx.Policy, ctx.EffectivePermission, file),
            // 找不到：执行时返回「没找到」和相近的名字，不会打开任何东西
            _ => PolicyDecision.Auto(),
        };
    }

    public string Describe(JsonElement args) => $"打开 {args.Str("name")}";

    public async Task<ToolResult> ExecuteAsync(JsonElement args, ToolContext ctx, CancellationToken ct)
    {
        var name = args.Required("name").Trim();
        var note = string.IsNullOrWhiteSpace(args.Str("arguments")) ? "" : "（Mac 上不使用启动参数，已忽略）";
        var target = Resolve(name, ctx);
        switch (target.Kind)
        {
            case TargetKind.Url:
                await OpenAsync(name, ct);
                return ToolResult.Success($"已在浏览器中打开 {name}{note}");
            case TargetKind.File:
                await OpenAsync(target.Path, ct);
                return ToolResult.Success($"已打开 {target.Path}{note}");
            case TargetKind.App:
                await OpenAsync(target.Path, ct);
                return ToolResult.Success($"已打开 {Path.GetFileNameWithoutExtension(target.Path)}{note}");
        }
        var key = MacLaunchRisk.AppKey(name);
        var prefix = key[..Math.Min(2, key.Length)];
        var suggestions = GetIndex().Keys.Where(k => k.Length > 1 && k.Contains(prefix)).Take(8).ToList();
        return ToolResult.Fail(
            $"没有找到名为“{name}”的软件。" + (suggestions.Count > 0 ? $"相近的有：{string.Join("、", suggestions)}" : "请确认软件已安装，或提供完整路径。"));
    }

    private enum TargetKind { None, Url, File, App }

    private sealed record Target(TargetKind Kind, string Path);

    private static string? Home => Environment.GetEnvironmentVariable("HOME");

    /// <summary>name 指的是什么：网址、文件 / 文件夹、程序，还是找不到。Assess 和 Execute 用同一个结果，判的就是要开的。</summary>
    private Target Resolve(string name, ToolContext ctx)
    {
        if (IsUrl(name))
        {
            return new(TargetKind.Url, name);
        }
        if (FromPath(name, ctx) is { } byPath)
        {
            return byPath;
        }
        // 管理员配置的别名：值是程序路径或程序名
        foreach (var (alias, value) in _aliases())
        {
            if (alias.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return FromPath(value, ctx) ?? FromIndex(value) ?? new(TargetKind.None, "");
            }
        }
        return FromIndex(name) ?? new(TargetKind.None, "");
    }

    private static Target? FromPath(string name, ToolContext ctx)
    {
        if (!(name.StartsWith('/') || name.StartsWith('~') || name.StartsWith('.') || name.Contains('/')))
        {
            return null;
        }
        string path;
        try
        {
            path = name.StartsWith("~/") && Home is { } home ? Path.Combine(home, name[2..]) : ctx.ResolvePath(name);
        }
        catch (Exception)
        {
            return null;
        }
        if (Directory.Exists(path) && path.TrimEnd('/').EndsWith(".app", StringComparison.OrdinalIgnoreCase))
        {
            return new(TargetKind.App, path.TrimEnd('/'));
        }
        return File.Exists(path) || Directory.Exists(path) ? new(TargetKind.File, path) : null;
    }

    private Target? FromIndex(string name)
    {
        var index = GetIndex();
        var key = MacLaunchRisk.AppKey(name);
        if (key.Length == 0)
        {
            return null;
        }
        var keys = CommonNames.TryGetValue(key, out var mapped) ? mapped : new[] { key };
        foreach (var k in keys)
        {
            if (index.TryGetValue(k, out var exact))
            {
                return new(TargetKind.App, exact);
            }
        }
        // 模糊匹配：只在名字够长时用，免得「qq」配上「qqmusic」之外的东西
        if (key.Length >= 3)
        {
            var fuzzy = index.Keys
                .Where(k => k.Replace(" ", "").Contains(key.Replace(" ", "")) || key.Replace(" ", "").Contains(k.Replace(" ", "")))
                .OrderBy(k => Math.Abs(k.Length - key.Length))
                .FirstOrDefault();
            if (fuzzy is not null)
            {
                return new(TargetKind.App, index[fuzzy]);
            }
        }
        return null;
    }

    /// <summary>「应用程序」文件夹里的 .app（含一层子文件夹，比如 Utilities、Microsoft Office），10 分钟内复用。</summary>
    private Dictionary<string, string> GetIndex()
    {
        if (_index is not null && DateTime.Now - _indexedAt < TimeSpan.FromMinutes(10))
        {
            return _index;
        }
        var index = new Dictionary<string, string>(StringComparer.Ordinal);
        var roots = new List<string> { "/Applications", "/System/Applications", "/System/Applications/Utilities", "/Applications/Utilities" };
        if (Home is { } home)
        {
            roots.Add(Path.Combine(home, "Applications"));
        }
        foreach (var root in roots.Where(Directory.Exists))
        {
            foreach (var dir in SafeDirs(root))
            {
                if (dir.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
                {
                    index.TryAdd(MacLaunchRisk.AppKey(dir), dir);
                }
                else
                {
                    foreach (var inner in SafeDirs(dir).Where(d => d.EndsWith(".app", StringComparison.OrdinalIgnoreCase)))
                    {
                        index.TryAdd(MacLaunchRisk.AppKey(inner), inner);
                    }
                }
            }
        }
        _index = index;
        _indexedAt = DateTime.Now;
        return index;
    }

    private static IEnumerable<string> SafeDirs(string root)
    {
        try
        {
            return Directory.GetDirectories(root);
        }
        catch (Exception)
        {
            return Array.Empty<string>();
        }
    }

    private static bool IsUrl(string name) =>
        name.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    private static async Task OpenAsync(string target, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false, RedirectStandardError = true };
        psi.ArgumentList.Add(target);
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("打不开：系统的 open 命令没启动");
        await process.WaitForExitAsync(ct);
        if (process.ExitCode != 0)
        {
            var err = (await process.StandardError.ReadToEndAsync(ct)).Trim();
            throw new InvalidOperationException(err.Length > 0 ? err : $"open 退出码 {process.ExitCode}");
        }
    }
}
