using BlueMail.Domain.Mail;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace BlueMail.MailStore;

/// <summary>
/// A change applied to a set of messages. Null flag = unchanged. Starred and Important are flags mirrored by the
/// STARRED / IMPORTANT system labels, so IMAP clients see them as folders (PROMPT phase 11).
/// </summary>
public sealed record MessageChange
{
    public bool? Seen { get; init; }
    public bool? Starred { get; init; }
    public bool? Important { get; init; }
    public IReadOnlyList<string> AddSystem { get; init; } = [];
    public IReadOnlyList<string> RemoveSystem { get; init; } = [];
    public IReadOnlyList<Guid> AddLabels { get; init; } = [];
    public IReadOnlyList<Guid> RemoveLabels { get; init; } = [];

    /// <summary>Delete forever: only for messages in Trash or Spam (the caller checks); removes them from every label.</summary>
    public bool Expunge { get; init; }

    // IMAP flags (RFC 3501 2.3.2): \Answered, $Forwarded, \Draft, keywords; \Deleted is per folder (label).
    public bool? Answered { get; init; }
    public bool? Forwarded { get; init; }
    public bool? Draft { get; init; }
    public IReadOnlyList<string> AddKeywords { get; init; } = [];
    public IReadOnlyList<string> RemoveKeywords { get; init; } = [];
    /// <summary>IMAP STORE FLAGS: <see cref="AddKeywords"/> are all the keywords from now on; the others go, also those the caller has not seen yet.</summary>
    public bool ReplaceKeywords { get; init; }
    public (Guid LabelId, bool Value)? DeletedIn { get; init; }

    /// <summary>
    /// IMAP EXPUNGE: only messages that are in this folder and marked \Deleted there when the change is made, not when the caller
    /// last looked. The others are left alone.
    /// </summary>
    public Guid? OnlyDeletedIn { get; init; }

    /// <summary>
    /// IMAP STORE UNCHANGEDSINCE (RFC 7162 3.1.3): only messages in this folder whose modseq is not above the value when the change is
    /// made; the others are left alone and named in <see cref="ChangeResult.Skipped"/>.
    /// </summary>
    public (Guid LabelId, long Modseq)? UnchangedSince { get; init; }
}

/// <param name="Skipped">With <see cref="MessageChange.UnchangedSince"/>: the messages it kept from changing.</param>
public sealed record ChangeResult(int Messages, long Modseq, IReadOnlyCollection<Guid>? Skipped = null);

public sealed class LabelNotFoundException() : Exception("Label not found in this mailbox.");

public sealed class LabelConflictException() : Exception("A label with this name already exists here.");

/// <summary>The mailbox has <see cref="PgMailStore.MaxLabels"/> labels, or the new one would nest deeper than <see cref="PgMailStore.MaxLabelDepth"/>.</summary>
public sealed class LabelLimitException() : Exception("This mailbox cannot have more labels, or labels nested this deep.");

public sealed partial class PgMailStore
{
    internal const string ExpungeSql = """
        UPDATE mail.messages SET deleted_at = coalesce(deleted_at, now()), modseq = @modseq, updated_at = now(),
            expunged_at = CASE WHEN legal_hold_count = 0
                                    AND received_at < now() - make_interval(days => compliance.f_keep_min_days(tenant_id, mailbox_id))
                               THEN now() END
        WHERE tenant_id = @t AND id = ANY(@ids) AND expunged_at IS NULL
        """;

    /// <summary>Messages of the given threads and/or ids that belong to the mailbox (others are silently dropped).</summary>
    public async Task<IReadOnlyList<Guid>> ResolveMessagesAsync(MailboxAccess access, IReadOnlyCollection<Guid> threadIds, IReadOnlyCollection<Guid> messageIds,
        CancellationToken ct = default)
    {
        access.Require(MailboxRights.Read);
        var threads = threadIds.ToList();
        var ids = messageIds.ToList();
        return await db.Messages.IgnoreQueryFilters().AsNoTracking()
            .Where(m => m.TenantId == access.TenantId && m.MailboxId == access.MailboxId && m.DeletedAt == null && m.ExpungedAt == null
                        && (threads.Contains(m.ThreadId) || ids.Contains(m.Id)))
            .Select(m => m.Id).ToListAsync(ct);
    }

