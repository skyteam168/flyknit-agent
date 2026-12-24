using System.Text.Json.Serialization;
using Flyknit.Core.Security;

namespace Flyknit.Core.Runner;

/// <summary>
/// 服务端执行池派来的一个任务（docs/server-runner-design.md）。安全设置、命令策略、工具规则、专家都是服务端
/// 按「发起的设备」算好的，节点和容器只照着用，不自己放宽。<see cref="Token"/> 是这个任务的短期令牌：只能调网关和报审计。
/// </summary>
public sealed class RunnerTask
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("channel")] public string Channel { get; set; } = "";
    [JsonPropertyName("text")] public string Text { get; set; } = "";
    [JsonPropertyName("permission")] public string Permission { get; set; } = "readonly";
    [JsonPropertyName("rehearsal")] public bool Rehearsal { get; set; } = true;
    [JsonPropertyName("token")] public string Token { get; set; } = "";
    [JsonPropertyName("expires_in")] public int ExpiresIn { get; set; }
    [JsonPropertyName("security")] public Dictionary<string, SecurityItem> Security { get; set; } = new();
    [JsonPropertyName("policy")] public PolicyConfig? Policy { get; set; }
    [JsonPropertyName("tool_rules")] public List<ToolRule> ToolRules { get; set; } = new();
    [JsonPropertyName("expert")] public Experts.Expert? Expert { get; set; }
    [JsonPropertyName("context_length")] public int ContextLength { get; set; }
}

public sealed class RunnerTaskList
{
    [JsonPropertyName("tasks")] public List<RunnerTask> Tasks { get; set; } = new();
}

/// <summary>容器里跑完交回来的结果（runner-exec 写到标准输出的最后一行）。</summary>
public sealed class RunnerResult
{
    [JsonPropertyName("status")] public string Status { get; set; } = "failed";
    [JsonPropertyName("answer")] public string Answer { get; set; } = "";
    [JsonPropertyName("error")] public string Error { get; set; } = "";

    public static RunnerResult Fail(string error) => new() { Status = "failed", Error = error };
}

/// <summary>容器的标准输入：任务 + 服务端地址。令牌走标准输入而不是环境变量，docker inspect 看不到。</summary>
public sealed class RunnerExecInput
{
    [JsonPropertyName("server")] public string Server { get; set; } = "";
    [JsonPropertyName("task")] public RunnerTask Task { get; set; } = new();
}

public sealed class RunnerRegistration
{
    [JsonPropertyName("node_id")] public int NodeId { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("token")] public string Token { get; set; } = "";
    [JsonPropertyName("max_parallel")] public int MaxParallel { get; set; } = 2;
}
