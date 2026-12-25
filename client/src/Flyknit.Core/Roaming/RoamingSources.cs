using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Flyknit.Core.Commands;
using Flyknit.Core.Skills;

namespace Flyknit.Core.Roaming;

/// <summary>我的快捷指令：一条一项，按名字合并；写回照常过名字 / 长度 / 总数校验。</summary>
public sealed class CommandRoamingSource : IRoamingSource
{
    public const string KindName = "command";

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly SlashCommandStore _store;

    public CommandRoamingSource(SlashCommandStore store) => _store = store;

    public string Kind => KindName;

    private sealed record Wire(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("title")] string Title,
        [property: JsonPropertyName("description")] string Description,
        [property: JsonPropertyName("template")] string Template);

    /// <summary>固定的序列化（摘要要两台电脑算得一样）。</summary>
    public static string Serialize(SlashCommand c) =>
        JsonSerializer.Serialize(new Wire(c.Name, c.Title, c.Description, c.Template), Json);

    public IReadOnlyDictionary<string, string> Load()
    {
        var out_ = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in _store.Load())
        {
            if (string.IsNullOrEmpty(c.Source) && c.Name.Length > 0)
            {
                out_[c.Name] = Serialize(c);
            }
        }
        return out_;
    }

    public Task<bool> ApplyAsync(string name, string data, CancellationToken ct)
    {
        Wire? wire;
        try
        {
            wire = JsonSerializer.Deserialize<Wire>(data);
        }
        catch (JsonException)
        {
            return Task.FromResult(false);
        }
        if (wire is null || !wire.Name.Equals(name, StringComparison.Ordinal))
        {
            return Task.FromResult(false);
        }
        var cmd = new SlashCommand { Name = wire.Name, Title = wire.Title ?? "", Description = wire.Description ?? "", Template = wire.Template ?? "" };
        var list = _store.Load().Where(c => !c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Append(cmd).ToList();
        return Task.FromResult(_store.Save(list) is null);
    }

    public bool Remove(string name)
    {
        var all = _store.Load();
        var list = all.Where(c => !c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        return list.Count == all.Count || _store.Save(list) is null;
    }
}

/// <summary>
/// AI 学会的技能：只同步 SKILL.md（不带脚本），和迁移包同一套规则——名字只认 a-z0-9-、必须是 AI 复盘出来的那种（source: learned）、
/// 不超过 64KB。「试用中 / 已启用 / 已退役」是每台电脑自己用出来的，不同步：内容里去掉 status 那一行再比对；
/// 拿下来的一律从「试用中」开始，在这台电脑上用成功一次才转正。
/// </summary>
public sealed class LearnedSkillRoamingSource : IRoamingSource
{
    public const string KindName = "skill";
    public const int MaxBytes = 64 * 1024;

    private readonly string _dir;

    public LearnedSkillRoamingSource(string learnedDir) => _dir = learnedDir;

    public string Kind => KindName;

    /// <summary>去掉 frontmatter 里的 status 行。</summary>
    public static string StripStatus(string text)
    {
        text = text.Replace("\r\n", "\n");
        if (!text.StartsWith("---\n", StringComparison.Ordinal))
        {
            return text;
        }
        var end = text.IndexOf("\n---", 4, StringComparison.Ordinal);
        if (end < 0)
        {
            return text;
        }
        var header = string.Join('\n', text[4..end].Split('\n').Where(l => !l.StartsWith("status:", StringComparison.Ordinal)));
        return "---\n" + header + text[end..];
    }

    private static string Wrap(string content) => JsonSerializer.Serialize(new Dictionary<string, string> { ["content"] = content });

    private static bool Acceptable(string name, string content) =>
        LearnedSkills.NormalizeName(name) == name
        && Encoding.UTF8.GetByteCount(content) <= MaxBytes
        && content.StartsWith("---\n", StringComparison.Ordinal)
        && content.Contains("source: learned", StringComparison.Ordinal);

    public IReadOnlyDictionary<string, string> Load()
    {
        var out_ = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!Directory.Exists(_dir))
        {
            return out_;
        }
        foreach (var dir in Directory.EnumerateDirectories(_dir))
        {
            var name = Path.GetFileName(dir);
            var file = Path.Combine(dir, "SKILL.md");
            try
            {
                if (!File.Exists(file) || new FileInfo(file).Length > MaxBytes)
                {
                    continue;
                }
                var content = StripStatus(File.ReadAllText(file));
                if (Acceptable(name, content))
                {
                    out_[name] = Wrap(content);
                }
            }
            catch (IOException)
            {
                // 正在被改：下次再说
            }
        }
        return out_;
    }

    public Task<bool> ApplyAsync(string name, string data, CancellationToken ct)
    {
        string? content;
        try
        {
            content = JsonSerializer.Deserialize<Dictionary<string, string>>(data)?.GetValueOrDefault("content");
        }
        catch (JsonException)
        {
            return Task.FromResult(false);
        }
        if (content is null)
        {
            return Task.FromResult(false);
        }
        content = StripStatus(content);
        if (!Acceptable(name, content))
        {
            return Task.FromResult(false);
        }
        var dir = Path.Combine(_dir, name);
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "SKILL.md");
        File.WriteAllText(file, content, new UTF8Encoding(false));
        LearnedSkills.SetStatus(file, LearnedSkillStatus.Candidate);
        return Task.FromResult(true);
    }

    public bool Remove(string name)
    {
        if (LearnedSkills.NormalizeName(name) != name)
        {
            return false;
        }
        var dir = Path.Combine(_dir, name);
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

/// <summary>由宿主给出读写方法的一类（从公司技能库装的技能：装、卸都要宿主的 SkillService）。</summary>
public sealed class DelegateRoamingSource : IRoamingSource
{
    private readonly Func<IReadOnlyDictionary<string, string>> _load;
    private readonly Func<string, string, CancellationToken, Task<bool>> _apply;
    private readonly Func<string, bool> _remove;

    public DelegateRoamingSource(string kind, Func<IReadOnlyDictionary<string, string>> load,
        Func<string, string, CancellationToken, Task<bool>> apply, Func<string, bool> remove)
    {
        Kind = kind;
        _load = load;
        _apply = apply;
        _remove = remove;
    }

    public string Kind { get; }
    public IReadOnlyDictionary<string, string> Load() => _load();
    public Task<bool> ApplyAsync(string name, string data, CancellationToken ct) => _apply(name, data, ct);
    public bool Remove(string name) => _remove(name);
}
