using System.Runtime.CompilerServices;
using BlueMail.Domain.Identity;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BlueMail.MailStore;

/// <summary>PostgreSQL implementation of <see cref="IMailStore"/>.</summary>
public sealed partial class PgMailStore(BlueMailDbContext db, BlobStore blobs, IMailEvents events, MailboxCountCache counts, IEnumerable<ISmimeOpener> smimeOpeners)
    : IMailStore
{
    public async Task<Guid> ProvisionMailboxAsync(Guid tenantId, Guid ownerId, MailboxOwnerKind kind, CancellationToken ct = default)
    {
        var existing = await db.Mailboxes.IgnoreQueryFilters()
            .Where(m => m.OwnerId == ownerId && m.TenantId == tenantId && m.DeletedAt == null)
            .Select(m => (Guid?)m.Id).FirstOrDefaultAsync(ct);
        if (existing is { } id)
        {
            return id;
        }

        var mailbox = new Mailbox { Id = Guid.NewGuid(), TenantId = tenantId, OwnerId = ownerId, OwnerKind = kind };
        db.Mailboxes.Add(mailbox);
        // UIDVALIDITY: seconds since epoch at creation, distinct per label creation instant (RFC 3501 2.3.1.1).
        var uidValidity = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var key in SystemLabels.All)
        {
            db.Labels.Add(new Label
            {
                TenantId = tenantId,
                MailboxId = mailbox.Id,
                SystemKey = key,
                Name = key,
                UidValidity = uidValidity,
                UidNext = 1,
                ShowInList = key.StartsWith("CATEGORY_", StringComparison.Ordinal) || key == SystemLabels.AllMail ? LabelVisibility.Hide : LabelVisibility.Show,
            });
        }

        try
        {
            await db.SaveChangesAsync(ct);
            return mailbox.Id;
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // A concurrent provisioning won the unique index on owner_id; use its mailbox.
            db.ChangeTracker.Clear();
            return await db.Mailboxes.IgnoreQueryFilters()
                .Where(m => m.OwnerId == ownerId && m.TenantId == tenantId && m.DeletedAt == null)
                .Select(m => m.Id).FirstAsync(ct);
        }
    }

    public async Task<MailboxAccess> OpenAsync(Guid tenantId, Guid userId, Guid? mailboxId, CancellationToken ct = default)
    {
        // Every lookup is bound to the tenant explicitly, independent of the ambient tenant filter.
        if (mailboxId is null)
        {
            var own = await db.Mailboxes.IgnoreQueryFilters()
                .Where(m => m.TenantId == tenantId && m.OwnerId == userId && m.OwnerKind == MailboxOwnerKind.User && m.DeletedAt == null)
                .Select(m => (Guid?)m.Id).FirstOrDefaultAsync(ct)
                ?? throw new MailboxAccessDeniedException();
            return new MailboxAccess(tenantId, own, userId, MailboxRights.Owner);
        }

        var target = await db.Mailboxes.IgnoreQueryFilters()
            .Where(m => m.Id == mailboxId && m.TenantId == tenantId && m.DeletedAt == null)
            .Select(m => new { m.Id, m.OwnerId, m.OwnerKind, m.LockedAt })
            .FirstOrDefaultAsync(ct) ?? throw new MailboxAccessDeniedException();

        var personal = target.OwnerKind == MailboxOwnerKind.User;
        if (personal && target.OwnerId == userId)
        {
            return new MailboxAccess(tenantId, target.Id, userId, MailboxRights.Owner);
        }

        // A colleague an administrator let in (P-MAIL-19); a mailbox its owner may not use (locked) is closed to them too.
        var grant = (personal
            ? target.LockedAt is not null ? null : await db.MailboxDelegates.IgnoreQueryFilters()
                .Where(g => g.TenantId == tenantId && g.OwnerUserId == target.OwnerId && g.UserId == userId && g.DeletedAt == null)
                .Select(g => new { g.CanRead, g.CanSendAs, g.CanSendOnBehalf }).FirstOrDefaultAsync(ct)
            : await db.SharedMailboxMembers.IgnoreQueryFilters()
                .Where(g => g.TenantId == tenantId && g.SharedMailboxId == target.OwnerId && g.UserId == userId && g.DeletedAt == null)
                .Select(g => new { g.CanRead, g.CanSendAs, g.CanSendOnBehalf }).FirstOrDefaultAsync(ct)) ?? throw new MailboxAccessDeniedException();

        var rights = MailboxRights.None;
        if (grant.CanRead)
        {
            rights |= MailboxRights.Read | MailboxRights.Write;
        }

        if (grant.CanSendAs)
        {
            rights |= MailboxRights.SendAs;
        }

        if (grant.CanSendOnBehalf)
        {
            rights |= MailboxRights.SendOnBehalf;
        }

        return rights == MailboxRights.None ? throw new MailboxAccessDeniedException() : new MailboxAccess(tenantId, target.Id, userId, rights, personal ? target.OwnerId : null);
    }

    public async Task<IReadOnlyList<LabelSummary>> GetLabelsAsync(MailboxAccess access, CancellationToken ct = default)
    {
        access.Require(MailboxRights.Read);
        var labels = await db.Labels.IgnoreQueryFilters().AsNoTracking()
            .Where(l => l.TenantId == access.TenantId && l.MailboxId == access.MailboxId && l.DeletedAt == null)
            .OrderBy(l => l.SystemKey == null).ThenBy(l => EF.Functions.Collate(l.Name, NameOrder.Collation)).ThenBy(l => l.Id)
            .ToListAsync(ct);

        // Counts come from the same rows as the lists (PROMPT 14.7), computed per request - in one grouped query for
        // every label (one correlated count per label read the whole mailbox once per label: 1.2 s at 100k messages).
        // All Mail (D51) is left out: it holds nearly every message, nothing shows its count, and it would double the rows read.
        var perLabel = await LabelCountsAsync(access, ct);
        return labels.Select(l => new LabelSummary(l.Id, l.SystemKey, l.Name, l.ParentId, l.ColorBg, l.ColorText, l.ShowInList, l.ShowInMessageList,
                perLabel.TryGetValue(l.Id, out var c) ? c.Total : 0, perLabel.TryGetValue(l.Id, out var u) ? u.Unread : 0))
            .ToList();
    }

    internal sealed record LabelCountRow(Guid LabelId, int Total, int Unread); // snake_case aliases (BUG-030)

    /// <summary>Messages and unread messages per label, for the current modseq (cached, exact).</summary>
    internal async Task<Dictionary<Guid, LabelCountRow>> LabelCountsAsync(MailboxAccess access, CancellationToken ct) =>
        await counts.GetAsync(access.MailboxId, "labels", await ModseqAsync(access, ct), async () => (await db.Database.SqlQuery<LabelCountRow>($"""
                WITH bins AS (SELECT l.id FROM mail.labels l
                              WHERE l.tenant_id = {access.TenantId} AND l.mailbox_id = {access.MailboxId} AND l.system_key IN ('TRASH', 'SPAM')),
                binned AS MATERIALIZED (SELECT DISTINCT b.message_id FROM mail.message_labels b
                                        WHERE b.tenant_id = {access.TenantId} AND b.label_id IN (SELECT id FROM bins))
                SELECT ml.label_id, count(*)::int AS total, (count(*) FILTER (WHERE NOT m.seen))::int AS unread
                FROM mail.message_labels ml JOIN mail.messages m ON m.tenant_id = ml.tenant_id AND m.id = ml.message_id
                LEFT JOIN binned ON binned.message_id = m.id
                WHERE ml.tenant_id = {access.TenantId}
                  AND ml.label_id IN (SELECT l.id FROM mail.labels l WHERE l.tenant_id = {access.TenantId} AND l.mailbox_id = {access.MailboxId}
                                     AND l.system_key IS DISTINCT FROM 'ALL')
                  AND m.mailbox_id = {access.MailboxId} AND m.expunged_at IS NULL AND m.deleted_at IS NULL
                  AND (binned.message_id IS NULL OR ml.label_id IN (SELECT id FROM bins)) -- as the lists (BUG-628)
                GROUP BY ml.label_id
                """).ToListAsync(ct))
            .ToDictionary(c => c.LabelId));

    public async Task<long> GetUsedBytesAsync(MailboxAccess access, CancellationToken ct = default)
    {
        access.Require(MailboxRights.Read);
        return (await counts.GetAsync(access.MailboxId, "bytes", await ModseqAsync(access, ct), async () => new StrongBox<long>(
            await db.Messages.IgnoreQueryFilters()
                .Where(m => m.TenantId == access.TenantId && m.MailboxId == access.MailboxId && m.ExpungedAt == null && m.DeletedAt == null)
                .SumAsync(m => (long?)m.Size, ct) ?? 0))).Value;
    }

    /// <summary>Current highest_modseq of the mailbox: the version of everything counted in it (MailboxCountCache).</summary>
    private async Task<long> ModseqAsync(MailboxAccess access, CancellationToken ct) =>
        (await db.Database.SqlQuery<long>($"SELECT highest_modseq AS \"Value\" FROM mail.mailboxes WHERE id = {access.MailboxId} AND tenant_id = {access.TenantId}")
            .ToListAsync(ct)).SingleOrDefault();

    /// <summary>
    /// Next modseq of a mailbox (RFC 7162), allocated atomically. Callers run it inside the transaction of the
    /// change it versions, so the row lock orders concurrent writers of one mailbox.
    /// </summary>
    internal async Task<long> NextModseqAsync(MailboxAccess access, CancellationToken ct)
    {
        access.Require(MailboxRights.Write);
        return (await db.Database.SqlQuery<long>(
            $"UPDATE mail.mailboxes SET highest_modseq = highest_modseq + 1 WHERE id = {access.MailboxId} AND tenant_id = {access.TenantId} RETURNING highest_modseq AS \"Value\"")
            .ToListAsync(ct)).Single();
    }

    /// <summary>Reserves <paramref name="count"/> consecutive IMAP UIDs in a label; returns the first.</summary>
    internal async Task<long> AllocateUidsAsync(MailboxAccess access, Guid labelId, int count, CancellationToken ct)
    {
        access.Require(MailboxRights.Write);
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        return (await db.Database.SqlQuery<long>(
            $"UPDATE mail.labels SET uid_next = uid_next + {count} WHERE id = {labelId} AND mailbox_id = {access.MailboxId} AND tenant_id = {access.TenantId} RETURNING uid_next - {count} AS \"Value\"")
            .ToListAsync(ct)).Single();
    }
}
