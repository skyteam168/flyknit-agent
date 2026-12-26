using System.Diagnostics;
using System.Text;
using Flyknit.Core.Documents;
using Flyknit.Core.Hosting;
using Flyknit.Core.Workspace;

namespace Flyknit.Core.Code;

/// <summary>
/// 编码模式（右侧「代码」标签，Monaco 编辑器）：员工在对话的工作区里看代码、自己改、保存；AI 用 write_file / edit_file
/// 改了文件时界面收到 code.changed，在编辑器里显示改动对比。
///
/// 读写都只在这个对话的工作区里（和「文件」标签一样）：
/// - 相对路径解析后必须还在工作区下（..\、绝对路径、别的盘一律不认）；
/// - 写之前再看一遍真实位置：路径上有符号链接 / 目录联接指到工作区外面的，不写（防借链接改到别处）；
/// - 二进制文件、太大的文件只读不改（编辑器会卡，按文本存回去还会改坏）。
/// 保存带打开时的版本号：期间被 AI 改过就不覆盖，把现在的内容交回界面让员工决定（沿用文档画布的做法）。
/// 这是员工自己在自己的工作区里改文件，和在记事本里改一样，不走 AI 的命令确认；每次保存记日志。
/// </summary>
public sealed class CodeFeature : IBridgeModule
{
    /// <summary>编辑器里最多打开这么大的文件（字符数）。</summary>
    public const int MaxChars = 2_000_000;

    private readonly Func<string, string?> _workspaceOf;
    private readonly Action<string> _log;

    /// <param name="workspaceOf">对话 id → 工作区目录（没有工作区返回 null）。</param>
    /// <param name="log">保存记录（只记路径和大小，不记内容）。</param>
    public CodeFeature(Func<string, string?> workspaceOf, Action<string> log)
    {
        _workspaceOf = workspaceOf;
        _log = log;
    }

    public IReadOnlyCollection<string> Methods { get; } = new[] { "code.load", "code.save", "code.openInVsCode", "code.focus", "code.create", "code.handoff", "code.handoffClear", "code.search" };

    /// <summary>每个对话的编辑器状态（code.focus 更新，EditorContextRunExtension 每轮读）。</summary>
    public EditorContextStore Editors { get; } = new();

    /// <summary>「带上摘要新建任务」等着第一句话取走的交接摘要（EditorContextRunExtension 读）。</summary>
    public HandoffStore Handoffs { get; } = new();

    /// <summary>
    /// 把一个对话整理成交接摘要（宿主给：经服务端网关调模型，和压缩对话同一套）。没给时不支持「带上摘要」。
    /// </summary>
    public Func<string, CancellationToken, Task<string?>>? Summarize { get; init; }

    /// <summary>
    /// 这个对话在不在（宿主给）。两个任务都没有工作区时靠它确认真有这两个对话；没给时没有工作区的任务不能交接（老行为）。
    /// </summary>
    public Func<string, bool>? Exists { get; init; }

    private bool Known(string id) => Exists?.Invoke(id) == true;

    /// <summary>启动 VS Code（测试里换成假的）。返回 false 表示没启动起来。</summary>
    public Func<ProcessStartInfo, bool> Launch { get; init; } = psi =>
    {
        using var p = Process.Start(psi);
        return p is not null;
    };

    /// <summary>找 VS Code 的 Code.exe（测试里换成假的）。</summary>
    public Func<string?> FindVsCode { get; init; } = () => VsCode.Find(Environment.GetEnvironmentVariable, File.Exists);

