using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Flyknit.Core.Security;

namespace Flyknit.Core.Credentials;

/// <summary>
/// 密码保管箱里的一个账号（docs/password-vault.md）。不含密码本身——密码只在 <see cref="CredentialVault"/> 里加密存着，
/// 只有代填的那一刻在本机解开，直接填进网页 / 程序，不进模型上下文、不进日志、不回给界面。
/// </summary>
public sealed record CredentialEntry
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N")[..12];

    /// <summary>名字（员工起的，AI 按它指定用哪个账号），例如「ERP」。</summary>
    public string Name { get; init; } = "";

    /// <summary>用户名 / 工号。不算秘密：AI 代填用户名框时用。</summary>
    public string Username { get; init; } = "";

    /// <summary>只能填到这些网站（主机名，小写，完全一致才算）。防钓鱼：别的网站一律拒填。</summary>
    public List<string> Sites { get; init; } = new();

    /// <summary>只能填到这些程序（进程名，不带 .exe）。</summary>
    public List<string> Apps { get; init; } = new();

    /// <summary>员工存的时候勾了「以后直接用，不再问」：AI 代填不再逐次确认（定时任务到点也能直接登录）。</summary>
    public bool AutoUse { get; init; }

    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.Now;

    public DateTimeOffset? LastUsedAt { get; init; }

    /// <summary>这个网站能不能用这个账号（主机名完全一致；端口不算）。</summary>
    public bool AllowsHost(string? host) =>
        !string.IsNullOrWhiteSpace(host) && Sites.Contains(CredentialVault.NormalizeHost(host) ?? "", StringComparer.OrdinalIgnoreCase);

    /// <summary>这个程序能不能用这个账号（进程名一致，不区分大小写、不管 .exe）。</summary>
    public bool AllowsApp(string? process) =>
        !string.IsNullOrWhiteSpace(process) && Apps.Contains(CredentialVault.NormalizeApp(process) ?? "", StringComparer.OrdinalIgnoreCase);

    /// <summary>给模型看的一行：名字、能用在哪。不带用户名、不带密码。</summary>
    public string Describe() => $"{Name}（{string.Join("、", Sites.Concat(Apps.Select(a => a + ".exe")))}）";
}

/// <summary>员工在「我的 → 密码保管箱」里填的内容。改已有账号时 Password 留空 = 不改密码。</summary>
public sealed record CredentialInput(string? Id, string Name, string Username, string? Password, IReadOnlyList<string> Sites, IReadOnlyList<string> Apps, bool AutoUse);

/// <summary>加密 / 解密密码。正式环境是 Windows DPAPI（绑在当前 Windows 账号上）；加不了密必须抛异常，不能退回明文。</summary>
public interface ISecretProtector
{
    string Protect(string plain);

    string Unprotect(string stored);
}

/// <summary>Windows DPAPI（<see cref="LocalSecret.ProtectStrict"/>）：换了 Windows 账号或拷到别的电脑都解不开。</summary>
public sealed class DpapiSecretProtector : ISecretProtector
{
    public string Protect(string plain) => LocalSecret.ProtectStrict(plain);

    public string Unprotect(string stored) => LocalSecret.UnprotectStrict(stored);
}

/// <summary>
/// 密码保管箱（docs/password-vault.md，安全中心 password_vault，默认关）：存在员工自己电脑上（%APPDATA%\Flyknit\credentials.json），
/// 密码用 DPAPI 加密，不上传服务器。对外只给账号信息（<see cref="List"/>），密码只有代填工具在填的那一刻用 <see cref="SecretFor"/> 取。
/// </summary>
public sealed class CredentialVault
{
    public const int MaxEntries = 50;
    public const int MaxTargets = 20;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string _path;
    private readonly ISecretProtector _protector;
    private readonly object _gate = new();

    public CredentialVault(string path, ISecretProtector protector)
    {
        _path = path;
        _protector = protector;
    }

