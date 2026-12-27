using BlueMail.Domain.Mail;
using Npgsql;

namespace BlueMail.MailStore;

public sealed partial class PgMailStore
{
    /// <summary>
    /// Deletes forever what has been in Trash or Spam for longer than <paramref name="age"/> (PROMPT 6.5: 30 days),
    /// Held messages and those inside KEEP_MIN retention leave the user's view but stay for compliance (the expunge decides).
    /// Runs as the system, not as a user: it goes through the normal change path (modseq, label log, events).
    /// One batch; the caller repeats while messages went. A mailbox that fails is added to <paramref name="failed"/> and left out of the
    /// caller's next batches: it stopped the deletion for everybody, at every run (BUG-525).
    /// </summary>
    public async Task<int> PurgeTrashAndSpamAsync(TimeSpan age, int limit, IDictionary<Guid, Exception> failed, CancellationToken ct = default)
    {
        var c = await OpenConnAsync(ct);
        var candidates = new List<(Guid Tenant, Guid Mailbox, Guid Id)>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT m.tenant_id, m.mailbox_id, m.id
            FROM mail.message_labels ml
            JOIN mail.labels l ON l.id = ml.label_id AND l.system_key IN ('TRASH', 'SPAM')
            JOIN mail.messages m ON m.tenant_id = ml.tenant_id AND m.id = ml.message_id
            WHERE m.expunged_at IS NULL AND m.deleted_at IS NULL AND NOT (m.mailbox_id = ANY(@failed))
              AND (SELECT max(lc.occurred_at) FROM mail.label_changes lc
                   WHERE lc.tenant_id = ml.tenant_id AND lc.label_id = ml.label_id AND lc.imap_uid = ml.imap_uid AND lc.change = 'ADDED') < now() - @age
            LIMIT @lim
            """, c))
        {
            cmd.Parameters.AddWithValue("age", age);
            cmd.Parameters.AddWithValue("lim", limit);
            cmd.Parameters.AddWithValue("failed", failed.Keys.ToArray());
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
            {
                candidates.Add((rd.GetGuid(0), rd.GetGuid(1), rd.GetGuid(2)));
            }
        }

        var done = 0;
        foreach (var g in candidates.GroupBy(x => (x.Tenant, x.Mailbox)))
        {
            var system = new MailboxAccess(g.Key.Tenant, g.Key.Mailbox, Guid.Empty, MailboxRights.Owner);
            try
            {
                done += (await ApplyAsync(system, g.Select(x => x.Id).ToList(), new MessageChange { Expunge = true }, ct)).Messages;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failed[g.Key.Mailbox] = ex;
                db.ChangeTracker.Clear();
            }
        }

        return done;
    }

    /// <summary>
    /// Outlook "AutoArchive" for one mailbox: read Inbox messages received more than <paramref name="days"/> days ago that are
    /// not starred and not pinned leave the Inbox (archive), through the normal change path. Returns how many.
    /// </summary>
    public async Task<int> AutoArchiveAsync(Guid tenantId, Guid mailboxId, int days, int limit, CancellationToken ct = default)
    {
        var c = await OpenConnAsync(ct);
        var ids = new List<Guid>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT m.id
            FROM mail.message_labels ml
            JOIN mail.labels l ON l.id = ml.label_id AND l.system_key = 'INBOX'
            JOIN mail.messages m ON m.tenant_id = ml.tenant_id AND m.id = ml.message_id
            WHERE ml.tenant_id = @t AND l.mailbox_id = @mb AND m.mailbox_id = @mb
              AND m.expunged_at IS NULL AND m.deleted_at IS NULL AND m.seen AND NOT m.flagged AND NOT (m.keywords @> ARRAY[@pin]::text[])
              AND m.received_at < now() - make_interval(days => @days)
            ORDER BY m.received_at
            LIMIT @lim
            """, c))
        {
            cmd.Parameters.AddWithValue("t", tenantId);
            cmd.Parameters.AddWithValue("mb", mailboxId);
            cmd.Parameters.AddWithValue("pin", Pinning.Keyword);
            cmd.Parameters.AddWithValue("days", days);
            cmd.Parameters.AddWithValue("lim", limit);
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
            {
                ids.Add(rd.GetGuid(0));
            }
        }

        return ids.Count == 0 ? 0
            : (await ApplyAsync(SystemAccess(tenantId, mailboxId), ids, new MessageChange { RemoveSystem = [SystemLabels.Inbox] }, ct)).Messages;
    }

    /// <summary>
    /// Index ix_messages_kept, and the keep time asked once per mailbox: asked per message it took 4 s for 100 000 kept ones (BUG-1035).
    /// </summary>
    internal const string ReleasedSql = """
        WITH boxes AS MATERIALIZED (
          SELECT k.tenant_id, k.mailbox_id, now() - make_interval(days => compliance.f_keep_min_days(k.tenant_id, k.mailbox_id)) AS until
          FROM (SELECT DISTINCT tenant_id, mailbox_id FROM mail.messages
                WHERE deleted_at IS NOT NULL AND expunged_at IS NULL AND legal_hold_count = 0 AND NOT (mailbox_id = ANY(@failed))) k)
        SELECT m.tenant_id, m.mailbox_id, m.id FROM boxes b
        JOIN mail.messages m ON m.tenant_id = b.tenant_id AND m.mailbox_id = b.mailbox_id AND m.received_at < b.until
        WHERE m.deleted_at IS NOT NULL AND m.expunged_at IS NULL AND m.legal_hold_count = 0
        LIMIT @lim
        """;

    /// <summary>
    /// Removes for good what the user deleted earlier but a legal hold or KEEP_MIN retention kept, once neither applies
    /// any more (hold released, period over). Same condition as the expunge. Returns how many.
    /// </summary>
    /// <param name="failed">Mailboxes that failed, with why: the others go on, and a next call with the same map leaves them out.</param>
    public async Task<int> ExpungeReleasedAsync(int limit, IDictionary<Guid, Exception> failed, CancellationToken ct = default)
    {
        var c = await OpenConnAsync(ct);
        var due = new List<(Guid Tenant, Guid Mailbox, Guid Id)>();
        await using (var cmd = new NpgsqlCommand(ReleasedSql, c))
        {
            cmd.Parameters.AddWithValue("lim", limit);
            cmd.Parameters.AddWithValue("failed", failed.Keys.ToArray());
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
            {
                due.Add((rd.GetGuid(0), rd.GetGuid(1), rd.GetGuid(2)));
            }
        }

        var done = 0;
        foreach (var g in due.GroupBy(x => (x.Tenant, x.Mailbox)))
        {
            try
            {
                // The conditions again: a hold or a KEEP_MIN rule may have come since the rows were read.
                await using var cmd = new NpgsqlCommand("""
                    UPDATE mail.messages SET expunged_at = now(), updated_at = now()
                    WHERE tenant_id = @t AND id = ANY(@ids) AND deleted_at IS NOT NULL AND expunged_at IS NULL AND legal_hold_count = 0
                      AND received_at < now() - make_interval(days => compliance.f_keep_min_days(tenant_id, mailbox_id))
                    """, c);
                cmd.Parameters.AddWithValue("t", g.Key.Tenant);
                cmd.Parameters.AddWithValue("ids", g.Select(x => x.Id).ToArray());
                done += await cmd.ExecuteNonQueryAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                failed[g.Key.Mailbox] = ex;
                c = await OpenConnAsync(ct); // a timeout may have broken the connection
            }
        }

        return done;
    }

    /// <summary>Recomputes legal_hold_count of every message of the mailboxes from the active holds (docs/00 D22).</summary>
    public async Task<int> RecomputeHoldCountsAsync(Guid tenantId, IReadOnlyCollection<Guid> mailboxIds, CancellationToken ct = default)
    {
        if (mailboxIds.Count == 0)
        {
            return 0;
        }

        var c = await OpenConnAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT compliance.f_recompute_hold_counts(@t, @mb)", c) { CommandTimeout = 600 }; // a whole department's mail
        cmd.Parameters.AddWithValue("t", tenantId);
        cmd.Parameters.AddWithValue("mb", mailboxIds.ToArray());
        return (int)(await cmd.ExecuteScalarAsync(ct))!;
    }

    /// <summary>Access of the system to a mailbox, for background work on behalf of its owner (snooze wake-up).</summary>
    public static MailboxAccess SystemAccess(Guid tenantId, Guid mailboxId) => new(tenantId, mailboxId, Guid.Empty, MailboxRights.Owner);

    /// <summary>How long FLAGS rows, and ADDED rows nothing reads, stay in mail.label_changes (BUG-324).</summary>
    public static readonly TimeSpan ChangeRowAge = TimeSpan.FromHours(1);

    /// <summary>How long REMOVED rows stay, and how many of the newest a folder keeps at most (BUG-324).</summary>
    public static readonly TimeSpan RemovalAge = TimeSpan.FromDays(30);

    public const int KeptRemovals = 20_000;

    /// <summary>
    /// One batch of mail.label_changes past its use; the caller repeats while it returns <paramref name="batch"/>. The table had no
    /// end: every action writes a row per (label, UID) it touches, and a person marking 500 messages read and unread in a loop
    /// added millions of rows an hour to the shared database (BUG-324). What reads it: IMAP VANISHED (REMOVED rows) and the
    /// 30 days of Trash and Spam (the ADDED row of a message still there). FLAGS rows and other ADDED rows go after
    /// <paramref name="otherAge"/>; REMOVED rows after <paramref name="removalAge"/> or past the newest <paramref name="keptRemovals"/>
    /// of their folder, leaving a PRUNED mark at the highest modseq removed so IMAP knows its history stops there.
    /// </summary>
    public async Task<int> PruneLabelChangesAsync(TimeSpan otherAge, TimeSpan removalAge, int keptRemovals, int batch, CancellationToken ct = default)
    {
        var c = await OpenConnAsync(ct);
        var deleted = 0;
        await using (var cmd = new NpgsqlCommand("""
            DELETE FROM mail.label_changes WHERE id IN (
              SELECT lc.id FROM mail.label_changes lc JOIN mail.labels l ON l.id = lc.label_id
              WHERE lc.occurred_at < now() - @other
                AND (lc.change = 'FLAGS'
                     OR (lc.change = 'ADDED' AND (l.system_key IS NULL OR l.system_key NOT IN ('TRASH', 'SPAM')
                         OR NOT EXISTS (SELECT 1 FROM mail.message_labels ml
                                        WHERE ml.tenant_id = lc.tenant_id AND ml.label_id = lc.label_id AND ml.imap_uid = lc.imap_uid))))
              LIMIT @batch)
            """, c))
        {
            cmd.Parameters.AddWithValue("other", otherAge);
            cmd.Parameters.AddWithValue("batch", batch);
            deleted += await cmd.ExecuteNonQueryAsync(ct);
        }

        await using (var cmd = new NpgsqlCommand("""
            WITH old AS (
              SELECT id FROM mail.label_changes WHERE change = 'REMOVED' AND occurred_at < now() - @age
              UNION
              SELECT id FROM (
                SELECT lc.id, row_number() OVER (PARTITION BY lc.label_id ORDER BY lc.modseq DESC, lc.id DESC) AS n
                FROM mail.label_changes lc
                WHERE lc.change = 'REMOVED'
                  AND lc.label_id IN (SELECT label_id FROM mail.label_changes WHERE change = 'REMOVED' GROUP BY label_id HAVING count(*) > @kept)) r
              WHERE r.n > @kept),
            gone AS (
              DELETE FROM mail.label_changes WHERE id IN (SELECT id FROM old LIMIT @batch)
              RETURNING tenant_id, label_id, modseq),
            marks AS (
              INSERT INTO mail.label_changes (tenant_id, label_id, imap_uid, modseq, change, occurred_at)
              SELECT tenant_id, label_id, 0, max(modseq), 'PRUNED', now() FROM gone GROUP BY tenant_id, label_id
              RETURNING 1)
            SELECT count(*)::int FROM gone
            """, c))
        {
            cmd.Parameters.AddWithValue("age", removalAge);
            cmd.Parameters.AddWithValue("kept", keptRemovals);
            cmd.Parameters.AddWithValue("batch", batch);
            deleted += (int)(await cmd.ExecuteScalarAsync(ct))!;
        }

        // Only the highest mark of a label says anything.
        await using (var cmd = new NpgsqlCommand("""
            DELETE FROM mail.label_changes p WHERE p.change = 'PRUNED'
              AND EXISTS (SELECT 1 FROM mail.label_changes q WHERE q.label_id = p.label_id AND q.change = 'PRUNED' AND (q.modseq, q.id) > (p.modseq, p.id))
            """, c))
        {
            await cmd.ExecuteNonQueryAsync(ct);
        }

        return deleted;
    }
}
