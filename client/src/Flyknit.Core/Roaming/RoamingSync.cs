using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Flyknit.Core.Roaming;

/// <summary>服务端存的一项（GET /api/v1/client/roaming 的 items）。</summary>
public sealed class RoamingRemoteItem
{
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("data")] public string Data { get; set; } = "";
    [JsonPropertyName("digest")] public string Digest { get; set; } = "";
    [JsonPropertyName("deleted")] public bool Deleted { get; set; }
}

public sealed class RoamingRemoteDevice
{
    [JsonPropertyName("id")] public int Id { get; set; }
    [JsonPropertyName("machine_name")] public string MachineName { get; set; } = "";
    [JsonPropertyName("last_seen")] public DateTimeOffset? LastSeen { get; set; }
}

/// <summary>服务端这个人的状态。enabled=false：开关关着、没认出是谁、或者老服务端没有这个接口。</summary>
public sealed class RoamingState
{
    [JsonPropertyName("enabled")] public bool Enabled { get; set; }
    /// <summary>服务端说这台电脑能不能同步长期记忆（roaming_memory 也开着）。false 时整类不碰。</summary>
    [JsonPropertyName("memory")] public bool Memory { get; set; }
    /// <summary>服务端说这台电脑能不能同步模板（roaming_templates 也开着）。false 时整类不碰。</summary>
    [JsonPropertyName("templates")] public bool Templates { get; set; }
    [JsonPropertyName("devices")] public List<RoamingRemoteDevice> Devices { get; set; } = new();
    [JsonPropertyName("items")] public List<RoamingRemoteItem> Items { get; set; } = new();
}

/// <summary>跨电脑同步要用的服务端接口（FlyknitServerClient 实现；测试里换成假的）。</summary>
public interface IRoamingServer
{
    Task<RoamingState> GetRoamingAsync(CancellationToken ct);
    Task PutRoamingAsync(string kind, string name, string data, CancellationToken ct);
    Task DeleteRoamingAsync(string kind, string name, CancellationToken ct);
}

/// <summary>
/// 本机的一类个人资产（快捷指令 / AI 学会的技能 / 从公司技能库装的技能）：读出「名字 → 内容」，按服务端的内容写回、删掉。
/// 写回时按外来内容处理（和迁移包同一套校验），校验不过返回 false，这一项就不算同步好，下次再试。
/// </summary>
public interface IRoamingSource
{
    string Kind { get; }
    IReadOnlyDictionary<string, string> Load();
    Task<bool> ApplyAsync(string name, string data, CancellationToken ct);
    bool Remove(string name);
}

/// <summary>
/// 这一类的内容要先把别的东西传上去（模板的文件）才能写那一项：推之前调 <see cref="PrepareAsync"/>，失败就这一项不推、下次再试。
/// </summary>
public interface IRoamingUploader
{
    Task PrepareAsync(string name, string data, CancellationToken ct);
}

/// <summary>
/// 本机有、但这次不同步的项（比如模板的文件不在了）：不能当成「本机删了」去删服务端的；服务端有就拿下来补上。
/// </summary>
public interface IRoamingPartial
{
    IReadOnlySet<string> Skipped();
}

/// <summary>一次同步要做的事。</summary>
public sealed record RoamingPlan(
    IReadOnlyList<string> Push, IReadOnlyList<string> Pull, IReadOnlyList<string> DeleteRemote, IReadOnlyList<string> DeleteLocal)
{
    public bool Empty => Push.Count + Pull.Count + DeleteRemote.Count + DeleteLocal.Count == 0;
}

/// <summary>一次同步的结果（界面上显示）。</summary>
public sealed record RoamingResult(bool Enabled, int Uploaded, int Downloaded, int Removed, int Failed, IReadOnlyList<string> Devices, string Error = "")
{
    public static RoamingResult Off { get; } = new(false, 0, 0, 0, 0, Array.Empty<string>());
}

