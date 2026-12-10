using Flyknit.Core.Hosting;

namespace Flyknit.Core.Credentials;

/// <summary>
/// 密码保管箱的界面桥模块（「我的 → 密码保管箱」）：列出、保存、删除。
/// 任何时候都不把密码返回给界面；修改时密码留空 = 保留原来的。IT 没打开开关时只回 enabled=false。
/// </summary>
public sealed class CredentialVaultFeature : IBridgeModule
{
    private readonly Func<bool> _enabled;
    private readonly CredentialVault _vault;

    public CredentialVaultFeature(Func<bool> enabled, CredentialVault vault)
    {
        _enabled = enabled;
        _vault = vault;
    }

    public IReadOnlyCollection<string> Methods { get; } = new[] { "vault.list", "vault.save", "vault.delete" };

    public Task<object?> HandleAsync(string method, BridgeArgs args, CancellationToken ct)
    {
        if (!_enabled())
        {
            return Task.FromResult<object?>(method == "vault.list"
                ? new { enabled = false, items = Array.Empty<object>() }
                : new { ok = false, error = "disabled" });
        }
        object? result = method switch
        {
            "vault.list" => new { enabled = true, items = _vault.List().Select(View).ToList() },
            "vault.save" => Save(args),
            "vault.delete" => new { ok = _vault.Delete(args.Str("id")) },
            _ => null,
        };
        return Task.FromResult(result);
    }

    private object Save(BridgeArgs args)
    {
        var (entry, error) = _vault.Save(new CredentialInput(
            args.OptStr("id"), args.Str("name"), args.Str("username"), args.Str("password"),
            args.StrList("sites"), args.StrList("apps"), args.Bool("autoUse")));
        return entry is null ? new { ok = false, error } : new { ok = true, item = View(entry) };
    }

    private static object View(CredentialEntry e) => new
    {
        id = e.Id,
        name = e.Name,
        username = e.Username,
        sites = e.Sites,
        apps = e.Apps,
        autoUse = e.AutoUse,
        createdAt = e.CreatedAt,
        lastUsedAt = e.LastUsedAt,
    };
}
