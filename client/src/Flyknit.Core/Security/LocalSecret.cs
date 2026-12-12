using System.Runtime.InteropServices;
using System.Text;

namespace Flyknit.Core.Security;

/// <summary>
/// 本机单值保护（DPAPI，绑在当前 Windows 账号上）：设备令牌、代理密码落盘时包一层。
/// 员工端（WPF）和命令行（flyknit.exe）读的是同一个 settings.json，所以放在 Core 共用，两边不能各写一套。
/// Mac：钥匙串里存一把随机密钥（<see cref="Platform.MacKeychain"/>），值用它做 AES-GCM 加密，前缀 keychain:。
/// 其他系统：保护时原样返回、还原带标记的值时返回空（解不开就当没有）。
/// </summary>
public static class LocalSecret
{
    public const string Marker = "dpapi:";

    /// <summary>Mac 上加密过的值的前缀。</summary>
    public const string KeychainMarker = "keychain:";

    public static bool IsProtected(string? value) => value is not null
        && (value.StartsWith(Marker, StringComparison.Ordinal) || value.StartsWith(KeychainMarker, StringComparison.Ordinal));

    /// <summary>保护。加密不可用时原样返回（功能不能因为加不了密就坏掉），<paramref name="warn"/> 收到原因。</summary>
    public static string Protect(string? plain, Action<string>? warn = null)
    {
        if (string.IsNullOrEmpty(plain) || IsProtected(plain))
        {
            return plain ?? "";
        }
        if (OperatingSystem.IsMacOS())
        {
            try
            {
                return KeychainMarker + Platform.MacKeychain.Seal(plain);
            }
            catch (Exception ex)
            {
                warn?.Invoke($"保护敏感配置失败，将以明文保存：{ex.Message}");
                return plain;
            }
        }
        if (!OperatingSystem.IsWindows())
        {
            return plain;
        }
        try
        {
            return Marker + Convert.ToBase64String(Dpapi(Encoding.UTF8.GetBytes(plain), protect: true));
        }
        catch (Exception ex)
        {
            warn?.Invoke($"保护敏感配置失败，将以明文保存：{ex.Message}");
            return plain;
        }
    }

    /// <summary>
    /// 还原。不带标记的按明文处理（老版本的设置文件里是明文）。
    /// 解不开（换了 Windows 账号、文件从别的机器拷来）返回空，让调用方当作没登录。
    /// </summary>
    public static string Unprotect(string? stored, Action<string>? warn = null)
    {
        if (string.IsNullOrEmpty(stored) || !IsProtected(stored))
        {
            return stored ?? "";
        }
        if (stored.StartsWith(KeychainMarker, StringComparison.Ordinal))
        {
            try
            {
                return OperatingSystem.IsMacOS() ? Platform.MacKeychain.Open(stored[KeychainMarker.Length..]) : "";
            }
            catch (Exception ex)
            {
                warn?.Invoke($"无法还原敏感配置（可能来自其他 Mac 账号或电脑）：{ex.Message}");
                return "";
            }
        }
        if (!OperatingSystem.IsWindows())
        {
            return "";
        }
        try
        {
            var bytes = Convert.FromBase64String(stored[Marker.Length..]);
            return Encoding.UTF8.GetString(Dpapi(bytes, protect: false));
        }
        catch (Exception ex)
        {
            warn?.Invoke($"无法还原敏感配置（可能来自其他 Windows 账号）：{ex.Message}");
            return "";
        }
    }

    /// <summary>
    /// 严格保护（密码保管箱用）：加不了密就抛异常，绝不退回明文。Windows（DPAPI）和 Mac（钥匙串）能用。
    /// </summary>
    public static string ProtectStrict(string plain)
    {
        if (OperatingSystem.IsMacOS())
        {
            return KeychainMarker + Platform.MacKeychain.Seal(plain);
        }
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("这台电脑不支持 Windows 数据保护，不能保存密码");
        }
        return Marker + Convert.ToBase64String(Dpapi(Encoding.UTF8.GetBytes(plain), protect: true));
    }

    /// <summary>严格还原：解不开（换了 Windows 账号、文件从别的电脑拷来）抛异常。</summary>
    public static string UnprotectStrict(string stored)
    {
        if (OperatingSystem.IsMacOS() && stored.StartsWith(KeychainMarker, StringComparison.Ordinal))
        {
            return Platform.MacKeychain.Open(stored[KeychainMarker.Length..]);
        }
        if (!OperatingSystem.IsWindows() || !stored.StartsWith(Marker, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("保存的密码解不开（可能来自其他 Windows 账号或电脑）");
        }
        return Encoding.UTF8.GetString(Dpapi(Convert.FromBase64String(stored[Marker.Length..]), protect: false));
    }

    /// <summary>
    /// 直接调 crypt32 的 DPAPI。不用 System.Security.Cryptography.ProtectedData，
    /// 是因为那在 .NET 8 里是单独的 NuGet 包，为了两个方法多带一个依赖不值得。
    /// </summary>
    private static byte[] Dpapi(byte[] data, bool protect)
    {
        var input = new DataBlob();
        var output = new DataBlob();
        var handle = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            input.cbData = data.Length;
            input.pbData = handle.AddrOfPinnedObject();

            var ok = protect
                ? CryptProtectData(ref input, "Flyknit", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, ref output)
                : CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, ref output);
            if (!ok)
            {
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }

            var result = new byte[output.cbData];
            Marshal.Copy(output.pbData, result, 0, output.cbData);
            return result;
        }
        finally
        {
            if (handle.IsAllocated) { handle.Free(); }
            if (output.pbData != IntPtr.Zero) { LocalFree(output.pbData); }
        }
    }

    private const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob dataIn, string? description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, ref DataBlob dataOut);

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, ref DataBlob dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr handle);
}
