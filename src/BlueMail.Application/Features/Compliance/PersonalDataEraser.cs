using BlueMail.Domain.Identity;
using BlueMail.Domain.Mail;
using BlueMail.Domain.Tenants;
using BlueMail.Infrastructure.Persistence;
using BlueMail.Infrastructure.Security;
using BlueMail.MailStore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace BlueMail.Application.Features.Compliance;

/// <summary>How much an erasure removed: messages taken out of every view, of them still stored for a legal hold or KEEP_MIN, other rows.</summary>
public sealed record ErasureResult(int Messages, int Kept, int Rows);

/// <summary>
/// Permanent deletion of a person's data (PROMPT "GDPR and similar laws": delete on request unless under legal hold), started
/// by BlueID's <c>user.deleted</c> with <c>permanent=true</c> and <c>tenant.deleted</c> (contract 7.5, docs/13 B2).
/// Mail goes through the store's expunge (docs/00 D22): held messages and those inside KEEP_MIN leave every view and are
/// expunged later by <c>ExpungeReleasedAsync</c>; their S3 objects go with the blob collector (D34). Everything else that is
/// the person's own (contacts, calendar, tasks, settings, filters, aliases…) is deleted outright. The audit log and the
/// legal hold records stay (they are the record of what happened). Idempotent: running it again changes nothing more.
/// </summary>
public sealed class PersonalDataEraser(BlueMailDbContext db, PgMailStore store, ISessionValidator sessions, ILogger<PersonalDataEraser> log)
{
    public const string Erased = "erased";
    private const int Batch = 5000;

    /// <summary>Tables with the person's own rows: (table, column naming the person). All have tenant_id.</summary>
    internal static readonly (string Table, string Column)[] PersonalTables =
    [
        ("admin.product_feedback", "user_id"), // only feedback sent with consent to be contacted names the person
        ("cal.calendar_feeds", "user_id"), ("cal.calendar_shares", "owner_user_id"), ("cal.calendar_shares", "grantee_user_id"), ("cal.events", "user_id"), ("cal.tasks", "user_id"),
        ("contact.contact_groups", "user_id"), ("contact.contact_shares", "owner_user_id"), ("contact.contact_shares", "grantee_user_id"), ("contact.contacts", "user_id"),
        ("contact.directory_overrides", "user_id"),
        ("identity.group_members", "user_id"), // gone from every group, as Exchange does for a deleted person (D40)
        ("identity.mailbox_delegates", "owner_user_id"), ("identity.mailbox_delegates", "user_id"),
        ("identity.shared_mailbox_members", "user_id"), ("identity.user_aliases", "user_id"),
        ("mail.blocked_senders", "user_id"), ("mail.bulk_jobs", "user_id"),
        // What anyone with a link could open (BUG-213): confidential mail they sent (its recipients' links go with it) and shared large files.
        ("mail.confidential_messages", "sender_user_id"), ("mail.large_attachments", "user_id"), ("mail.center_requests", "subject_user_id"), ("mail.drafts", "user_id"), ("mail.filter_jobs", "user_id"),
        ("mail.filters", "user_id"), ("mail.forwarding", "user_id"), ("mail.outgoing", "user_id"), ("mail.safe_senders", "user_id"),
        ("mail.signatures", "user_id"), ("mail.smime_certificates", "user_id"), ("mail.smime_identities", "user_id"), ("mail.snoozes", "user_id"), ("mail.survey_prompts", "user_id"), ("mail.templates", "user_id"), ("mail.user_activity_days", "user_id"), ("mail.user_settings", "user_id"),
        ("mail.vacation", "user_id"), ("mail.vacation_replies", "user_id"), ("migration.batch_users", "user_id"), ("migration.import_jobs", "user_id"),
        ("migration.migrated_items", "user_id"), ("spam.training", "user_id"),
    ];

    /// <summary>The statements, from the fixed table names above only (parameters @t tenant, @u user).</summary>
    private static readonly string[] DeleteSql = [.. PersonalTables.Select(x => "DELETE FROM " + x.Table + " WHERE tenant_id = @t AND " + x.Column + " = @u")];

