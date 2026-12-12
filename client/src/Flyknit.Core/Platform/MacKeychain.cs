using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace Flyknit.Core.Platform;

/// <summary>
/// Mac 上替代 Windows DPAPI：登录钥匙串里放一把 256 位随机密钥（只在这台 Mac、这个账号下能取到），
/// 设备令牌、保管箱密码这些值用它做 AES-GCM 加密后再写进设置文件。
///
/// 为什么不把每个值都直接存进钥匙串：设置文件、密码保管箱的格式要和 Windows 一致（值就在文件里，带前缀），
/// 员工端和命令行读的是同一份；钥匙串里只放一把钥匙，换账号、拷到别的电脑就解不开，和 DPAPI 的效果一样。
/// 用的是 Security 框架的 C 接口（SecKeychain*GenericPassword），不带第三方依赖。
/// </summary>
public static class MacKeychain
{
    private const string Service = "FlyknitBuddy";
    private const string Account = "local-secret-key";
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const int ErrItemNotFound = -25300;
    private const int ErrDuplicateItem = -25299;

    private static readonly object Gate = new();
    private static byte[]? _key;

    /// <summary>加密，返回 base64(nonce | tag | 密文)。</summary>
    public static string Seal(string plain)
    {
        var key = Key();
        var data = Encoding.UTF8.GetBytes(plain);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var cipher = new byte[data.Length];
        using (var aes = new AesGcm(key, 16))
        {
            aes.Encrypt(nonce, data, cipher, tag);
        }
        return Convert.ToBase64String(nonce.Concat(tag).Concat(cipher).ToArray());
    }

    /// <summary>解密。钥匙串里没有钥匙（换了账号、拷来的文件）或密文被改过时抛异常。</summary>
    public static string Open(string sealedText)
    {
        var all = Convert.FromBase64String(sealedText);
        if (all.Length < 28)
        {
            throw new CryptographicException("数据不完整");
        }
        var key = Key(create: false) ?? throw new CryptographicException("这台 Mac 的钥匙串里没有 FlyknitBuddy 的密钥");
        var plain = new byte[all.Length - 28];
        using (var aes = new AesGcm(key, 16))
        {
            aes.Decrypt(all.AsSpan(0, 12), all.AsSpan(28), all.AsSpan(12, 16), plain);
        }
        return Encoding.UTF8.GetString(plain);
    }

    private static byte[] Key() => Key(create: true)!;

    private static byte[]? Key(bool create)
    {
        lock (Gate)
        {
            if (_key is not null)
            {
                return _key;
            }
            if (!OperatingSystem.IsMacOS())
            {
                throw new PlatformNotSupportedException("只有 Mac 有钥匙串");
            }
            var found = Find();
            if (found is null && create)
            {
                var fresh = RandomNumberGenerator.GetBytes(32);
                var status = Add(fresh);
                // 另一个进程（命令行和员工端同时启动）抢先建好了：用它的
                found = status == ErrDuplicateItem ? Find() : status == 0 ? fresh : throw new CryptographicException($"写入钥匙串失败（{status}）");
            }
            if (found is { Length: 32 })
            {
                _key = found;
            }
            return _key;
        }
    }

    private static byte[]? Find()
    {
        var service = Encoding.UTF8.GetBytes(Service);
        var account = Encoding.UTF8.GetBytes(Account);
        var status = SecKeychainFindGenericPassword(IntPtr.Zero, (uint)service.Length, service, (uint)account.Length, account,
            out var length, out var data, IntPtr.Zero);
        if (status == ErrItemNotFound)
        {
            return null;
        }
        if (status != 0)
        {
            throw new CryptographicException($"读取钥匙串失败（{status}）");
        }
        try
        {
            var bytes = new byte[length];
            Marshal.Copy(data, bytes, 0, (int)length);
            return bytes;
        }
        finally
        {
            SecKeychainItemFreeContent(IntPtr.Zero, data);
        }
    }

    private static int Add(byte[] key)
    {
        var service = Encoding.UTF8.GetBytes(Service);
        var account = Encoding.UTF8.GetBytes(Account);
        return SecKeychainAddGenericPassword(IntPtr.Zero, (uint)service.Length, service, (uint)account.Length, account,
            (uint)key.Length, key, IntPtr.Zero);
    }

    [DllImport(Security)]
    private static extern int SecKeychainFindGenericPassword(IntPtr keychainOrArray, uint serviceNameLength, byte[] serviceName,
        uint accountNameLength, byte[] accountName, out uint passwordLength, out IntPtr passwordData, IntPtr itemRef);

    [DllImport(Security)]
    private static extern int SecKeychainAddGenericPassword(IntPtr keychain, uint serviceNameLength, byte[] serviceName,
        uint accountNameLength, byte[] accountName, uint passwordLength, byte[] passwordData, IntPtr itemRef);

    [DllImport(Security)]
    private static extern int SecKeychainItemFreeContent(IntPtr attrList, IntPtr data);
}