/// <summary>
/// 跨电脑同步（docs/roaming.md）：同一个人的几台电脑共用快捷指令、AI 学会的技能、从公司技能库装了哪些。
///
/// 三方合并：本机现在的内容、服务端的内容、上次同步好时的内容（记在本机 roaming-state.json，只存摘要）。
/// - 只有一边变了：照这边改另一边；新加的传上去 / 拿下来；删掉的另一边也删（服务端留墓碑）；
/// - 两边都改了：以服务端为准（另一台电脑先传的），本机这份被覆盖——快捷指令、技能都是一小段文字，代价小，换来不会来回打架。
/// - 开关、认人、能不能装（技能库的范围）都在服务端判断；这里只按服务端回的做。
/// </summary>
public sealed class RoamingSync
{
    private readonly IRoamingServer _server;
    private readonly Func<IReadOnlyList<IRoamingSource>> _sources;
    private readonly string _stateFile;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public RoamingSync(IRoamingServer server, IEnumerable<IRoamingSource> sources, string stateFile)
        : this(server, FixedSources(sources), stateFile)
    {
    }

    /// <param name="sources">这一次同步哪几类：每次同步时取。没取到的类型（比如员工没勾「同步长期记忆」）整类不碰——
    /// 不能当成「本机删光了」去删服务端的。</param>
    public RoamingSync(IRoamingServer server, Func<IReadOnlyList<IRoamingSource>> sources, string stateFile)
    {
        _server = server;
        _sources = sources;
        _stateFile = stateFile;
    }

    private static Func<IReadOnlyList<IRoamingSource>> FixedSources(IEnumerable<IRoamingSource> sources)
    {
        var list = sources.ToList();
        return () => list;
    }

    /// <summary>最近一次同步的结果（没同步过为 null）。</summary>
    public RoamingResult? Last { get; private set; }

    public DateTimeOffset? LastAt { get; private set; }

