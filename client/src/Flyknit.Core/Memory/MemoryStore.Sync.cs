namespace Flyknit.Core.Memory;

/// <summary>同步过来的一条记忆（跨电脑同步，docs/roaming.md 第二期）。用量、确认次数、最近一次用到这些每台电脑自己算，不带。</summary>
public sealed record SyncedMemory(MemoryKind Kind, string Text, string Origin, string Evidence, bool Pinned, string? Slot, int? ValidDays);

public sealed partial class MemoryStore
{
    /// <summary>
    /// 写入另一台电脑同步来的一条记忆（同一个人自己的记忆）。和 <see cref="Save"/> 不同，**不按相似度合并**：
    /// 两台电脑各自合并会把同一条认成不同的 ID，删来删去。规则照旧：
    /// <list type="bullet">
    /// <item>密码 / 密钥 / 令牌一类的内容拒收（SensitiveScanner），来自文件网页的（from_content）拒收；</item>
    /// <item>这台电脑上员工删过的（墓碑）、已经被更新掉的旧说法：不写回来，返回 true——同步会据此把另一台的也删掉；</item>
    /// <item>偏好槽位：同一个槽位只留一条，新来的取代这台电脑上原来那条（旧的留作历史）。</item>
    /// </list>
    /// 返回 false = 内容不合规，这一项不算同步好。
    /// </summary>
    public bool ApplySynced(SyncedMemory m)
    {
        var text = m.Text ?? "";
        var origin = MemoryOrigin.Normalize(m.Origin);
        if (origin == MemoryOrigin.FromContent || Clean(text) != text || text.Length < 2)
        {
            return false;
        }
        var check = SensitiveScanner.Check(text);
        if (check.Rejected || check.Text != text)
        {
            return false;
        }
        var slot = m.Kind == MemoryKind.Preference ? MemorySlots.Normalize(m.Slot) : null;
        var id = IdOf(text);
        lock (_lock)
        {
            using var c = Open();
            SyncLocked(c);
            var rows = LoadRows(c);
            var existing = rows.FirstOrDefault(r => r.Id == id);
            var tomb = TombOf(text);
            // 这台电脑上删掉的、（不是槽位的）已经被更新掉的旧说法：不翻回来。
            // 槽位偏好按槽位同步，另一台把值改回旧说法就是员工的新决定，照样换回来
            if (existing is { Status: Deleted } || rows.Any(r => r.Status == Deleted && r.TombHash == tomb)
                || (existing is { Status: Superseded } && slot is null))
            {
                return true;
            }
            var today = Today();
            if (existing is not { Status: Active })
            {
                InsertOrRevive(c, rows, m.Kind, text, "sync", null, today, today);
            }
            // 来源、依据、置顶、槽位、有效期照另一台的（同步是同一个人的数据，置顶可以取消）
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = """
                    UPDATE memory_items SET origin = $origin, evidence = $evidence, pinned = $pinned,
                        slot = $slot, valid_days = $days, updated_at = $now WHERE id = $id
                    """;
                cmd.Parameters.AddWithValue("$origin", origin);
                cmd.Parameters.AddWithValue("$evidence", Clean(m.Evidence.Length > 200 ? m.Evidence[..200] : m.Evidence));
                cmd.Parameters.AddWithValue("$pinned", m.Pinned ? 1 : 0);
                cmd.Parameters.AddWithValue("$slot", (object?)slot ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$days", m.ValidDays is > 0 ? Math.Min(m.ValidDays.Value, 3650) : DBNull.Value);
                cmd.Parameters.AddWithValue("$now", Clock().ToString("O"));
                cmd.Parameters.AddWithValue("$id", id);
                cmd.ExecuteNonQuery();
            }
            if (slot is not null)
            {
                foreach (var occupant in rows.Where(r => r.Status == Active && r.Slot == slot && r.Id != id))
                {
                    using var cmd = c.CreateCommand();
                    cmd.CommandText = "UPDATE memory_items SET status='superseded', superseded_by=$new WHERE id=$old";
                    cmd.Parameters.AddWithValue("$new", id);
                    cmd.Parameters.AddWithValue("$old", occupant.Id);
                    cmd.ExecuteNonQuery();
                }
            }
            EvictLocked(c, m.Kind);
            ExportLocked(c, FileOf(m.Kind));
            return true;
        }
    }
}