    /// <summary>所有账号（不含密码）。</summary>
    public IReadOnlyList<CredentialEntry> List()
    {
        lock (_gate)
        {
            return Load().Select(r => r.Entry).OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
    }

    /// <summary>按名字（不区分大小写）或编号找。</summary>
    public CredentialEntry? Find(string? nameOrId)
    {
        var key = (nameOrId ?? "").Trim();
        if (key.Length == 0)
        {
            return null;
        }
        var all = List();
        return all.FirstOrDefault(e => e.Id == key) ?? all.FirstOrDefault(e => e.Name.Equals(key, StringComparison.CurrentCultureIgnoreCase));
    }

    /// <summary>新建或修改。返回 (账号, 错误码)：invalid_name / invalid_target / need_password / too_long / exists / too_many / protect_failed / not_found。</summary>
    public (CredentialEntry? Entry, string? Error) Save(CredentialInput input)
    {
        var name = Regex.Replace(input.Name ?? "", @"\s+", " ").Trim();
        if (name.Length is 0 or > 40)
        {
            return (null, "invalid_name");
        }
        var sites = input.Sites.Select(NormalizeHost).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxTargets).ToList();
        var apps = input.Apps.Select(NormalizeApp).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxTargets).ToList();
        if (sites.Count + apps.Count == 0)
        {
            return (null, "invalid_target");
        }
        var username = (input.Username ?? "").Trim();
        var password = input.Password ?? "";
        if (username.Length > 200 || password.Length > 500)
        {
            return (null, "too_long");
        }
        lock (_gate)
        {
            var rows = Load();
            var existing = input.Id is { Length: > 0 } id ? rows.FirstOrDefault(r => r.Entry.Id == id) : null;
            if (input.Id is { Length: > 0 } && existing is null)
            {
                return (null, "not_found");
            }
            if (rows.Any(r => r != existing && r.Entry.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase)))
            {
                return (null, "exists");
            }
            if (existing is null && rows.Count >= MaxEntries)
            {
                return (null, "too_many");
            }
            if (existing is null && password.Length == 0)
            {
                return (null, "need_password");
            }
            string secret;
            try
            {
                secret = password.Length > 0 ? _protector.Protect(password) : existing!.Secret;
            }
            catch (Exception)
            {
                // 加不了密就不存：绝不退回明文
                return (null, "protect_failed");
            }
            var entry = (existing?.Entry ?? new CredentialEntry()) with
            {
                Name = name,
                Username = username,
                Sites = sites,
                Apps = apps,
                AutoUse = input.AutoUse,
            };
            if (existing is not null)
            {
                rows.Remove(existing);
            }
            rows.Add(new Row(entry, secret));
            Write(rows);
            return (entry, null);
        }
    }

    public bool Delete(string id)
    {
        lock (_gate)
        {
            var rows = Load();
            if (rows.RemoveAll(r => r.Entry.Id == id) == 0)
            {
                return false;
            }
            Write(rows);
            return true;
        }
    }

    /// <summary>
    /// 取出密码（只给代填工具在填的那一刻用；调用方不得记日志、不得放进给模型的结果）。解不开返回 null。
    /// 取的同时记下最近使用时间。
    /// </summary>
    public string? SecretFor(CredentialEntry entry)
    {
        lock (_gate)
        {
            var rows = Load();
            var row = rows.FirstOrDefault(r => r.Entry.Id == entry.Id);
            if (row is null)
            {
                return null;
            }
            string plain;
            try
            {
                plain = _protector.Unprotect(row.Secret);
            }
            catch (Exception)
            {
                return null;
            }
            rows.Remove(row);
            rows.Add(row with { Entry = row.Entry with { LastUsedAt = DateTimeOffset.Now } });
            Write(rows);
            return plain;
        }
    }

    /// <summary>网址或主机名 → 小写主机名；通配符、空格、非 http(s) 的不要。</summary>
    public static string? NormalizeHost(string? text)
    {
        var t = (text ?? "").Trim().ToLowerInvariant();
        if (t.Length == 0 || t.Contains('*') || t.Any(char.IsWhiteSpace))
        {
            return null;
        }
        if (t.Contains("://"))
        {
            if (!Uri.TryCreate(t, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https"))
            {
                return null;
            }
            t = u.Host;
        }
        t = t.Split('/', '?', '#')[0];
        var colon = t.LastIndexOf(':');
        if (colon > 0 && !t.Contains(']'))
        {
            t = t[..colon];
        }
        t = t.TrimEnd('.');
        return Regex.IsMatch(t, @"^[a-z0-9\-\.\[\]:]{1,253}$") && t.Any(char.IsLetterOrDigit) ? t : null;
    }

    /// <summary>程序名 → 进程名（不带路径、不带 .exe）。</summary>
    public static string? NormalizeApp(string? text)
    {
        var t = (text ?? "").Trim();
        t = t.Replace('\\', '/');
        t = t[(t.LastIndexOf('/') + 1)..];
        if (t.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            t = t[..^4];
        }
        return Regex.IsMatch(t, @"^[\w\-\. ]{1,80}$") ? t : null;
    }

    private sealed record Row(CredentialEntry Entry, string Secret);

    private sealed class FileRow
    {
        public CredentialEntry Entry { get; set; } = new();

        [JsonPropertyName("secret")]
        public string Secret { get; set; } = "";
    }

    private List<Row> Load()
    {
        if (!File.Exists(_path))
        {
            return new List<Row>();
        }
        try
        {
            var rows = JsonSerializer.Deserialize<List<FileRow>>(File.ReadAllText(_path), Json) ?? new List<FileRow>();
            return rows.Where(r => r.Entry.Name.Length > 0 && r.Secret.Length > 0).Select(r => new Row(r.Entry, r.Secret)).ToList();
        }
        catch (Exception)
        {
            return new List<Row>();
        }
    }

    private void Write(List<Row> rows)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(rows.Select(r => new FileRow { Entry = r.Entry, Secret = r.Secret }).ToList(), Json));
        File.Move(tmp, _path, overwrite: true);
    }
}
