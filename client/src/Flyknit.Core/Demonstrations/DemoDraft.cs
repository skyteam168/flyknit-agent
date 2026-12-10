using System.Text;
using System.Text.RegularExpressions;
using Flyknit.Core.Agent;
using Flyknit.Core.Chat;
using Flyknit.Core.Gateway;
using Flyknit.Core.Skills;

namespace Flyknit.Core.Demonstrations;

/// <summary>整理好的草稿：员工在界面上还能改，点保存才落盘。</summary>
public sealed record DemoDraftText(string Name, string Title, string Description, string Body, string ShortcutName, string ShortcutTemplate);

/// <summary>
/// 把录下来的步骤写成技能（SKILL.md 正文）和快捷指令的草稿。草稿只是给 AI 看的做法说明：
/// 照着做时每一步照常确认，敏感的地方交给员工自己填——不会自动回放录下来的动作。
/// </summary>
public static class DemoDraft
{
    private sealed record Words(
        string Intro, string Rules, string Places, string Steps, string Open, string OpenApp, string Click, string Fill, string FillSecret,
        string Choose, string Submit, string Press, string Example, string Shortcut, string DefaultTitle, string Note);

    private static readonly Words Zh = new(
        "员工演示过一遍的操作步骤（录制后员工审阅过）。",
        "- 每一步照常走确认；网页或程序和录制时不一样时先停下来问员工，不要猜。\n"
        + "- 标「员工自己填」的地方（密码、验证码等）不要用 browser_type / desktop_type 代填；密码保管箱里存了这个网站 / 程序的账号时用 browser_fill_credential / desktop_fill_credential 填，验证码和没存的密码请员工自己输入。\n"
        + "- 「示例」是录制时填的内容，这次填什么以员工的要求为准；员工没说的先问。",
        "用到的网页 / 程序", "步骤", "打开 {0}", "切到「{0}」", "点「{0}」", "在「{0}」里填：{1}", "在「{0}」里填写（员工自己填，没有录制内容）",
        "在「{0}」里选「{1}」", "提交", "按 {0}", "示例", "按我演示过的步骤做：{0}\n\n{1}\n\n这次要填的内容：", "演示的操作", "（说明）{0}");

    private static readonly Words Vi = new(
        "Các bước nhân viên đã thao tác mẫu một lần (đã được nhân viên xem lại sau khi ghi).",
        "- Mỗi bước vẫn xác nhận như thường; nếu trang web hoặc phần mềm khác lúc ghi thì dừng lại hỏi nhân viên, không đoán.\n"
        + "- Chỗ ghi «nhân viên tự nhập» (mật khẩu, mã xác nhận…) không điền bằng browser_type / desktop_type; nếu kho mật khẩu có tài khoản cho trang / phần mềm này thì dùng browser_fill_credential / desktop_fill_credential, mã xác nhận và mật khẩu chưa lưu thì để nhân viên tự nhập.\n"
        + "- «Ví dụ» là nội dung lúc ghi; lần này điền gì theo yêu cầu của nhân viên, chưa rõ thì hỏi trước.",
        "Trang web / phần mềm dùng đến", "Các bước", "Mở {0}", "Chuyển sang «{0}»", "Bấm «{0}»", "Điền vào «{0}»: {1}",
        "Điền vào «{0}» (nhân viên tự nhập, không ghi nội dung)", "Chọn «{1}» trong «{0}»", "Gửi", "Nhấn {0}", "ví dụ",
        "Làm theo các bước tôi đã thao tác mẫu: {0}\n\n{1}\n\nNội dung cần điền lần này:", "Thao tác mẫu", "(Ghi chú) {0}");

