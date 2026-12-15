using BlueMail.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.MailStore;

/// <summary>
/// Storage quota (PROMPT 2.5): usage recomputed from message sizes, compared with the mailbox's quota. Asked when mail arrives
/// (MX, internal delivery), when the person sends (the Sent copy) and when a mail program APPENDs (BUG-220).
/// </summary>
public static class MailboxQuota
{
    /// <summary>True when <paramref name="adding"/> more bytes would go past the quota (no quota set: never).</summary>
    public static async Task<bool> WouldExceedAsync(BlueMailDbContext db, Guid tenantId, Guid mailboxId, long adding, CancellationToken ct)
    {
        var quota = await db.Mailboxes.IgnoreQueryFilters().AsNoTracking().Where(m => m.Id == mailboxId && m.TenantId == tenantId)
            .Select(m => m.QuotaBytes).FirstOrDefaultAsync(ct);
        if (quota <= 0)
        {
            return false;
        }

        var used = await db.Messages.IgnoreQueryFilters().AsNoTracking()
            .Where(m => m.TenantId == tenantId && m.MailboxId == mailboxId && m.ExpungedAt == null && m.DeletedAt == null)
            .SumAsync(m => (long?)m.Size, ct) ?? 0;
        return used + Math.Max(0, adding) > quota;
    }
}

public sealed partial class PgMailStore
{
    /// <inheritdoc cref="MailboxQuota.WouldExceedAsync"/>
    public Task<bool> WouldExceedQuotaAsync(MailboxAccess access, long adding, CancellationToken ct) =>
        MailboxQuota.WouldExceedAsync(db, access.TenantId, access.MailboxId, adding, ct);
}
