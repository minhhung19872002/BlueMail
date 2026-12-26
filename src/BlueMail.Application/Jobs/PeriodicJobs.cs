using BlueMail.Application.Features.Admin.Domains;
using BlueMail.Application.Features.Mail;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using Hangfire;
using Hangfire.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BlueMail.Application.Jobs;

/// <summary>
/// Periodic business jobs run by Hangfire (PROMPT 1, 9; PostgreSQL storage, schema <c>hangfire</c>; docs/00 D35).
/// Each takes a distributed lock so two worker processes never run the same job at once, and each is safe to run
/// again after a crash. Queues that need low latency (bulk actions, filters, imports/exports, snoozes) and the
/// outbound queue keep their lease-based workers.
/// </summary>
public sealed class PeriodicJobs(IServiceScopeFactory scopes, ILogger<PeriodicJobs> log)
{
    public const string PurgeId = "mail-purge-trash-spam";
    public const string BlobsId = "mail-collect-blobs";
    public const string DomainsId = "domains-dns-check";
    public const string AutoArchiveId = "mail-auto-archive";
    public const string BlueIdDirectoryId = "blueid-directory-sync";
    public const string BlueIdReturnsId = "blueid-mail-returns";
    public const string UploadsId = "mail-collect-uploads";
    public const string LogsId = "logs-retention";
    public const string RoomsId = "calendar-room-series";
    public const string AuditChainId = "audit-chain-check";

    /// <summary>Sign-ins (IMAP/SMTP, with the address they came from) are kept this long (docs/00 D53).</summary>
    public const int LoginEventDays = 90;

    /// <summary>The mail log (message trace, reports) is kept this long: longer than the longest report period, 180 days (D53).</summary>
    public const int MailLogDays = 182;

    /// <summary>A greylisted triple that never came back is forgotten after this many days (D53).</summary>
    public const int GreylistDays = 2;

    /// <summary>
    /// A triple that passed but was not seen again for this many days goes (as postgrey's max-age): kept for ever, any client could
    /// add rows without sending a message (BUG-387). A pass refreshes it once a day.
    /// </summary>
    public const int GreylistPassedDays = 35;

    /// <summary>An answer to an invitation no longer in the mailbox is kept this long (BUG-389).</summary>
    public const int InviteResponseDays = 30;

    /// <summary>
    /// A sent or discarded draft row (its whole composed state) goes after this many days (BUG-223). The dispatcher reads it again only
    /// while its send is pending; the Sent copy is the mail.
    /// </summary>
    public const int FinishedDraftDays = 7;

    /// <summary>
    /// Confidential mail and shared large files are gone from S3 once expired; their rows (subject, file name, recipients' addresses)
    /// go this many days later (BUG-231). Until then a late visitor reads "expired" rather than "not found".
    /// </summary>
    public const int ExpiredLinkDays = 30;

    /// <summary>
    /// Warnings and errors of the processes in logs.app_logs (addresses, IPs): a month, longer than the 14 days of the log files
    /// beside them, enough to look back on an incident (BUG-259).
    /// </summary>
    public const int AppLogDays = 30;

    /// <summary>
    /// Quarantined mail nobody decided on is deleted after this many days, as Exchange Online's quarantine does (BUG-260); its content
    /// goes a week later (BlobRefs), the decided row with the mail log.
    /// </summary>
    public const int QuarantineDays = 30;