    private static readonly Words En = new(
        "Steps the employee demonstrated once (reviewed by the employee after recording).",
        "- Confirm each step as usual; if the page or program looks different from the recording, stop and ask instead of guessing.\n"
        + "- Do not fill places marked \"employee enters\" (passwords, codes…) with browser_type / desktop_type; if the password vault has an account for this site / program use browser_fill_credential / desktop_fill_credential, otherwise (codes, unsaved passwords) let the employee type them.\n"
        + "- \"Example\" values are what was typed during recording; use what the employee asks for this time and ask if unclear.",
        "Pages / programs used", "Steps", "Open {0}", "Switch to \"{0}\"", "Click \"{0}\"", "In \"{0}\" enter: {1}",
        "In \"{0}\" enter a value (employee enters it, not recorded)", "In \"{0}\" choose \"{1}\"", "Submit", "Press {0}", "example",
        "Follow the steps I demonstrated: {0}\n\n{1}\n\nWhat to enter this time:", "Demonstrated task", "(Note) {0}");

    private static Words For(string lang) => lang.StartsWith("vi", StringComparison.OrdinalIgnoreCase) ? Vi
        : lang.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? En : Zh;

    /// <summary>一步写成一行（员工审阅界面和草稿共用）。</summary>
    public static string Describe(DemoStep s, string lang)
    {
        var w = For(lang);
        return s.Kind switch
        {
            "open" when s.Url.Length > 0 => string.Format(w.Open, s.Title.Length > 0 ? $"{s.Url}（{s.Title}）" : s.Url),
            "open" => string.Format(w.OpenApp, s.Title.Length > 0 ? s.Title : s.App),
            "click" => string.Format(w.Click, s.Label),
            "input" when s.Sensitive => string.Format(w.FillSecret, s.Label),
            "input" => string.Format(w.Fill, s.Label, $"{s.Value}（{w.Example}）"),
            "select" when s.Sensitive => string.Format(w.FillSecret, s.Label),
            "select" => string.Format(w.Choose, s.Label, s.Value),
            "submit" => s.Label.Length > 0 ? string.Format(w.Click, s.Label) : w.Submit,
            "key" => string.Format(w.Press, s.Label),
            // 员工审阅时自己加的一句说明（「这里选本周的日期」「数量以仓库表为准」）
            "note" => string.Format(w.Note, s.Label),
            _ => s.Label,
        };
    }

    /// <summary>技能名：英文标题就用标题，中文、越南文（只剩几个英文字母，看不出是什么）按时间起一个；员工可以改。</summary>
    public static string NameFor(string title, DateTime now) =>
        (title.Any(c => c > 0x7F && char.IsLetter(c)) ? null : LearnedSkills.NormalizeName(title)) ?? $"demo-{now:yyyyMMdd-HHmm}";

    /// <summary>不经过模型、按固定格式写出的草稿。</summary>
    public static DemoDraftText Build(IReadOnlyList<DemoStep> steps, string title, string lang, DateTime now)
    {
        var w = For(lang);
        title = Regex.Replace(title ?? "", @"\s+", " ").Trim();
        if (title.Length == 0)
        {
            title = w.DefaultTitle;
        }
        var list = new StringBuilder();
        for (var i = 0; i < steps.Count; i++)
        {
            list.Append(i + 1).Append(". ").AppendLine(Describe(steps[i], lang));
        }
        var places = steps.Where(s => s.Kind == "open")
            .Select(s => s.Url.Length > 0 ? s.Url : s.Title.Length > 0 ? $"{s.Title}（{s.App}）" : s.App)
            .Where(p => p.Length > 0).Distinct().ToList();
        var body = new StringBuilder()
            .AppendLine($"# {title}").AppendLine()
            .AppendLine(w.Intro).AppendLine()
            .AppendLine(w.Rules).AppendLine();
        if (places.Count > 0)
        {
            body.AppendLine($"## {w.Places}").AppendLine();
            places.ForEach(p => body.AppendLine($"- {p}"));
            body.AppendLine();
        }
        body.AppendLine($"## {w.Steps}").AppendLine().Append(list);
        var shortcutName = Regex.Replace(title, @"[^\w\-一-鿿]", "");
        shortcutName = shortcutName.Length > 20 ? shortcutName[..20] : shortcutName;
        // 「什么时候用」是 AI 挑技能时看的：带上用到的网页 / 程序，比光一个标题好认
        var where = steps.Where(s => s.Kind == "open").Select(s => s.Url.Length > 0 ? HostOf(s.Url) : s.App.Length > 0 ? s.App : s.Title)
            .Where(p => p.Length > 0).Distinct().Take(3).ToList();
        var description = where.Count > 0 ? $"{title} ({string.Join(", ", where)})" : title;
        return new DemoDraftText(NameFor(title, now), title, description, body.ToString().TrimEnd() + "\n",
            shortcutName.Length > 0 ? shortcutName : $"demo{now:MMddHHmm}",
            string.Format(w.Shortcut, title, list.ToString().TrimEnd()));
    }

