namespace Flyknit.Core.Documents;

/// <summary>
/// 放进 Word / PPT 的一张图片：按文件头认类型（PNG / JPEG / GIF），顺带读出像素尺寸算排版大小。
/// 认不出来的一律不收（扩展名骗不了），SVG 也不收（Office 里要另配 PNG 才显示）。
/// </summary>
public sealed record OfficeImage(byte[] Data, string Extension, string ContentType, int Width, int Height)
{
    public const int MaxBytes = 10 * 1024 * 1024;

    /// <summary>读一张图片的字节。不是 PNG / JPEG / GIF、读不出尺寸或太大时返回 null。</summary>
    public static OfficeImage? From(byte[] data)
    {
        if (data.Length is < 24 or > MaxBytes)
        {
            return null;
        }
        if (data[0] == 0x89 && data[1] == (byte)'P' && data[2] == (byte)'N' && data[3] == (byte)'G')
        {
            var w = BigEndian(data, 16);
            var h = BigEndian(data, 20);
            return Valid(w, h) ? new OfficeImage(data, "png", "image/png", w, h) : null;
        }
        if (data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F')
        {
            int w = data[6] | data[7] << 8, h = data[8] | data[9] << 8;
            return Valid(w, h) ? new OfficeImage(data, "gif", "image/gif", w, h) : null;
        }
        if (data[0] == 0xFF && data[1] == 0xD8)
        {
            var (w, h) = JpegSize(data);
            return Valid(w, h) ? new OfficeImage(data, "jpeg", "image/jpeg", w, h) : null;
        }
        return null;
    }

    /// <summary>按最大宽高等比缩放，返回 EMU（1 英寸 = 914400）。按 96 DPI 算原始大小，小图不放大。</summary>
    public (long Cx, long Cy) Fit(long maxCx, long maxCy)
    {
        const long PerPixel = 9525; // 914400 / 96
        double cx = Width * PerPixel, cy = Height * PerPixel;
        var scale = Math.Min(1.0, Math.Min(maxCx / cx, maxCy / cy));
        return ((long)(cx * scale), (long)(cy * scale));
    }

    private static bool Valid(int w, int h) => w is > 0 and <= 20000 && h is > 0 and <= 20000;

    private static int BigEndian(byte[] d, int i) => d[i] << 24 | d[i + 1] << 16 | d[i + 2] << 8 | d[i + 3];

    /// <summary>JPEG：找 SOF 段（C0–CF，除了 C4 / C8 / CC）里的高、宽。</summary>
    private static (int, int) JpegSize(byte[] d)
    {
        var i = 2;
        while (i + 9 < d.Length)
        {
            if (d[i] != 0xFF)
            {
                i++;
                continue;
            }
            var marker = d[i + 1];
            if (marker is 0xD8 or 0x01 or >= 0xD0 and <= 0xD7)
            {
                i += 2;
                continue;
            }
            var len = d[i + 2] << 8 | d[i + 3];
            if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
            {
                return (d[i + 7] << 8 | d[i + 8], d[i + 5] << 8 | d[i + 6]);
            }
            if (len < 2)
            {
                break;
            }
            i += 2 + len;
        }
        return (0, 0);
    }
}