    public static string Digest(string data) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(data))).ToLowerInvariant();

    public static string Key(string kind, string name) => kind + "/" + name;

    /// <summary>
    /// 算要做什么。local / last：键 → 摘要；remote：服务端的项（含墓碑）。
    /// </summary>
    public static RoamingPlan Plan(IReadOnlyDictionary<string, string> local, IReadOnlyCollection<RoamingRemoteItem> remote,
        IReadOnlyDictionary<string, string> last)
    {
        var remoteBy = remote.GroupBy(r => Key(r.Kind, r.Name)).ToDictionary(g => g.Key, g => g.Last());
        var push = new List<string>();
        var pull = new List<string>();
        var deleteRemote = new List<string>();
        var deleteLocal = new List<string>();
        foreach (var key in local.Keys.Union(remoteBy.Keys).Distinct())
        {
            local.TryGetValue(key, out var l);
            remoteBy.TryGetValue(key, out var r);
            var rv = r is { Deleted: false } ? r.Digest : null;
            var tomb = r is { Deleted: true };
            last.TryGetValue(key, out var b);
            if (l is not null && rv is not null)
            {
                if (l == rv)
                {
                    continue;
                }
                if (l != b && rv == b)
                {
                    push.Add(key);   // 只有本机改了
                }
                else
                {
                    pull.Add(key);   // 服务端改了（两边都改了也以服务端为准）
                }
            }
            else if (l is not null)
            {
                if (tomb && b is not null && l == b)
                {
                    deleteLocal.Add(key); // 另一台删了，本机没动过
                }
                else
                {
                    push.Add(key);        // 新加的；或者另一台删了但本机又改过 / 服务端没有
                }
            }
            else if (rv is not null)
            {
                if (b is not null && rv == b)
                {
                    deleteRemote.Add(key); // 本机删了，服务端还是上次那份
                }
                else
                {
                    pull.Add(key);         // 另一台新加的 / 本机删了但另一台又改过
                }
            }
        }
        return new RoamingPlan(push, pull, deleteRemote, deleteLocal);
    }

    public async Task<RoamingResult> SyncAsync(CancellationToken ct)
    {
        if (!await _gate.WaitAsync(0, ct))
        {
            return Last ?? RoamingResult.Off; // 正在同步，不重复跑
        }
        try
        {
            var result = await SyncCoreAsync(ct);
            Last = result;
            LastAt = DateTimeOffset.Now;
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<RoamingResult> SyncCoreAsync(CancellationToken ct)
    {
        RoamingState state;
        try
        {
            state = await _server.GetRoamingAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new RoamingResult(Last?.Enabled ?? false, 0, 0, 0, 0, Last?.Devices ?? Array.Empty<string>(), ex.Message);
        }
        if (!state.Enabled)
        {
            return RoamingResult.Off;
        }
        var sources = _sources();
        if (!state.Memory)
        {
            // 服务端没给记忆（开关关着）：本机的记忆整类不碰，不能当成「服务端删光了」
            sources = sources.Where(s => s.Kind != MemoryRoamingSource.KindName).ToList();
        }
        if (!state.Templates)
        {
            // 模板（第四期）同理
            sources = sources.Where(s => s.Kind != TemplateRoamingSource.KindName).ToList();
        }
        var bySource = sources.ToDictionary(s => s.Kind);
        var localData = new Dictionary<string, string>();
        foreach (var source in sources)
        {
            foreach (var (name, data) in source.Load())
            {
                localData[Key(source.Kind, name)] = data;
            }
        }
        var local = localData.ToDictionary(p => p.Key, p => Digest(p.Value));
        // 只认本机能处理的类型：服务端多出来的（新版本加的）不碰
        var remote = state.Items.Where(i => bySource.ContainsKey(i.Kind)).ToList();
        var remoteBy = remote.GroupBy(r => Key(r.Kind, r.Name)).ToDictionary(g => g.Key, g => g.Last());
        var last = LoadState();
        var plan = Plan(local, remote, last);
        var skipped = sources.OfType<IRoamingPartial>().SelectMany(p => p.Skipped().Select(n => Key(((IRoamingSource)p).Kind, n))).ToHashSet();
        if (skipped.Count > 0)
        {
            // 本机有但这次没读出来的：服务端那份不删，拿下来补上
            plan = plan with
            {
                DeleteRemote = plan.DeleteRemote.Where(k => !skipped.Contains(k)).ToList(),
                Pull = plan.Pull.Concat(plan.DeleteRemote.Where(skipped.Contains)).ToList(),
            };
        }

        int up = 0, down = 0, removed = 0, failed = 0;
        var next = new Dictionary<string, string>(last);
        // 两边已经一样的直接记成同步好
        foreach (var (key, digest) in local)
        {
            if (remoteBy.TryGetValue(key, out var r) && !r.Deleted && r.Digest == digest)
            {
                next[key] = digest;
            }
        }
        foreach (var key in plan.Push)
        {
            var (kind, name) = Split(key);
            try
            {
                if (bySource[kind] is IRoamingUploader uploader)
                {
                    await uploader.PrepareAsync(name, localData[key], ct);
                }
                await _server.PutRoamingAsync(kind, name, localData[key], ct);
                next[key] = local[key];
                up++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++; // 服务端拒收（太大、不认得）：下次再试，本机不动
            }
        }
        foreach (var key in plan.DeleteRemote)
        {
            var (kind, name) = Split(key);
            try
            {
                await _server.DeleteRoamingAsync(kind, name, ct);
                next.Remove(key);
                removed++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
            }
        }
        foreach (var key in plan.Pull)
        {
            var (kind, name) = Split(key);
            var item = remoteBy[key];
            bool ok;
            try
            {
                ok = await bySource[kind].ApplyAsync(name, item.Data, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                ok = false;
            }
            if (!ok)
            {
                failed++;
                continue;
            }
            // 写回以后本机读出来的内容可能被规整过（换行、空白）：按服务端的摘要记，下次比对用本机读出的摘要会再对一次
            next[key] = item.Digest;
            down++;
        }
        foreach (var key in plan.DeleteLocal)
        {
            var (kind, name) = Split(key);
            if (bySource[kind].Remove(name))
            {
                next.Remove(key);
                removed++;
            }
            else
            {
                failed++;
            }
        }
        // 两边都没有了的，不用再记（这次没同步的类型不动）
        foreach (var key in next.Keys.ToList())
        {
            if (bySource.ContainsKey(Split(key).Kind) && !local.ContainsKey(key) && !(remoteBy.TryGetValue(key, out var r) && !r.Deleted) && !plan.Pull.Contains(key))
            {
                next.Remove(key);
            }
        }
        SaveState(next);
        return new RoamingResult(true, up, down, removed, failed, state.Devices.Select(d => d.MachineName).ToList());
    }

    private static (string Kind, string Name) Split(string key)
    {
        var i = key.IndexOf('/');
        return (key[..i], key[(i + 1)..]);
    }

    private Dictionary<string, string> LoadState()
    {
        try
        {
            return File.Exists(_stateFile)
                ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_stateFile)) ?? new()
                : new();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new();
        }
    }

    private void SaveState(Dictionary<string, string> state)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_stateFile))!);
            var temp = _stateFile + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(state));
            File.Move(temp, _stateFile, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 记不下来：下次按「上次没同步过」算，最多多传一遍
        }
    }
}
