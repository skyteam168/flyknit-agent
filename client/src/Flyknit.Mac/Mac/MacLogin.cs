using System;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Flyknit.Client.Services;
using Flyknit.Core.Gateway;
using Flyknit.Core.Setup;
using Photino.NET;

namespace Flyknit.Client.Mac;

/// <summary>
/// Mac 版首次登录：同一个 login.html，同一套 { id, type } ↔ { id, ok, data | error, code } 消息（见 Windows/LoginWindow.cs）。
///
/// 和 Windows 一样两种：
/// - 有开通信息（IT 下载的 Mac 开通包，员工双击里面的「双击开通.flyknit」，存到数据目录）：页面显示「用这台 Mac 的账号登录」，
///   点了由系统确认本人（指纹或开机密码，<see cref="MacLocalAuth"/>），再拿开通信息里的安装凭证注册，登录方式记 mac。
///   和 Windows 本机账号一样，信任来自安装凭证（IT 能吊销），系统确认只证明是这台 Mac 的主人在操作。
/// - 没有：服务器地址 + 注册密钥。
/// Mac 程序包里不能塞文件（一改签名就坏），所以开通信息不放在程序旁边，而是员工双击一次开通文件。
/// </summary>
public sealed class MacLogin
{
    private readonly AppSettings _settings;
    private Provision? _provision;
    private bool _provisionError;
    private readonly string _user = Environment.UserName;
    private readonly string _fullName = FullUserName() is { Length: > 0 } name ? name : Environment.UserName;
    private PhotinoWindow? _window;
    private readonly string _token = Flyknit.Core.Platform.HostChannel.NewToken();

    public MacLogin(AppSettings settings)
    {
        _settings = settings;
        _provision = Provisioning.Load(AppPaths.Root);
    }

    private Uri PageUri()
    {
        var page = Path.Combine(AppScheme.Root, "login.html");
        var version = File.Exists(page) ? File.GetLastWriteTimeUtc(page).Ticks : 0;
        return new Uri($"{AppScheme.Origin}/login.html?v={version}&lang={_settings.ResolveUiLanguage()}&fk={_token}");
    }

    /// <summary>窗口建好（[NSApp run] 之前）就接开通文件：程序是被双击开通文件拉起来的时候，事件在 run 开始后才到。</summary>
    private void OnCreated()
    {
        MacUrlHandler.OnProvisionFile = OnProvisionFile;
        MacUrlHandler.Install(_ => Log.Info("登录前收到分享链接：登录后请再点一次"));
    }

    /// <summary>员工双击了开通文件：有效就存好、重新加载登录页（显示「用这台 Mac 的账号登录」），无效就在页面上说。主线程上调。</summary>
    private void OnProvisionFile(string path)
    {
        var imported = Provisioning.Import(path, AppPaths.Root);
        if (imported is not null)
        {
            _provision = imported;
            _provisionError = false;
            Log.Info($"开通文件有效，服务器 {imported.ServerUrl}");
        }
        else
        {
            _provisionError = true;
            Log.Warn("开通文件无效");
        }
        if (_window is not null)
        {
            _window.SetMinimized(false);
            _window.Load(PageUri());
            ObjC_Activate();
        }
    }

    /// <summary>显示登录窗口，关掉后返回是否已经登录。必须在主线程上调。</summary>
    public bool Run()
    {
        _window = new PhotinoWindow()
            .SetTitle("FlyknitBuddy")
            .SetUseOsDefaultSize(false)
            .SetSize(440, 660)
            .SetResizable(false)
            .Center()
            .SetContextMenuEnabled(false)
            .SetDevToolsEnabled(false)
            .RegisterCustomSchemeHandler(AppScheme.Scheme, (object sender, string scheme, string url, out string contentType) =>
                AppScheme.Open(url, out contentType)!)
            .RegisterWindowCreatedHandler((_, _) => OnCreated())
            .RegisterWebMessageReceivedHandler((_, message) =>
            {
                if (Flyknit.Core.Platform.HostChannel.Open(message, _token) is { } inner)
                {
                    _ = HandleAsync(inner);
                }
            });
        _window.Load(PageUri());
        _window.WaitForClose();
        MacUrlHandler.OnProvisionFile = null;
        return _settings.IsRegistered;
    }