    /// <summary>
    /// Applies a change atomically: one modseq for the whole operation, new IMAP UIDs for added labels, and a
    /// label_changes row per (label, UID) touched, so web sync and IMAP CONDSTORE/QRESYNC see the same history.
    /// </summary>
    public async Task<ChangeResult> ApplyAsync(MailboxAccess access, IReadOnlyCollection<Guid> messageIds, MessageChange change, CancellationToken ct = default)
    {
        access.Require(MailboxRights.Write);
        var ids = messageIds.Distinct().ToArray();
        if (ids.Length == 0)
        {
            return new ChangeResult(0, 0);
        }

        var add = new HashSet<Guid>(change.AddLabels);
        var remove = new HashSet<Guid>(change.RemoveLabels);
        var addKeys = change.AddSystem.ToList();
        var removeKeys = change.RemoveSystem.ToList();
        if (change.Starred is { } s)
        {
            (s ? addKeys : removeKeys).Add(SystemLabels.Starred);
        }

        if (change.Important is { } imp)
        {
            (imp ? addKeys : removeKeys).Add(SystemLabels.Important);
        }

        long modseq;
        int touched;
        Guid[] applied;
        var unscheduled = new List<Guid>();
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            var c = (NpgsqlConnection)db.Database.GetDbConnection();
            var t = (NpgsqlTransaction)tx.GetDbTransaction();
            modseq = await Scalar<long>(c, t, ct, "UPDATE mail.mailboxes SET highest_modseq = highest_modseq + 1 WHERE id = @mb AND tenant_id = @t RETURNING highest_modseq",
                ("mb", access.MailboxId), ("t", access.TenantId));

            // Label ids of this mailbox only: a label id of another mailbox is "not found", never applied.
            var labelRows = new List<(Guid Id, string? Key)>();
            await using (var cmd = new NpgsqlCommand("SELECT id, system_key FROM mail.labels WHERE tenant_id = @t AND mailbox_id = @mb AND deleted_at IS NULL", c, t))
            {
                cmd.Parameters.AddWithValue("t", access.TenantId);
                cmd.Parameters.AddWithValue("mb", access.MailboxId);
                await using var rd = await cmd.ExecuteReaderAsync(ct);
                while (await rd.ReadAsync(ct))
                {
                    labelRows.Add((rd.GetGuid(0), rd.IsDBNull(1) ? null : rd.GetString(1)));
                }
            }

            // Starred and Important named by their label (dragged onto it, a move in a mail program): the flag goes with it, or the
            // message is in the list of starred ones without a star (BUG-1023).
            bool? Named(string key) => labelRows.Any(l => l.Key == key && add.Contains(l.Id)) ? true : labelRows.Any(l => l.Key == key && remove.Contains(l.Id)) ? false : null;
            change = change with
            {
                Starred = change.Starred ?? Named(SystemLabels.Starred),
                Important = change.Important ?? Named(SystemLabels.Important),
            };

            var known = labelRows.Select(l => l.Id).ToHashSet();
            if (!add.Concat(remove).All(known.Contains))
            {
                throw new LabelNotFoundException();
            }

            add.UnionWith(labelRows.Where(l => l.Key is not null && addKeys.Contains(l.Key)).Select(l => l.Id));
            remove.UnionWith(labelRows.Where(l => l.Key is not null && removeKeys.Contains(l.Key)).Select(l => l.Id));
            remove.ExceptWith(add); // a label both added and removed (move onto itself) stays

            // Lock the rows (concurrent changes to the same messages are serialised; the mailbox row orders modseqs).
            var live = new List<Guid>();
            var stillDeleted = change.OnlyDeletedIn is null ? ""
                : "AND EXISTS (SELECT 1 FROM mail.message_labels ml WHERE ml.tenant_id = m.tenant_id AND ml.message_id = m.id AND ml.label_id = @only AND ml.imap_deleted)";
            var unchanged = change.UnchangedSince is null ? ""
                : "AND EXISTS (SELECT 1 FROM mail.message_labels ml WHERE ml.tenant_id = m.tenant_id AND ml.message_id = m.id AND ml.label_id = @since_l AND greatest(m.modseq, ml.modseq) <= @since)";
            await using (var cmd = new NpgsqlCommand($"""
                SELECT m.id FROM mail.messages m WHERE m.tenant_id = @t AND m.mailbox_id = @mb AND m.id = ANY(@ids) AND m.deleted_at IS NULL AND m.expunged_at IS NULL
                {stillDeleted} {unchanged}
                ORDER BY m.id FOR UPDATE
                """, c, t))
            {
                if (change.OnlyDeletedIn is { } only)
                {
                    cmd.Parameters.AddWithValue("only", only);
                }

                if (change.UnchangedSince is { } since)
                {
                    cmd.Parameters.AddWithValue("since_l", since.LabelId);
                    cmd.Parameters.AddWithValue("since", since.Modseq);
                }

                cmd.Parameters.AddWithValue("t", access.TenantId);
                cmd.Parameters.AddWithValue("mb", access.MailboxId);
                cmd.Parameters.AddWithValue("ids", ids);
                await using var rd = await cmd.ExecuteReaderAsync(ct);
                while (await rd.ReadAsync(ct))
                {
                    live.Add(rd.GetGuid(0));
                }
            }

            var target = live.ToArray();
            applied = target;
            var changedIds = new HashSet<Guid>();

            if (change.Expunge)
            {
                remove = known.ToHashSet();
                add.Clear();
            }

            // Deleted mail that waits for its time is not sent (BUG-627), whichever way it was deleted.
            if (change.Expunge || labelRows.Any(l => l.Key is SystemLabels.Trash or SystemLabels.Spam && add.Contains(l.Id)))
            {
                await using var cmd = new NpgsqlCommand("""
                    UPDATE mail.outgoing o SET status = 'CANCELLED', updated_at = now()
                    FROM mail.drafts d
                    WHERE o.tenant_id = @t AND o.mailbox_id = @mb AND o.status = 'SCHEDULED' AND d.id = o.draft_id AND d.message_id = ANY(@ids)
                    RETURNING d.message_id
                    """, c, t);
                cmd.Parameters.AddWithValue("t", access.TenantId);
                cmd.Parameters.AddWithValue("mb", access.MailboxId);
                cmd.Parameters.AddWithValue("ids", target);
                await using var rd = await cmd.ExecuteReaderAsync(ct);
                while (await rd.ReadAsync(ct))
                {
                    unscheduled.Add(rd.GetGuid(0));
                }
            }

            if (!change.Expunge && (change.Seen is not null || change.Starred is not null || change.Important is not null))
            {
                await using var cmd = new NpgsqlCommand("""
                    UPDATE mail.messages SET seen = coalesce(@seen, seen), flagged = coalesce(@flag, flagged), is_important = coalesce(@imp, is_important),
                        modseq = @modseq, updated_at = now()
                    WHERE tenant_id = @t AND id = ANY(@ids)
                      AND (seen IS DISTINCT FROM coalesce(@seen, seen) OR flagged IS DISTINCT FROM coalesce(@flag, flagged) OR is_important IS DISTINCT FROM coalesce(@imp, is_important))
                    RETURNING id
                    """, c, t);
                cmd.Parameters.Add(new NpgsqlParameter("seen", NpgsqlTypes.NpgsqlDbType.Boolean) { Value = (object?)change.Seen ?? DBNull.Value });
                cmd.Parameters.Add(new NpgsqlParameter("flag", NpgsqlTypes.NpgsqlDbType.Boolean) { Value = (object?)change.Starred ?? DBNull.Value });
                cmd.Parameters.Add(new NpgsqlParameter("imp", NpgsqlTypes.NpgsqlDbType.Boolean) { Value = (object?)change.Important ?? DBNull.Value });
                cmd.Parameters.AddWithValue("modseq", modseq);
                cmd.Parameters.AddWithValue("t", access.TenantId);
                cmd.Parameters.AddWithValue("ids", target);
                var flagged = new List<Guid>();
                await using (var rd = await cmd.ExecuteReaderAsync(ct))
                {
                    while (await rd.ReadAsync(ct))
                    {
                        flagged.Add(rd.GetGuid(0));
                    }
                }

                if (flagged.Count > 0)
                {
                    await Exec(c, t, ct, """
                        INSERT INTO mail.label_changes (tenant_id, label_id, imap_uid, modseq, change, occurred_at)
                        SELECT tenant_id, label_id, imap_uid, @modseq, 'FLAGS', now() FROM mail.message_labels WHERE tenant_id = @t AND message_id = ANY(@ids)
                        """, ("modseq", modseq), ("t", access.TenantId), ("ids", flagged.ToArray()));
                    await Exec(c, t, ct, "UPDATE mail.message_labels SET modseq = @modseq WHERE tenant_id = @t AND message_id = ANY(@ids)",
                        ("modseq", modseq), ("t", access.TenantId), ("ids", flagged.ToArray()));
                    changedIds.UnionWith(flagged);
                }
            }

            if (!change.Expunge && (change.Answered is not null || change.Forwarded is not null || change.Draft is not null
                                    || change.AddKeywords.Count > 0 || change.RemoveKeywords.Count > 0 || change.ReplaceKeywords))
            {
                await using var cmd = new NpgsqlCommand("""
                    WITH upd AS (
                        UPDATE mail.messages m SET answered = coalesce(@ans, answered), forwarded = coalesce(@fwd, forwarded), draft = coalesce(@dr, draft),
                            keywords = ARRAY(SELECT DISTINCT k FROM unnest(array_cat(CASE WHEN @all THEN NULL ELSE m.keywords END, @add)) k WHERE NOT k = ANY(@rem) ORDER BY k),
                            modseq = @modseq, updated_at = now()
                        WHERE tenant_id = @t AND id = ANY(@ids)
                          AND (answered IS DISTINCT FROM coalesce(@ans, answered) OR forwarded IS DISTINCT FROM coalesce(@fwd, forwarded)
                               OR draft IS DISTINCT FROM coalesce(@dr, draft)
                               OR keywords IS DISTINCT FROM ARRAY(SELECT DISTINCT k FROM unnest(array_cat(CASE WHEN @all THEN NULL ELSE m.keywords END, @add)) k WHERE NOT k = ANY(@rem) ORDER BY k))
                        RETURNING id)
                    SELECT id FROM upd
                    """, c, t);
                cmd.Parameters.Add(new NpgsqlParameter("ans", NpgsqlTypes.NpgsqlDbType.Boolean) { Value = (object?)change.Answered ?? DBNull.Value });
                cmd.Parameters.Add(new NpgsqlParameter("fwd", NpgsqlTypes.NpgsqlDbType.Boolean) { Value = (object?)change.Forwarded ?? DBNull.Value });
                cmd.Parameters.Add(new NpgsqlParameter("dr", NpgsqlTypes.NpgsqlDbType.Boolean) { Value = (object?)change.Draft ?? DBNull.Value });
                cmd.Parameters.AddWithValue("add", change.AddKeywords.ToArray());
                cmd.Parameters.AddWithValue("all", change.ReplaceKeywords);
                cmd.Parameters.AddWithValue("rem", change.RemoveKeywords.ToArray());
                cmd.Parameters.AddWithValue("modseq", modseq);
                cmd.Parameters.AddWithValue("t", access.TenantId);
                cmd.Parameters.AddWithValue("ids", target);
                var flagged = new List<Guid>();
                await using (var rd = await cmd.ExecuteReaderAsync(ct))
                {
                    while (await rd.ReadAsync(ct))
                    {
                        flagged.Add(rd.GetGuid(0));
                    }
                }

                if (flagged.Count > 0)
                {
                    await Exec(c, t, ct, """
                        INSERT INTO mail.label_changes (tenant_id, label_id, imap_uid, modseq, change, occurred_at)
                        SELECT tenant_id, label_id, imap_uid, @modseq, 'FLAGS', now() FROM mail.message_labels WHERE tenant_id = @t AND message_id = ANY(@ids)
                        """, ("modseq", modseq), ("t", access.TenantId), ("ids", flagged.ToArray()));
                    await Exec(c, t, ct, "UPDATE mail.message_labels SET modseq = @modseq WHERE tenant_id = @t AND message_id = ANY(@ids)",
                        ("modseq", modseq), ("t", access.TenantId), ("ids", flagged.ToArray()));
                    changedIds.UnionWith(flagged);
                }
            }

            if (!change.Expunge && change.DeletedIn is { } del)
            {
                await using var cmd = new NpgsqlCommand("""
                    WITH upd AS (
                        UPDATE mail.message_labels SET imap_deleted = @v, modseq = @modseq
                        WHERE tenant_id = @t AND label_id = @l AND message_id = ANY(@ids) AND imap_deleted <> @v
                        RETURNING message_id, imap_uid)
                    , logged AS (
                        INSERT INTO mail.label_changes (tenant_id, label_id, imap_uid, modseq, change, occurred_at)
                        SELECT @t, @l, imap_uid, @modseq, 'FLAGS', now() FROM upd)
                    SELECT message_id FROM upd
                    """, c, t);
                cmd.Parameters.AddWithValue("v", del.Value);
                cmd.Parameters.AddWithValue("modseq", modseq);
                cmd.Parameters.AddWithValue("t", access.TenantId);
                cmd.Parameters.AddWithValue("l", del.LabelId);
                cmd.Parameters.AddWithValue("ids", target);
                await using var rd = await cmd.ExecuteReaderAsync(ct);
                while (await rd.ReadAsync(ct))
                {
                    changedIds.Add(rd.GetGuid(0));
                }
            }

            if (remove.Count > 0)
            {
                await using var cmd = new NpgsqlCommand("""
                    WITH gone AS (
                        DELETE FROM mail.message_labels WHERE tenant_id = @t AND message_id = ANY(@ids) AND label_id = ANY(@labels)
                        RETURNING message_id, label_id, imap_uid)
                    , logged AS (
                        INSERT INTO mail.label_changes (tenant_id, label_id, imap_uid, modseq, change, occurred_at)
                        SELECT @t, label_id, imap_uid, @modseq, 'REMOVED', now() FROM gone)
                    SELECT DISTINCT message_id FROM gone
                    """, c, t);
                cmd.Parameters.AddWithValue("t", access.TenantId);
                cmd.Parameters.AddWithValue("ids", target);
                cmd.Parameters.AddWithValue("labels", remove.ToArray());
                cmd.Parameters.AddWithValue("modseq", modseq);
                await using var rd = await cmd.ExecuteReaderAsync(ct);
                while (await rd.ReadAsync(ct))
                {
                    changedIds.Add(rd.GetGuid(0));
                }
            }

            foreach (var label in add)
            {
                // Messages not yet in the label get consecutive new UIDs (RFC 3501: UIDs strictly ascending per folder).
                // Which are in it is asked in one go: as a join, PostgreSQL may compare every message with every one of a folder that just grew.
                var absent = target.ToHashSet();
                await using (var cmd = new NpgsqlCommand("SELECT message_id FROM mail.message_labels WHERE tenant_id = @t AND label_id = @l AND message_id = ANY(@ids)", c, t))
                {
                    cmd.Parameters.AddWithValue("ids", target);
                    cmd.Parameters.AddWithValue("t", access.TenantId);
                    cmd.Parameters.AddWithValue("l", label);
                    await using var rd = await cmd.ExecuteReaderAsync(ct);
                    while (await rd.ReadAsync(ct))
                    {
                        absent.Remove(rd.GetGuid(0));
                    }
                }

                // New UIDs follow the caller's order (IMAP COPY keeps the source order, RFC 3501 6.4.7).
                var missing = ids.Where(absent.Remove).ToList();

                if (missing.Count == 0)
                {
                    continue;
                }

                var first = await Scalar<long>(c, t, ct, "UPDATE mail.labels SET uid_next = uid_next + @n WHERE id = @l RETURNING uid_next - @n",
                    ("n", (long)missing.Count), ("l", label));
                await Exec(c, t, ct, """
                    WITH added AS (
                        INSERT INTO mail.message_labels (tenant_id, message_id, label_id, imap_uid, modseq)
                        SELECT @t, m.id, @l, @first + m.ord - 1, @modseq FROM unnest(@ids) WITH ORDINALITY AS m(id, ord)
                        RETURNING imap_uid)
                    INSERT INTO mail.label_changes (tenant_id, label_id, imap_uid, modseq, change, occurred_at)
                    SELECT @t, @l, imap_uid, @modseq, 'ADDED', now() FROM added
                    """, ("t", access.TenantId), ("l", label), ("first", first), ("modseq", modseq), ("ids", missing.ToArray()));
                changedIds.UnionWith(missing);
            }

            if (!change.Expunge && (add.Count > 0 || remove.Count > 0) && target.Length > 0)
            {
                changedIds.UnionWith(await SyncAllMailAsync(c, t, access, target, modseq, ct));
            }

            if (change.Expunge)
            {
                // Gone for the user in every case; really removed only when no legal hold covers it and KEEP_MIN retention
                // has passed - decided in this same statement (PROMPT 7.5). Hidden copies stay for compliance search.
                await Exec(c, t, ct, ExpungeSql, ("modseq", modseq), ("t", access.TenantId), ("ids", target));
                changedIds.UnionWith(target);
            }

            if (changedIds.Count > 0)
            {
                await Exec(c, t, ct, "UPDATE mail.messages SET modseq = @modseq, updated_at = now() WHERE tenant_id = @t AND id = ANY(@ids)",
                    ("modseq", modseq), ("t", access.TenantId), ("ids", changedIds.ToArray()));
            }

            touched = changedIds.Count;
            await tx.CommitAsync(ct);
        }

