using Flyknit.Core.Hosting;
using Flyknit.Core.Library;

namespace Flyknit.Core.Assets;

/// <summary>
/// 「我的」页面里的模板（docs/personal-assets.md）：IT 在后台「首页场景」打开「个人资产」（默认关）才有。
/// 快捷指令、AI 学会的技能、记住的偏好、收藏的文件、定时任务都用已有的接口，这里只管模板。
/// 用模板 = 把资料库里那份副本作为附件交给输入框，和员工自己附文件一样，不给 AI 新的读文件权限。
/// </summary>
public sealed class AssetsFeature : IBridgeModule
{
    private readonly Func<bool> _enabled;

    public AssetsFeature(TemplateStore templates, Func<bool> enabled)
    {
        Templates = templates;
        _enabled = enabled;
    }

    public TemplateStore Templates { get; }

    public IReadOnlyCollection<string> Methods { get; } = new[]
    {
        "assets.templates", "assets.saveTemplate", "assets.updateTemplate", "assets.deleteTemplate", "assets.useTemplate",
    };

    public Task<object?> HandleAsync(string method, BridgeArgs args, CancellationToken ct)
    {
        object? result;
        if (!_enabled())
        {
            result = method == "assets.templates" ? null : new { ok = false, message = "IT 没有打开「个人资产」" };
            return Task.FromResult(result);
        }
        result = method switch
        {
            "assets.templates" => Templates.List(),
            "assets.saveTemplate" => Save(args.Str("path"), args.OptStr("name"), args.OptStr("usage")),
            "assets.updateTemplate" => Templates.Update(args.Str("id"), args.OptStr("name"), args.OptStr("usage")),
            "assets.deleteTemplate" => Templates.Delete(args.Str("id")),
            "assets.useTemplate" => Use(args.Str("id")),
            _ => null,
        };
        return Task.FromResult(result);
    }

    private object Save(string path, string? name, string? usage)
    {
        var (template, message) = Templates.Save(path, name, usage);
        return new { ok = template is not null, message, template };
    }

    private object? Use(string id)
    {
        var template = Templates.Get(id);
        var item = template is null ? null : Templates.Use(id);
        if (template is null || item is null)
        {
            return null;
        }
        return new
        {
            template = template with { UsedCount = template.UsedCount + 1 },
            // 和 library.attachments 一样的附件形状，界面直接放进待发送的附件里
            attachment = new { fileName = item.Name, localPath = item.Path, mime = item.Mime, size = item.Size },
        };
    }
}
