using BlueMail.Application.Features.Admin.Policies;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.Admin.Users;

/// <summary>
/// A person's mailbox, created with the organisation's defaults for new mailboxes (policies <see cref="PolicyKeys.NewMailboxQuotaMb"/>
/// and <see cref="PolicyKeys.NewMailboxMailPrograms"/>, set in BlueMail's policies or by BlueAdmin, docs/15 P-MAIL-08). An existing
/// mailbox keeps what it has.
/// </summary>
public static class NewMailboxes
{
    public static async Task<Guid> ProvisionUserAsync(BlueMailDbContext db, IMailStore store, Guid tenantId, Guid userId, CancellationToken ct)
    {
        var existed = await db.Mailboxes.IgnoreQueryFilters().AnyAsync(m => m.TenantId == tenantId && m.OwnerId == userId && m.DeletedAt == null, ct);
        var id = await store.ProvisionMailboxAsync(tenantId, userId, MailboxOwnerKind.User, ct);
        if (existed)
        {
            return id;
        }

        var policies = new PolicyService(db);
        var quotaMb = await policies.IntAsync(tenantId, null, PolicyKeys.NewMailboxQuotaMb, ct);
        var programs = await policies.BoolAsync(tenantId, null, PolicyKeys.NewMailboxMailPrograms, ct);
        var quota = quotaMb > 0 ? quotaMb * 1024L * 1024 : Mailbox.DefaultQuotaBytes;
        if (quota != Mailbox.DefaultQuotaBytes || !programs)
        {
            await db.Mailboxes.IgnoreQueryFilters().Where(m => m.Id == id)
                .ExecuteUpdateAsync(m => m.SetProperty(x => x.QuotaBytes, quota).SetProperty(x => x.ImapEnabled, programs), ct);
        }

        return id;
    }
}
