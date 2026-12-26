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
    /// <summary>对话、消息、侧聊、上下文、改动、文件、文档、终端、工具、任务、浏览器、沙箱、仓库、PR 这些「对话与任务」类请求。认不出的方法返回 <see cref="NotHandled"/>，交回 <see cref="HandleAsync"/> 接着找。</summary>
    private async Task<object?> HandleConversationsAsync(string method, JsonElement p, List<string> droppedPaths)
    {
        List<string> StrList(string name) => p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
            : new List<string>();
        string Str(string name) => p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        bool Bool(string name) => p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        string? OptStr(string name) => Str(name) is { Length: > 0 } v ? v : null;
        int? Int(string name) => p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

        switch (method)
        {
            case "subtasks.list":
                return _host.SubtasksOf(Str("conversationId"));

            case "subtasks.get":
                return _host.Subtask(Str("id"));

            case "conversations.list":
            {
                var query = Str("query");
                var trash = Bool("trash");
                var list = await Task.Run(() => _host.Store.List(query, trash));
                return list.Select(ConversationDto.From).ToList();
            }

            case "conversation.create":
            {
                var mode = ConversationStore.TextToMode(Str("mode"));
                var modelId = Int("modelId");
                var workspace = OptStr("workspace") ?? _settings.ResolveWorkspace(_settings.DefaultWorkspace);
                var permission = Flyknit.Core.Security.PermissionModes.Parse(OptStr("permission") ?? _settings.DefaultPermission);
                // 呼叫专家：只认本机列表里员工可以呼叫的；专家对话一律是「办事」模式
                var expert = _host.Experts.Get(OptStr("expertId"));
                if (expert is { AllowDirect: true })
                {
                    mode = ConversationMode.Agent;
                }
                else
                {
                    expert = null;
                }
                // 团队任务：只认这台电脑能用的团队（服务端下发的列表里的）；团队对话一律是「办事」模式
                var team = expert is null && OptStr("teamId") is { } teamId ? await _host.Teams.FindAsync(teamId, CancellationToken.None) : null;
                if (team is not null)
                {
                    mode = ConversationMode.Agent;
                }
                var conv = await Task.Run(() => _host.Store.Create(mode, "", modelId, workspace, permission, expert?.Id, team?.Id));
                return ConversationDto.From(conv);
            }

            case "conversation.rename":
                await Task.Run(() => _host.Store.Rename(Str("id"), Str("title")));
                return null;

            case "conversation.exportMarkdown":
            {
                // 输入框里的 /export：把对话存成 Markdown 放进这个对话的工作区（没有就放默认工作区）。
                // 文件名由宿主拼、只写在工作区目录里，不接受页面给的路径；已有同名文件不覆盖
                var id = Str("id");
                var conv = _host.Store.Get(id);
                if (conv is null)
                {
                    return new { ok = false, path = "", message = "对话不存在" };
                }
                var dir = _settings.ResolveWorkspace(string.IsNullOrWhiteSpace(conv.Workspace) ? _settings.DefaultWorkspace : conv.Workspace);
                if (!Directory.Exists(dir))
                {
                    return new { ok = false, path = "", message = $"工作区不在了：{dir}" };
                }
                var now = DateTimeOffset.Now;
                var messages = await Task.Run(() => _host.Store.GetMessages(id));
                var markdown = Flyknit.Core.Storage.ConversationExport.ToMarkdown(conv.Title, messages, now);
                var path = Flyknit.Core.Storage.ConversationExport.UniquePath(dir, Flyknit.Core.Storage.ConversationExport.FileName(conv.Title, now));
                await File.WriteAllTextAsync(path, markdown, new System.Text.UTF8Encoding(false));
                return new { ok = true, path, message = "" };
            }

            case "conversation.delete":
                _host.Stop(Str("id"));
                _host.StopTerminalFor(Str("id"));
                await Task.Run(() => _host.Store.Delete(Str("id")));
                return null;

            case "conversation.restore":
                await Task.Run(() => _host.Store.Restore(Str("id")));
                return null;

            case "conversation.purge":
                await Task.Run(() => _host.Store.Purge(Str("id")));
                return null;

            case "conversation.pin":
                await Task.Run(() => _host.Store.SetPinned(Str("id"), Bool("pinned")));
                return null;

            case "conversation.setMode":
                await Task.Run(() => _host.Store.SetMode(Str("id"), ConversationStore.TextToMode(Str("mode"))));
                return null;

            case "conversation.setModel":
                await Task.Run(() => _host.Store.SetModel(Str("id"), Int("modelId")));
                return null;

            case "conversations.reorder":
                await Task.Run(() => _host.Store.Reorder(StrList("ids")));
                return null;

            case "conversation.setWorkspace":
                await Task.Run(() => _host.Store.SetWorkspace(Str("id"), OptStr("path")));
                return null;

            case "conversation.setPermission":
                await Task.Run(() => _host.Store.SetPermission(Str("id"), Flyknit.Core.Security.PermissionModes.Parse(Str("permission"))));
                return null;

            case "message.feedback":
            {
                var conversationId = Str("conversationId");
                var messageId = Str("id");
                var value = Int("value");
                await Task.Run(() => _host.Feedback(conversationId, messageId, value, _settings.ResolveUiLanguage(), this));
                return null;
            }

            case "chat.regenerate":
                _host.Regenerate(Str("conversationId"), _settings.ResolveUiLanguage(), this, this);
                return null;

            case "chat.edit":
                _host.EditAndResend(Str("conversationId"), Str("messageId"), Str("text"), OptStr("newMessageId"), _settings.ResolveUiLanguage(), this, this);
                return null;

            case "conversation.setTranslate":
                await Task.Run(() => _host.Store.SetTranslateLanguages(Str("id"), Str("from"), Str("to")));
                return null;

            case "messages.load":
            {
                var messages = await Task.Run(() => _host.Store.GetMessages(Str("id")));
                return messages.Select(MessageDto.From).ToList();
            }

            case "conversations.plan":
                return Flyknit.Core.Tools.TaskPlan.Parse(_host.Store.Get(Str("id"))?.Plan)
                    .Select(p => new { step = p.Step, status = p.Status }).ToList();

            case "chat.send":
            {
                var attachments = p.TryGetProperty("attachments", out var a) && a.ValueKind == JsonValueKind.Array
                    ? a.Deserialize<List<AttachmentDto>>(Json) ?? new()
                    : new();
                var files = UploadsOf(attachments);
                // 界面以为已经结束、其实这一轮还没收尾：当插话收下（带附件也行），不报「正在处理中」
                if (_host.Interject(Str("conversationId"), Str("text"), RunInbox.Steer, OptStr("messageId"), files))
                {
                    return new { pending = true };
                }
                _host.Send(
                    Str("conversationId"),
                    Str("text"),
                    files,
                    OptStr("messageId"),
                    _settings.ResolveUiLanguage(),
                    this,
                    this);
                return null;
            }

            case "chat.stop":
                _host.Stop(Str("conversationId"));
                return null;

            case "browser.show":
                _host.ShowBrowser();
                return null;

            // 员工在侧面板「浏览器」里自己打开网址（和在浏览器窗口地址栏里输入一样，不经过 AI）
            case "browser.open":
                return await _host.OpenBrowserAsync(Str("url"));

            // ---------- 终端：AI 执行的命令和输出，后台命令可以停 ----------
            case "terminal.list":
                return _host.TerminalRuns(Str("conversationId"));

            case "terminal.stop":
                return _host.StopTerminalRun(Str("conversationId"), Str("runId"));

            case "terminal.clear":
                _host.ClearTerminal(Str("conversationId"));
                return null;

            // ---------- 快捷指令：输入框里打 / 选的提示词模板 ----------
            case "repo.info":
            {
                var info = await _host.RepoInfoAsync(Str("conversationId"));
                return info is null ? null : new
                {
                    root = info.Root,
                    name = info.DisplayName,
                    branch = info.Branch,
                    detached = info.Detached,
                    remoteUrl = info.RemoteUrl,
                    webUrl = info.WebUrl,
                    branchUrl = info.BranchUrl,
                    host = info.Host,
                    isGitHub = info.IsGitHub,
                    defaultBranch = info.DefaultBranch,
                    changed = info.Changed,
                    ahead = info.Ahead,
                    behind = info.Behind,
                };
            }

            case "repo.branches":
                return await _host.BranchesAsync(Str("conversationId"));

            case "repo.branch":
            {
                // 员工在界面上新建或切换分支（create=true 新建并切过去）
                var (ok, message) = await _host.ChangeBranchAsync(Str("conversationId"), Str("name"), Bool("create"));
                return new { ok, message };
            }

            case "repo.open":
            {
                // 只打开宿主自己算出来的地址（仓库、分支、PR），不接受界面传任意网址
                var conv = Str("conversationId");
                string url = "";
                switch (Str("what"))
                {
                    case "repo":
                        url = (await _host.RepoInfoAsync(conv))?.WebUrl ?? "";
                        break;
                    case "branch":
                        url = (await _host.RepoInfoAsync(conv))?.BranchUrl ?? "";
                        break;
                    case "pr":
                        url = _host.PrWatchesOf(conv).FirstOrDefault(w => w.Id == Str("id"))?.Url ?? "";
                        break;
                }
                if (!Uri.TryCreate(url, UriKind.Absolute, out var target) || target.Scheme != Uri.UriSchemeHttps)
                {
                    return false;
                }
                ShellOpen.Launch(target.ToString());
                return true;
            }

            case "repo.card":
            {
                // 聊天里 PR / Issue 链接的悬停卡片；宿主只认 PR / Issue 格式的 https 地址，只读查询
                var card = await _host.RefCardAsync(Str("url"));
                return card is null ? null : new
                {
                    kind = card.Kind,
                    state = card.State,
                    repo = card.Repo,
                    number = card.Number,
                    title = card.Title,
                    author = card.Author,
                    url = card.Url,
                    at = card.At,
                    additions = card.Additions,
                    deletions = card.Deletions,
                    files = card.Files,
                    comments = card.Comments,
                };
            }

            case "pr.list":
                return _host.PrWatchesOf(Str("conversationId")).Select(AgentHost.PrDto).ToList();

            case "pr.check":
                return await _host.CheckPrNowAsync(Str("id")) is { } checkedWatch ? AgentHost.PrDto(checkedWatch) : null;

            case "pr.stop":
                return _host.StopPrWatch(Str("id")) is { } stopped ? AgentHost.PrDto(stopped) : null;

            case "pr.autoFix":
                return _host.SetPrAutoFix(Str("id"), Bool("on")) is { } changed ? AgentHost.PrDto(changed) : null;

            // ---------- 工作区文件：右侧「文件」标签浏览、搜索（只读、只在工作区里） ----------
            case "document.open":
                return new { ok = _host.OpenDocument(Str("conversationId"), Str("path")) };

            case "document.load":
            {
                var doc = await Task.Run(() => _host.LoadDocument(Str("conversationId"), Str("path")));
                return doc is null
                    ? new { ok = false, path = Str("path"), name = Path.GetFileName(Str("path")), text = "", version = "", exists = false, tooLarge = false }
                    : new { ok = true, path = doc.Path, name = Path.GetFileName(doc.Path), text = doc.Text, version = doc.Version, exists = doc.Exists, tooLarge = doc.TooLarge };
            }

            case "document.save":
            {
                var r = await Task.Run(() => _host.SaveDocument(Str("conversationId"), Str("path"), Str("text"), Str("version")));
                return new { ok = r.Ok, conflict = r.Conflict, version = r.Version, currentText = r.CurrentText, message = r.Message };
            }

            case "document.exportDocx":
            {
                // 文档内容由界面按 markdown-it 的解析结果拆成块传过来（和画布里看到的一致），这里只负责写成 Word
                Flyknit.Core.Documents.DocModel? model = null;
                if (p.TryGetProperty("doc", out var d) && d.ValueKind == JsonValueKind.Object)
                {
                    model = d.Deserialize<Flyknit.Core.Documents.DocModel>(Json);
                }
                if (model is null)
                {
                    return new { ok = false, cancelled = false, path = "", message = "没有内容" };
                }
                var baseName = Path.GetFileNameWithoutExtension(Str("path"));
                var name = (baseName.Length > 0 ? baseName : model.Title.Length > 0 ? model.Title : "文档") + ".docx";
                foreach (var ch in Path.GetInvalidFileNameChars())
                {
                    name = name.Replace(ch, '_');
                }
                var target = _window.PickSaveFile(name, "Word 文档 (*.docx)|*.docx");
                if (target is null)
                {
                    return new { ok = false, cancelled = true, path = "", message = "" };
                }
                try
                {
                    var bytes = await Task.Run(() => Flyknit.Core.Documents.DocxWriter.ToBytes(model));
                    await File.WriteAllBytesAsync(target, bytes);
                    return new { ok = true, cancelled = false, path = target, message = "" };
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Word 里正开着同名文件时会写不进去
                    return new { ok = false, cancelled = false, path = target, message = ex.Message };
                }
            }

            // ---------- 侧聊：顺便问一句，读任务对话、不写回 ----------
            case "sidechat.ask":
            {
                var history = new List<Flyknit.Core.Chat.ChatMessage>();
                if (p.TryGetProperty("history", out var h) && h.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in h.EnumerateArray())
                    {
                        var role = item.TryGetProperty("role", out var r) ? r.GetString() : "";
                        var content = item.TryGetProperty("content", out var c) ? c.GetString() ?? "" : "";
                        if (content.Length == 0)
                        {
                            continue;
                        }
                        history.Add(role == "assistant"
                            ? Flyknit.Core.Chat.ChatMessage.Assistant(content, Array.Empty<Flyknit.Core.Chat.ToolCall>(), null)
                            : Flyknit.Core.Chat.ChatMessage.User(content));
                    }
                }
                _host.AskSide(Str("conversationId"), Str("requestId"), Str("question"), history, this);
                return null;
            }

            case "sidechat.stop":
                _host.StopSide(Str("requestId"));
                return null;

            // ---------- 文件改动：改了哪些、对比、还原 ----------
            case "changes.list":
            {
                var list = await Task.Run(() => _host.FileChanges(Str("conversationId")));
                return list.GroupBy(c => c.TurnId).Select(g => new
                {
                    turnId = g.Key,
                    at = g.First().At.ToString("O"),
                    // 同一个文件改了几次只列一行：看第一次（任务之前的样子、能不能还原）和最后的状态
                    files = g.GroupBy(c => c.Change.Path, StringComparer.OrdinalIgnoreCase).Select(f =>
                    {
                        var first = f.First();
                        var last = f.Last();
                        return new
                        {
                            path = first.Change.Path,
                            name = Path.GetFileName(first.Change.Path),
                            kind = first.Change.Kind == Flyknit.Core.Tools.FileChange.Created ? "created"
                                : last.Change.Kind == Flyknit.Core.Tools.FileChange.Deleted ? "deleted" : "modified",
                            source = last.Change.Source,
                            times = f.Count(),
                            backup = first.Change.BackupPath,
                            emptyBefore = first.Change.EmptyBefore,
                            restorable = first.Change.Restorable && (first.Change.BackupPath is null || File.Exists(first.Change.BackupPath)),
                            exists = File.Exists(first.Change.Path),
                            reverted = f.All(x => x.RevertedAt is not null),
                        };
                    }).ToList(),
                }).ToList();
            }

            case "changes.revert":
            {
                var paths = p.TryGetProperty("paths", out var ps) && ps.ValueKind == JsonValueKind.Array
                    ? ps.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
                    : null;
                var result = await Task.Run(() => _host.RevertTurn(Str("conversationId"), Str("turnId"), paths));
                return new
                {
                    reverted = result.Reverted,
                    skipped = result.Skipped.Select(x => new { path = x.Path, reason = x.Reason }).ToList(),
                };
            }

            // ---------- 长任务、任务中心 ----------
            case "conversation.fork":
            {
                // 从某条消息分叉：新对话复制到那条为止，原对话不动
                var fork = await Task.Run(() => _host.Store.Fork(Str("id"), Str("messageId"), Str("title")));
                return fork is null ? null : ConversationDto.From(fork);
            }

            case "conversation.setPlanMode":
                _host.SetPlanMode(Str("id"), p.TryGetProperty("on", out var pm) && pm.ValueKind == JsonValueKind.True);
                return true;

            // ---------- 沙箱任务（本机 Docker） ----------
            case "sandbox.status":
                return await _host.SandboxStatusAsync(Str("conversationId"));

            case "sandbox.set":
            {
                var conv = Str("conversationId");
                var (ok, message) = await _host.SetSandboxAsync(conv, Bool("on"));
                if (ok && _host.Store.Get(conv) is { } updated)
                {
                    Post(new { type = "conversation.updated", conversation = ConversationDto.From(updated) });
                }
                return new { ok, message };
            }

            case "conversation.setLongMode":
                return _host.SetLongMode(Str("id"), p.TryGetProperty("on", out var lm) && lm.ValueKind == JsonValueKind.True);

            case "runs.list":
                return await RunsListAsync();

            // 任务中心按任务列（docs/c1-unified-tasks.md 第 6 节）
            case "tasks.list":
                return _host.TasksList();

            case "tasks.stop":
                return _host.StopTask(Str("id"));

            // 调度（docs/c2-router.md 3.3）：拆分建议 → 员工点「分开做」→ 原对话的汇总卡
            case "tasks.watchdogDismiss":
                return _host.DismissWatchdog(Str("id"));

            case "runs.resume":
                _host.ResumeInterrupted(Str("conversationId"), _settings.ResolveUiLanguage(), this, this);
                return null;

            case "runs.dismiss":
                _host.DismissInterrupted(Str("conversationId"));
                return null;

            // 暂停 / 继续：正在做的这一步做完后停住，继续后接着往下走
            case "chat.pause":
                return _host.Pause(Str("conversationId"));

            case "chat.resume":
                return _host.Resume(Str("conversationId"));

            // 运行中又发的话：steer 插话 / queue 排到本轮之后 / interrupt 打断并优先。返回 false 表示已经不在运行，界面照常发送
            case "chat.interject":
            {
                // 插话也能带截图、文件（老界面不传 attachments）
                var attachments = p.TryGetProperty("attachments", out var a) && a.ValueKind == JsonValueKind.Array
                    ? a.Deserialize<List<AttachmentDto>>(Json) ?? new()
                    : new();
                return _host.Interject(Str("conversationId"), Str("text"), Str("mode"), OptStr("messageId"), UploadsOf(attachments));
            }

            case "chat.pending":
                return AgentHost.PendingDto(_host.Inbox.List(Str("conversationId")));

            // AI 读到之前还能改、能撤回；已经被读走返回 false
            case "chat.pending.update":
                return _host.Inbox.Update(Str("conversationId"), Str("id"), Str("text"), OptStr("mode"));

            case "chat.pending.remove":
                return _host.Inbox.Remove(Str("conversationId"), Str("id"));

            case "tool.confirm":
            {
                var choice = Str("choice") switch
                {
                    "allowOnce" => ConfirmChoice.AllowOnce,
                    // 「本任务内不再询问」：之前没映射，落到下面的 Reject——用户点了允许，操作却被拒绝
                    "allowForSession" => ConfirmChoice.AllowForSession,
                    "allowAlways" => ConfirmChoice.AllowAlways,
                    "allowForConversation" => ConfirmChoice.AllowAlways,
                    _ => ConfirmChoice.Reject,
                };
                if (_confirms.TryGetValue(Str("requestId"), out var pending))
                {
                    pending.Completion.TrySetResult(choice);
                }
                return null;
            }

            case "tool.confirmBatch":
            {
                // 合并卡的回答：allowed = 勾了允许的调用，rejected = 明确拒绝的；都不在里面的执行时再单独问。
                // session = 勾了「本任务内同类不再询问」，只对不用逐个勾的项生效（Core 里高危的本来就不进会话授权）
                if (_batches.TryGetValue(Str("requestId"), out var batch))
                {
                    var answers = new Dictionary<string, ConfirmChoice>(StringComparer.Ordinal);
                    var session = Bool("session");
                    if (p.TryGetProperty("rejected", out var rejected) && rejected.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var id in rejected.EnumerateArray())
                        {
                            answers[id.GetString() ?? ""] = ConfirmChoice.Reject;
                        }
                    }
                    if (p.TryGetProperty("allowed", out var allowed) && allowed.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var id in allowed.EnumerateArray())
                        {
                            answers[id.GetString() ?? ""] = session ? ConfirmChoice.AllowForSession : ConfirmChoice.AllowOnce;
                        }
                    }
                    batch.TrySetResult(answers);
                }
                return null;
            }

            case "context.usage":
                return _host.ContextUsageOf(Str("conversationId"));

            case "context.summary":
                // 对话里「以上内容已压缩为摘要」那条分隔线点开：看 AI 现在凭的是哪份摘要（只读）
                return _host.Store.Get(Str("conversationId"))?.Summary;

            case "context.compact":
            {
                // focus：输入框里「/compact 保留报价和交期」后面那段（老界面不传）
                var (ok, message) = await _host.CompactConversationAsync(Str("conversationId"), this, CancellationToken.None, Str("focus"));
                return new { ok, message };
            }

            case "tool.answer":
            {
                // skip：员工点了「跳过」，按没有回答处理
                if (_questions.TryGetValue(Str("requestId"), out var question))
                {
                    question.Completion.TrySetResult(Bool("skip") ? null : ParseAnswers(p));
                }
                return null;
            }

            case "files.pick":
                return _window.PickFiles().Select(AttachmentDto.FromPath).ToList();

            case "files.dropped":
                return droppedPaths.Where(File.Exists).Select(AttachmentDto.FromPath).ToList();

            case "files.saveBlob":
            {
                var fileName = Str("fileName");
                var base64 = Str("base64");
                // 解码、写盘放到后台线程：粘贴一张截图是几 MB 的 base64，任务跑着时界面线程本来就忙，
                // 在这里解码会让界面（和后面排队的请求）一起卡住
                return await Task.Run(async () =>
                {
                    // 每次一个子目录：同名的「粘贴文本.txt」连粘几段也不会互相覆盖
                    var dir = Path.Combine(PasteDir, Guid.NewGuid().ToString("N")[..12]);
                    Directory.CreateDirectory(dir);
                    var name = string.Join("_", fileName.Split(Path.GetInvalidFileNameChars()));
                    var path = Path.Combine(dir, string.IsNullOrWhiteSpace(name) ? $"paste-{Guid.NewGuid():N}.png" : name);
                    await File.WriteAllBytesAsync(path, Convert.FromBase64String(base64));
                    return AttachmentDto.FromPath(path);
                });
            }

            // ---------- 资料库 ----------
            case "files.open":
            case "files.reveal":
            {
                // 在资源管理器里定位到这个文件（选中它），或者直接打开这个文件夹
                var path = Str("path");
                if (!File.Exists(path) && !Directory.Exists(path))
                {
                    return new { ok = false, message = "文件不存在，可能已被移动或删除" };
                }
                return ShellOpen.Reveal(path) ? new { ok = true, message = "" } : new { ok = false, message = "打不开文件夹" };
            }

            case "files.launch":
            {
                // 用系统默认应用打开（.pptx → PowerPoint，.xlsx → Excel…）
                var path = Str("path");
                if (!File.Exists(path))
                {
                    return new { ok = false, message = "文件不存在，可能已被移动或删除" };
                }
                return ShellOpen.Launch(path) ? new { ok = true, message = "" } : new { ok = false, message = "打开失败" };
            }

            case "files.saveCopy":
            {
                // 预览里点「下载」：员工自己在保存框里选位置，把这个文件复制一份过去（原文件不动）。
                // 只由员工点按钮触发，不是 AI 的工具；保存框自己会问要不要替换已有的文件
                var source = Str("path");
                if (!File.Exists(source))
                {
                    return new { ok = false, cancelled = false, path = "", message = "文件不存在，可能已被移动或删除" };
                }
                var name = Path.GetFileName(source);
                var ext = Path.GetExtension(name);
                var target = _window.PickSaveFile(name, ext.Length > 1 ? $"{ext.TrimStart('.').ToUpperInvariant()}|*{ext}|所有文件|*.*" : "所有文件|*.*");
                if (string.IsNullOrEmpty(target))
                {
                    return new { ok = false, cancelled = true, path = "", message = "" };
                }
                if (string.Equals(Path.GetFullPath(target), Path.GetFullPath(source), StringComparison.OrdinalIgnoreCase))
                {
                    return new { ok = true, cancelled = false, path = target, message = "" };
                }
                try
                {
                    await Task.Run(() => File.Copy(source, target, overwrite: true));
                    return new { ok = true, cancelled = false, path = target, message = "" };
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return new { ok = false, cancelled = false, path = "", message = "保存失败：" + ex.Message };
                }
            }

            case "files.preview":
            {
                var path = Str("path");
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                var doc = await _preview.LoadAsync(path, cts.Token);
                return new
                {
                    path,
                    name = Path.GetFileName(path),
                    kind = doc.Kind.ToString().ToLowerInvariant(),
                    text = doc.Text,
                    language = doc.Language,
                    dataUrl = doc.DataUrl,
                    // 视频 / 音频：不给本机路径，给一个只对应这个文件的令牌地址，播放时由宿主分段提供
                    url = doc.MediaPath is { } media ? MediaService.UrlFor(media) : null,
                    mime = doc.Mime,
                    notice = doc.Notice,
                    error = doc.Error,
                    sections = doc.Sections.Select(x => new { title = x.Title, text = x.Text, rows = x.Rows, html = x.Html, notes = x.Notes }).ToList(),
                    aspect = doc.Aspect,
                    images = doc.Images,
                };
            }

            default:
                return NotHandled;
        }
    }

    /// <summary>界面发来的附件：只收本机真有的文件；粘贴的长文本照原样（发消息和插话共用）。</summary>
    private List<Flyknit.Core.Chat.Attachment> UploadsOf(List<AttachmentDto> attachments) =>
        attachments.Where(x => File.Exists(x.LocalPath)).Select(x => x.ToModel(allowPasted: IsPastedText(x.LocalPath))).ToList();
}
