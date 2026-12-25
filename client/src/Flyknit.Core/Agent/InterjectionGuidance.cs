using Flyknit.Core.Tools;

namespace Flyknit.Core.Agent;

/// <summary>
/// 任务进行中用户又说话时，附给模型的说明（放在用户消息的 TurnContext 里：跟着消息发给模型、界面不显示，员工原话不改）。
///
/// 为什么要有：以前插话原样作为一条普通用户消息接在后面，模型看到最后一条是新要求，常常当成「换任务了」，
/// 把做到一半的事丢下，只做插话的事；多轮插话后更明显。打断（停掉这一轮再发）和这一轮结束后才读到的插话会开新的一轮，
/// 上一轮被停下的工具结果写着「用户已停止任务」，模型更容易以为原任务取消了。
/// 这里告诉模型：原任务没有取消、做到哪了；先判断这句话和原任务的关系，再决定怎么排。
/// </summary>
public static class InterjectionGuidance
{
    /// <summary>原任务的原话最多带多少字（太长的截断，只是让模型认得出是哪件事）。</summary>
    public const int MaxTaskChars = 300;

    /// <summary>
    /// 这一轮还在做的时候读到插话（AgentLoop 每一步开始前 / 准备收尾前）。
    /// </summary>
    /// <param name="originalTask">这一轮开始时用户的那句话（原任务）。</param>
    /// <param name="plan">现在的任务计划。</param>
    /// <param name="batch">这次一起读到几条插话（连着说的几句）。</param>
    /// <param name="round">这是这一轮里第几次读到插话（从 1 开始）。</param>
    public static string WhileRunning(string? originalTask, IReadOnlyList<PlanItem> plan, int batch, int round)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("<任务进行中的插话>");
        sb.AppendLine(batch > 1
            ? $"用户在你执行任务的过程中连着补充了 {batch} 句话（就是上面这几条，按先后顺序）。"
            : "用户在你执行任务的过程中补充了一句话（就是上面这条）。");
        if (round > 1)
        {
            sb.AppendLine($"这是这次任务里第 {round} 次插话，前面几次插话的要求如果没被改掉，仍然有效。");
        }
        AppendTask(sb, originalTask, plan, "正在做的任务");
        sb.AppendLine("原来的任务没有取消，已经做完的步骤和拿到的结果都还算数，不要从头重做。先判断这句话属于哪种，再继续：");
        sb.AppendLine("1. 补充或修改原任务（改要求、加条件、纠正做法）：把它合进原任务接着做，需要改计划就先用 update_plan 改。");
        sb.AppendLine("2. 另一件事：不影响原任务的话，排进计划（先做哪件按用户的意思和轻重缓急定，用户说先做它就先做），两件都要做完。");
        sb.AppendLine("3. 用户明确说停下、不做了、换成这件：才放下原任务，用 update_plan 把计划改成新的。");
        sb.AppendLine("多句插话要求冲突时以后说的为准。拿不准属于哪种，就按 1 或 2 理解，不要把原任务丢掉。最后回答时把原任务和插话的事都交代清楚。");
        sb.Append("</任务进行中的插话>");
        return sb.ToString();
    }

    /// <summary>
    /// 新的一轮开始时，上一个任务的计划还有没做完的步骤（被打断、上一轮结束后才读到的插话、排队的话、停下后又发的新话）。
    /// 计划没有没做完的步骤时返回 null。
    /// </summary>
    public static string? UnfinishedTask(IReadOnlyList<PlanItem> plan)
    {
        if (!TaskPlan.HasOpenSteps(plan))
        {
            return null;
        }
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("<上一个任务还没做完>");
        AppendTask(sb, null, plan, "上一个任务的计划");
        sb.AppendLine("上一轮被停下或中断了，被停下的那一步写着「用户已停止任务」，不代表用户取消了整个任务。已经做完的步骤和结果都还算数。先判断用户这句话和上一个任务的关系：");
        sb.AppendLine("1. 补充、修改上一个任务，或者让你继续：结合起来接着做没做完的步骤，不要从头重做。");
        sb.AppendLine("2. 另一件事：先做这件；做完后不要自己接着做上一个任务，在回答末尾用一句话提醒还剩哪几步、要不要接着做。");
        sb.AppendLine("3. 用户说不做了、取消：用 update_plan 把计划清掉或改成新的。");
        sb.Append("</上一个任务还没做完>");
        return sb.ToString();
    }

    private static void AppendTask(System.Text.StringBuilder sb, string? originalTask, IReadOnlyList<PlanItem> plan, string label)
    {
        var task = originalTask?.Trim().Replace('\n', ' ') ?? "";
        if (task.Length > 0)
        {
            sb.AppendLine($"{label}（用户原话）：{(task.Length > MaxTaskChars ? task[..MaxTaskChars] + "…" : task)}");
        }
        if (plan.Count > 0)
        {
            var done = plan.Count(p => p.Status == "completed");
            sb.AppendLine($"当前计划（已完成 {done}/{plan.Count}）：");
            for (var i = 0; i < plan.Count; i++)
            {
                var mark = plan[i].Status switch { "completed" => "[x]", "in_progress" => "[>]", _ => "[ ]" };
                sb.AppendLine($"{i + 1}. {mark} {plan[i].Step}");
            }
        }
    }
}