    public async Task<object?> HandleAsync(string method, BridgeArgs args, CancellationToken ct)
    {
        var conversation = args.Str("conversationId");
        var path = args.Str("path");
        return method switch
        {
            "code.load" => await Task.Run(() => Load(conversation, path), ct),
            "code.save" => await Task.Run(() => Save(conversation, path, args.Str("text"), args.Str("version")), ct),
            "code.openInVsCode" => OpenInVsCode(conversation, path, args.Int("line") ?? 0),
            "code.create" => await Task.Run(() => Create(conversation, args.Str("parent"), args.Str("name"), args.Bool("directory")), ct),
            "code.focus" => await Task.Run(() => Focus(conversation, args.Str("activeFile"), args.Int("line") ?? 0, args.Int("selectionFrom") ?? 0,
                args.Int("selectionTo") ?? 0, args.StrList("openFiles")), ct),
            "code.search" => await SearchAsync(conversation, args.Str("query"), args.Bool("regex"), args.Bool("matchCase"), args.Bool("wholeWord"),
                args.Str("include"), args.Str("exclude"), ct),
            "code.handoff" => await HandoffAsync(conversation, args.Str("from")),
            "code.handoffClear" => ClearHandoff(conversation),
            _ => null,
        };
    }

    /// <summary>
    /// 新任务 <paramref name="to"/> 带上旧任务 <paramref name="from"/> 的交接摘要：等摘要做好再返回（界面显示「正在整理」），
    /// 摘要交给界面看一眼，第一句话发出时放进参考资料。两个任务都要有工作区，而且是同一个项目（一个在另一个里面也算）。
    /// </summary>
    public async Task<object> HandoffAsync(string to, string from)
    {
        if (Summarize is null)
        {
            return new { ok = false, message = "这个版本不支持带上摘要" };
        }
        if (to.Length == 0 || from.Length == 0 || to == from)
        {
            return new { ok = false, message = "要带上摘要的任务不对" };
        }
        // 两个都有工作区：要是同一个项目；都没有工作区（普通办事对话太长了，员工点「带上摘要新建」）也行；
        // 一个有一个没有不行——摘要里说的文件在新任务里找不到
        var a = _workspaceOf(to);
        var b = _workspaceOf(from);
        var bothNone = string.IsNullOrEmpty(a) && string.IsNullOrEmpty(b) && Known(to) && Known(from);
        if (!bothNone && (a is not { Length: > 0 } || b is not { Length: > 0 } || !SameProject(a, b)))
        {
            return new { ok = false, message = "只能带上同一个项目里的任务" };
        }
        var summary = await Handoffs.Start(to, from, ct => Summarize(from, ct)).ConfigureAwait(false);
        if (summary is null)
        {
            // 取消了（员工点了「不带了」）或者没整理出来
            Handoffs.Clear(to);
            return new { ok = false, message = "没整理出摘要（上一个任务可能还没有内容），这次不带了" };
        }
        _log($"新任务 {to} 带上任务 {from} 的交接摘要（{summary.Length} 字）");
        return new { ok = true, message = "", summary };
    }

    /// <summary>全局搜索（编码模式左边的「搜索」）：只在这个对话的工作区里找；最多 20 秒。</summary>
    public async Task<SearchResult> SearchAsync(string conversationId, string query, bool regex, bool matchCase, bool wholeWord, string include, string exclude, CancellationToken ct)
    {
        if (_workspaceOf(conversationId) is not { Length: > 0 } ws || WorkspaceBrowser.Resolve(ws, "") is not { } root)
        {
            return new SearchResult(Array.Empty<SearchFileHits>(), 0, false, "这个任务没有工作区");
        }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            return await Task.Run(() => CodeSearch.Run(root, query, regex, matchCase, wholeWord, include, exclude, cts.Token), cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new SearchResult(Array.Empty<SearchFileHits>(), 0, true, "搜索太久了，换个更具体的词，或者用「包含的文件」缩小范围");
        }
    }

