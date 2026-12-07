using System.Text;
using Flyknit.Core.Commands;
using Flyknit.Core.Library;
using Flyknit.Core.Skills;

namespace Flyknit.Core.Assets;

/// <summary>迁移包里的一个 AI 学会的技能：只带 SKILL.md 正文。</summary>
public sealed class BundledSkill
{
    public string Name { get; set; } = "";
    public string Content { get; set; } = "";
}

/// <summary>迁移包里的一个模板：文件本身 + 名字、用法。</summary>
public sealed class BundledTemplate
{
    public string Name { get; set; } = "";
    public string Usage { get; set; } = "";
    public string FileName { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public byte[] Data { get; set; } = Array.Empty<byte>();
}

/// <summary>换电脑时一起带走的个人资产：我的快捷指令、我的模板、AI 学会的技能（docs/personal-assets.md）。</summary>
public sealed class AssetsBundle
{
    public List<SlashCommand> Commands { get; set; } = new();
    public List<BundledSkill> Skills { get; set; } = new();
    public List<BundledTemplate> Templates { get; set; } = new();
}

public sealed record AssetsImportResult(int Commands, int Skills, int Templates, int Skipped);

/// <summary>
/// 个人资产进出迁移包。迁移包是员工拿来的文件，导入时按「外来文件」处理：
/// <list type="bullet">
/// <item>快捷指令：按名字合并，已有同名的不动，每条照常过名字 / 长度校验、总数上限；</item>
/// <item>技能：只写 SKILL.md（不带脚本），名字只认 a-z0-9-（不会写出 learned 目录），必须是 AI 复盘出来的那种（source: learned），
/// 已有同名的不动；导入后一律标成「试用中」，在新电脑上用成功一次才转正；</item>
/// <item>模板：只认能存成模板的文件类型，复制进资料库，和在本机存模板一样。</item>
/// </list>
/// </summary>
public static class AssetsBundles
{
    public const int MaxSkillBytes = 64 * 1024;
    public const long MaxTemplateBytes = 50L * 1024 * 1024;
    public const long MaxTemplatesTotal = 150L * 1024 * 1024;

    public static AssetsBundle Collect(SlashCommandStore commands, string learnedDir, TemplateStore templates, LibraryStore library)
    {
        var bundle = new AssetsBundle { Commands = commands.Load().ToList() };
        if (Directory.Exists(learnedDir))
        {
            foreach (var dir in Directory.EnumerateDirectories(learnedDir))
            {
                var file = Path.Combine(dir, "SKILL.md");
                var name = Path.GetFileName(dir);
                if (!File.Exists(file) || new FileInfo(file).Length > MaxSkillBytes || LearnedSkills.NormalizeName(name) != name)
                {
                    continue;
                }
                var content = File.ReadAllText(file);
                if (content.Contains("source: learned", StringComparison.Ordinal))
                {
                    bundle.Skills.Add(new BundledSkill { Name = name, Content = content });
                }
            }
        }
        long total = 0;
        foreach (var t in templates.List().Where(t => t.Exists))
        {
            var item = library.Get(t.LibraryItemId);
            if (item is null || !File.Exists(item.Path))
            {
                continue;
            }
            var size = new FileInfo(item.Path).Length;
            if (size > MaxTemplateBytes || total + size > MaxTemplatesTotal)
            {
                continue; // 太大的不带（迁移包是一个文件，要拷来拷去）；新电脑上从原来的文件重新存
            }
            total += size;
            bundle.Templates.Add(new BundledTemplate
            {
                Name = t.Name,
                Usage = t.Usage,
                FileName = t.FileName,
                CreatedAt = t.CreatedAt,
                Data = File.ReadAllBytes(item.Path),
            });
        }
        return bundle;
    }

    public static AssetsImportResult Import(AssetsBundle bundle, SlashCommandStore commands, string learnedDir, TemplateStore templates, LibraryStore library, string tempDir)
    {
        int addedCommands = 0, addedSkills = 0, addedTemplates = 0, skipped = 0;

        // 快捷指令：同名的已有就跳过，一条一条校验
        var mine = commands.Load().ToList();
        foreach (var raw in bundle.Commands)
        {
            if (raw is null || string.IsNullOrWhiteSpace(raw.Name) || string.IsNullOrWhiteSpace(raw.Template))
            {
                skipped++;
                continue;
            }
            var cmd = raw with { Title = raw.Title ?? "", Description = raw.Description ?? "", Source = "" };
            if (mine.Any(m => m.Name.Equals(cmd.Name, StringComparison.OrdinalIgnoreCase)))
            {
                skipped++;
                continue;
            }
            var candidate = mine.Append(cmd).ToList();
            if (SlashCommandStore.Validate(candidate) is not null)
            {
                skipped++;
                continue;
            }
            mine = candidate;
            addedCommands++;
        }
        if (addedCommands > 0 && commands.Save(mine) is not null)
        {
            skipped += addedCommands;
            addedCommands = 0;
        }

        // 技能
        foreach (var skill in bundle.Skills.Where(x => x is not null))
        {
            var name = skill.Name ?? "";
            var content = (skill.Content ?? "").Replace("\r\n", "\n");
            if (LearnedSkills.NormalizeName(name) != name || Encoding.UTF8.GetByteCount(content) > MaxSkillBytes
                || !content.StartsWith("---\n", StringComparison.Ordinal) || !content.Contains("source: learned", StringComparison.Ordinal))
            {
                skipped++;
                continue;
            }
            var dir = Path.Combine(learnedDir, name);
            if (Directory.Exists(dir))
            {
                skipped++;
                continue;
            }
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "SKILL.md");
            File.WriteAllText(file, content, new UTF8Encoding(false));
            LearnedSkills.SetStatus(file, LearnedSkillStatus.Candidate);
            addedSkills++;
        }

        // 模板
        Directory.CreateDirectory(tempDir);
        foreach (var t in bundle.Templates.Where(x => x is not null))
        {
            t.Data ??= Array.Empty<byte>();
            var fileName = Path.GetFileName(t.FileName ?? "");
            if (fileName.Length == 0 || !TemplateStore.Extensions.Contains(Path.GetExtension(fileName)) || t.Data.LongLength is 0 or > MaxTemplateBytes)
            {
                skipped++;
                continue;
            }
            var temp = Path.Combine(tempDir, Guid.NewGuid().ToString("N")[..8] + "-" + fileName);
            try
            {
                File.WriteAllBytes(temp, t.Data);
                var item = library.Add(temp, "template", copy: true, displayName: fileName);
                if (item is { Managed: true } && templates.Insert(item.Id, t.Name, t.Usage, fileName,
                        string.IsNullOrWhiteSpace(t.CreatedAt) ? DateTimeOffset.Now.ToString("O") : t.CreatedAt))
                {
                    addedTemplates++;
                }
                else
                {
                    skipped++;
                }
            }
            finally
            {
                File.Delete(temp);
            }
        }
        return new AssetsImportResult(addedCommands, addedSkills, addedTemplates, skipped);
    }
}
