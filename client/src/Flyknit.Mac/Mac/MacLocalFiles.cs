using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Flyknit.Client.Services;
using Flyknit.Core.Platform;
using Flyknit.Core.Preview;

namespace Flyknit.Client.Mac;

/// <summary>
/// 资料库文件、视频 / 音频预览、通知里的图片视频：Windows 上 WebView2 拦截 https://files|media|notices.flyknit.local 提供，
/// Mac 上换成本机回环地址上的小服务（Core 的 LocalFileServer：随机端口、地址里带随机口令、只认 127.0.0.1）。
/// 这里只是把请求交给和 Windows 同一套宿主服务：资料库按 ID 找、媒体按令牌找（支持 Range，视频能拖进度）、通知媒体带设备令牌去服务端取。
/// </summary>
internal static class MacLocalFiles
{
    public static LocalFileServer? Start(AgentHost host)
    {
        try
        {
            var server = LocalFileServer.Start((kind, id, query, range, ct) => kind switch
            {
                "files" => Library(host, id, query),
                "media" => Media(id, range),
                "notices" => Notice(host, id, range, ct),
                _ => Task.FromResult(LocalResponse.NotFound),
            }, AppScheme.Origin);
            Log.Info($"本机文件服务已启动：127.0.0.1:{server.Port}");
            return server;
        }
        catch (Exception ex)
        {
            // 起不来时资料库预览、视频、通知图片看不了，其他照常
            Log.Warn("本机文件服务启动失败", ex);
            return null;
        }
    }

    private static Task<LocalResponse> Library(AgentHost host, string id, string query) => Task.Run(() =>
    {
        try
        {
            var thumb = query.Contains("thumb=1", StringComparison.Ordinal);
            return host.Library.Open(id, thumb) is { } f
                ? new LocalResponse(200, f.Mime, f.Stream, f.Stream.CanSeek ? f.Stream.Length : null)
                : LocalResponse.NotFound;
        }
        catch (Exception ex)
        {
            Log.Warn($"读取资料库文件失败：{id}", ex);
            return new LocalResponse(500);
        }
    });

    private static Task<LocalResponse> Media(string token, string? range)
    {
        try
        {
            if (!MediaService.Tokens.TryResolve(token, out var path) || !File.Exists(path))
            {
                return Task.FromResult(LocalResponse.NotFound);
            }
            var mime = MediaPreviewProvider.MimeOf(path) ?? "application/octet-stream";
            // 员工可能正开着这个文件（播放器、剪辑软件），按共享方式只读打开
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024);
            var length = stream.Length;
            var r = HttpRange.Parse(range, length);
            if (r is null)
            {
                return Task.FromResult(new LocalResponse(200, mime, stream, length));
            }
            if (!r.IsValid)
            {
                stream.Dispose();
                return Task.FromResult(new LocalResponse(416, ContentRange: $"bytes */{length}"));
            }
            return Task.FromResult(new LocalResponse(206, mime, new BoundedStream(stream, r.Start, r.Length), r.Length,
                $"bytes {r.Start}-{r.End}/{length}"));
        }
        catch (Exception ex)
        {
            Log.Warn("读取媒体文件失败", ex);
            return Task.FromResult(new LocalResponse(500));
        }
    }

    private static async Task<LocalResponse> Notice(AgentHost host, string id, string? range, CancellationToken ct)
    {
        try
        {
            var media = await host.Notices.OpenMediaAsync(id, range, ct);
            return media.Body is null
                ? new LocalResponse(media.Status)
                : new LocalResponse(media.Status, media.ContentType, media.Body, media.Length, media.ContentRange, "private, max-age=3600");
        }
        catch (Exception ex)
        {
            Log.Warn("读取通知媒体失败", ex);
            return new LocalResponse(502);
        }
    }
}
