using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Flyknit.Client.Services;
using Flyknit.Core.Gateway;
using Flyknit.Core.Setup;
using Photino.NET;

namespace Flyknit.Client.Mac;

/// <summary>
/// Mac 版首次登录：同一个 login.html，同一套 { id, type } ↔ { id, ok, data | error, code } 消息（见 Windows/LoginWindow.cs）。
/// 区别：Windows 的「授权登录」靠 Windows 替员工担保账号（域登录 / LogonUser 验密码），Mac 上没有这个担保，
/// 所以这里一律报「没有开通文件」，只走「服务器地址 + 注册密钥」；开通文件里的服务器地址照样填好。
/// </summary>
public sealed class MacLogin
{
    private readonly AppSettings _settings;
    private readonly Provision? _provision;
    private readonly WindowsAccount _account = WindowsAccount.Current();
    private PhotinoWindow? _window;
    private readonly string _token = Flyknit.Core.Platform.HostChannel.NewToken();

    public MacLogin(AppSettings settings)
    {
        _settings = settings;
        _provision = Provisioning.Load(AppContext.BaseDirectory, AppPaths.Root);
    }

    /// <summary>显示登录窗口，关掉后返回是否已经登录。必须在主线程上调。</summary>
    public bool Run()
    {
        var page = Path.Combine(AppScheme.Root, "login.html");
        var version = File.Exists(page) ? File.GetLastWriteTimeUtc(page).Ticks : 0;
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
            .RegisterWebMessageReceivedHandler((_, message) =>
            {
                if (Flyknit.Core.Platform.HostChannel.Open(message, _token) is { } inner)
                {
                    _ = HandleAsync(inner);
                }
            });
        _window.Load(new Uri($"{AppScheme.Origin}/login.html?v={version}&lang={_settings.ResolveUiLanguage()}&fk={_token}"));
        _window.WaitForClose();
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
                    account = new { display = _account.User, user = _account.User, domain = "", kind = "local" },
                    provisioned = false,
                    server = _provision?.ServerUrl ?? "",
                    lang = _settings.ResolveUiLanguage(),
                    version = Version(),
                },
                "manual" => await ManualAsync(Str("server"), Str("key")),
                "done" => Close(onlyIfRegistered: true),
                "window" => WindowAction(Str("action")),
                "login" or "legal" => throw new LoginException("Mac 版请用服务器地址和注册密钥登录", "other"),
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
            var code = ex is HttpRequestException or OperationCanceledException or GatewayException ? "server" : "other";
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

    private async Task<object?> ManualAsync(string server, string key)
    {
        var url = server.Trim().TrimEnd('/');
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
        {
            throw new LoginException(NativeStrings.T("login.badServer"), "other");
        }
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var client = new FlyknitServerClient(ProxyFactory.CreateHttpClient(_settings), url, null);
        var reg = await client.RegisterAsync(key.Trim(), _settings.ResolveUiLanguage(), Version(), cts.Token);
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

    private static string Version() => typeof(MacLogin).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";

    private sealed class LoginException(string message, string code) : Exception(message)
    {
        public string Code { get; } = code;
    }
}
