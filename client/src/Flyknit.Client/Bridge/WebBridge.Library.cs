using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
#if MACOS
// Mac 外壳（Flyknit.Mac）：同名的 WebView / Dispatcher 兼容层，桥接代码一行不改（见 Flyknit.Mac/Mac/Compat）
using Flyknit.Client.Mac.Compat;
#else
using System.Windows.Threading;
#endif
using Flyknit.Client.Services;
using Flyknit.Core.Agent;
using Flyknit.Core.Storage;
using Flyknit.Core.Library;
#if !MACOS
using Microsoft.Web.WebView2.Core;
#endif

namespace Flyknit.Client.Bridge;

public sealed partial class WebBridge
{
    /// <summary>资料库、技能、快捷指令、专家、插件、记忆、连接器这些「知识与能力」类请求。认不出的方法返回 <see cref="NotHandled"/>，交回 <see cref="HandleAsync"/> 接着找。</summary>
    private async Task<object?> HandleLibraryAsync(string method, JsonElement p, List<string> droppedPaths)
    {
        List<string> StrList(string name) => p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
            : new List<string>();
        List<string> Ids() => StrList("ids");
        string Str(string name) => p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        bool Bool(string name) => p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        string? OptStr(string name) => Str(name) is { Length: > 0 } v ? v : null;

        switch (method)
        {
            case "memory.list":
            {
                _host.Skills.Refresh();
                var items = _host.Memory.List();
                return new
                {
                    items = items.Select(i => new
                    {
                        id = i.Id,
                        kind = i.Kind.ToString().ToLowerInvariant(),
                        text = i.Text,
                        date = i.Date?.ToString("yyyy-MM-dd"),
                        lastSeen = i.LastSeen?.ToString("yyyy-MM-dd"),
                        proofCount = i.ProofCount,
                        uses = i.Uses,
                        feedback = i.Feedback,
                        source = i.Source,
                        history = i.History,
                        pinned = i.Pinned,
                        origin = i.Origin,
                        evidence = i.Evidence,
                        slot = i.Slot,
                        slotLabel = i.Slot is { } s ? Flyknit.Core.Memory.MemorySlots.LabelOf(s) : null,
                        validUntil = i.ValidUntil?.ToString("yyyy-MM-dd"),
                        expired = i.IsExpired(DateOnly.FromDateTime(DateTime.Now)),
                    }).ToList(),
                    episodes = _host.Episodes.List().Select(e => new
                    {
                        id = e.Id,
                        conversationId = e.ConversationId,
                        title = e.Title,
                        task = e.Task,
                        summary = e.Summary,
                        outcome = e.Outcome,
                        procedure = e.Procedure,
                        lessons = e.Lessons,
                        feedback = e.Feedback,
                        uses = e.Uses,
                        createdAt = e.CreatedAt.ToString("O"),
                    }).ToList(),
                    skills = _host.Skills.Skills.Where(k => k.IsLearned).Select(k =>
                    {
                        var version = Flyknit.Core.Skills.LearnedSkillStatus.VersionOf(k);
                        var stats = _host.LearnedSkillLedger.Stats(k.Name, version);
                        return new
                        {
                            name = k.Name,
                            description = k.Description,
                            path = k.Directory,
                            status = k.LearnedStatus,
                            version,
                            uses = stats.Uses,
                            successes = stats.Successes,
                            failures = stats.Failures,
                            lastUsed = _host.LearnedSkillLedger.LastUsed(k.Name)?.ToString("O"),
                        };
                    }).ToList(),
                    learning = _settings.EnableLearning,
                };
            }

            case "memory.delete":
            {
                // 遗忘：记忆里的原文清掉，历史任务里同样的教训也删掉
                var forgotten = _host.Memory.Forget(Str("id"));
                if (forgotten is not null)
                {
                    _host.Episodes.Forget(forgotten);
                }
                return null;
            }

            case "memory.pin":
                return _host.Memory.Pin(Str("id"), Bool("pinned"));

            case "memory.renew":
                // 用户确认一条过了有效期的记忆仍然对：从今天起重新算有效期
                return _host.Memory.Renew(Str("id"));

            case "memory.add":
            {
                var kind = Str("kind") switch
                {
                    "preference" => Flyknit.Core.Memory.MemoryKind.Preference,
                    "success" => Flyknit.Core.Memory.MemoryKind.Success,
                    "lesson" => Flyknit.Core.Memory.MemoryKind.Lesson,
                    _ => Flyknit.Core.Memory.MemoryKind.Fact,
                };
                var saved = _host.Memory.Save(kind, Str("text"), "user", origin: Flyknit.Core.Memory.MemoryOrigin.UserSaid, pinned: Bool("pinned"));
                return new { outcome = saved.Outcome.ToString().ToLowerInvariant(), reason = saved.Reason };
            }

            case "memory.consolidate":
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(8));
                var report = await _host.ConsolidateMemoryAsync(cts.Token);
                return new { groups = report.Groups, merged = report.ItemsMerged, errors = report.Errors };
            }

