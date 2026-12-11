using System;
using System.Collections.Generic;
using System.IO;

namespace Flyknit.Client.Mac;

/// <summary>
/// 界面文件走自定义协议 app://localhost/…，只从程序自带的 wwwroot 里给（Windows 版是 https://app.flyknit.local 虚拟主机，同一个意思）。
/// 路径检查在 Core 的 HostChannel.StaticFile（有单测）：../ 之类跳不出 wwwroot；目录、不存在的文件一律 404（返回 null）。
/// </summary>
public static class AppScheme
{
    public const string Scheme = "app";
    public const string Origin = "app://localhost";

    private static readonly Dictionary<string, string> Mime = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8",
        [".js"] = "text/javascript; charset=utf-8",
        [".mjs"] = "text/javascript; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".json"] = "application/json",
        [".svg"] = "image/svg+xml",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".ico"] = "image/x-icon",
        [".woff"] = "font/woff",
        [".woff2"] = "font/woff2",
        [".ttf"] = "font/ttf",
        [".wasm"] = "application/wasm",
        [".mp3"] = "audio/mpeg",
        [".wav"] = "audio/wav",
    };

    public static string Root => Path.Combine(AppContext.BaseDirectory, "wwwroot");

    /// <summary>url 对应的 wwwroot 里的文件；不在 wwwroot 里、不存在都返回 null。</summary>
    public static string? Resolve(string root, string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !uri.Scheme.Equals(Scheme, StringComparison.OrdinalIgnoreCase)
            || !uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return Flyknit.Core.Platform.HostChannel.StaticFile(root, Uri.UnescapeDataString(uri.AbsolutePath));
    }

    public static Stream? Open(string url, out string contentType)
    {
        contentType = "text/plain";
        var file = Resolve(Root, url);
        if (file is null)
        {
            Services.Log.Warn($"界面文件不存在或不允许：{url}");
            return null;
        }
        contentType = Mime.TryGetValue(Path.GetExtension(file), out var mime) ? mime : "application/octet-stream";
        return File.OpenRead(file);
    }
}
