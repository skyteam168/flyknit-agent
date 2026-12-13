using System.Text.Json;
using System.Text.Json.Nodes;
using Flyknit.Core.Hosting;

namespace Flyknit.Core.Mcp;

/// <summary>
/// 员工自己添加连接器的界面桥模块（docs/user-connectors.md）。
///
/// 只是把「连接器」页的添加 / 修改 / 删除 / 搜索转给服务端：开关（安全中心 user_connectors）和全部检查都在服务端执行，
/// 这里看开关只为了界面上显不显示按钮、少发几个注定 403 的请求。存好以后刷新连接器列表——员工端仍然只从
/// /client/mcp/vendors 拿连接器，连接、确认、审计都走原来那条路。
/// 密钥不经过这里：表单里只写 ${KEY} 占位符，值在点「连接」时填，存在本机（DPAPI，McpService 的连接存档）。
/// </summary>
public sealed class McpUserConnectorFeature : IBridgeModule
{
    /// <summary>服务端那几个接口（FlyknitServerClient 的方法；测试里换成假的）。</summary>
    public sealed record ServerCalls(
        Func<CancellationToken, Task<JsonNode>> List,
        Func<string?, JsonObject, CancellationToken, Task<JsonNode>> Save,
        Func<string, CancellationToken, Task> Delete,
        Func<string, CancellationToken, Task<JsonNode>> Search,
        Func<string, CancellationToken, Task<JsonNode>> RegistryDraft);

    private readonly ServerCalls _server;
    private readonly Func<bool> _allowed;
    private readonly Func<CancellationToken, Task> _refresh;
    private readonly Func<string, Task> _forget;

    /// <param name="allowed">IT 给这台电脑打开了没有（本机拿到的安全设置；服务端会再查一次）。</param>
    /// <param name="refresh">重新拉连接器列表（存好、删掉以后马上能在列表里看到 / 消失）。</param>
    /// <param name="forget">断开并忘掉本机存的密钥和登录令牌（删除时用）。</param>
    public McpUserConnectorFeature(ServerCalls server, Func<bool> allowed, Func<CancellationToken, Task> refresh, Func<string, Task> forget)
    {
        _server = server;
        _allowed = allowed;
        _refresh = refresh;
        _forget = forget;
    }

    public IReadOnlyCollection<string> Methods { get; } = new[]
    {
        "mcp.mine.list", "mcp.mine.save", "mcp.mine.delete", "mcp.mine.search", "mcp.mine.registry",
    };

    /// <summary>员工端也先挡一道：只认在线服务（服务端同样拒收），免得把本机程序的配置发出去。</summary>
    public static string? Check(JsonObject body)
    {
        var transport = body["transport"]?.GetValue<string>() ?? "http";
        if (transport is not ("http" or "sse"))
        {
            return "只能添加在线服务（填网址）";
        }
        foreach (var key in new[] { "command", "args", "env" })
        {
            if (body.ContainsKey(key))
            {
                body.Remove(key);
            }
        }
        return null;
    }

    /// <summary>服务端用下划线、界面用驼峰的那几个字段（只改这几个顶层字段：请求头的名字原样不动）。</summary>
    private static readonly (string Server, string Ui)[] Renames =
    {
        ("registry_name", "registryName"), ("created_at", "createdAt"), ("updated_at", "updatedAt"), ("needs_key", "needsKey"),
    };

    /// <summary>服务端回来的：列表的 items、搜索结果数组、单个对象，都把那几个字段改成界面用的名字。</summary>
    public static JsonNode ToUi(JsonNode node)
    {
        switch (node)
        {
            case JsonArray arr:
                foreach (var item in arr)
                {
                    if (item is not null)
                    {
                        ToUi(item);
                    }
                }
                break;
            case JsonObject obj:
                Rename(obj, toUi: true);
                if (obj["items"] is JsonArray items)
                {
                    ToUi(items);
                }
                break;
        }
        return node;
    }

    private static void Rename(JsonObject obj, bool toUi)
    {
        foreach (var (server, ui) in Renames)
        {
            var (from, to) = toUi ? (server, ui) : (ui, server);
            if (obj.ContainsKey(from) && !obj.ContainsKey(to))
            {
                var value = obj[from];
                obj.Remove(from);
                obj[to] = value;
            }
        }
    }

    public async Task<object?> HandleAsync(string method, BridgeArgs args, CancellationToken ct)
    {
        switch (method)
        {
            case "mcp.mine.list":
                return ToUi(await _server.List(ct));

            case "mcp.mine.delete":
            {
                // 删除不看开关：IT 关掉以后员工也该能把自己加过的清掉
                var id = args.Str("id");
                if (!id.StartsWith("my-", StringComparison.Ordinal))
                {
                    return new { ok = false, message = "只能删除自己添加的连接器" };
                }
                await _forget(id);
                await _server.Delete(id, ct);
                await _refresh(ct);
                return new { ok = true, message = "" };
            }
        }

        if (!_allowed())
        {
            return new { ok = false, message = "IT 没有给这台电脑打开「自己添加连接器」" };
        }

        switch (method)
        {
            case "mcp.mine.save":
            {
                if (args.Raw.ValueKind != JsonValueKind.Object || !args.Raw.TryGetProperty("connector", out var raw)
                    || JsonNode.Parse(raw.GetRawText()) is not JsonObject body)
                {
                    return new { ok = false, message = "内容不对" };
                }
                Rename(body, toUi: false);
                if (Check(body) is { } problem)
                {
                    return new { ok = false, message = problem };
                }
                var id = args.OptStr("id");
                if (id is not null && !id.StartsWith("my-", StringComparison.Ordinal))
                {
                    return new { ok = false, message = "只能修改自己添加的连接器" };
                }
                JsonNode saved;
                try
                {
                    saved = await _server.Save(id, body, ct);
                }
                catch (Gateway.GatewayException ex) when (!ex.IsNetworkError)
                {
                    // 服务端拒收的原因（网址不是 https、请求头里像是写了密钥……）原样给员工看
                    return new { ok = false, message = ex.Message };
                }
                await _refresh(ct);
                return new { ok = true, message = "", connector = ToUi(saved) };
            }
            case "mcp.mine.search":
                return ToUi(await _server.Search(args.Str("q"), ct));
            case "mcp.mine.registry":
                return ToUi(await _server.RegistryDraft(args.Str("name"), ct));
        }
        return null;
    }
}