            case "episodes.delete":
                _host.Episodes.Delete(Str("id"));
                return null;

            case "memory.metrics":
            {
                var m = _host.Memory.Metrics();
                var (total, reused, recent) = _host.Episodes.Stats();
                var learned = _host.Skills.Skills.Where(k => k.IsLearned).ToList();
                return new
                {
                    days = m.Days,
                    active = m.Active,
                    pinned = m.Pinned,
                    inferred = m.Inferred,
                    answers = m.Answers,
                    answersWithMemory = m.AnswersWithMemory,
                    avgItems = m.AvgItemsInjected,
                    avgTokens = m.AvgTokensInjected,
                    maxTokens = m.MaxTokensInjected,
                    usedRecently = m.UsedRecently,
                    usedShare = m.UsedShare,
                    neverUsed = m.NeverUsed,
                    liked = m.Liked,
                    disliked = m.Disliked,
                    fresh30 = m.Fresh30,
                    fresh90 = m.Fresh90,
                    stale = m.Stale,
                    medianAgeDays = m.MedianAgeDays,
                    expired = m.Expired,
                    semantic = _host.Memory.Semantic is { Working: true },
                    runs = _host.Store.RunStats(m.Days) is var r
                        ? new
                        {
                            total = r.Runs,
                            completed = r.Completed,
                            paused = r.Paused,
                            cancelled = r.Cancelled,
                            errors = r.Errors,
                            completionRate = r.CompletionRate,
                            avgSteps = r.AvgSteps,
                            disliked = r.Disliked,
                            liked = r.Liked,
                            outputProblems = r.RunsWithOutputProblems,
                            outputProblemsAtEnd = r.RunsWithProblemsAtEnd,
                            planNudges = r.PlanNudges,
                            avgTokens = r.AvgTokens,
                            maxTokens = r.MaxTokens,
                            budgetStops = r.BudgetStops,
                            budgetTokenStops = r.BudgetTokenStops,
                            budgetStalledStops = r.BudgetStalledStops,
                            stuckStops = r.StuckStops,
                            guardNudgeRuns = r.RunsWithGuardNudges,
                        }
                        : null,
                    episodes = total,
                    episodesReused = reused,
                    episodesRecent = recent,
                    skillsActive = learned.Count(k => k.LearnedStatus == Flyknit.Core.Skills.LearnedSkillStatus.Active),
                    skillsCandidate = learned.Count(k => k.LearnedStatus == Flyknit.Core.Skills.LearnedSkillStatus.Candidate),
                    skillsRetired = learned.Count(k => k.LearnedStatus == Flyknit.Core.Skills.LearnedSkillStatus.Retired),
                    // 用了记忆的任务和没用的比一比（审计 M-05）；记忆库读不出来时不给
                    memoryEffect = MemoryEffectDto(m.Days),
                };
            }

            case "skills.setLearnedStatus":
            {
                // 用户手动把退役的技能重新启用（或者停掉一个）
                var skill = _host.Skills.Skills.FirstOrDefault(k => k.IsLearned && k.Name == Str("name"));
                var ok = skill is not null && _host.LearnedSkillLedger.SetStatus(skill, Str("status"));
                if (ok)
                {
                    _host.SkillManager.Refresh();
                }
                return ok;
            }

            case "skills.deleteLearned":
            {
                var skill = _host.Skills.Skills.FirstOrDefault(k => k.IsLearned && k.Name == Str("name"));
                if (skill is not null && Directory.Exists(skill.Directory))
                {
                    Directory.Delete(skill.Directory, recursive: true);
                    _host.Skills.Refresh();
                }
                return null;
            }