    /// <summary>两个工作区是同一个，或者一个在另一个里面（收窄到项目之后新开的任务）。</summary>
    public static bool SameProject(string a, string b)
    {
        var fa = Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar);
        var fb = Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar);
        return Inside(fa, fb) || Inside(fb, fa);
    }

    public object ClearHandoff(string to)
    {
        Handoffs.Clear(to);
        return new { ok = true };
    }

    public CodeFile Load(string conversationId, string relative)
    {
        var root = _workspaceOf(conversationId);
        var full = root is null ? null : WorkspaceBrowser.Resolve(root, relative);
        if (root is null || full is null || Directory.Exists(full))
        {
            return CodeFile.Missing(relative, "不在这个对话的工作区里");
        }
        var rel = Path.GetRelativePath(root, full);
        if (!File.Exists(full))
        {
            return new CodeFile(rel, full, "", "", Exists: false, ReadOnly: false, Reason: "");
        }
        try
        {
            var info = new FileInfo(full);
            if (info.Length > MaxChars * 4L)
            {
                return new CodeFile(rel, full, "", "", true, ReadOnly: true, Reason: "tooLarge");
            }
            if (LooksBinary(full))
            {
                return new CodeFile(rel, full, "", "", true, ReadOnly: true, Reason: "binary");
            }
            var snapshot = DocumentCanvas.Load(full);
            if (snapshot.Text.Length > MaxChars || snapshot.TooLarge)
            {
                return new CodeFile(rel, full, "", snapshot.Version, true, ReadOnly: true, Reason: "tooLarge");
            }
            // 工作区外的链接目标：能看（和「文件」标签一样），不能存
            var escapes = !StaysInside(root, full);
            return new CodeFile(rel, full, snapshot.Text, snapshot.Version, true, ReadOnly: escapes, Reason: escapes ? "outside" : "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return CodeFile.Missing(rel, ex.Message);
        }
    }

    public SaveResult Save(string conversationId, string relative, string text, string baseVersion)
    {
        var root = _workspaceOf(conversationId);
        var full = root is null ? null : WorkspaceBrowser.Resolve(root, relative);
        if (root is null || full is null || Directory.Exists(full) || Path.GetFileName(full).Length == 0)
        {
            return new SaveResult(false, false, baseVersion, "", "不在这个对话的工作区里，不能保存");
        }
        if (!StaysInside(root, full))
        {
            return new SaveResult(false, false, baseVersion, "", "这个文件通过链接指到了工作区外面，不能在这里保存");
        }
        if (text.Length > MaxChars)
        {
            return new SaveResult(false, false, baseVersion, "", "文件太大，保存不了");
        }
        if (File.Exists(full) && LooksBinary(full))
        {
            return new SaveResult(false, false, baseVersion, "", "这是二进制文件，不能按文本保存");
        }
        try
        {
            var result = DocumentCanvas.Save(full, text, baseVersion);
            if (result.Ok)
            {
                _log($"员工在代码编辑器里保存了 {full}（{Encoding.UTF8.GetByteCount(text)} 字节）");
            }
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new SaveResult(false, false, baseVersion, "", ex.Message);
        }
    }

    /// <summary>
    /// 员工在项目文件树里新建文件 / 文件夹（像 VS Code 的「新建文件」「新建文件夹」）。
    /// 只在这个对话的工作区里、父文件夹不能是指到工作区外的链接；名字不能带路径分隔符和 Windows 不允许的字符；
    /// 已经有同名的不覆盖。返回新建的相对路径（界面接着在编辑器里打开文件）。
    /// </summary>
    public object Create(string conversationId, string parent, string name, bool directory)
    {
        var root = _workspaceOf(conversationId);
        name = (name ?? "").Trim();
        if (root is null)
        {
            return new { ok = false, path = "", message = "这个对话还没选工作区" };
        }
        if (!ValidName(name))
        {
            return new { ok = false, path = "", message = "名字不能为空，也不能带 \\ / : * ? \" < > | 这些字符" };
        }
        var dir = WorkspaceBrowser.Resolve(root, parent ?? "");
        if (dir is null || !Directory.Exists(dir))
        {
            return new { ok = false, path = "", message = "不在这个对话的工作区里" };
        }
        var full = Path.Combine(dir, name);
        if (WorkspaceBrowser.Resolve(root, Path.GetRelativePath(root, full)) is null || !StaysInside(root, full))
        {
            return new { ok = false, path = "", message = "不能在工作区外面新建" };
        }
        if (File.Exists(full) || Directory.Exists(full))
        {
            return new { ok = false, path = "", message = $"已经有「{name}」了" };
        }
        try
        {
            if (directory)
            {
                Directory.CreateDirectory(full);
            }
            else
            {
                using (new FileStream(full, FileMode.CreateNew, FileAccess.Write))
                {
                }
            }
            _log($"员工在代码编辑器里新建了{(directory ? "文件夹" : "文件")} {full}");
            return new { ok = true, path = Path.GetRelativePath(root, full), message = "" };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new { ok = false, path = "", message = ex.Message };
        }
    }

    private static bool ValidName(string name) =>
        name.Length is > 0 and <= 200 && name is not "." and not ".."
        && name.IndexOfAny(new[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' }) < 0
        && !name.Any(char.IsControl) && !name.EndsWith('.') && !name.EndsWith(' ');

    /// <summary>
    /// 界面告诉宿主员工现在在看什么（编码模式切标签、移光标时）。路径都按这个对话的工作区校验，工作区外的不收；
    /// 什么都没开（或者退出了编码模式）时清掉。返回推断出的当前项目，界面据此提示「设为这个任务的工作区」。
    /// </summary>
    public object Focus(string conversationId, string activeFile, int line, int selectionFrom, int selectionTo, IReadOnlyList<string> openFiles)
    {
        var root = _workspaceOf(conversationId);
        string? Inside(string rel) => root is not null && rel.Length > 0 && WorkspaceBrowser.Resolve(root, rel) is { } full && File.Exists(full) ? full : null;
        var active = Inside(activeFile);
        var open = openFiles.Take(30).Select(Inside).Where(f => f is not null).Select(f => f!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (root is null || active is null && open.Count == 0)
        {
            Editors.Set(conversationId, null);
            return new { projectRoot = (string?)null, projectName = "", workspace = root ?? "", narrower = false };
        }
        var project = ProjectInsight.FindRoot(active ?? open[0], root);
        Editors.Set(conversationId, new EditorState
        {
            ActiveFile = active ?? "",
            Line = Math.Max(0, line),
            SelectionFrom = Math.Max(0, selectionFrom),
            SelectionTo = Math.Max(0, selectionTo),
            OpenFiles = open,
            ProjectRoot = project,
        });
        var narrower = project is not null && !string.Equals(project.TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
        return new { projectRoot = project, projectName = project is null ? "" : Path.GetFileName(project.TrimEnd(Path.DirectorySeparatorChar)), workspace = root, narrower };
    }

    /// <summary>
    /// 用员工自己装的 VS Code 打开这个对话的工作区（带了文件就跳到那个文件、那一行）。
    /// 直接启动 Code.exe、参数逐个传，不经过 code.cmd 和命令行解释器（路径里有 &amp; 之类的也不会被当成命令）。
    /// </summary>
    public object OpenInVsCode(string conversationId, string relative, int line)
    {
        var root = _workspaceOf(conversationId);
        if (root is null)
        {
            return new { ok = false, message = "这个对话还没选工作区" };
        }
        if (FindVsCode() is not { } exe)
        {
            return new { ok = false, message = "没找到 VS Code。装好后再试（https://code.visualstudio.com）" };
        }
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = root };
        psi.ArgumentList.Add(root);
        if (relative.Length > 0 && WorkspaceBrowser.Resolve(root, relative) is { } file && File.Exists(file))
        {
            psi.ArgumentList.Add("--goto");
            psi.ArgumentList.Add(line > 0 ? $"{file}:{line}" : file);
        }
        try
        {
            return Launch(psi) ? new { ok = true, message = "" } : new { ok = false, message = "VS Code 没有启动起来" };
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return new { ok = false, message = ex.Message };
        }
    }

    /// <summary>
    /// 路径上每一段（从工作区往下）都不能是指到工作区外面的链接。文件本身是链接时看它的最终目标。
    /// 还不存在的部分跳过（新建文件）。
    /// </summary>
    public static bool StaysInside(string root, string full)
    {
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        var current = rootFull;
        var rest = Path.GetRelativePath(rootFull, full).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in rest)
        {
            current = Path.Combine(current, part);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (!info.Exists || info.LinkTarget is null)
            {
                continue;
            }
            var target = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
            if (target is null || !Inside(rootFull, target))
            {
                return false;
            }
        }
        return true;
    }

    private static bool Inside(string rootFull, string path)
    {
        var rel = Path.GetRelativePath(rootFull, Path.GetFullPath(path));
        return !Path.IsPathRooted(rel) && rel != ".." && !rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    /// <summary>开头 8KB 里有 0 字节就当二进制（图片、压缩包、Office 文件、编译产物）。</summary>
    public static bool LooksBinary(string path)
    {
        using var stream = File.OpenRead(path);
        var buffer = new byte[8192];
        var read = stream.Read(buffer, 0, buffer.Length);
        // UTF-16 文本有 BOM，里面的 0 字节不算
        if (read >= 2 && ((buffer[0] == 0xFF && buffer[1] == 0xFE) || (buffer[0] == 0xFE && buffer[1] == 0xFF)))
        {
            return false;
        }
        return Array.IndexOf(buffer, (byte)0, 0, read) >= 0;
    }
}

/// <param name="Path">工作区里的相对路径。</param>
/// <param name="FullPath">完整路径（界面拿它对 AI 改动的通知）。</param>
/// <param name="ReadOnly">只能看不能存（二进制、太大、链接指到工作区外）。</param>
/// <param name="Reason">只读或打不开的原因：binary / tooLarge / outside，或者一句错误说明。</param>
public sealed record CodeFile(string Path, string FullPath, string Text, string Version, bool Exists, bool ReadOnly, string Reason)
{
    public static CodeFile Missing(string path, string reason) => new(path, "", "", "", false, true, reason);
}

/// <summary>找员工电脑上装的 VS Code（用户安装版、系统安装版，或者 PATH 里的 code 命令旁边的 Code.exe）。</summary>
public static class VsCode
{
    public static string? Find(Func<string, string?> env, Func<string, bool> exists) => Find(env, exists, OperatingSystem.IsMacOS());

    /// <param name="mac">Mac 上找「Visual Studio Code.app」里带的 code 命令（它认 --goto），不找 Code.exe。</param>
    public static string? Find(Func<string, string?> env, Func<string, bool> exists, bool mac)
    {
        var candidates = new List<string>();
        if (mac)
        {
            const string bundled = "Visual Studio Code.app/Contents/Resources/app/bin/code";
            candidates.Add("/Applications/" + bundled);
            if (env("HOME") is { Length: > 0 } home)
            {
                candidates.Add(Path.Combine(home, "Applications", bundled));
            }
            // 员工用「Shell Command: Install 'code' command in PATH」装过的
            candidates.Add("/usr/local/bin/code");
            candidates.Add("/opt/homebrew/bin/code");
            return candidates.FirstOrDefault(exists);
        }
        void Add(string? baseDir, params string[] parts)
        {
            if (!string.IsNullOrWhiteSpace(baseDir))
            {
                candidates.Add(Path.Combine(new[] { baseDir }.Concat(parts).ToArray()));
            }
        }
        Add(env("LOCALAPPDATA"), "Programs", "Microsoft VS Code", "Code.exe");
        Add(env("ProgramFiles"), "Microsoft VS Code", "Code.exe");
        Add(env("ProgramFiles(x86)"), "Microsoft VS Code", "Code.exe");
        // PATH 里的 ...\Microsoft VS Code\bin\code.cmd → 上一层的 Code.exe（自定义安装位置）
        foreach (var dir in (env("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (exists(Path.Combine(dir, "code.cmd")))
            {
                Add(Path.GetDirectoryName(dir.TrimEnd('\\', '/')), "Code.exe");
            }
        }
        return candidates.FirstOrDefault(exists);
    }
}
