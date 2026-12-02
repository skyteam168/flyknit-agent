using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Flyknit.Core.Images;

namespace Flyknit.Client.Services;

/// <summary>
/// 出图（docs/image-generation.md）：generate_image 走服务端的生图模型（IT 打开「AI 生图」并配了模型才有），
/// render_image 在本机把 HTML 排版画成 PNG（一直都有）。能不能生图跟着服务端的配置刷新。
/// </summary>
public sealed partial class AgentHost
{
    private volatile ImageStatus _imageStatus = ImageStatus.Off;
    private readonly HtmlImageRenderer _imageRenderer = new();

    private async Task RefreshImageStatusAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var r = await Server.SendShareAsync(HttpMethod.Get, "api/v1/images/status", null, cts.Token);
            if (!r.Ok || r.Body is not { } body)
            {
                _imageStatus = ImageStatus.Off; // 老服务端没有这个接口：当没开
                return;
            }
            bool B(string name) => body.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.True;
            int I(string name) => body.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) ? n : 0;
            _imageStatus = new ImageStatus(B("enabled"), I("remaining"), I("daily_limit"),
                body.TryGetProperty("model", out var m) ? m.GetString() ?? "" : "", B("edit_enabled") && B("switch"));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Log.Warn("查询生图状态失败", ex);
        }
    }
}
