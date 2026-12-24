using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace Flyknit.Core.Runner;

/// <summary>执行节点和服务端之间的三件事：登记、领任务、回报。节点令牌只能做这三件事。</summary>
public sealed class RunnerClient
{
    private readonly HttpClient _http;

    public RunnerClient(HttpClient http, string serverUrl, string? token)
    {
        _http = http;
        _http.BaseAddress = new Uri(serverUrl.TrimEnd('/') + "/");
        _http.Timeout = TimeSpan.FromSeconds(60);
        if (!string.IsNullOrEmpty(token))
        {
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
    }

    public static async Task<RunnerRegistration> RegisterAsync(HttpClient http, string serverUrl, string code, string version, CancellationToken ct)
    {
        http.BaseAddress ??= new Uri(serverUrl.TrimEnd('/') + "/");
        using var resp = await http.PostAsJsonAsync("api/v1/runner/register", new { code, version }, ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new RunnerException((int)resp.StatusCode, await Detail(resp, ct));
        }
        return await resp.Content.ReadFromJsonAsync<RunnerRegistration>(cancellationToken: ct)
            ?? throw new RunnerException(0, "服务端没有返回令牌");
    }

    public async Task<IReadOnlyList<RunnerTask>> TakeAsync(int wait, int running, CancellationToken ct)
    {
        using var resp = await _http.GetAsync($"api/v1/runner/tasks?wait={wait}&running={running}", ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new RunnerException((int)resp.StatusCode, await Detail(resp, ct));
        }
        return (await resp.Content.ReadFromJsonAsync<RunnerTaskList>(cancellationToken: ct))?.Tasks ?? new();
    }

    public async Task FinishAsync(int taskId, RunnerResult result, CancellationToken ct)
    {
        using var resp = await _http.PostAsJsonAsync($"api/v1/runner/tasks/{taskId}/finish", new
        {
            status = result.Status,
            answer = Clip(result.Answer, 20000),
            error = Clip(result.Error, 2000),
        }, ct);
        if (!resp.IsSuccessStatusCode)
        {
            throw new RunnerException((int)resp.StatusCode, await Detail(resp, ct));
        }
    }

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max];

    private static async Task<string> Detail(HttpResponseMessage resp, CancellationToken ct)
    {
        try
        {
            var body = await resp.Content.ReadFromJsonAsync<System.Text.Json.Nodes.JsonObject>(cancellationToken: ct);
            return body?["detail"]?.ToString() ?? resp.ReasonPhrase ?? "";
        }
        catch (Exception)
        {
            return resp.ReasonPhrase ?? "";
        }
    }
}

public sealed class RunnerException : Exception
{
    public RunnerException(int status, string message) : base(message) => Status = status;

    public int Status { get; }

    /// <summary>令牌不认了（被停用、重新登记）：节点应该停下，等 IT 处理。</summary>
    public bool Unauthorized => Status is (int)HttpStatusCode.Unauthorized or (int)HttpStatusCode.Forbidden;
}
