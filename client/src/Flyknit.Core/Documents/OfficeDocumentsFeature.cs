using Flyknit.Core.Agent;
using Flyknit.Core.Agent.Extensions;
using Flyknit.Core.Chat;
using Flyknit.Core.Tools;

namespace Flyknit.Core.Documents;

/// <summary>
/// 功能模块「生成 Office 文件」（docs/office-documents.md、docs/extension-architecture.md）：
/// 办事对话里加上 <see cref="CreateDocumentTool"/>、<see cref="ReadDocumentTool"/>、<see cref="EditDocumentTool"/> 和一段用法说明。底座（ToolRegistry.CreateDefault、PromptBuilder）不认识它。
/// 写权限、备份、改动记录都在工具自己里面走 write_file 那一套；计划模式、专家限制由宿主照常再筛一遍。
/// 「什么时候出文件、怎么写好」的做法放在「通用办公」等技能里，这里只留最基本的几句。
/// </summary>
public sealed class OfficeDocumentsRunExtension : IRunExtension<RunScope>
{
    public const string ExtensionId = "office_documents";

    private readonly IWorkConverter? _iwork;

    /// <param name="iwork">Mac 上装了 Keynote / Pages / Numbers 时由宿主给：能读 iWork 文件，并多一个 convert_document。</param>
    public OfficeDocumentsRunExtension(IWorkConverter? iwork = null)
    {
        _iwork = iwork;
    }

    public string Id => ExtensionId;
    public IReadOnlyCollection<string> Excludes { get; } = Array.Empty<string>();

    public const string Guide = """
        ## 生成 Word / Excel / PPT
        员工明确要 Word / Excel / PPT 文件（要发给别人、要打印、说了「做个表格 / 做个 PPT / 出一份 Word」）时，用 create_document 直接生成，
        不需要电脑上装 Office 或 Python，不要为了出文件去写 Python 脚本。只要一篇文字、想先在画布里改的，照常写 .md。
        生成后回复里说一下放在哪、有几页 / 几张表，不要把内容再贴一遍。

        ## 读、改已有的 Word / Excel / PPT
        要看 .docx / .xlsx / .pptx 里写了什么、表里有哪些数，用 read_document（不需要 Python，不要为此写脚本）。
        员工要在已有文件或模板上改（填数、加行、换几个字、填 {{占位符}}），先 read_document 看清编号和原文，再用 edit_document 改，
        原来的格式、样式、公式都保留；不要用 create_document 整份重写。员工没说可以覆盖的模板、别人发来的原件，用 save_as 另存一份。
        """;

    public const string IWorkGuide = """

        ## Keynote 讲演 / Pages 文稿 / Numbers 表格（这台 Mac 上有）
        员工要 Keynote / Pages / Numbers 格式，或者说「做个讲演 / 文稿」时：先用 create_document 生成 .pptx / .docx / .xlsx，再用 convert_document 转成 keynote / pages / numbers。
        .key / .pages / .numbers 可以直接用 read_document 读（只读）；要改先 convert_document 转成 Office，用 edit_document 改完再转回去。
        要发给用 Windows 的同事、或要 PDF 时，用 convert_document 转成 pptx / docx / xlsx / pdf。
        """;

    public ValueTask<RunContribution?> PrepareAsync(RunScope scope, CancellationToken ct) =>
        ValueTask.FromResult<RunContribution?>(scope.Conversation.Mode == ConversationMode.Agent
            ? new RunContribution
            {
                SystemPrompt = _iwork is null ? Guide : Guide + IWorkGuide,
                Tools = _iwork is null
                    ? new ITool[] { new CreateDocumentTool(), new ReadDocumentTool(), new EditDocumentTool() }
                    : new ITool[] { new CreateDocumentTool(), new ReadDocumentTool(_iwork), new EditDocumentTool(), new ConvertDocumentTool(_iwork) },
            }
            : null);
}
