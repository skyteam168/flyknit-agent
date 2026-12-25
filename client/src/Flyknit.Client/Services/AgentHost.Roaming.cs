using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Flyknit.Core.Roaming;
using Flyknit.Core.Skills;

namespace Flyknit.Client.Services;

/// <summary>跨电脑同步（docs/roaming.md）：快捷指令、AI 学会的技能、从公司技能库装的技能、（员工勾了的）长期记忆、（IT 打开了的）对话记录和模板。自己加的连接器由服务端按人下发，不经过这里。</summary>
public sealed partial class AgentHost
{
    private RoamingFeature CreateRoaming()
    {
        var fixedSources = new IRoamingSource[]
        {
            new CommandRoamingSource(CommandStore),
            new LearnedSkillRoamingSource(AppPaths.LearnedSkills),
            new DelegateRoamingSource("library_skill", LibrarySkillsForRoaming, InstallLibrarySkillForRoamingAsync, RemoveLibrarySkillForRoaming),
        };
        var memory = new MemoryRoamingSource(Memory);
        var templates = new TemplateRoamingSource(Assets.Templates, Library.Store, Server);
        RoamingFeature? feature = null;
        // 长期记忆（第二期）：IT 允许 + 员工自己勾了才带上；模板（第四期）：IT 打开 + 个人资产开着才带上。没带上时整类不碰
        var sync = new RoamingSync(Server,
            () =>
            {
                var list = new List<IRoamingSource>(fixedSources);
                if (feature?.MemoryOn == true)
                {
                    list.Add(memory);
                }
                if (TemplatesRoamingOn())
                {
                    list.Add(templates);
                }
                return list;
            },
            Path.Combine(AppPaths.Root, "roaming-state.json"));
        feature = new RoamingFeature(sync,
            () => Security.On(Flyknit.Core.Security.SecuritySettings.Roaming, fallback: false),
            () => Security.On(Flyknit.Core.Security.SecuritySettings.RoamingMemory, fallback: false),
            Path.Combine(AppPaths.Root, "roaming-choice.json"),
            // 对话记录（第三期）：正在跑的对话这一轮不碰
            new ChatRoamingSync(Server, Store, Path.Combine(AppPaths.Root, "chat-roaming-state.json"), IsRunning),
            () => Security.On(Flyknit.Core.Security.SecuritySettings.RoamingChats, fallback: false))
        {
            TemplatesAllowed = TemplatesRoamingOn,
            ChatsChanged = ids =>
            {
                foreach (var id in ids)
                {
                    if (Store.Get(id) is { } conv)
                    {
                        Events?.Post(new { type = "conversation.updated", conversation = Flyknit.Client.Bridge.ConversationDto.From(conv) });
                    }
                }
                Log.Info($"跨电脑同步：{ids.Count} 个对话有更新");
            },
            Synced = result =>
            {
                SkillManager.Refresh();
                Log.Info($"跨电脑同步：拿下 {result.Downloaded} 项、删掉 {result.Removed} 项");
            },
        };
        return feature;
    }

    /// <summary>
    /// 模板同步要两个都开：安全中心 roaming_templates，和后台「个人资产」（模板功能本身）。
    /// 个人资产关着时本机模板列表读不到东西，不能带上——否则会当成「本机删光了」去删服务端的。
    /// </summary>
    private bool TemplatesRoamingOn() =>
        Security.On(Flyknit.Core.Security.SecuritySettings.RoamingTemplates, fallback: false) && HomeScenes.Last.PersonalAssets;

    /// <summary>员工自己从公司技能库装的（个人目录里、来源是技能库）；必装的在 org 目录，每台电脑都会自动装，不用同步。</summary>
    private IReadOnlyDictionary<string, string> LibrarySkillsForRoaming()
    {
        var root = Path.GetFullPath(SkillService.UserRoot).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        var learned = Path.GetFullPath(AppPaths.LearnedSkills).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        var out_ = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var skill in SkillManager.List())
        {
            var dir = Path.GetFullPath(skill.Directory);
            if (skill.Origin == LibrarySkillScope.Origin && dir.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                && !dir.StartsWith(learned, StringComparison.OrdinalIgnoreCase))
            {
                out_[Path.GetFileName(dir.TrimEnd('\\', '/'))] = "";
            }
        }
        return out_;
    }

    private async System.Threading.Tasks.Task<bool> InstallLibrarySkillForRoamingAsync(string name, string data, System.Threading.CancellationToken ct)
    {
        // 照常从服务端下载：不在这台电脑范围里的（别的部门的技能）服务端回 404，装不上
        var result = await SkillManager.InstallFromLibraryAsync(name, ct);
        return result.Ok;
    }

    private bool RemoveLibrarySkillForRoaming(string name)
    {
        var root = Path.GetFullPath(SkillService.UserRoot).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
        var skill = SkillManager.List().FirstOrDefault(s => s.Origin == LibrarySkillScope.Origin
            && Path.GetFullPath(s.Directory).StartsWith(root, StringComparison.OrdinalIgnoreCase)
            && LibrarySkillScope.Matches(s, name));
        return skill is null || SkillManager.Uninstall(skill.Name).Ok;
    }
}