    private async Task HandleAsync(string message)
    {
        string? id = null;
        try
        {
            using var doc = JsonDocument.Parse(message);
            var msg = doc.RootElement;
            id = msg.GetProperty("id").GetString();
            string Str(string name) => msg.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            object? data = Str("type") switch
            {
                "init" => new
                {
                    account = new { display = _fullName, user = _user, domain = "", kind = "mac" },
                    provisioned = _provision is not null,
                    server = _provision?.ServerUrl ?? "",
                    lang = _settings.ResolveUiLanguage(),
                    version = Version(),
                    provisionError = _provisionError,
                },
                "legal" => await LegalAsync(),
                "login" => await LoginAsync(Str("agreed")),
                "manual" => await ManualAsync(Str("server"), Str("key")),
                "done" => Close(onlyIfRegistered: true),
                "window" => WindowAction(Str("action")),
                _ => null,
            };
            Reply(id, true, data, null, null);
        }
        catch (LoginException ex)
        {
            Reply(id, false, null, ex.Message, ex.Code);
        }
        catch (Exception ex)
        {
            Log.Warn("登录失败", ex);
            var code = ex is GatewayException { StatusCode: 409 } ? "legal_outdated" : ex is HttpRequestException or OperationCanceledException or GatewayException ? "server" : "other";
            var text = ex is OperationCanceledException ? NativeStrings.T("login.timeout") : ex.Message;
            Reply(id, false, null, text, code);
        }
    }

    private void Reply(string? id, bool ok, object? data, string? error, string? code)
    {
        if (id is null || _window is null)
        {
            return;
        }
        var json = JsonSerializer.Serialize(new { id, ok, data, error, code });
        _window.Invoke(() =>
        {
            try
            {
                _window.SendWebMessage(json);
            }
            catch (Exception)
            {
                // 窗口正在关：页面已经不在了，不用回
            }
        });
    }

    private FlyknitServerClient Client(string url) => new(ProxyFactory.CreateHttpClient(_settings), url, null);

    private async Task<object?> LegalAsync()
    {
        var provision = _provision ?? throw new LoginException(NativeStrings.T("login.noProvision"), "other");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        return JsonNode.Parse(await Client(provision.ServerUrl).GetLegalAsync(cts.Token));
    }

    /// <summary>用开通信息登录：先让系统确认是本人（指纹 / 开机密码），再用安装凭证注册。</summary>
    private async Task<object?> LoginAsync(string agreed)
    {
        var provision = _provision ?? throw new LoginException(NativeStrings.T("login.noProvision"), "other");
        var (outcome, message) = await MacLocalAuth.ConfirmAsync(NativeStrings.T("login.macReason"));
        if (outcome == MacLocalAuth.Outcome.Cancelled)
        {
            throw new LoginException(NativeStrings.T("login.macCancelled"), "other");
        }
        if (outcome != MacLocalAuth.Outcome.Ok)
        {
            throw new LoginException(string.Format(NativeStrings.T("login.macFailed"), message ?? ""), "other");
        }
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var account = new WindowsAccount("", _user, Environment.MachineName);
        var reg = await Client(provision.ServerUrl).RegisterWithTicketAsync(
            provision.Ticket, account, agreed, _settings.ResolveUiLanguage(), Version(), cts.Token, loginMethod: "mac");
        _settings.ServerUrl = provision.ServerUrl;
        _settings.DeviceToken = reg.Token;
        _settings.Save();
        Log.Info($"已登录（Mac 账号 {_user}，开通包），服务器 {provision.ServerUrl}");
        return null;
    }

    private async Task<object?> ManualAsync(string server, string key)
    {
        var url = server.Trim().TrimEnd('/');
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
        {
            throw new LoginException(NativeStrings.T("login.badServer"), "other");
        }
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var reg = await Client(url).RegisterAsync(key.Trim(), _settings.ResolveUiLanguage(), Version(), cts.Token);
        _settings.ServerUrl = url;
        _settings.DeviceToken = reg.Token;
        _settings.Save();
        Log.Info($"已登录（注册密钥），服务器 {url}");
        return null;
    }

    private object? Close(bool onlyIfRegistered)
    {
        if (!onlyIfRegistered || _settings.IsRegistered)
        {
            _window?.Invoke(() => _window.Close());
        }
        return null;
    }

    private object? WindowAction(string action)
    {
        if (action == "minimize")
        {
            _window?.Invoke(() => _window.SetMinimized(true));
        }
        else if (action == "close")
        {
            Close(onlyIfRegistered: false);
        }
        // drag：系统标题栏自己能拖
        return null;
    }

    /// <summary>这台 Mac 账号的全名（「张三」），登录页上显示；读不到用短名。</summary>
    private static string? FullUserName()
    {
        try
        {
            return OperatingSystem.IsMacOS() ? Native.ObjC.ToManaged(NSFullUserName()) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void ObjC_Activate() =>
        Native.ObjC.SendBool(Native.ObjC.App, Native.ObjC.Sel("activateIgnoringOtherApps:"), true);

    [DllImport("/System/Library/Frameworks/Foundation.framework/Foundation")]
    private static extern IntPtr NSFullUserName();

    private static string Version() => typeof(MacLogin).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";

    private sealed class LoginException(string message, string code) : Exception(message)
    {
        public string Code { get; } = code;
    }
}