    public async Task<ErasureResult> EraseUserAsync(Guid tenantId, Guid userId, CancellationToken ct)
    {
        var user = await db.Users.IgnoreQueryFilters().FirstOrDefaultAsync(u => u.Id == userId && u.TenantId == tenantId, ct);
        if (user is null)
        {
            return new ErasureResult(0, 0, 0);
        }

        // First nobody signs in as the person any more, then the data goes.
        user.Status = UserStatus.Deleted;
        user.DeletedAt ??= DateTimeOffset.UtcNow;
        user.SecurityStamp = Guid.NewGuid().ToString("N");
        await db.SaveChangesAsync(ct);
        await sessions.InvalidateUserAsync(userId);

        var mailboxes = await db.Mailboxes.IgnoreQueryFilters()
            .Where(m => m.TenantId == tenantId && m.OwnerId == userId && m.OwnerKind == MailboxOwnerKind.User).Select(m => m.Id).ToListAsync(ct);
        var (messages, kept) = await EraseMailboxesAsync(tenantId, mailboxes, ct);

        // Their meetings give the rooms back (BUG-227): deleting cal.events below would leave the bookings holding the rooms.
        var rows = await db.RoomBookings.IgnoreQueryFilters()
            .Where(b => b.TenantId == tenantId && db.CalendarItems.IgnoreQueryFilters().Any(e => e.Id == b.EventId && e.TenantId == tenantId && e.UserId == userId))
            .ExecuteDeleteAsync(ct);
        // Errors of their imports name their folders; the jobs go below and the errors have no key to follow them (BUG-226).
        rows += await db.ImportErrors.IgnoreQueryFilters()
            .Where(x => x.TenantId == tenantId && db.ImportJobs.IgnoreQueryFilters().Any(j => j.Id == x.JobId && j.TenantId == tenantId && j.UserId == userId))
            .ExecuteDeleteAsync(ct);
        foreach (var sql in DeleteSql)
        {
            rows += await db.Database.ExecuteSqlRawAsync(sql, [new NpgsqlParameter("t", tenantId), new NpgsqlParameter("u", userId)], ct);
        }

        // The person's own spam model was learned from their mail (word hashes a dictionary turns back into words): it goes (BUG-229).
        rows += await db.BayesTokens.Where(b => b.Scope == (short)BlueMail.Antispam.BayesScope.User && b.ScopeId == userId).ExecuteDeleteAsync(ct);
        rows += await db.BayesTotals.Where(b => b.Scope == (short)BlueMail.Antispam.BayesScope.User && b.ScopeId == userId).ExecuteDeleteAsync(ct);

        // Uploaded files expire now: the collection of expired uploads removes their stored chunks (a deleted row would leave them).
        var now = DateTimeOffset.UtcNow;
        rows += await db.Uploads.IgnoreQueryFilters().Where(u => u.TenantId == tenantId && u.UserId == userId && u.DeletedAt == null && u.ExpiresAt > now)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.ExpiresAt, now), ct);

        // The person's own "download my data" exports are a copy of the whole mailbox: a finished one expires now (the worker removes
        // its files), one not built yet is not built (BUG-276). Exports an administrator made of the person (offboarding) stay theirs.
        // Those being built first: one that finished between the two statements was in neither (BUG-500).
        rows += await db.DataExports.IgnoreQueryFilters()
            .Where(e => e.TenantId == tenantId && e.Kind == Domain.Compliance.ExportKind.UserData && e.RequestedBy == userId && e.SubjectUserId == userId
                        && (e.Status == Domain.Compliance.JobStatus.Queued || e.Status == Domain.Compliance.JobStatus.Running))
            .ExecuteUpdateAsync(e => e.SetProperty(x => x.Status, Domain.Compliance.JobStatus.Cancelled).SetProperty(x => x.LockedUntil, (DateTimeOffset?)null), ct);
        rows += await db.DataExports.IgnoreQueryFilters()
            .Where(e => e.TenantId == tenantId && e.Kind == Domain.Compliance.ExportKind.UserData && e.RequestedBy == userId && e.SubjectUserId == userId
                        && e.Status == Domain.Compliance.JobStatus.Done && e.ExpiresAt > now)
            .ExecuteUpdateAsync(e => e.SetProperty(x => x.ExpiresAt, now), ct);

        // The row stays as the key of the audit log and holds; what describes the person goes.
        await db.Users.IgnoreQueryFilters().Where(u => u.Id == userId)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.DisplayName, "").SetProperty(x => x.GivenName, (string?)null).SetProperty(x => x.FamilyName, (string?)null)
                .SetProperty(x => x.Locale, (string?)null).SetProperty(x => x.TimeZone, (string?)null).SetProperty(x => x.RegionalSettingsChosenAt, (DateTimeOffset?)null)
                .SetProperty(x => x.HourCycle, (string?)null).SetProperty(x => x.WeekStart, (int?)null).SetProperty(x => x.ManagerSub, (string?)null), ct);

        log.LogInformation("Erased the data of user {UserId}: {Messages} messages removed, {Kept} of the mailbox still kept by holds or retention, {Rows} other rows",
            userId, messages, kept, rows);
        return new ErasureResult(messages, kept, rows);
    }

    /// <summary>
    /// A group BlueID deleted for good: the mail of its shared mailbox goes (P-MAIL-27), as a person's does. The mail its members got in
    /// their own mailboxes is theirs and stays.
    /// </summary>
    public async Task<ErasureResult> EraseGroupAsync(Guid tenantId, string blueIdGroupId, CancellationToken ct)
    {
        var groups = await db.Groups.IgnoreQueryFilters().Where(g => g.TenantId == tenantId && g.BlueIdGroupId == blueIdGroupId).Select(g => g.Id).ToListAsync(ct);
        if (groups.Count == 0)
        {
            return new ErasureResult(0, 0, 0);
        }

        var now = DateTimeOffset.UtcNow;
        await db.Groups.IgnoreQueryFilters().Where(g => groups.Contains(g.Id) && g.DeletedAt == null).ExecuteUpdateAsync(g => g.SetProperty(x => x.DeletedAt, now), ct);
        var boxes = await db.SharedMailboxes.IgnoreQueryFilters().Where(s => s.TenantId == tenantId && s.GroupId != null && groups.Contains(s.GroupId.Value)).Select(s => s.Id).ToListAsync(ct);
        await db.SharedMailboxes.IgnoreQueryFilters().Where(s => boxes.Contains(s.Id) && s.DeletedAt == null).ExecuteUpdateAsync(s => s.SetProperty(x => x.DeletedAt, now), ct);
        var people = await db.SharedMailboxMembers.IgnoreQueryFilters().Where(m => boxes.Contains(m.SharedMailboxId)).Select(m => m.UserId).Distinct().ToListAsync(ct);
        var rows = await db.SharedMailboxMembers.IgnoreQueryFilters().Where(m => boxes.Contains(m.SharedMailboxId)).ExecuteDeleteAsync(ct);
        rows += await db.GroupMembers.IgnoreQueryFilters().Where(m => groups.Contains(m.GroupId)).ExecuteDeleteAsync(ct);
        foreach (var who in people)
        {
            await sessions.InvalidateUserAsync(who);
        }

        var mailboxes = await db.Mailboxes.IgnoreQueryFilters().Where(m => m.TenantId == tenantId && m.OwnerKind == MailboxOwnerKind.Shared && boxes.Contains(m.OwnerId))
            .Select(m => m.Id).ToListAsync(ct);
        var (messages, kept) = await EraseMailboxesAsync(tenantId, mailboxes, ct);
        log.LogInformation("Erased the mailbox of group {Group}: {Messages} messages removed, {Kept} still kept by holds or retention", blueIdGroupId, messages, kept);
        return new ErasureResult(messages, kept, rows);
    }

    /// <summary>A tenant that ended at BlueID (contract 7.5 tenant.deleted): nobody of it signs in again, and its data goes.</summary>
    public async Task<ErasureResult> EraseTenantAsync(Guid tenantId, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        await db.Tenants.IgnoreQueryFilters().Where(t => t.Id == tenantId)
            .ExecuteUpdateAsync(t => t.SetProperty(x => x.Status, TenantStatus.Suspended).SetProperty(x => x.DeletedAt, x => x.DeletedAt ?? now), ct);

        // No mail is accepted for its domains any more (the recipient resolver knows only live domains).
        await db.Domains.IgnoreQueryFilters().Where(d => d.TenantId == tenantId && d.DeletedAt == null)
            .ExecuteUpdateAsync(d => d.SetProperty(x => x.DeletedAt, now), ct);

        // One person or mailbox that fails keeps nobody else's data (BUG-513); the job tries again for what is left.
        Exception? failure = null;
        async Task Try(Guid id, Func<Task> erase)
        {
            try
            {
                await erase();
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogError(ex, "Tenant {Tenant}: {Id} could not be erased; the others go on", tenantId, id);
                db.ChangeTracker.Clear();
                failure ??= ex;
            }
        }

        var total = new ErasureResult(0, 0, 0);
        foreach (var userId in await db.Users.IgnoreQueryFilters().Where(u => u.TenantId == tenantId).Select(u => u.Id).ToListAsync(ct))
        {
            await Try(userId, async () =>
            {
                var r = await EraseUserAsync(tenantId, userId, ct);
                total = new ErasureResult(total.Messages + r.Messages, total.Kept + r.Kept, total.Rows + r.Rows);
            });
        }

        // The organisation's mail contacts are outside people's names and numbers: they go too.
        await db.OrgContacts.IgnoreQueryFilters().Where(c => c.TenantId == tenantId).ExecuteDeleteAsync(ct);

        // The organisation's spam model, learned from its people's mail (BUG-229).
        await db.BayesTokens.Where(b => b.Scope == (short)BlueMail.Antispam.BayesScope.Tenant && b.ScopeId == tenantId).ExecuteDeleteAsync(ct);
        await db.BayesTotals.Where(b => b.Scope == (short)BlueMail.Antispam.BayesScope.Tenant && b.ScopeId == tenantId).ExecuteDeleteAsync(ct);

        // Migration batches and connections (with their encrypted secrets).
        await db.MigrationBatches.IgnoreQueryFilters().Where(b => b.TenantId == tenantId).ExecuteDeleteAsync(ct);
        await db.MigrationConnections.IgnoreQueryFilters().Where(c => c.TenantId == tenantId).ExecuteDeleteAsync(ct);

        // Shared mailboxes and every other mailbox of the tenant.
        var rest = await db.Mailboxes.IgnoreQueryFilters().Where(m => m.TenantId == tenantId).Select(m => m.Id).ToListAsync(ct);
        var (messages, kept) = (0, 0);
        foreach (var mailbox in rest)
        {
            await Try(mailbox, async () =>
            {
                var r = await EraseMailboxesAsync(tenantId, [mailbox], ct);
                (messages, kept) = (messages + r.Messages, kept + r.Kept);
            });
        }

        return failure is null ? new ErasureResult(total.Messages + messages, kept, total.Rows)
            : throw new InvalidOperationException("Not all of the tenant's data could be erased", failure);
    }

    /// <summary>
    /// The user's own labels go with their mail (BUG-230). Expunging takes every label off a message, a held one too, so none is
    /// still in use; deleting a label clears its name and colours (trigger <c>trg_labels_scrub_deleted</c>).
    /// </summary>
    private Task<int> EraseLabelsAsync(Guid tenantId, Guid mailboxId, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        return db.Labels.IgnoreQueryFilters()
            .Where(l => l.TenantId == tenantId && l.MailboxId == mailboxId && l.SystemKey == null && l.DeletedAt == null)
            .ExecuteUpdateAsync(l => l.SetProperty(x => x.DeletedAt, now), ct);
    }

    /// <summary>Expunges every message of the mailboxes and locks them; returns (deleted for good, kept hidden by a hold or KEEP_MIN).</summary>
    private async Task<(int Messages, int Kept)> EraseMailboxesAsync(Guid tenantId, IReadOnlyList<Guid> mailboxIds, CancellationToken ct)
    {
        var messages = 0;
        foreach (var mailboxId in mailboxIds)
        {
            await db.Mailboxes.IgnoreQueryFilters().Where(m => m.Id == mailboxId && m.LockReason != Erased)
                .ExecuteUpdateAsync(m => m.SetProperty(x => x.LockedAt, DateTimeOffset.UtcNow).SetProperty(x => x.LockReason, Erased), ct);
            var access = PgMailStore.SystemAccess(tenantId, mailboxId);
            await db.ImapSubscriptions.IgnoreQueryFilters().Where(s => s.TenantId == tenantId && s.MailboxId == mailboxId).ExecuteDeleteAsync(ct);
            // Rows of the mailbox that name other people or hold keys (BUG-226): trusted image senders, meeting mail tracking, URLAUTH keys.
            await db.TrustedImageSenders.IgnoreQueryFilters().Where(s => s.TenantId == tenantId && s.MailboxId == mailboxId).ExecuteDeleteAsync(ct);
            await db.InviteMessages.IgnoreQueryFilters().Where(s => s.TenantId == tenantId && s.MailboxId == mailboxId).ExecuteDeleteAsync(ct);
            await db.InviteResponses.IgnoreQueryFilters().Where(s => s.TenantId == tenantId && s.MailboxId == mailboxId).ExecuteDeleteAsync(ct);
            await db.UrlAuthKeys.IgnoreQueryFilters().Where(s => s.TenantId == tenantId && s.MailboxId == mailboxId).ExecuteDeleteAsync(ct);
            await db.ImportedMessages.IgnoreQueryFilters().Where(s => s.TenantId == tenantId && s.MailboxId == mailboxId).ExecuteDeleteAsync(ct);
            while (true)
            {
                var ids = await db.Messages.IgnoreQueryFilters()
                    .Where(m => m.TenantId == tenantId && m.MailboxId == mailboxId && m.DeletedAt == null && m.ExpungedAt == null)
                    .OrderBy(m => m.Id).Select(m => m.Id).Take(Batch).ToListAsync(ct);
                if (ids.Count == 0)
                {
                    break;
                }

                messages += (await store.ApplyAsync(access, ids, new MessageChange { Expunge = true }, ct)).Messages;
            }

            await EraseLabelsAsync(tenantId, mailboxId, ct);
        }

        var kept = mailboxIds.Count == 0 ? 0 : await db.Messages.IgnoreQueryFilters()
            .CountAsync(m => m.TenantId == tenantId && mailboxIds.Contains(m.MailboxId) && m.ExpungedAt == null, ct);
        return (messages, kept);
    }
}