            case "mcp.list":
                return await _host.Mcp.ListAsync(Bool("refresh"));

            case "mcp.connect":
            {
                // 连接可能要等浏览器登录，最长几分钟；结果（成功或原因）都放在返回值里，界面就地显示
                var values = new Dictionary<string, string>();
                if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("values", out var raw) && raw.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in raw.EnumerateObject())
                    {
                        if (prop.Value.ValueKind == JsonValueKind.String)
                        {
                            values[prop.Name] = prop.Value.GetString() ?? "";
                        }
                    }
                }
                var vendorId = Str("id");
                try
                {
                    var vendor = await _host.Mcp.ConnectAsync(vendorId, values, interactive: true, CancellationToken.None);
                    return new { ok = true, message = "", vendor };
                }
                catch (Flyknit.Core.Mcp.McpException ex)
                {
                    return new { ok = false, message = ex.Message, vendor = _host.Mcp.Get(vendorId) };
                }
            }

            case "mcp.cancel":
                _host.Mcp.Cancel(Str("id"));
                return null;

            case "mcp.disconnect":
                return await _host.Mcp.DisconnectAsync(Str("id"), Bool("forget"));

            case "mcp.openLog":
            {
                // 连接器自己的日志（打过码），用系统默认的文本编辑器打开
                if (_host.Mcp.LogPath(Str("id")) is not { } logPath)
                {
                    return false;
                }
                ShellOpen.Launch(logPath);
                return true;
            }

            case "skills.list":
                _host.SkillManager.Refresh();
                return SkillList();

            case "skills.setEnabled":
            {
                var (ok, message) = _host.SkillManager.Enable(Str("name"), Bool("enabled"));
                return new { ok, message, skills = SkillList() };
            }

            case "skills.uninstall":
            {
                var (ok, message) = _host.SkillManager.Uninstall(Str("name"));
                return new { ok, message, skills = SkillList() };
            }

            case "skills.inspect":
            {
                var path = OptStr("path") ?? _window.PickFiles().FirstOrDefault();
                if (path is null)
                {
                    return null;
                }
                return new { path, inspection = Inspection(_host.SkillManager.Inspect(path)) };
            }

            case "skills.install":
            {
                // path 为空时弹文件选择框；zip 里有多个技能时全部安装
                var path = OptStr("path") ?? _window.PickFiles().FirstOrDefault();
                if (path is null)
                {
                    return null;
                }
                var results = Directory.Exists(path)
                    ? new List<Flyknit.Core.Skills.SkillInstallResult> { _host.SkillManager.InstallFrom(path) }
                    : _host.SkillManager.InstallAllFrom(path);
                return InstallOutcome(results);
            }

            case "skills.installFolder":
            {
                var folder = OptStr("path") ?? _window.PickFolder();
                if (folder is null)
                {
                    return null;
                }
                var roots = Flyknit.Core.Skills.SkillPackage.FindAllSkillRoots(folder);
                var results = (roots.Count > 0 ? roots : new List<string> { folder })
                    .Select(r => _host.SkillManager.InstallFrom(r, folder)).ToList();
                return InstallOutcome(results);
            }

            case "skills.installFromUrl":
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                var result = await _host.SkillManager.InstallFromUrlAsync(Str("url"), cts.Token);
                return InstallOutcome(new List<Flyknit.Core.Skills.SkillInstallResult> { result });
            }

            case "skills.library":
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var library = await _host.Server.GetSkillsAsync(cts.Token);
                // 服务端的技能名是包名（slug，如 excel-xlsx），而本地 SkillInfo.Name 取自 SKILL.md 的
                // name 字段（可能是 "Excel / XLSX" 这种显示名）。安装时目录名用的是 Sanitize(SKILL.md 名)，
                // 正好等于包名，所以这里同时按 原名 / 规范化名 / 目录名 建索引，避免已装却仍显示“安装”。
                var installed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var sk in _host.Skills.Skills)
                {
                    foreach (var key in new[]
                    {
                        sk.Name,
                        Flyknit.Core.Skills.SkillPackage.Sanitize(sk.Name),
                        Path.GetFileName(sk.Directory.TrimEnd('\\', '/')),
                    })
                    {
                        if (!string.IsNullOrEmpty(key))
                        {
                            installed[key] = sk.Version;
                        }
                    }
                }
                return library.Select(s => new
                {
                    name = s.Name,
                    description = s.Description,
                    version = s.Version,
                    author = s.Author,
                    origin = s.Origin,
                    size = s.Size,
                    required = s.Required,
                    category = s.Category,
                    installed = installed.ContainsKey(s.Name),
                    updatable = installed.TryGetValue(s.Name, out var v) && s.Version.Length > 0 && v != s.Version,
                }).ToList();
            }

            case "skills.suites":
            {
                // 技能广场的套件（旧服务端没有：空列表）。装没装、能不能更新由界面拿 skills.library 对
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                return (await _host.Server.GetSkillSuitesAsync(cts.Token)).Select(s => new
                {
                    id = s.Id,
                    name = s.Name,
                    description = s.Description,
                    theme = s.Theme,
                    icon = s.Icon,
                    skills = s.Skills,
                }).ToList();
            }

            case "skills.installFromLibrary":
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
                var result = await _host.SkillManager.InstallFromLibraryAsync(Str("name"), cts.Token);
                return InstallOutcome(new List<Flyknit.Core.Skills.SkillInstallResult> { result });
            }

            case "skills.openFolder":
            {
                var target = OptStr("path") is { } p2 && Directory.Exists(p2) ? p2 : AppPaths.Skills;
                Directory.CreateDirectory(target);
                ShellOpen.Folder(target);
                return null;
            }

            case "prompt.enhance":
            {
                // 专家对话没有对话 ID 时（还没发第一句）由界面直接带 expertId
                var conv = OptStr("conversationId") is { } cid ? _host.Store.Get(cid) : null;
                var mode = conv?.Mode ?? ConversationStore.TextToMode(Str("mode"));
                var text = await _host.EnhancePromptAsync(Str("text"), mode, conv?.ExpertId ?? OptStr("expertId"), _settings.ResolveUiLanguage());
                return new { text };
            }

            case "experts.list":
                return _host.Experts.Callable.Select(ExpertDto.From).ToList();

            case "commands.list":
            {
                var (it, mine) = await _host.ListCommandsAsync();
                return new { it, mine };
            }

            case "commands.save":
            {
                var items = p.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array
                    ? arr.Deserialize<List<Flyknit.Core.Commands.SlashCommand>>(Json) ?? new()
                    : new List<Flyknit.Core.Commands.SlashCommand>();
                var problem = await Task.Run(() => _host.SaveMyCommands(items));
                return new { ok = problem is null, message = problem ?? "" };
            }

            // ---------- 插件：IT 按部门下发的一包技能 / 专家 / 连接器 / 快捷指令 / 工具规则（只读展示） ----------
            case "plugins.list":
            {
                var items = await _host.ListPluginsAsync();
                return new { ok = items is not null, items = (object?)items ?? Array.Empty<object>() };
            }

            // ---------- 仓库和 PR（开发者工具开着时）：「文件」标签上方的仓库信息、分支、盯着的 PR ----------
            case "library.list":
            {
                var query = new LibraryQuery
                {
                    Tab = Str("tab") is { Length: > 0 } tab ? tab : "all",
                    FolderId = OptStr("folderId"),
                    ConversationId = OptStr("conversationId"),
                    Search = Str("search"),
                    Kind = Str("kind"),
                    Sort = Str("sort") is { Length: > 0 } sort ? sort : "updated",
                    IncludeHidden = Bool("hidden"),
                };
                var lib = _host.Library.Store;
                var (items, folders) = await Task.Run(() => (lib.List(query), lib.Folders()));
                return new { items = items.Select(LibraryDto).ToList(), folders = folders.Select(FolderDto).ToList() };
            }

            case "library.upload":
            {
                var filter = Str("accept") == "image" ? "图片|*.png;*.jpg;*.jpeg;*.gif;*.webp;*.bmp;*.svg|所有文件|*.*" : null;
                var paths = _window.PickFiles(filter);
                var folder = OptStr("folderId");
                var added = await Task.Run(() => _host.Library.Upload(paths, folder));
                return added.Select(LibraryDto).ToList();
            }

            case "library.addDropped":
            {
                var folder = OptStr("folderId");
                var added = await Task.Run(() => _host.Library.Upload(droppedPaths.Where(File.Exists).ToList(), folder));
                return added.Select(LibraryDto).ToList();
            }

            case "library.addNote":
                return LibraryDto(_host.Library.Store.AddNote(Str("title"), Str("text"), OptStr("folderId")));

            case "library.updateNote":
                return _host.Library.Store.UpdateNote(Str("id"), Str("text"));

            case "library.rename":
                return _host.Library.Store.Rename(Str("id"), Str("name"));

            case "library.favorite":
                return _host.Library.Store.SetFavorite(Ids(), Bool("favorite"));

            case "library.move":
                return _host.Library.Store.Move(Ids(), OptStr("folderId"));

            case "library.delete":
                return _host.Library.Store.Delete(Ids());

            case "library.restore":
                return _host.Library.Store.Restore(Ids());

            case "library.purge":
                return await Task.Run(() => _host.Library.Store.Purge(Ids()));

            case "library.emptyTrash":
                return await Task.Run(() => _host.Library.Store.EmptyTrash());

            case "library.createFolder":
                return FolderDto(_host.Library.Store.CreateFolder(Str("name")));

            case "library.renameFolder":
                return _host.Library.Store.RenameFolder(Str("id"), Str("name"));

            case "library.deleteFolder":
                return _host.Library.Store.DeleteFolder(Str("id"));

            case "library.download":
                return _host.Library.Download(Ids(), name =>
                {
                    var ext = Path.GetExtension(name);
                    return _window.PickSaveFile(name, ext.Length > 1 ? $"{ext.TrimStart('.').ToUpperInvariant()}|*{ext}|所有文件|*.*" : "所有文件|*.*");
                }, _window.PickFolder);

            case "library.share":
                return _host.Library.CopyToClipboard(Ids());

            case "library.reveal":
            {
                var item = _host.Library.Store.Get(Str("id"));
                if (item is null || !File.Exists(item.Path))
                {
                    return new { ok = false, message = "文件不存在，可能已被移动或删除" };
                }
                ShellOpen.Reveal(item.Path);
                return new { ok = true, message = "" };
            }

            case "library.preview":
            {
                var item = _host.Library.Store.Get(Str("id")) ?? throw new InvalidOperationException("文件不存在");
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var doc = await _preview.LoadAsync(item.Path, cts.Token);
                return new
                {
                    path = item.Path,
                    name = item.Name,
                    kind = doc.Kind.ToString().ToLowerInvariant(),
                    text = doc.Text,
                    language = doc.Language,
                    // 图片直接用资料库地址显示原图，不再转一遍 base64
                    dataUrl = doc.Kind.ToString() == "Image" ? null : doc.DataUrl,
                    notice = doc.Notice,
                    error = doc.Error,
                    sections = doc.Sections.Select(x => new { title = x.Title, text = x.Text, rows = x.Rows, html = x.Html, notes = x.Notes }).ToList(),
                    aspect = doc.Aspect,
                    images = doc.Images,
                };
            }

            case "library.attachments":
                // 围绕这些文件开始对话：转成附件交给输入框
                return Ids().Select(_host.Library.Store.Get).OfType<LibraryItem>().Where(i => File.Exists(i.Path))
                    .Select(i => new AttachmentDto { FileName = i.Name, LocalPath = i.Path, Mime = i.Mime, Size = i.Size }).ToList();

            default:
                return NotHandled;
        }
    }

    /// <summary>「用了记忆」和「没用」的任务各做得怎么样（只有数字）。读不出来时返回 null，界面不显示这一格。</summary>
    private object? MemoryEffectDto(int days)
    {
        try
        {
            var e = _host.Store.MemoryEffect(_host.Memory.AnswersWithMemory(days), days);
            static object Group(Flyknit.Core.Storage.RunGroupStats g) => new
            {
                runs = g.Runs,
                completionRate = g.CompletionRate,
                dislikeRate = g.DislikeRate,
                avgSteps = g.AvgSteps,
                avgTokens = g.AvgTokens,
            };
            return new { with = Group(e.WithMemory), without = Group(e.WithoutMemory) };
        }
        catch (Exception ex)
        {
            Log.Warn("统计记忆效果失败", ex);
            return null;
        }
    }
}