    private static string HostOf(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : url;

    /// <summary>草稿里标「员工自己填」的那几个字。</summary>
    public static string SecretMarker(string lang) => lang.StartsWith("vi", StringComparison.OrdinalIgnoreCase) ? "nhân viên tự nhập"
        : lang.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? "employee enters" : "员工自己填";

    private static int Count(string text, string marker) => Regex.Matches(text, Regex.Escape(marker), RegexOptions.IgnoreCase).Count;

    /// <summary>
    /// 让模型把固定格式的步骤整理得更好读（合并琐碎的步骤、写清每步的目的）。只把已经去掉敏感内容的步骤发出去；
    /// 失败、超时、模型没配时返回 null，界面照用 <see cref="Build"/> 的草稿。
    /// </summary>
    public static async Task<string?> PolishAsync(IChatGateway gateway, DemoDraftText draft, string lang, CancellationToken ct)
    {
        var system = lang.StartsWith("vi", StringComparison.OrdinalIgnoreCase)
            ? "Bạn chỉnh sửa bản nháp kỹ năng (Markdown) từ các bước nhân viên đã thao tác. Giữ nguyên tiêu đề, phần quy tắc và mọi chỗ «nhân viên tự nhập»; gộp các bước vụn, ghi rõ mục đích mỗi bước; không thêm bước mới, không bịa nội dung. Chỉ trả về Markdown."
            : lang.StartsWith("en", StringComparison.OrdinalIgnoreCase)
                ? "You tidy a skill draft (Markdown) written from steps an employee demonstrated. Keep the title, the rules section and every \"employee enters\" placeholder; merge trivial steps and state each step's purpose; never add steps or invent values. Reply with Markdown only."
                : "你在整理一份技能草稿（Markdown），它来自员工演示的操作步骤。保留标题、规则那一段和所有「员工自己填」的地方；把琐碎的步骤合并、写清每一步是为了什么；不要加新步骤，不要编造内容。只输出 Markdown。";
        try
        {
            var turn = await gateway.CompleteAsync(new ChatRequest
            {
                Scene = Scenes.Title,
                Purpose = Purposes.Title,
                Stream = false,
                MaxTokens = 2000,
                Temperature = 0.2,
                ExtraBody = new Dictionary<string, System.Text.Json.Nodes.JsonNode?> { ["enable_thinking"] = false },
                Messages = new[] { ChatMessage.System(system), ChatMessage.User(draft.Body) },
            }, null, ct);
            var text = turn.Content;
            var thinkEnd = text.IndexOf("</think>", StringComparison.OrdinalIgnoreCase);
            if (thinkEnd >= 0)
            {
                text = text[(thinkEnd + 8)..];
            }
            text = Regex.Replace(text.Trim(), @"^```(?:markdown|md)?\s*|\s*```$", "").Trim();
            // 模型把「员工自己填」的地方弄丢了：不用它的（员工可能被引着把密码交给 AI）
            var marker = SecretMarker(lang);
            if (text.Length < 20 || Count(text, marker) < Count(draft.Body, marker))
            {
                return null;
            }
            return text + "\n";
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return null;
        }
    }
}
