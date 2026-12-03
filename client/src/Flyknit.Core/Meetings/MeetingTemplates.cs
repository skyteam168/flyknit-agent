namespace Flyknit.Core.Meetings;

/// <summary>
/// 纪要模板：不同会议要的纪要不一样（例会看进度和问题，质量会看不良和对策，客户会看需求和承诺）。
/// 写进交给 AI 的转写稿开头；界面上的名字在 i18n 里（ui.meeting.templates.*）。
/// </summary>
public static class MeetingTemplates
{
    public static readonly IReadOnlyList<string> Keys = new[] { "general", "production", "quality", "customer", "training", "interview" };

    public static string Normalize(string? key) => key is not null && Keys.Contains(key) ? key : "general";

    public static string Name(string key) => Normalize(key) switch
    {
        "production" => "生产例会",
        "quality" => "质量会议",
        "customer" => "客户会议",
        "training" => "培训",
        "interview" => "面试",
        _ => "通用会议",
    };

    public static string Instructions(string key) => Normalize(key) switch
    {
        "production" =>
            "请整理成生产例会纪要：上期计划完成情况（产量、交期、达成率，有数字就列数字）、存在的问题和原因（停线、物料、设备、人员）、"
            + "本期计划和排产安排、需要协调的事项、待办事项（负责人、内容、完成时间）。",
        "quality" =>
            "请整理成质量会议纪要：本期质量数据（不良率、主要不良项，有数字就列数字）、问题描述、原因分析、纠正和预防措施、"
            + "验证方法、待办事项（负责人、内容、完成时间）。",
        "customer" =>
            "请整理成客户会议纪要：客户和我方参会人员（转写里能看出来的）、客户的需求和关注点、双方确认的事项（价格、交期、规格、样品）、"
            + "我方的承诺、还没谈定的问题、下一步安排和待办事项（负责人、内容、完成时间）。",
        "training" =>
            "请整理成培训笔记：培训主题、主要知识点（分点，保留关键步骤和数字）、注意事项和常见错误、讲师布置的练习或作业。",
        "interview" =>
            "请整理成面试记录：候选人基本情况（转写里提到的）、问过的主要问题和候选人的回答要点、优势、顾虑或风险、需要进一步核实的地方。"
            + "只根据转写内容写，不要替面试官下录用结论。",
        _ =>
            "请根据下面的会议转写稿和笔记整理会议纪要：会议主题、主要讨论内容（按话题分点）、达成的结论、待办事项（谁、做什么、什么时候）。",
    };
}