    /// <summary>Every tenant's directory from BlueID (docs/13 B1): users delta, domains, licences.</summary>
    [DisableConcurrentExecution(timeoutInSeconds: 1800)]
    [AutomaticRetry(Attempts = 1)]
    public async Task SyncBlueIdDirectoryAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<Features.BlueId.BlueIdDirectorySync>().SyncAllAsync(ct);
    }

    /// <summary>BlueID's own mail that came back (its contract 1.82).</summary>
    [DisableConcurrentExecution(timeoutInSeconds: 600)]
    [AutomaticRetry(Attempts = 0)]
    public async Task TellBlueIdReturnsAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<Features.BlueId.BlueIdMailReturns>().SendAsync(ct);
    }

    /// <summary>One tenant right away (its mail subscription started, or a person or group changed: contract 7.2).</summary>
    /// <remarks>One at a time: a burst of events must not read the same delta token side by side.</remarks>
    [DisableConcurrentExecution(timeoutInSeconds: 600)]
    [AutomaticRetry(Attempts = 3)]
    public async Task SyncBlueIdTenantAsync(string tid, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<Features.BlueId.BlueIdDirectorySync>().SyncTenantAsync(tid, null, ct);
    }

    /// <summary>A person BlueID deleted for good (contract 7.5a): their data goes, except what a legal hold keeps.</summary>
    [AutomaticRetry(Attempts = 5)]
    public async Task EraseBlueIdUserAsync(string tid, string sub, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<Features.Compliance.PersonalDataEraser>()
            .EraseUserAsync(BlueMail.Infrastructure.Configuration.BlueIdKeys.Of(tid), BlueMail.Infrastructure.Configuration.BlueIdKeys.Of(sub), ct);
    }

    /// <summary>A tenant that ended at BlueID (contract 7.5 tenant.deleted).</summary>
    [AutomaticRetry(Attempts = 5)]
    public async Task EraseBlueIdTenantAsync(string tid, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<Features.Compliance.PersonalDataEraser>().EraseTenantAsync(BlueMail.Infrastructure.Configuration.BlueIdKeys.Of(tid), ct);
    }

    /// <summary>
    /// The audit log's hash chain is checked every night: nobody asked it, so a row changed in the database itself went unseen (BUG-759).
    /// A broken chain fails the job: an error in the log and a failed job on the dashboard. Not retried: it does not mend itself.
    /// Each break is reported once and then listed in the audit log itself: one from long ago would hide those that come later.
    /// The newest rows taken away leave a chain that fits; that is not seen here.
    /// </summary>
    [DisableConcurrentExecution(timeoutInSeconds: 1800)]
    [AutomaticRetry(Attempts = 0)]
    public async Task CheckAuditChainAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Audit.AuditChainVerifier>().VerifyAsync(ct);
        if (result.New.Count > 0)
        {
            await scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Audit.AuditWriter>().WriteAsync(new BlueMail.Infrastructure.Audit.AuditEntry("audit.chain_break",
                BlueMail.Domain.Audit.AuditResult.Failure, Entity: "audit_log", EntityId: result.New[0].Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                NewValueJson: System.Text.Json.JsonSerializer.Serialize(result.New)), ct);
            throw new InvalidOperationException("The audit log was changed outside BlueMail or by two writers at once: "
                + string.Join(", ", result.New.Take(20).Select(b => $"row {b.Id} does not fit the chain ({b.RowsBefore} rows before it)")) + (result.New.Count > 20 ? ", ..." : "")
                + $"; {result.New.Count} new, {result.Known} reported before");
        }

        if (result.Known > 0)
        {
            log.LogWarning("Audit chain checked: {Rows} rows, nothing new; {Known} rows that do not fit were reported before", result.Checked, result.Known);
            return;
        }

        log.LogInformation("Audit chain checked: {Rows} rows", result.Checked);
    }

    /// <summary>Series that go on past the year their rooms were booked for keep them (BUG-586).</summary>
    [DisableConcurrentExecution(timeoutInSeconds: 600)]
    [AutomaticRetry(Attempts = 2)]
    public async Task ExtendRoomBookingsAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var (added, failed) = await scope.ServiceProvider.GetRequiredService<Features.Calendar.RoomBooker>().ExtendAsync(ct);
        foreach (var (id, ex) in failed)
        {
            log.LogError(ex, "The rooms of series {Event} could not be booked further; the others were, this one again tomorrow", id);
        }

        if (added > 0)
        {
            log.LogInformation("Booked {Count} more times for the rooms of long series", added);
        }
    }

    /// <summary>Outlook "AutoArchive": for every user who turned it on, old read Inbox mail is archived.</summary>
    [DisableConcurrentExecution(timeoutInSeconds: 600)]
    [AutomaticRetry(Attempts = 2)]
    public async Task AutoArchiveAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var store = scope.ServiceProvider.GetRequiredService<PgMailStore>();
        var rows = await db.UserSettings.IgnoreQueryFilters().AsNoTracking()
            .Where(s => EF.Functions.JsonExists(s.Settings, "autoArchiveDays")).Select(s => new { s.UserId, s.Settings }).ToListAsync(ct);
        var total = 0;
        foreach (var row in rows)
        {
            if (Features.Me.MailSettings.Parse(row.Settings).AutoArchiveDays is not { } days)
            {
                continue;
            }

            var mailbox = await db.Mailboxes.IgnoreQueryFilters().AsNoTracking()
                .Where(m => m.OwnerKind == Domain.Mail.MailboxOwnerKind.User && m.OwnerId == row.UserId && m.DeletedAt == null)
                .Select(m => new { m.Id, m.TenantId }).FirstOrDefaultAsync(ct);
            if (mailbox is not null)
            {
                try
                {
                    total += await store.AutoArchiveAsync(mailbox.TenantId, mailbox.Id, days, 5000, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    log.LogError(ex, "AutoArchive of mailbox {Mailbox} failed; the others go on", mailbox.Id); // BUG-499
                }
            }
        }

        if (total > 0)
        {
            log.LogInformation("AutoArchive moved {Count} old read messages out of the Inbox", total);
        }
    }

    /// <summary>Deletes forever what stayed 30 days in Trash or Spam (PROMPT 6.5; legal holds are respected by the store).</summary>
    [DisableConcurrentExecution(timeoutInSeconds: 600)]
    [AutomaticRetry(Attempts = 2)]
    public async Task PurgeTrashAndSpamAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<PgMailStore>();
        var total = 0;
        int n;
        var failed = new Dictionary<Guid, Exception>();
        int failedBefore;
        do
        {
            failedBefore = failed.Count;
            n = await store.PurgeTrashAndSpamAsync(MailMaintenanceWorker.TrashRetention, 5000, failed, ct);
            total += n;
        }
        while ((n > 0 || failed.Count > failedBefore) && !ct.IsCancellationRequested);

        foreach (var (mailbox, ex) in failed)
        {
            log.LogError(ex, "Trash and Spam of mailbox {Mailbox} could not be emptied; the others were, this one again at the next run", mailbox); // BUG-525
        }

        if (total > 0)
        {
            log.LogInformation("Deleted {Count} messages kept over 30 days in Trash or Spam", total);
        }

        // The change log of labels, past what IMAP and the Trash/Spam purge read (BUG-324). After the purge: it reads ADDED rows.
        var pruned = 0;
        do
        {
            n = await store.PruneLabelChangesAsync(PgMailStore.ChangeRowAge, PgMailStore.RemovalAge, PgMailStore.KeptRemovals, 5000, ct);
            pruned += n;
        }
        while (n >= 5000 && !ct.IsCancellationRequested);

        if (pruned > 0)
        {
            log.LogInformation("Deleted {Count} label change rows past their use", pruned);
        }

        // Deleted calendar items, kept for a while (a REFRESH of a deleted meeting gets its cancellation), then gone (BUG-327).
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var calendar = 0;
        var before = DateTimeOffset.UtcNow - Features.Calendar.CalendarLimits.DeletedKept;
        do
        {
            n = (await db.Database.SqlQuery<int>($"""
                WITH gone AS (
                  DELETE FROM cal.events WHERE id IN (SELECT id FROM cal.events WHERE deleted_at < {before} LIMIT 1000) RETURNING id),
                bookings AS (DELETE FROM cal.room_bookings WHERE event_id IN (SELECT id FROM gone) RETURNING 1)
                SELECT count(*)::int AS value FROM gone
                """).ToListAsync(ct))[0];
            calendar += n;
        }
        while (n == 1000 && !ct.IsCancellationRequested);

        if (calendar > 0)
        {
            log.LogInformation("Deleted {Count} calendar items deleted over 90 days ago", calendar);
        }

        var rows = 0;
        foreach (var table in SoftDeletedTables)
        {
            do
            {
                // Group memberships of a contact or a group go with it.
                var member = table switch { "contact.contacts" => "contact_id", "contact.contact_groups" => "group_id", _ => null };
                var members = member is null ? "" : $"members AS (DELETE FROM contact.contact_group_members WHERE {member} IN (SELECT id FROM gone) RETURNING 1),";
                // Table names come from SoftDeletedTables only (constants), never from input.
                var sql = $"""
                    WITH gone AS (
                      DELETE FROM {table} WHERE id IN (SELECT id FROM {table} WHERE deleted_at < @before LIMIT 1000) RETURNING id),
                    {members}
                    done AS (SELECT count(*)::int AS value FROM gone)
                    SELECT value FROM done
                    """;
                n = (await db.Database.SqlQueryRaw<int>(sql, new Npgsql.NpgsqlParameter("before", before)).ToListAsync(ct))[0];
                rows += n;
            }
            while (n == 1000 && !ct.IsCancellationRequested);
        }

        if (rows > 0)
        {
            log.LogInformation("Deleted {Count} filters, lists, shares, groups and tasks deleted over 90 days ago", rows);
        }

        // History nothing reads (BUG-330): snoozes that ended (snoozing a conversation again ends the earlier one) and finished
        // filter and bulk jobs (their progress is read while they run). Each snooze or job added a row for good.
        var history = 0;
        var ended = DateTimeOffset.UtcNow - HistoryKept;
        foreach (var sql in new[]
                 {
                     "DELETE FROM mail.snoozes WHERE id IN (SELECT id FROM mail.snoozes WHERE status <> 'ACTIVE' AND coalesce(woken_at, created_at) < @before LIMIT 1000)",
                     "DELETE FROM mail.filter_jobs WHERE id IN (SELECT id FROM mail.filter_jobs WHERE finished_at < @before LIMIT 1000)",
                     "DELETE FROM mail.bulk_jobs WHERE id IN (SELECT id FROM mail.bulk_jobs WHERE finished_at < @before LIMIT 1000)",
                 })
        {
            do
            {
                n = await db.Database.ExecuteSqlRawAsync(sql, [new Npgsql.NpgsqlParameter("before", ended)], ct);
                history += n;
            }
            while (n == 1000 && !ct.IsCancellationRequested);
        }

        if (history > 0)
        {
            log.LogInformation("Deleted {Count} ended snoozes and finished jobs", history);
        }
    }

    /// <summary>How long ended snoozes and finished filter/bulk jobs stay (BUG-330).</summary>
    public static readonly TimeSpan HistoryKept = TimeSpan.FromDays(30);

    /// <summary>
    /// What people add and delete themselves, deleted by setting deleted_at: the bounds on each (MaxFilters, MaxShares, …) count
    /// the live rows only, so adding and deleting in a loop grew these tables without end (BUG-328). Nothing reads a deleted
    /// row of them (cloud migration takes a missing target as a deleted one); they go after <see cref="Features.Calendar.CalendarLimits.DeletedKept"/>.
    /// </summary>
    public static readonly string[] SoftDeletedTables =
    [
        "mail.filters", "mail.blocked_senders", "mail.safe_senders", "mail.forwarding", "contact.contacts", "contact.contact_groups",
        "contact.contact_shares", "cal.calendar_shares", "cal.calendar_feeds", "cal.tasks",
    ];

    /// <summary>S3 objects nothing refers to any more (docs/00 D34).</summary>
    [DisableConcurrentExecution(timeoutInSeconds: 600)]
    [AutomaticRetry(Attempts = 2)]
    public async Task CollectBlobsAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var blobs = scope.ServiceProvider.GetRequiredService<BlobStore>();
        while (await BlobRefs.CollectAsync(db, blobs, BlobRefs.Grace, 1000, log, ct) == 1000 && !ct.IsCancellationRequested)
        {
        }
    }

    /// <summary>
    /// Uploaded files past their expiry (compose attachments 2 days, large-file links 30 days + 1, mbox imports): their S3 chunks go.
    /// A file a live draft still names or an import not finished yet still reads is kept (docs/00 D40: "uploads expire").
    /// </summary>
    [DisableConcurrentExecution(timeoutInSeconds: 600)]
    [AutomaticRetry(Attempts = 2)]
    public async Task CollectUploadsAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var uploads = scope.ServiceProvider.GetRequiredService<UploadStore>();
        var (total, failed) = (0, 0);
        while (!ct.IsCancellationRequested)
        {
            var due = await db.Database.SqlQuery<ExpiredUpload>($"""
                SELECT u.id, u.tenant_id, u.chunks FROM mail.uploads u
                WHERE (u.deleted_at IS NOT NULL AND u.chunks > 0) OR (u.expires_at < now() AND u.deleted_at IS NULL
                  AND NOT EXISTS (SELECT 1 FROM mail.drafts d WHERE d.tenant_id = u.tenant_id AND d.user_id = u.user_id AND d.deleted_at IS NULL
                                  AND d.state -> 'attachments' @> jsonb_build_array(jsonb_build_object('uploadId', u.id::text)))
                  AND NOT EXISTS (SELECT 1 FROM migration.import_jobs j WHERE j.tenant_id = u.tenant_id AND j.upload_id = u.id
                                  AND j.status IN ('QUEUED', 'RUNNING')))
                ORDER BY u.expires_at, u.id LIMIT 200 OFFSET {failed}
                """).ToListAsync(ct);
            foreach (var u in due)
            {
                try
                {
                    await uploads.DeleteAsync(u.TenantId, u.Id, ct);
                    await db.Uploads.IgnoreQueryFilters().Where(x => x.Id == u.Id)
                        .ExecuteUpdateAsync(x => x.SetProperty(y => y.DeletedAt, y => y.DeletedAt ?? DateTimeOffset.UtcNow).SetProperty(y => y.Chunks, 0), ct);
                    total++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    failed++; // the others behind it go on; this one again at the next run (BUG-524)
                    log.LogError(ex, "Upload {Upload} could not be removed from storage", u.Id);
                }
            }

            if (due.Count < 200)
            {
                break;
            }
        }

        if (total > 0)
        {
            log.LogInformation("Deleted {Count} expired uploaded files", total);
        }
    }

    private sealed record ExpiredUpload(Guid Id, Guid TenantId, int Chunks);

    /// <summary>
    /// Sign-in rows past <see cref="LoginEventDays"/> and mail log rows past <see cref="MailLogDays"/> go, in batches (BUG-214: both grew for
    /// ever and kept people's addresses). The mail log goes tenant by tenant, along its (tenant_id, occurred_at) index.
    /// </summary>
    [DisableConcurrentExecution(timeoutInSeconds: 1800)]
    [AutomaticRetry(Attempts = 2)]
    public async Task PruneLogsAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var signIns = DateTimeOffset.UtcNow.AddDays(-LoginEventDays);
        var mail = DateTimeOffset.UtcNow.AddDays(-MailLogDays);
        long deleted = 0;
        int n;
        do
        {
            n = await db.Database.ExecuteSqlAsync($"""
                DELETE FROM identity.login_events WHERE id IN (SELECT id FROM identity.login_events WHERE occurred_at < {signIns} LIMIT 5000)
                """, ct);
            deleted += n;
        }
        while (n > 0 && !ct.IsCancellationRequested);

        // Greylisting: a triple that never came back within GreylistDays was not a mail server retrying.
        var unpassed = DateTimeOffset.UtcNow.AddDays(-GreylistDays);
        var stale = DateTimeOffset.UtcNow.AddDays(-GreylistPassedDays);
        do
        {
            n = await db.Database.ExecuteSqlAsync($"""
                DELETE FROM spam.greylist WHERE id IN (SELECT id FROM spam.greylist WHERE (passed_at IS NULL AND first_seen < {unpassed}) OR passed_at < {stale} LIMIT 5000)
                """, ct);
            deleted += n;
        }
        while (n > 0 && !ct.IsCancellationRequested);

        foreach (var tenant in await db.Tenants.IgnoreQueryFilters().AsNoTracking().Select(t => t.Id).ToListAsync(ct))
        {
            do
            {
                n = await db.Database.ExecuteSqlAsync($"""
                    DELETE FROM admin.mail_log WHERE id IN (SELECT id FROM admin.mail_log WHERE tenant_id = {tenant} AND occurred_at < {mail} LIMIT 5000)
                    """, ct);
                deleted += n;
            }
            while (n > 0 && !ct.IsCancellationRequested);
        }

        // The outbound queue says who every message went to and what the remote server answered: kept like the mail log, unless a
        // recipient is still waiting (BUG-217). Recipients go with their message (cascade); late reports find nothing and are logged.
        do
        {
            n = await db.Database.ExecuteSqlAsync($"""
                DELETE FROM mta.outbound_messages WHERE id IN (
                  SELECT o.id FROM mta.outbound_messages o WHERE o.created_at < {mail}
                    AND NOT EXISTS (SELECT 1 FROM mta.outbound_recipients r WHERE r.outbound_message_id = o.id AND r.status IN ('QUEUED', 'DEFERRED'))
                  LIMIT 1000)
                """, ct);
            deleted += n;
        }
        while (n > 0 && !ct.IsCancellationRequested);

        do
        {
            n = await db.Database.ExecuteSqlAsync($"""
                DELETE FROM mta.feedback_events WHERE id IN (SELECT id FROM mta.feedback_events WHERE received_at < {mail} LIMIT 5000)
                """, ct);
            deleted += n;
        }
        while (n > 0 && !ct.IsCancellationRequested);

        // Aggregate reports received about our domains: kept for a while, by arrival (BUG-228). Rows go with them (cascade).
        var reports = DateTimeOffset.UtcNow.AddDays(-BlueMail.Application.Features.Sending.AggregateReportProcessor.RetentionDays);
        do
        {
            n = await db.Database.ExecuteSqlAsync($"""
                DELETE FROM mta.aggregate_reports WHERE id IN (SELECT id FROM mta.aggregate_reports WHERE received_at < {reports} LIMIT 1000)
                """, ct);
            deleted += n;
        }
        while (n > 0 && !ct.IsCancellationRequested);

        var drafts = DateTimeOffset.UtcNow.AddDays(-FinishedDraftDays);
        do
        {
            n = await db.Database.ExecuteSqlAsync($"""
                DELETE FROM mail.drafts WHERE id IN (
                  SELECT d.id FROM mail.drafts d
                  WHERE d.deleted_at < {drafts}
                    AND NOT EXISTS (SELECT 1 FROM mail.outgoing o WHERE o.draft_id = d.id AND o.status IN ('UNDO_WINDOW', 'SCHEDULED', 'SUBMITTING'))
                  LIMIT 1000)
                """, ct);
            deleted += n;
        }
        while (n > 0 && !ct.IsCancellationRequested);

        // Which days each person used mail: the reports go back 180 days, "last active" needs only the latest day (BUG-235).
        var activity = DateOnly.FromDateTime(mail.UtcDateTime);
        do
        {
            n = await db.Database.ExecuteSqlAsync($"""
                DELETE FROM mail.user_activity_days WHERE ctid IN (
                  SELECT a.ctid FROM mail.user_activity_days a WHERE a.day < {activity}
                    AND EXISTS (SELECT 1 FROM mail.user_activity_days b WHERE b.user_id = a.user_id AND b.day > a.day)
                  LIMIT 5000)
                """, ct);
            deleted += n;
        }
        while (n > 0 && !ct.IsCancellationRequested);

        // Quarantine (BUG-260): mail nobody decided on is deleted after QuarantineDays, its content collected a week later (BlobRefs);
        // a decided row (a stranger's subject and address, the recipients) goes with the mail log.
        var undecided = DateTimeOffset.UtcNow.AddDays(-QuarantineDays);
        deleted += await db.Quarantine.IgnoreQueryFilters().Where(q => q.Status == BlueMail.Domain.Mail.QuarantineStatus.Held && q.CreatedAt < undecided)
            .ExecuteUpdateAsync(q => q.SetProperty(x => x.Status, BlueMail.Domain.Mail.QuarantineStatus.Deleted).SetProperty(x => x.DecidedAt, DateTimeOffset.UtcNow), ct);
        do
        {
            n = await db.Database.ExecuteSqlAsync($"""
                DELETE FROM admin.quarantine WHERE id IN (SELECT id FROM admin.quarantine WHERE status <> 'HELD' AND decided_at < {mail} LIMIT 1000)
                """, ct);
            deleted += n;
        }
        while (n > 0 && !ct.IsCancellationRequested);

        // Warnings and errors of the processes (BUG-259). Serilog's sink makes the table on its first write: none yet, nothing to do.
        if ((await db.Database.SqlQuery<bool>($"SELECT to_regclass('logs.app_logs') IS NOT NULL AS value").ToListAsync(ct))[0])
        {
            var appLogs = DateTimeOffset.UtcNow.AddDays(-AppLogDays);
            do
            {
                n = await db.Database.ExecuteSqlAsync($"""
                    DELETE FROM logs.app_logs WHERE ctid IN (SELECT ctid FROM logs.app_logs WHERE occurred_at < {appLogs} LIMIT 5000)
                    """, ct);
                deleted += n;
            }
            while (n > 0 && !ct.IsCancellationRequested);
        }

        // Expired confidential mail (recipients go with it, cascade) and shared large files (BUG-231).
        var links = DateTimeOffset.UtcNow.AddDays(-ExpiredLinkDays);
        do
        {
            n = await db.Database.ExecuteSqlAsync($"""
                DELETE FROM mail.confidential_messages WHERE id IN (SELECT id FROM mail.confidential_messages WHERE expires_at < {links} LIMIT 1000)
                """, ct);
            n += await db.Database.ExecuteSqlAsync($"""
                DELETE FROM mail.large_attachments WHERE id IN (SELECT id FROM mail.large_attachments WHERE expires_at < {links} LIMIT 1000)
                """, ct);
            deleted += n;
        }
        while (n > 0 && !ct.IsCancellationRequested);

        // Who got an auto reply: past VacationInterval a row changes nothing (the next mail is answered either way), it only keeps a
        // stranger's address (BUG-223).
        var replied = DateTimeOffset.UtcNow - Features.Rules.MailboxRules.VacationInterval;
        do
        {
            n = await db.Database.ExecuteSqlAsync($"""
                DELETE FROM mail.vacation_replies WHERE id IN (SELECT id FROM mail.vacation_replies WHERE last_replied_at < {replied} LIMIT 5000)
                """, ct);
            deleted += n;
        }
        while (n > 0 && !ct.IsCancellationRequested);

        // Meeting mail the person deleted for good: its row (UID, a guest's address) stayed after the message itself (BUG-337).
        do
        {
            n = await db.Database.ExecuteSqlAsync($"""
                DELETE FROM mail.invite_messages WHERE id IN (
                  SELECT im.id FROM mail.invite_messages im
                  JOIN mail.messages m ON m.tenant_id = im.tenant_id AND m.id = im.message_id
                  WHERE m.expunged_at IS NOT NULL LIMIT 5000)
                """, ct);
            deleted += n;
        }
        while (n > 0 && !ct.IsCancellationRequested);

        // Answers to invitations (also the away declines a stranger's invitations cause) were kept for ever (BUG-389): one goes
        // when it is older than InviteResponseDays and its invitation has left the mailbox.
        var answered = DateTimeOffset.UtcNow.AddDays(-InviteResponseDays);
        do
        {
            n = await db.Database.ExecuteSqlAsync($"""
                DELETE FROM mail.invite_responses WHERE id IN (
                  SELECT ir.id FROM mail.invite_responses ir
                  WHERE ir.responded_at < {answered} AND NOT EXISTS (
                    SELECT 1 FROM mail.invite_messages im WHERE im.mailbox_id = ir.mailbox_id AND im.uid = ir.uid)
                  LIMIT 5000)
                """, ct);
            deleted += n;
        }
        while (n > 0 && !ct.IsCancellationRequested);

        if (deleted > 0)
        {
            log.LogInformation("Deleted {Count} sign-in, mail log and outbound rows past their retention", deleted);
        }
    }

    /// <summary>DNS of every domain not checked for <see cref="DomainWatchWorker.Interval"/> (PROMPT 7.2).</summary>
    [DisableConcurrentExecution(timeoutInSeconds: 1800)]
    [AutomaticRetry(Attempts = 1)]
    public Task CheckDomainsAsync(CancellationToken ct) =>
        scopes.CreateScope().ServiceProvider.GetRequiredService<DomainWatchWorker>().RunOnceAsync(DateTimeOffset.UtcNow - DomainWatchWorker.Interval, ct);
}