        if (touched > 0)
        {
            await events.PublishAsync(access.TenantId, access.MailboxId, modseq, "message.changed");
        }

        if (unscheduled.Count > 0 && !change.Expunge)
        {
            // A draft again, as after "cancel": that is what it is when it is restored.
            await ApplyAsync(access, unscheduled, new MessageChange { AddSystem = [SystemLabels.Drafts], RemoveSystem = [SystemLabels.Scheduled] }, ct);
        }

        return new ChangeResult(touched, modseq, change.UnchangedSince is null ? null : ids.Except(applied).ToHashSet());
    }

    /// <summary>
    /// Keeps All Mail (D51) exact for these messages after a label change: in it unless in Trash or Spam. Joining gets a new UID
    /// (as any label added), leaving is logged REMOVED; both under this change's modseq. Returns the messages it changed.
    /// </summary>
    private static async Task<IReadOnlyCollection<Guid>> SyncAllMailAsync(NpgsqlConnection c, NpgsqlTransaction t, MailboxAccess access, Guid[] ids, long modseq,
        CancellationToken ct)
    {
        var all = await Scalar<Guid?>(c, t, ct, "SELECT id FROM mail.labels WHERE tenant_id = @t AND mailbox_id = @mb AND system_key = 'ALL' AND deleted_at IS NULL",
            ("t", access.TenantId), ("mb", access.MailboxId));
        if (all is not { } label)
        {
            return [];
        }

        var changed = new HashSet<Guid>();
        await using (var cmd = new NpgsqlCommand("""
            WITH gone AS (
                DELETE FROM mail.message_labels ml WHERE ml.tenant_id = @t AND ml.label_id = @l AND ml.message_id = ANY(@ids)
                  AND EXISTS (SELECT 1 FROM mail.message_labels x JOIN mail.labels xl ON xl.id = x.label_id
                              WHERE x.tenant_id = @t AND x.message_id = ml.message_id AND xl.system_key IN ('TRASH', 'SPAM'))
                RETURNING message_id, imap_uid)
            , logged AS (
                INSERT INTO mail.label_changes (tenant_id, label_id, imap_uid, modseq, change, occurred_at)
                SELECT @t, @l, imap_uid, @modseq, 'REMOVED', now() FROM gone)
            SELECT message_id FROM gone
            """, c, t))
        {
            cmd.Parameters.AddWithValue("t", access.TenantId);
            cmd.Parameters.AddWithValue("l", label);
            cmd.Parameters.AddWithValue("ids", ids);
            cmd.Parameters.AddWithValue("modseq", modseq);
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
            {
                changed.Add(rd.GetGuid(0));
            }
        }

        var joining = new List<Guid>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT u.m FROM unnest(@ids) WITH ORDINALITY AS u(m, ord)
            WHERE NOT EXISTS (SELECT 1 FROM mail.message_labels ml WHERE ml.tenant_id = @t AND ml.message_id = u.m AND ml.label_id = @l)
              AND NOT EXISTS (SELECT 1 FROM mail.message_labels x JOIN mail.labels xl ON xl.id = x.label_id
                              WHERE x.tenant_id = @t AND x.message_id = u.m AND xl.system_key IN ('TRASH', 'SPAM'))
            ORDER BY u.ord
            """, c, t))
        {
            cmd.Parameters.AddWithValue("ids", ids);
            cmd.Parameters.AddWithValue("t", access.TenantId);
            cmd.Parameters.AddWithValue("l", label);
            await using var rd = await cmd.ExecuteReaderAsync(ct);
            while (await rd.ReadAsync(ct))
            {
                joining.Add(rd.GetGuid(0));
            }
        }

        if (joining.Count > 0)
        {
            var first = await Scalar<long>(c, t, ct, "UPDATE mail.labels SET uid_next = uid_next + @n WHERE id = @l RETURNING uid_next - @n",
                ("n", (long)joining.Count), ("l", label));
            await Exec(c, t, ct, """
                WITH added AS (
                    INSERT INTO mail.message_labels (tenant_id, message_id, label_id, imap_uid, modseq)
                    SELECT @t, m.id, @l, @first + m.ord - 1, @modseq FROM unnest(@ids) WITH ORDINALITY AS m(id, ord)
                    RETURNING imap_uid)
                INSERT INTO mail.label_changes (tenant_id, label_id, imap_uid, modseq, change, occurred_at)
                SELECT @t, @l, imap_uid, @modseq, 'ADDED', now() FROM added
                """, ("t", access.TenantId), ("l", label), ("first", first), ("modseq", modseq), ("ids", joining.ToArray()));
            changed.UnionWith(joining);
        }

        return changed;
    }

    public async Task SetThreadMutedAsync(MailboxAccess access, IReadOnlyCollection<Guid> threadIds, bool muted, CancellationToken ct = default)
    {
        access.Require(MailboxRights.Write);
        var ids = threadIds.ToList();
        var n = await db.Threads.IgnoreQueryFilters()
            .Where(t => t.TenantId == access.TenantId && t.MailboxId == access.MailboxId && ids.Contains(t.Id))
            .ExecuteUpdateAsync(t => t.SetProperty(x => x.Muted, muted).SetProperty(x => x.UpdatedAt, DateTimeOffset.UtcNow), ct);
        if (n > 0)
        {
            var modseq = await NextModseqAsync(access, ct);
            await events.PublishAsync(access.TenantId, access.MailboxId, modseq, "thread.changed");
        }
    }

    /// <summary>A new UIDVALIDITY for the mailbox: the clock, but always above every value used before (deleted labels too).</summary>
    private async Task<long> NextUidValidityAsync(MailboxAccess access, CancellationToken ct)
    {
        var used = await db.Labels.IgnoreQueryFilters().Where(l => l.MailboxId == access.MailboxId && l.TenantId == access.TenantId)
            .MaxAsync(l => (long?)l.UidValidity, ct) ?? 0;
        return Math.Max(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), used + 1);
    }

    /// <summary>Creates a user label (nested with "/" semantics through <paramref name="parentId"/>).</summary>
    /// <summary>User labels one mailbox may have (Gmail's number).</summary>
    public const int MaxLabels = 10_000;

    /// <summary>How deep user labels nest; IMAP folder paths are built this many levels up.</summary>
    public const int MaxLabelDepth = 32;

    /// <summary>
    /// User labels one mailbox makes in a day, deleted ones included (BUG-329). A deleted label stays (UIDVALIDITY must keep
    /// growing past it, and removing one costs a scan of every message_labels partition), and <see cref="MaxLabels"/> counts
    /// the live ones only: creating and deleting labels in a loop grew mail.labels without end.
    /// </summary>
    public const int MaxNewLabelsPerDay = 2000;

    public async Task<Guid> CreateLabelAsync(MailboxAccess access, string name, Guid? parentId, string? colorBg, string? colorText, CancellationToken ct = default)
    {
        access.Require(MailboxRights.Write);
        // The labels are counted and the new one added under the mailbox's lock: requests at once each counted the same
        // number (BUG-312). Within a caller's transaction the lock is taken in it.
        await using var own = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtextextended({0}, 0))", ["labels:" + access.MailboxId.ToString("N")], ct);
        if (parentId is { } p && !await db.Labels.IgnoreQueryFilters().AnyAsync(l => l.Id == p && l.MailboxId == access.MailboxId && l.TenantId == access.TenantId && l.DeletedAt == null, ct))
        {
            throw new LabelNotFoundException();
        }

        // Every IMAP command lists the labels and every web page loads them: their number is bounded (BUG-175).
        var tree = await db.Labels.IgnoreQueryFilters().AsNoTracking()
            .Where(l => l.TenantId == access.TenantId && l.MailboxId == access.MailboxId && l.SystemKey == null && l.DeletedAt == null)
            .Select(l => new { l.Id, l.ParentId }).ToListAsync(ct);
        var parents = tree.ToDictionary(l => l.Id, l => l.ParentId);
        var depth = 1;
        for (var at = parentId; at is { } a && depth <= MaxLabelDepth && parents.TryGetValue(a, out var up); at = up)
        {
            depth++;
        }

        if (tree.Count >= MaxLabels || depth > MaxLabelDepth)
        {
            throw new LabelLimitException();
        }

        var since = DateTimeOffset.UtcNow.AddDays(-1);
        if (await db.Labels.IgnoreQueryFilters().Where(l => l.MailboxId == access.MailboxId && l.SystemKey == null && l.CreatedAt > since)
                .OrderBy(l => l.CreatedAt).Take(MaxNewLabelsPerDay).CountAsync(ct) >= MaxNewLabelsPerDay)
        {
            throw new LabelLimitException();
        }

        var label = new Label
        {
            TenantId = access.TenantId, MailboxId = access.MailboxId, Name = name.Trim(), ParentId = parentId, ColorBg = colorBg, ColorText = colorText,
            UidValidity = await NextUidValidityAsync(access, ct), UidNext = 1,
        };
        db.Labels.Add(label);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.ChangeTracker.Clear();
            throw new LabelConflictException();
        }

        if (own is not null)
        {
            await own.CommitAsync(ct);
        }

        var modseq = await NextModseqAsync(access, ct);
        await events.PublishAsync(access.TenantId, access.MailboxId, modseq, "label.changed");
        return label.Id;
    }

    public async Task UpdateLabelAsync(MailboxAccess access, Guid labelId, string name, string? colorBg, string? colorText,
        LabelVisibility? showInList = null, bool? showInMessageList = null, CancellationToken ct = default)
    {
        access.Require(MailboxRights.Write);
        var label = await db.Labels.IgnoreQueryFilters()
            .FirstOrDefaultAsync(l => l.Id == labelId && l.MailboxId == access.MailboxId && l.TenantId == access.TenantId && l.DeletedAt == null && l.SystemKey == null, ct)
            ?? throw new LabelNotFoundException();
        label.Name = name.Trim();
        label.ColorBg = colorBg;
        label.ColorText = colorText;
        label.ShowInList = showInList ?? label.ShowInList;
        label.ShowInMessageList = showInMessageList ?? label.ShowInMessageList;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.ChangeTracker.Clear();
            throw new LabelConflictException();
        }

        var modseq = await NextModseqAsync(access, ct);
        await events.PublishAsync(access.TenantId, access.MailboxId, modseq, "label.changed");
    }

    /// <summary>Deletes a user label and its sub-labels; messages stay (they only lose the label).</summary>
    public async Task DeleteLabelAsync(MailboxAccess access, Guid labelId, CancellationToken ct = default)
    {
        access.Require(MailboxRights.Write);
        var all = await db.Labels.IgnoreQueryFilters().AsNoTracking()
            .Where(l => l.MailboxId == access.MailboxId && l.TenantId == access.TenantId && l.DeletedAt == null)
            .Select(l => new { l.Id, l.ParentId, l.SystemKey }).ToListAsync(ct);
        var root = all.FirstOrDefault(l => l.Id == labelId && l.SystemKey == null) ?? throw new LabelNotFoundException();
        var doomed = new HashSet<Guid> { root.Id };
        bool grew;
        do
        {
            grew = false;
            foreach (var l in all.Where(l => l.ParentId is { } p && doomed.Contains(p) && !doomed.Contains(l.Id)))
            {
                doomed.Add(l.Id);
                grew = true;
            }
        }
        while (grew);

        var members = await db.MessageLabels.IgnoreQueryFilters().AsNoTracking()
            .Where(ml => ml.TenantId == access.TenantId && doomed.Contains(ml.LabelId)).Select(ml => ml.MessageId).Distinct().ToListAsync(ct);
        if (members.Count > 0)
        {
            await ApplyAsync(access, members, new MessageChange { RemoveLabels = doomed.ToList() }, ct);
        }

        var now = DateTimeOffset.UtcNow;
        await db.Labels.IgnoreQueryFilters().Where(l => doomed.Contains(l.Id))
            .ExecuteUpdateAsync(l => l.SetProperty(x => x.DeletedAt, now), ct);
        var modseq = await NextModseqAsync(access, ct);
        await events.PublishAsync(access.TenantId, access.MailboxId, modseq, "label.changed");
    }

    public Task<bool> IsImageSenderTrustedAsync(MailboxAccess access, string address, CancellationToken ct = default)
    {
        access.Require(MailboxRights.Read);
        var a = address.ToLowerInvariant();
        return db.TrustedImageSenders.IgnoreQueryFilters().AnyAsync(x => x.TenantId == access.TenantId && x.MailboxId == access.MailboxId && x.Address == a && x.DeletedAt == null, ct);
    }

    /// <summary>Senders whose outside images a mailbox always shows; a new one past this forgets the oldest (BUG-370).</summary>
    public const int MaxTrustedImageSenders = 2000;

    public async Task TrustImageSenderAsync(MailboxAccess access, string address, CancellationToken ct = default)
    {
        access.Require(MailboxRights.Write);
        if (await IsImageSenderTrustedAsync(access, address, ct))
        {
            return;
        }

        var rows = db.TrustedImageSenders.IgnoreQueryFilters().Where(x => x.TenantId == access.TenantId && x.MailboxId == access.MailboxId);
        var extra = await rows.CountAsync(ct) - (MaxTrustedImageSenders - 1);
        if (extra > 0)
        {
            await rows.OrderBy(x => x.CreatedAt).Take(extra).ExecuteDeleteAsync(ct);
        }

        db.TrustedImageSenders.Add(new TrustedImageSender { TenantId = access.TenantId, MailboxId = access.MailboxId, Address = address.ToLowerInvariant() });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.ChangeTracker.Clear(); // a parallel request trusted the same sender
        }
    }

    public async Task<IReadOnlyList<Guid>> GetMessagesThreadsAsync(MailboxAccess access, IReadOnlyCollection<Guid> messageIds, CancellationToken ct = default)
    {
        access.Require(MailboxRights.Read);
        var ids = messageIds.ToList();
        return await db.Messages.IgnoreQueryFilters().AsNoTracking()
            .Where(m => m.TenantId == access.TenantId && m.MailboxId == access.MailboxId && ids.Contains(m.Id))
            .Select(m => m.ThreadId).Distinct().ToListAsync(ct);
    }

    /// <summary>True when every given message is in Trash or Spam (the precondition of delete forever).</summary>
    public async Task<bool> InTrashOrSpamAsync(MailboxAccess access, IReadOnlyCollection<Guid> messageIds, CancellationToken ct = default)
    {
        access.Require(MailboxRights.Read);
        var ids = messageIds.Distinct().ToList();
        return ids.Count > 0 && (await InSystemLabelsAsync(access, ids, [SystemLabels.Trash, SystemLabels.Spam], ct)).Count == ids.Count;
    }

    public Task<bool> IsTrashOrSpamAsync(MailboxAccess access, Guid labelId, CancellationToken ct = default) =>
        db.Labels.IgnoreQueryFilters().AsNoTracking().AnyAsync(l => l.TenantId == access.TenantId && l.MailboxId == access.MailboxId && l.Id == labelId
            && (l.SystemKey == SystemLabels.Trash || l.SystemKey == SystemLabels.Spam), ct);

    /// <summary>Those of the messages that have one of the system labels, in their order.</summary>
    public async Task<IReadOnlyList<Guid>> InSystemLabelsAsync(MailboxAccess access, IReadOnlyCollection<Guid> messageIds, IReadOnlyCollection<string> systemKeys,
        CancellationToken ct = default)
    {
        access.Require(MailboxRights.Read);
        var ids = messageIds.ToList();
        var keys = systemKeys.ToList();
        var bins = await db.Labels.IgnoreQueryFilters().AsNoTracking()
            .Where(l => l.TenantId == access.TenantId && l.MailboxId == access.MailboxId && l.SystemKey != null && keys.Contains(l.SystemKey))
            .Select(l => l.Id).ToListAsync(ct);
        var found = await db.MessageLabels.IgnoreQueryFilters().AsNoTracking()
            .Where(ml => ml.TenantId == access.TenantId && ids.Contains(ml.MessageId) && bins.Contains(ml.LabelId))
            .Select(ml => ml.MessageId).Distinct().ToHashSetAsync(ct);
        return ids.Where(found.Contains).ToList();
    }

    /// <summary>
    /// Sets \Answered or $Forwarded after a reply/forward was sent: a flag change like any other, with a new modseq
    /// and FLAGS rows in label_changes so IMAP clients see it (RFC 7162).
    /// </summary>
    public async Task MarkRepliedAsync(MailboxAccess access, Guid messageId, bool forwarded, CancellationToken ct = default)
    {
        access.Require(MailboxRights.Write);
        long modseq;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            var c = (NpgsqlConnection)db.Database.GetDbConnection();
            var t = (NpgsqlTransaction)tx.GetDbTransaction();
            modseq = await Scalar<long>(c, t, ct, "UPDATE mail.mailboxes SET highest_modseq = highest_modseq + 1 WHERE id = @mb AND tenant_id = @t RETURNING highest_modseq",
                ("mb", access.MailboxId), ("t", access.TenantId));
            var column = forwarded ? "forwarded" : "answered";
            var n = await Scalar<long>(c, t, ct,
                $"WITH u AS (UPDATE mail.messages SET {column} = true, modseq = @modseq, updated_at = now() " +
                $"WHERE tenant_id = @t AND mailbox_id = @mb AND id = @m AND NOT {column} RETURNING id) SELECT count(*) FROM u",
                ("modseq", modseq), ("t", access.TenantId), ("mb", access.MailboxId), ("m", messageId));
            if (n == 0)
            {
                await tx.RollbackAsync(ct);
                return;
            }

            await Exec(c, t, ct,
                "INSERT INTO mail.label_changes (tenant_id, label_id, imap_uid, modseq, change, occurred_at) " +
                "SELECT tenant_id, label_id, imap_uid, @modseq, 'FLAGS', now() FROM mail.message_labels WHERE tenant_id = @t AND message_id = @m",
                ("modseq", modseq), ("t", access.TenantId), ("m", messageId));
            await Exec(c, t, ct, "UPDATE mail.message_labels SET modseq = @modseq WHERE tenant_id = @t AND message_id = @m",
                ("modseq", modseq), ("t", access.TenantId), ("m", messageId));
            await tx.CommitAsync(ct);
        }

        await events.PublishAsync(access.TenantId, access.MailboxId, modseq, "message.changed");
    }

    /// <summary>
    /// Claims one due send for submission (UNDO_WINDOW/SCHEDULED past send_at, or SUBMITTING whose lease expired):
    /// one conditional UPDATE with SKIP LOCKED, so two dispatchers never take the same send.
    /// </summary>
    public async Task<Guid?> ClaimDueSendAsync(TimeSpan lease, CancellationToken ct = default)
    {
        var seconds = lease.TotalSeconds;
        var claimed = await db.Database.SqlQuery<Guid>($"""
            UPDATE mail.outgoing SET status = 'SUBMITTING', attempts = attempts + 1, claimed_at = now(), updated_at = now()
            WHERE id = (
                SELECT id FROM mail.outgoing
                WHERE deleted_at IS NULL AND (
                      (status IN ('UNDO_WINDOW', 'SCHEDULED') AND send_at <= now())
                   OR (status = 'SUBMITTING' AND claimed_at < now() - make_interval(secs => {seconds})))
                ORDER BY send_at
                LIMIT 1
                FOR UPDATE SKIP LOCKED)
            RETURNING id AS "Value"
            """).ToListAsync(ct);
        return claimed.Count == 0 ? null : claimed[0];
    }
}
