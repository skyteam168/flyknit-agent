using System;
using System.IO;
using System.Threading.Tasks;
using Flyknit.Core.Agent;
using Flyknit.Core.Gateway;

namespace Flyknit.Client.Services;

/// <summary>
/// 员工端的审计上报：记录先落到本机发件箱（data/audit-outbox.jsonl），每 20 秒批量上报，报成功了才删。
/// 断网只退避重试、不丢，重启后接着报（规则见 <see cref="AuditOutbox"/>，审计 S-01）。
/// </summary>
public sealed class AuditQueue : IAuditSink, IDisposable
{
    private readonly AuditOutbox _outbox;

    public AuditQueue(FlyknitServerClient server)
    {
        _outbox = new AuditOutbox(server.ReportAuditAsync, OutboxFile, (message, ex) => Log.Warn(message, ex));
    }

    /// <summary>本机审计发件箱：还没报上去的记录。</summary>
    public static string OutboxFile => Path.Combine(AppPaths.Root, "data", "audit-outbox.jsonl");

    public void Record(AuditEntry entry) => _outbox.Record(entry);

    /// <summary>马上报一轮（退出时调用）：不等退避，没报完的留在发件箱里下次接着报。</summary>
    public Task FlushAsync() => _outbox.FlushAsync(force: true);

    public void Dispose() => _outbox.Dispose();
}
