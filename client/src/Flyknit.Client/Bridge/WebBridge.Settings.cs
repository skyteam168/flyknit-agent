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
    /// <summary>设置、窗口、安全中心、网络、升级、语音、快捷键、存储这些「本机设置」类请求。认不出的方法返回 <see cref="NotHandled"/>，交回 <see cref="HandleAsync"/> 接着找。</summary>
    private async Task<object?> HandleSettingsAsync(string method, JsonElement p)
    {
        string Str(string name) => p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        bool Bool(string name) => p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        string? OptStr(string name) => Str(name) is { Length: > 0 } v ? v : null;
        int? Int(string name) => p.ValueKind == JsonValueKind.Object && p.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : null;

        switch (method)
        {
            case "update.state":
                return UpdateInfo(_host.Updater.State);

            case "update.apply":
            {
                // 装不上去就别让程序退出——退了用户只会看到助手消失了
                if (!_host.Updater.ApplyNow())
                {
                    return new { ok = false, message = "更新没能启动，请联系 IT" };
                }
                // 先让这句回话送到页面再退出：退出排在回话前面的话，页面收不到回音，20 秒后误报「更新没能启动」
                _dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(_host.RequestExit));
                return new { ok = true, message = "" };
            }

            case "update.check":
            {
                // 设置里「检查更新」：等服务器回话（最多 20 秒），告诉用户结果；下载在后台继续
                using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(20));
                var result = await _host.Updater.CheckNowAsync(cts.Token);
                return new
                {
                    outcome = result.Outcome switch
                    {
                        UpdateCheckOutcome.UpToDate => "upToDate",
                        UpdateCheckOutcome.Downloading => "downloading",
                        UpdateCheckOutcome.Ready => "ready",
                        UpdateCheckOutcome.NeedsIt => "needsIt",
                        UpdateCheckOutcome.Manual => "manual",
                        _ => "failed",
                    },
                    version = result.Version,
                    current = typeof(WebBridge).Assembly.GetName().Version?.ToString(3) ?? "0.1.0",
                    message = result.Message,
                };
            }

            case "security.settings":
                return SecurityList();

            case "security.setItem":
            {
                // 锁住的项在这里就拒掉。界面上置灰只是提示，不能只靠界面拦。
                var key = Str("key");
                object value = p.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.Number
                    ? v.GetInt32()
                    : Bool("value");
                var why = SetSecurityValue(key, value);
                return new { ok = why is null, message = why ?? "", items = SecurityList() };
            }

            case "security.openBackups":
                StorageUsage.Open(AppPaths.Backups);
                return null;

            case "speech.start":
                try
                {
                    _speech.Start();
                    return new { ok = true };
                }
                catch (Services.Audio.AudioDeviceException ex)
                {
                    // 麦克风被占用、被禁用等等，消息本身就是中文，直接给界面显示
                    return new { ok = false, reason = "device", message = ex.Message };
                }

            case "speech.stop":
            {
                var outcome = await _speech.StopAndTranscribeAsync(Str("language"));
                return new { ok = outcome.Ok, text = outcome.Text, reason = outcome.Reason, message = outcome.Message };
            }

            case "speech.cancel":
                _speech.Cancel();
                return null;

            case "window.toggleMaximize":
                return _window.ToggleMaximize();

            case "window.startResize":
                _window.StartResize(Str("direction"));
                return null;

            case "window.startDrag":
                _window.StartDrag();
                return null;

            case "settings.setMaxSteps":
            {
                var n = Int("value") ?? 0;
                if (!AppSettings.AgentMaxStepsChoices.Contains(n))
                {
                    throw new ArgumentException("不支持的步数上限");
                }
                _settings.AgentMaxSteps = n;
                _settings.Save();
                return n;
            }

            case "settings.setCompactAt":
            {
                // 自动压缩线（万 token，0 = 自动）：只收 IT 上限以内的档位，下一轮对话生效
                var n = Int("value") ?? 0;
                if (!Flyknit.Core.Context.CompactLine.Allowed(_host.CompactMaxWan).Contains(n))
                {
                    throw new ArgumentException("不支持的压缩线");
                }
                _settings.ContextCompactAt = n;
                _settings.Save();
                return new
                {
                    value = n,
                    tokens = Flyknit.Core.Context.CompactLine.Resolve(n, _host.CompactAutoWan, _host.CompactMaxWan),
                };
            }

            case "settings.setChatPrefs":
                // 深度思考 / 联网：输入框开关，写本地，下一轮对话生效
                if (p.TryGetProperty("deepThinking", out var dt) && (dt.ValueKind is JsonValueKind.True or JsonValueKind.False))
                {
                    _settings.DeepThinking = dt.GetBoolean();
                }
                if (p.TryGetProperty("webSearch", out var ws) && (ws.ValueKind is JsonValueKind.True or JsonValueKind.False))
                {
                    _settings.WebSearch = ws.GetBoolean();
                }
                _settings.Save();
                Post(new
                {
                    type = "app.status",
                    connected = _host.Connected,
                    serverMessage = _host.ServerMessage,
                    modelName = _host.ModelName,
                    webSearchEnabled = _host.WebSearchEnabled,
                    deepThinking = _settings.DeepThinking,
                    webSearch = _settings.WebSearch,
                });
                return null;

            case "settings.setLearning":
                _settings.EnableLearning = Bool("enabled");
                _settings.Save();
                return null;

            // 完成通知和提示音只有一份设置：服务端下发了对应的安全项就改那一项（IT 锁了就改不了、改了进审计），
            // 没下发（连不上服务端的新机器）才退回本机设置
            case "settings.setNotifications":
            {
                var enabled = Bool("enabled");
                string? why = null;
                if (_host.Security.Get(Flyknit.Core.Security.SecuritySettings.Notifications) is not null)
                {
                    why = SetSecurityValue(Flyknit.Core.Security.SecuritySettings.Notifications, enabled);
                }
                else
                {
                    _settings.EnableNotifications = enabled;
                    _settings.Save();
                }
                return new { ok = why is null, message = why ?? "", enabled = _settings.EnableNotifications };
            }

            case "settings.setNotificationSound":
            {
                var sound = Flyknit.Core.Notices.SoundThemes.Normalize(Str("sound"));
                if (_host.Security.Get(Flyknit.Core.Security.SecuritySettings.NotificationSound) is not null)
                {
                    var why = SetSecurityValue(Flyknit.Core.Security.SecuritySettings.NotificationSound, sound != "none");
                    if (why is not null)
                    {
                        return new { ok = false, message = why, sound = _host.NotificationSoundChoice() };
                    }
                    if (sound != "none")
                    {
                        _settings.NotificationSound = sound; // 关掉时保留上次选的音色，再打开还是它
                    }
                }
                else
                {
                    _settings.NotificationSound = sound;
                }
                _settings.Save();
                return new { ok = true, message = "", sound = _host.NotificationSoundChoice() };
            }

            case "settings.previewSound":
                _host.Sounds.Preview(Str("sound"), Str("cue") switch
                {
                    "attention" => Flyknit.Core.Notices.SoundCue.Attention,
                    "failed" => Flyknit.Core.Notices.SoundCue.Failed,
                    _ => Flyknit.Core.Notices.SoundCue.Done,
                });
                return null;

            case "settings.setSoundEvents":
            {
                if (p.TryGetProperty("done", out var d) && d.ValueKind is JsonValueKind.True or JsonValueKind.False) _settings.SoundOnDone = d.GetBoolean();
                if (p.TryGetProperty("attention", out var a) && a.ValueKind is JsonValueKind.True or JsonValueKind.False) _settings.SoundOnAttention = a.GetBoolean();
                if (p.TryGetProperty("failed", out var f) && f.ValueKind is JsonValueKind.True or JsonValueKind.False) _settings.SoundOnFailed = f.GetBoolean();
                _settings.Save();
                return new { done = _settings.SoundOnDone, attention = _settings.SoundOnAttention, failed = _settings.SoundOnFailed };
            }

            case "settings.setFontScale":
            {
                // 只接受预设的几档，避免存进一个让界面没法看的数
                var scale = p.TryGetProperty("scale", out var sv) && sv.ValueKind == JsonValueKind.Number ? sv.GetDouble() : 1.0;
                _settings.FontScale = Flyknit.Core.Settings.FontScales.Nearest(scale);
                _settings.Save();
                return _settings.FontScale;
            }

            case "settings.setExplorerMenu":
                _settings.ExplorerMenu = Bool("enabled");
                _settings.Save();
                ExplorerMenuRegistration.Apply(_settings.ExplorerMenu, _settings.ResolveUiLanguage());
                return null;

            case "settings.setAutoStart":
            {
                var (ok, message) = AutoStart.Set(Bool("enabled"));
                if (ok)
                {
                    _settings.AutoStart = Bool("enabled");
                    _settings.Save();
                }
                return new { ok, message, enabled = AutoStart.IsEnabled() };
            }

            case "settings.setKeepAwake":
            {
                // 界面上锁住的选项置灰了，这里再拦一次：不能只靠界面
                var mode = Flyknit.Core.Settings.KeepAwake.Normalize(Str("mode"));
                string? why = mode == Flyknit.Core.Settings.KeepAwake.Off ? null
                    : !_host.KeepAwakeAllowed ? "锁屏运行由 IT 统一配置，本机只能选“关闭”"
                    : mode == Flyknit.Core.Settings.KeepAwake.Screen && !_host.KeepScreenOnAllowed ? "“保持屏幕常亮”已被 IT 关闭"
                    : null;
                if (why is null)
                {
                    _settings.KeepAwakeMode = mode;
                    _settings.Save();
                    _host.RefreshKeepAwake();
                }
                return new { ok = why is null, message = why ?? "", mode = Flyknit.Core.Settings.KeepAwake.Normalize(_settings.KeepAwakeMode) };
            }

            case "persona.get":
                return PersonaInfo();

            case "persona.set":
            {
                // 每次只传改了的那几项
                if (OptStr("preset") is { } preset)
                {
                    preset = Flyknit.Core.Settings.Personas.Normalize(preset);
                    if (Flyknit.Core.Settings.Personas.Effective(preset, _host.PlayfulPersonasAllowed, _host.CustomPersonaAllowed) != preset)
                    {
                        return new { ok = false, message = "这个语气已被 IT 关闭", persona = PersonaInfo() };
                    }
                    _settings.Persona = preset;
                }
                if (p.TryGetProperty("custom", out var custom) && custom.ValueKind == JsonValueKind.String)
                {
                    if (!_host.CustomPersonaAllowed)
                    {
                        return new { ok = false, message = "自定义语气已被 IT 关闭", persona = PersonaInfo() };
                    }
                    var text = custom.GetString()!.Trim();
                    _host.Memory.Write(Flyknit.Core.Memory.MemoryStore.SoulFile, "# 性格与语气\n\n" + (text.Length > 2000 ? text[..2000] : text) + "\n");
                }
                if (p.TryGetProperty("callName", out var call) && call.ValueKind == JsonValueKind.String)
                {
                    _settings.UserCallName = Flyknit.Core.Settings.Personas.CleanName(call.GetString());
                }
                if (p.TryGetProperty("assistantName", out var name) && name.ValueKind == JsonValueKind.String)
                {
                    if (!_host.CustomPersonaAllowed && name.GetString()!.Trim().Length > 0)
                    {
                        return new { ok = false, message = "修改 AI 的名字已被 IT 关闭", persona = PersonaInfo() };
                    }
                    _settings.AssistantName = Flyknit.Core.Settings.Personas.CleanName(name.GetString());
                }
                if (p.TryGetProperty("about", out var about) && about.ValueKind == JsonValueKind.Object)
                {
                    string F(string key) => about.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
                    var me = new Flyknit.Core.Settings.AboutMe(F("department"), F("position"), F("language"), F("systems"), F("folders"), F("other"));
                    _host.Memory.Write(Flyknit.Core.Memory.MemoryStore.RoleFile, me.Render());
                }
                _settings.Save();
                return new { ok = true, message = "", persona = PersonaInfo() };
            }

            case "settings.setProxy":
            {
                var mode = Str("mode");
                var url = Str("url");
                var (valid, why) = ProxyFactory.Validate(mode, url);
                if (!valid)
                {
                    return new { ok = false, message = why };
                }
                _settings.ProxyMode = mode is "direct" or "manual" ? mode : "system";
                _settings.ProxyUrl = url;
                _settings.ProxyUser = Str("user");
                if (p.TryGetProperty("password", out var pw) && pw.ValueKind == JsonValueKind.String)
                {
                    _settings.ProxyPassword = pw.GetString() ?? "";
                }
                _settings.Save();
                _host.ApplyProxy();   // 立即生效，不用重启
                return new { ok = true, message = "" };
            }

            case "settings.testProxy":
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var (ok, message) = await _host.TestConnectionAsync(cts.Token);
                return new { ok, message };
            }

            case "legal.get":
            {
                // 「意见反馈」里的隐私保护声明链接：读服务器上 IT 维护的那份（和登录界面同一份）
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var json = await _host.Server.GetLegalAsync(cts.Token);
                var kind = Str("kind");
                var doc = System.Text.Json.Nodes.JsonNode.Parse(json)?["docs"]?.AsArray()
                    .FirstOrDefault(d => (string?)d?["kind"] == kind);
                return doc is null ? null : new { title = (string?)doc["title"] ?? "", content = (string?)doc["content"] ?? "" };
            }

            case "feedback.submit":
            {
                var text = Str("content").Trim();
                if (text.Length > Flyknit.Core.Diagnostics.FeedbackPackage.MaxContent)
                {
                    return new { ok = false, message = "too_long" };
                }
                var images = new List<Flyknit.Core.Diagnostics.FeedbackImage>();
                if (p.TryGetProperty("images", out var list) && list.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in list.EnumerateArray().Take(Flyknit.Core.Diagnostics.FeedbackPackage.MaxImages))
                    {
                        var image = item.ValueKind == JsonValueKind.String ? Flyknit.Core.Diagnostics.FeedbackPackage.DecodeImage(item.GetString()!) : null;
                        if (image is null)
                        {
                            return new { ok = false, message = "bad_image" };
                        }
                        images.Add(image);
                    }
                }
                if (text.Length == 0 && images.Count == 0)
                {
                    return new { ok = false, message = "empty" };
                }
                byte[]? logs = null;
                if (Bool("logs"))
                {
                    Log.Info("员工提交反馈，附带日志");
                    logs = await Task.Run(() => Flyknit.Core.Diagnostics.FeedbackPackage.BuildLogs(AppPaths.Logs, DateTime.Now, new Dictionary<string, string>
                    {
                        ["version"] = typeof(WebBridge).Assembly.GetName().Version?.ToString(3) ?? "0.1.0",
                        ["machine"] = Environment.MachineName,
                        ["user"] = $"{Environment.UserDomainName}\\{Environment.UserName}",
                        ["os"] = Environment.OSVersion.VersionString,
                        ["arch"] = System.Runtime.InteropServices.RuntimeInformation.OSArchitecture.ToString(),
                        ["runtime"] = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                        ["webview2"] = SafeWebViewVersion(),
                        ["language"] = _settings.ResolveUiLanguage(),
                        ["culture"] = System.Globalization.CultureInfo.CurrentCulture.Name,
                        ["time"] = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"),
                        ["memoryMB"] = (GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1024 / 1024).ToString(),
                        ["processMB"] = (Environment.WorkingSet / 1024 / 1024).ToString(),
                    }));
                }
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                    await _host.Server.SubmitFeedbackAsync(text, images, logs, cts.Token);
                    return new { ok = true, message = "" };
                }
                catch (Exception ex)
                {
                    Log.Warn("提交反馈失败", ex);
                    return new { ok = false, message = ex is OperationCanceledException ? "timeout" : ex.Message };
                }
            }

            case "account.logout":
                // 界面已经确认过。服务端作废令牌，App 清掉本机令牌后重启到登录窗口
                await _host.LogoutAsync();
                return null;

            case "network.last":
                return _lastNetwork is { } last ? NetworkInfo(last.Report, last.Path) : null;

            case "network.diagnose":
            {
                var server = _host.Server;
                var proxy = Uri.TryCreate(server.ServerUrl, UriKind.Absolute, out var target)
                    ? ProxyFactory.Describe(_settings, target)
                    : new Flyknit.Core.Diagnostics.ProxyInfo(_settings.ProxyMode ?? "", "");
                var probe = new Flyknit.Core.Diagnostics.SystemNetworkProbe(server.HealthStatusAsync, server.AuthStatusAsync);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                var report = await Task.Run(() => Flyknit.Core.Diagnostics.NetworkDiagnostics.RunAsync(server.ServerUrl, proxy, probe, cts.Token));
                var dir = Path.Combine(AppPaths.Logs, "network");
                var file = Path.Combine(dir, $"network-diagnostics-{report.At:yyyyMMdd-HHmmss-fff}.txt");
                try
                {
                    Directory.CreateDirectory(dir);
                    var text = Flyknit.Core.Diagnostics.NetworkDiagnostics.FormatReport(report, new Dictionary<string, string>
                    {
                        ["version"] = typeof(WebBridge).Assembly.GetName().Version?.ToString(3) ?? "0.1.0",
                        ["machine"] = Environment.MachineName,
                        ["user"] = $"{Environment.UserDomainName}\\{Environment.UserName}",
                        ["os"] = Environment.OSVersion.VersionString,
                    });
                    await File.WriteAllTextAsync(file, text);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Log.Warn("写网络检测报告失败", ex);
                    file = "";
                }
                Log.Info($"网络检测：{report.Overall}，{string.Join(" ", report.Checks.Select(c => $"{c.Id}={c.Status}"))}");
                _lastNetwork = (report, file);
                return NetworkInfo(report, file);
            }

            case "network.openReports":
            {
                var dir = Path.Combine(AppPaths.Logs, "network");
                Directory.CreateDirectory(dir);
                ShellOpen.Folder(dir);
                return null;
            }

            case "network.revealReport":
                if (_lastNetwork is { Path.Length: > 0 } shown && File.Exists(shown.Path))
                {
                    ShellOpen.Reveal(shown.Path);
                }
                return null;

            case "network.exportReport":
            {
                if (_lastNetwork is not { Path.Length: > 0 } latest || !File.Exists(latest.Path))
                {
                    return new { ok = false, path = "" };
                }
                var dest = _window.PickSaveFile(Path.GetFileName(latest.Path), "文本文件 (*.txt)|*.txt");
                if (dest is null)
                {
                    return new { ok = false, path = "" };
                }
                File.Copy(latest.Path, dest, overwrite: true);
                return new { ok = true, path = dest };
            }

            case "storage.info":
            {
                var data = await Task.Run(() => StorageUsage.Measure(AppPaths.Root));
                var workspace = _settings.ResolveWorkspace(_settings.DefaultWorkspace);
                return new
                {
                    dataDir = data.Path,
                    bytes = data.Bytes,
                    files = data.Files,
                    diskTotal = data.DiskTotal,
                    diskUsed = data.DiskUsed,
                    diskFree = data.DiskFree,
                    workspace,
                };
            }

            case "storage.openDataFolder":
                StorageUsage.Open(AppPaths.Root);
                return null;

            case "shortcuts.list":
                return ShortcutList();

            case "shortcuts.set":
            {
                var id = Str("id");
                var binding = Str("binding");
                var command = Flyknit.Core.Settings.Shortcuts.Find(id);
                if (command is null || command.Fixed)
                {
                    return new { ok = false, reason = "fixed" };
                }
                if (binding.Length > 0)
                {
                    var (valid, reason) = Flyknit.Core.Settings.Shortcuts.Validate(binding);
                    if (!valid)
                    {
                        return new { ok = false, reason };
                    }
                    var resolved = Flyknit.Core.Settings.Shortcuts.Resolve(_settings.Shortcuts);
                    if (Flyknit.Core.Settings.Shortcuts.Conflict(id, binding, resolved) is { } clash)
                    {
                        return new { ok = false, reason = "conflict", conflictsWith = clash };
                    }
                }
                _settings.Shortcuts[id] = Flyknit.Core.Settings.Shortcuts.Normalize(binding);
                _settings.Save();
                _window.RefreshHotkey();
                return new { ok = true, reason = "", shortcuts = ShortcutList() };
            }

            case "shortcuts.reset":
            {
                var id = OptStr("id");
                if (id is { Length: > 0 })
                {
                    _settings.Shortcuts.Remove(id);
                }
                else
                {
                    _settings.Shortcuts.Clear();
                }
                _settings.Save();
                _window.RefreshHotkey();
                return ShortcutList();
            }

            case "settings.setDefaultWorkspace":
                _settings.DefaultWorkspace = OptStr("path");
                _settings.Save();
                return null;

            case "settings.setDefaultPermission":
                // 完全权限只对单个任务生效，不保存为默认值
                _settings.DefaultPermission = Str("permission") == "readonly" ? "readonly" : "workspace";
                _settings.Save();
                return null;

            case "ui.activeConversation":
                ActiveConversationId = OptStr("id");
                return null;

            case "usage.stats":
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                var usage = await _host.Server.GetUsageAsync(cts.Token);
                return new
                {
                    day = usage.Day,
                    todayTokens = usage.TodayTokens,
                    dailyLimit = usage.DailyLimit,
                    remaining = usage.Remaining,
                    exceeded = usage.Exceeded,
                    resetsAt = usage.ResetsAt?.ToString("O"),
                    byScene = usage.ByScene.Select(x => new { scene = x.Scene, prompt = x.Prompt, completion = x.Completion, total = x.Total, requests = x.Requests }).ToList(),
                    byDay = usage.ByDay.Select(x => new { day = x.Day, tokens = x.Tokens }).ToList(),
                    contactName = usage.ContactName,
                    contactEmail = usage.ContactEmail,
                    contactPhone = usage.ContactPhone,
                };
            }

            case "security.list":
            {
                var filter = Str("decision");
                var limit = Math.Clamp(Int("limit") ?? 200, 1, ConversationStore.SecurityEventLimit);
                var events = await Task.Run(() => _host.Store.ListSecurityEvents(filter.Length > 0 ? filter : null, limit));
                return events.Select(e => new
                {
                    id = e.Id,
                    conversationId = e.ConversationId,
                    title = e.ConversationTitle,
                    scene = e.Scene,
                    tool = e.Tool,
                    detail = e.Detail,
                    decision = e.Decision,
                    reason = e.Reason,
                    createdAt = e.CreatedAt.ToString("O"),
                }).ToList();
            }

            case "security.clear":
                await Task.Run(() => _host.Store.ClearSecurityEvents());
                return null;

            case "security.export":
            {
                var path = _window.PickSaveFile($"flyknit-security-{DateTime.Now:yyyyMMdd-HHmm}.csv", "CSV 文件 (*.csv)|*.csv");
                if (path is null)
                {
                    return new { ok = false, cancelled = true, message = "", path = "", count = 0 };
                }
                // 界面按条件筛过时只导出筛出来的那些
                HashSet<long>? only = null;
                if (p.ValueKind == JsonValueKind.Object && p.TryGetProperty("ids", out var idList) && idList.ValueKind == JsonValueKind.Array)
                {
                    only = idList.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Number).Select(x => x.GetInt64()).ToHashSet();
                }
                try
                {
                    var events = await Task.Run(() => _host.Store.ListSecurityEvents(null, ConversationStore.SecurityEventLimit)
                        .Where(e => only is null || only.Contains(e.Id)).ToList());
                    await Task.Run(() =>
                    {
                        using var writer = new StreamWriter(path, false, new System.Text.UTF8Encoding(false));
                        ConversationStore.WriteSecurityEventsCsv(events, writer);
                    });
                    return new { ok = true, cancelled = false, message = "", path, count = events.Count };
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return new { ok = false, cancelled = false, message = ex.Message, path, count = 0 };
                }
            }

            case "security.network":
            {
                var network = _host.Policy.Network;
                return new
                {
                    enabled = _host.Security.On(Flyknit.Core.Security.SecuritySettings.NetworkAllowlist),
                    domains = network.Domains,
                    allowPrivate = network.AllowPrivateNetwork,
                };
            }

            case "approvals.list":
                return _host.Approvals.List().Select(a => new
                {
                    id = a.Id,
                    tool = a.Tool,
                    shell = a.Shell,
                    prefix = a.Prefix,
                    scope = a.Scope,
                    display = a.Display,
                    approvedAt = a.CreatedAt.ToString("O"),
                    lastUsedAt = a.LastUsedAt.ToString("O"),
                    uses = a.Uses,
                }).ToList();

            case "approvals.revoke":
                _host.Approvals.Revoke(Str("id"));
                return null;

            case "approvals.clear":
                _host.Approvals.Clear();
                return null;

            case "models.list":
            {
                var models = await _host.GetModelsAsync(Bool("refresh"));
                return models.Select(m => new
                {
                    id = m.Id,
                    name = m.Name,
                    model = m.Model,
                    provider = m.Provider,
                    supportsTools = m.SupportsTools,
                    supportsVision = m.SupportsVision,
                }).ToList();
            }

            case "settings.setDefaultModel":
                _settings.DefaultModelId = Int("modelId");
                _settings.Save();
                return null;

            // ---------- 钉钉通道 ----------
            case "settings.setLanguage":
                _settings.UiLanguage = Str("language");
                _settings.Save();
                _window.LanguageChanged(_settings.UiLanguage);
                return null;

            case "settings.setTheme":
                _settings.Theme = Str("theme");
                _settings.Save();
                return null;

            case "settings.openMemoryFolder":
                Directory.CreateDirectory(AppPaths.Memory);
                ShellOpen.Folder(AppPaths.Memory);
                return null;

            case "window.hide":
                _window.HideMain();
                return null;

            case "window.minimize":
                _window.MinimizeMain();
                return null;

            case "window.setBackground":
                _window.SetBackground(Str("color"));
                return null;

            case "window.toggleTopmost":
                return _window.ToggleTopmost();

            // 面板拆成独立窗口（task.md B5）：只认已有的对话；标签、预览的文件原样带过去
            case "panelWindow.open":
            {
                var id = Str("conversationId");
                if (_host.Store.Get(id) is null)
                {
                    return false;
                }
                var query = $"lang={_settings.ResolveUiLanguage()}&panel={Uri.EscapeDataString(id)}";
                if (OptStr("tab") is { } tab)
                {
                    query += $"&tab={Uri.EscapeDataString(tab)}";
                }
                if (OptStr("file") is { } file)
                {
                    query += $"&file={Uri.EscapeDataString(file)}";
                }
                return _window.OpenPanelWindow(id, query);
            }

            case "panelWindow.close":
                _window.ClosePanelWindow();
                return null;

            default:
                return NotHandled;
        }
    }
}
