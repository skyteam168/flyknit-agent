using System.Text.Json;

namespace Flyknit.Core.Setup;

/// <summary>
/// IT 从后台下载的员工端安装包里带的开通信息：服务器地址和一张安装凭证（flyknit.provision.json，放在 FlyknitBuddy.exe 旁边）。
/// 有它，员工第一次打开只需要点「登录」，不用再问 IT 服务器地址和注册密钥。
/// </summary>
public sealed record Provision(string ServerUrl, string Ticket, string Label);

public static class Provisioning
{
    public const string FileName = "flyknit.provision.json";

    /// <summary>按顺序在这几个目录里找开通文件，用第一个有效的。都没有返回 null（退回手动填写服务器地址）。</summary>
    public static Provision? Load(params string[] directories) =>
        directories.Select(LoadFrom).FirstOrDefault(p => p is not null);

    /// <summary>
    /// 登录成功后把开通文件留一份到用户数据目录：自动升级会整个换掉程序目录，
    /// 以后设备令牌失效要重新登录时，还能直接点「登录」而不是退回手动填服务器。
    /// </summary>
    public static void Keep(string programDirectory, string dataDirectory)
    {
        var source = Path.Combine(programDirectory, FileName);
        if (File.Exists(source) && LoadFrom(programDirectory) is not null)
        {
            Directory.CreateDirectory(dataDirectory);
            File.Copy(source, Path.Combine(dataDirectory, FileName), overwrite: true);
        }
    }

    /// <summary>Mac 开通包里和程序放在一起的开通文件的扩展名（员工双击它，见 docs/macos.md「登录」）。</summary>
    public const string MacExtension = ".flyknit";

    /// <summary>
    /// 员工双击的开通文件（Mac 开通包里的「双击开通.flyknit」）：内容有效就存成数据目录里的 flyknit.provision.json，
    /// 返回读到的开通信息；无效（不是开通文件、地址不是 http(s)、没有凭证、太大）返回 null，不动原来的。
    /// </summary>
    public static Provision? Import(string file, string dataDirectory)
    {
        try
        {
            var info = new FileInfo(file);
            if (!info.Exists || info.Length > 64 * 1024)
            {
                return null;
            }
            var text = File.ReadAllText(file);
            var provision = Parse(text);
            if (provision is null)
            {
                return null;
            }
            Directory.CreateDirectory(dataDirectory);
            var target = Path.Combine(dataDirectory, FileName);
            var temp = target + ".tmp";
            File.WriteAllText(temp, text);
            File.Move(temp, target, overwrite: true);
            return provision;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// IT 用新的安装程序重装过（比如第一次下载时服务器地址填错了）：程序目录里的开通文件换了服务器，
    /// 而员工还登录在旧开通文件的那台服务器上。这时该让员工按新的重新登录，不然员工端永远连着旧地址。
    /// 员工自己用「连接其他服务器」登录的不算（那时登录的服务器和留下的开通文件对不上）。
    /// </summary>
    public static bool ServerReplaced(string programDirectory, string dataDirectory, string currentServer)
    {
        var installed = LoadFrom(programDirectory);
        var kept = LoadFrom(dataDirectory);
        static bool Same(string a, string b) => string.Equals(a.TrimEnd('/'), b.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
        return installed is not null && kept is not null
            && Same(kept.ServerUrl, currentServer)
            && !Same(installed.ServerUrl, currentServer);
    }

    private static Provision? LoadFrom(string directory)
    {
        var path = Path.Combine(directory, FileName);
        if (!File.Exists(path))
        {
            return null;
        }
        try
        {
            return Parse(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static Provision? Parse(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }
            string Str(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";
            var url = Str("server_url").TrimEnd('/');
            var ticket = Str("ticket");
            if (ticket.Length == 0 || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
            {
                return null;
            }
            return new Provision(url, ticket, Str("label"));
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>员工怎么证明自己是谁。</summary>
public enum LoginKind
{
    /// <summary>域账号（含 Azure AD）：Windows 开机时已经由域控验证过，点一下「登录」就行。</summary>
    Domain,

    /// <summary>本机账号（含微软账号登录的本机用户）：要输入这个账号的 Windows 密码，由本机校验。</summary>
    Local,
}

/// <summary>当前登录 Windows 的账号。</summary>
public sealed record WindowsAccount(string Domain, string User, string MachineName)
{
    /// <summary>账号所属的不是本机（域名和计算机名不同）就是域账号。</summary>
    public LoginKind Kind =>
        Domain.Length > 0 && !Domain.Equals(MachineName, StringComparison.OrdinalIgnoreCase) ? LoginKind.Domain : LoginKind.Local;

    /// <summary>DOMAIN\user 的写法，记到服务端的设备台账里。</summary>
    public string Display => Domain.Length > 0 ? $"{Domain}\\{User}" : User;

    public static WindowsAccount Current() => new(Environment.UserDomainName, Environment.UserName, Environment.MachineName);
}

/// <summary>登录界面「账号密码」里填的账号怎么交给 Windows 校验。</summary>
public sealed record AccountInput(WindowsAccount Account, string LogonUser, string? LogonDomain)
{
    /// <summary>
    /// 支持三种写法：DOMAIN\user（域账号，“.\user” 表示本机）、user@corp.com（UPN）、只写 user（本机账号）。
    /// 填不出账号返回 null。
    /// </summary>
    public static AccountInput? Parse(string input, string machineName)
    {
        input = input.Trim();
        var slash = input.IndexOf('\\');
        if (slash >= 0)
        {
            var domain = input[..slash].Trim();
            var user = input[(slash + 1)..].Trim();
            if (user.Length == 0)
            {
                return null;
            }
            var local = domain.Length == 0 || domain == "." || domain.Equals(machineName, StringComparison.OrdinalIgnoreCase);
            return local
                ? new AccountInput(new WindowsAccount(machineName, user, machineName), user, ".")
                : new AccountInput(new WindowsAccount(domain, user, machineName), user, domain);
        }
        var at = input.IndexOf('@');
        if (at > 0 && at < input.Length - 1)
        {
            // UPN：交给 Windows 时域名传空，它自己按 @ 后面找域
            return new AccountInput(new WindowsAccount(input[(at + 1)..], input[..at], machineName), input, null);
        }
        return input.Length == 0 ? null : new AccountInput(new WindowsAccount(machineName, input, machineName), input, ".");
    }
}
