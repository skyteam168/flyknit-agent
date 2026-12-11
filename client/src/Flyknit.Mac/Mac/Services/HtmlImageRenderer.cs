using System.Threading;
using System.Threading.Tasks;
using Flyknit.Core.Images;

namespace Flyknit.Client.Services;

/// <summary>Mac 版还没有离屏渲染（Windows 用隐藏的 WebView2 截图）：返回 null，render_image 会告诉模型这台电脑画不了。</summary>
public sealed class HtmlImageRenderer : IHtmlImageRenderer
{
    public Task<byte[]?> RenderAsync(string html, int width, CancellationToken ct) => Task.FromResult<byte[]?>(null);
}
