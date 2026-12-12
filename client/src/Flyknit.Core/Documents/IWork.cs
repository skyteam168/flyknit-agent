namespace Flyknit.Core.Documents;

/// <summary>苹果的三个办公 App：Keynote 讲演、Pages 文稿、Numbers 表格。</summary>
public enum IWorkApp
{
    Keynote,
    Pages,
    Numbers,
}

/// <summary>
/// 让 Keynote / Pages / Numbers 自己打开文件、另存或导出（Mac 宿主实现：AppleScript 交给 App 做）。
/// iWork 的文件格式是苹果私有的（压缩包里是 protobuf），自己解析既不稳又容易读错，交给 App 做最可靠。
/// 只有装了对应 App 的 Mac 上才有实现；Windows、没装 App 的 Mac 上不注册相关能力。
/// </summary>
public interface IWorkConverter
{
    /// <summary>这台电脑上装没装这个 App。</summary>
    bool IsInstalled(IWorkApp app);

    /// <summary>
    /// 用 app 打开 source，存到 output。target 是 "native"（存成 .key / .pages / .numbers）、"pptx" / "docx" / "xlsx" 或 "pdf"。
    /// 出错抛 <see cref="IWorkException"/>，消息直接给员工看。
    /// </summary>
    Task ConvertAsync(IWorkApp app, string source, string output, string target, CancellationToken ct);
}

public sealed class IWorkException(string message) : Exception(message);

/// <summary>
/// 文件后缀和 App、能转成什么的对应表（纯规则，有单测）。
/// - .key → .pptx / .pdf，.pages → .docx / .pdf，.numbers → .xlsx / .pdf；
/// - .pptx → .key / .pdf，.docx → .pages / .pdf，.xlsx → .numbers / .pdf（Office 文件交给对应的 App 打开再存）。
/// </summary>
public static class IWorkFormats
{
    public static string AppName(IWorkApp app) => app switch
    {
        IWorkApp.Keynote => "Keynote",
        IWorkApp.Pages => "Pages",
        _ => "Numbers",
    };

    public static string NativeExtension(IWorkApp app) => app switch
    {
        IWorkApp.Keynote => ".key",
        IWorkApp.Pages => ".pages",
        _ => ".numbers",
    };

    public static string OfficeExtension(IWorkApp app) => app switch
    {
        IWorkApp.Keynote => ".pptx",
        IWorkApp.Pages => ".docx",
        _ => ".xlsx",
    };

    /// <summary>是不是 iWork 自己的文件（.key / .pages / .numbers）。</summary>
    public static IWorkApp? NativeApp(string path) => Path.GetExtension(path.TrimEnd('/')).ToLowerInvariant() switch
    {
        ".key" => IWorkApp.Keynote,
        ".pages" => IWorkApp.Pages,
        ".numbers" => IWorkApp.Numbers,
        _ => null,
    };

    /// <summary>这个 Office 文件对应哪个 App。</summary>
    public static IWorkApp? OfficeApp(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".pptx" or ".pptm" => IWorkApp.Keynote,
        ".docx" or ".docm" => IWorkApp.Pages,
        ".xlsx" or ".xlsm" => IWorkApp.Numbers,
        _ => null,
    };

    /// <summary>一次转换要怎么做：交给哪个 App、App 那边的目标、输出后缀。</summary>
    public sealed record Plan(IWorkApp App, string Target, string Extension);

    /// <summary>
    /// source 要转成 to（keynote / pages / numbers / key / pptx / docx / xlsx / pdf，不分大小写），返回做法；不支持返回 null 和原因。
    /// </summary>
    public static (Plan? Plan, string? Error) PlanFor(string source, string to)
    {
        var want = to.Trim().TrimStart('.').ToLowerInvariant();
        if (NativeApp(source) is { } native)
        {
            if (want == "pdf")
            {
                return (new Plan(native, "pdf", ".pdf"), null);
            }
            var office = OfficeExtension(native).TrimStart('.');
            if (want == office || (native == IWorkApp.Keynote && want is "ppt" or "powerpoint")
                || (native == IWorkApp.Pages && want is "word" or "doc")
                || (native == IWorkApp.Numbers && want is "excel" or "xls"))
            {
                return (new Plan(native, office, "." + office), null);
            }
            return (null, $"{AppName(native)} 文件只能转成 {office} 或 pdf");
        }
        if (OfficeApp(source) is { } app)
        {
            if (want == "pdf")
            {
                return (new Plan(app, "pdf", ".pdf"), null);
            }
            var nativeName = AppName(app).ToLowerInvariant();
            if (want == nativeName || want == NativeExtension(app).TrimStart('.'))
            {
                return (new Plan(app, "native", NativeExtension(app)), null);
            }
            return (null, $"{Path.GetExtension(source)} 文件只能转成 {nativeName}（{NativeExtension(app)}）或 pdf");
        }
        return (null, "只认 .key / .pages / .numbers 和 .pptx / .docx / .xlsx");
    }
}