public static class JobsRegistration
{
    public const string Schema = "hangfire";

    /// <summary>Hangfire storage for every API role (the dashboard reads it); the server only where jobs run.</summary>
    public static IServiceCollection AddBlueMailHangfire(this IServiceCollection services, string connectionString, bool runServer)
    {
        services.AddSingleton<PeriodicJobs>();
        services.AddHangfire(c => c
            .SetDataCompatibilityLevel(CompatibilityLevel.Version_180)
            .UseSimpleAssemblyNameTypeSerializer()
            .UseRecommendedSerializerSettings()
            .UsePostgreSqlStorage(o => o.UseNpgsqlConnection(connectionString), new PostgreSqlStorageOptions
            {
                SchemaName = Schema,
                PrepareSchemaIfNecessary = true,
                DistributedLockTimeout = TimeSpan.FromMinutes(10),
            }));
        if (runServer)
        {
            services.AddHangfireServer(o =>
            {
                o.WorkerCount = 2;
                o.ServerName = "bluemail-" + Environment.MachineName;
            });
        }

        return services;
    }

    /// <summary>The recurring jobs, registered (or updated) at start of a job-running process. Times are UTC.</summary>
    public static void RegisterRecurring(IRecurringJobManager jobs)
    {
        jobs.AddOrUpdate<PeriodicJobs>(PeriodicJobs.PurgeId, j => j.PurgeTrashAndSpamAsync(CancellationToken.None), "5 * * * *");
        jobs.AddOrUpdate<PeriodicJobs>(PeriodicJobs.BlobsId, j => j.CollectBlobsAsync(CancellationToken.None), "35 * * * *");
        jobs.AddOrUpdate<PeriodicJobs>(PeriodicJobs.UploadsId, j => j.CollectUploadsAsync(CancellationToken.None), "45 * * * *");
        jobs.AddOrUpdate<PeriodicJobs>(PeriodicJobs.LogsId, j => j.PruneLogsAsync(CancellationToken.None), "25 3 * * *");
        jobs.AddOrUpdate<PeriodicJobs>(PeriodicJobs.RoomsId, j => j.ExtendRoomBookingsAsync(CancellationToken.None), "40 3 * * *");
        jobs.AddOrUpdate<PeriodicJobs>(PeriodicJobs.AuditChainId, j => j.CheckAuditChainAsync(CancellationToken.None), "10 2 * * *");
        jobs.AddOrUpdate<PeriodicJobs>(PeriodicJobs.DomainsId, j => j.CheckDomainsAsync(CancellationToken.None), "*/30 * * * *");
        jobs.AddOrUpdate<PeriodicJobs>(PeriodicJobs.AutoArchiveId, j => j.AutoArchiveAsync(CancellationToken.None), "15 * * * *");
        jobs.AddOrUpdate<PeriodicJobs>(PeriodicJobs.BlueIdDirectoryId, j => j.SyncBlueIdDirectoryAsync(CancellationToken.None), "*/5 * * * *");
        jobs.AddOrUpdate<PeriodicJobs>(PeriodicJobs.BlueIdReturnsId, j => j.TellBlueIdReturnsAsync(CancellationToken.None), "2-59/5 * * * *");
    }
}
