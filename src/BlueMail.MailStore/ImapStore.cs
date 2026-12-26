using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BlueMail.MailStore;

/// <summary>A message as seen in one IMAP folder (label): its UID there, flags, size, date.</summary>
public sealed record ImapMessageRow(long Uid, Guid MessageId, long Modseq, bool Seen, bool Flagged, bool Answered, bool Forwarded, bool Draft, bool Deleted,
    string[] Keywords, DateTimeOffset ReceivedAt, long Size);

public sealed record ImapFolderStatus(long Messages, long Unseen, long UidNext, long UidValidity, long HighestModseq, long Size);

/// <summary>Reads for the IMAP server (Phase 11). Every write still goes through <see cref="ApplyAsync"/> / DeliverAsync.</summary>
public sealed partial class PgMailStore
{
    private const string RowColumns = """
        ml.imap_uid, m.id, greatest(m.modseq, ml.modseq), m.seen, m.flagged, m.answered, m.forwarded, m.draft, ml.imap_deleted, m.keywords, m.received_at, m.size
        """;

    private static ImapMessageRow ReadRow(NpgsqlDataReader rd) => new(rd.GetInt64(0), rd.GetGuid(1), rd.GetInt64(2), rd.GetBoolean(3), rd.GetBoolean(4),
        rd.GetBoolean(5), rd.GetBoolean(6), rd.GetBoolean(7), rd.GetBoolean(8), rd.GetFieldValue<string[]>(9), rd.GetFieldValue<DateTimeOffset>(10), rd.GetInt64(11));

    /// <summary>Every message of a folder, by UID: the state of a SELECT.</summary>
    public async Task<IReadOnlyList<ImapMessageRow>> ImapListAsync(MailboxAccess access, Guid labelId, CancellationToken ct = default) =>
        await ImapQueryAsync(access, labelId, null, ct);

    /// <summary>Current state of the given UIDs (after a change).</summary>
    public Task<IReadOnlyList<ImapMessageRow>> ImapRowsAsync(MailboxAccess access, Guid labelId, IReadOnlyCollection<long> uids, CancellationToken ct = default) =>
        ImapQueryAsync(access, labelId, uids, ct);

    private async Task<IReadOnlyList<ImapMessageRow>> ImapQueryAsync(MailboxAccess access, Guid labelId, IReadOnlyCollection<long>? uids, CancellationToken ct)
    {
        access.Require(MailboxRights.Read);
        var c = await OpenConnAsync(ct);
        await using var cmd = new NpgsqlCommand($"""
            SELECT {RowColumns}
            FROM mail.message_labels ml JOIN mail.messages m ON m.tenant_id = ml.tenant_id AND m.id = ml.message_id
            JOIN mail.labels l ON l.id = ml.label_id AND l.mailbox_id = @mb
            WHERE ml.tenant_id = @t AND ml.label_id = @l AND m.deleted_at IS NULL AND m.expunged_at IS NULL AND (@all OR ml.imap_uid = ANY(@uids))
            ORDER BY ml.imap_uid
            """, c);
        cmd.Parameters.AddWithValue("t", access.TenantId);
        cmd.Parameters.AddWithValue("mb", access.MailboxId);
        cmd.Parameters.AddWithValue("l", labelId);
        cmd.Parameters.AddWithValue("all", uids is null);
        cmd.Parameters.AddWithValue("uids", (uids ?? []).ToArray());
        var list = new List<ImapMessageRow>();
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            list.Add(ReadRow(rd));
        }

        return list;
    }

    /// <summary>Removals one answer reads at most; past it the caller names every UID not in the folder (BUG-324).</summary>
    public const int MaxVanished = 50_000;

    /// <summary>
    /// UIDs removed from a folder after <paramref name="sinceModseq"/> (QRESYNC VANISHED). Null when the history does not reach
    /// back that far (pruned, <see cref="PruneLabelChangesAsync"/>) or holds more than <see cref="MaxVanished"/>: the caller then
    /// names every UID below UIDNEXT that is not in the folder, which RFC 7162 3.2.5.1 allows (a client ignores UIDs it never
    /// had). Every change was read into memory before, and a client asking from modseq 1 read the folder's whole history.
    /// </summary>
    public async Task<IReadOnlyList<long>?> ImapVanishedAsync(MailboxAccess access, Guid labelId, long sinceModseq, CancellationToken ct = default)
    {
        access.Require(MailboxRights.Read);
        var c = await OpenConnAsync(ct);
        await using (var mark = new NpgsqlCommand("""
            SELECT coalesce(max(lc.modseq), 0) FROM mail.label_changes lc
            JOIN mail.labels l ON l.id = lc.label_id AND l.mailbox_id = @mb
            WHERE lc.tenant_id = @t AND lc.label_id = @l AND lc.change = 'PRUNED'
            """, c))
        {
            mark.Parameters.AddWithValue("t", access.TenantId);
            mark.Parameters.AddWithValue("mb", access.MailboxId);
            mark.Parameters.AddWithValue("l", labelId);
            if (sinceModseq < (long)(await mark.ExecuteScalarAsync(ct))!)
            {
                return null;
            }
        }

        await using var cmd = new NpgsqlCommand("""
            SELECT DISTINCT lc.imap_uid FROM mail.label_changes lc
            JOIN mail.labels l ON l.id = lc.label_id AND l.mailbox_id = @mb
            WHERE lc.tenant_id = @t AND lc.label_id = @l AND lc.change = 'REMOVED' AND lc.modseq > @since
            ORDER BY lc.imap_uid LIMIT @lim
            """, c);
        cmd.Parameters.AddWithValue("t", access.TenantId);
        cmd.Parameters.AddWithValue("mb", access.MailboxId);
        cmd.Parameters.AddWithValue("l", labelId);
        cmd.Parameters.AddWithValue("since", sinceModseq);
        cmd.Parameters.AddWithValue("lim", MaxVanished + 1);
        var list = new List<long>();
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            list.Add(rd.GetInt64(0));
        }

        return list.Count > MaxVanished ? null : list;
    }

    public async Task<long> HighestModseqAsync(MailboxAccess access, CancellationToken ct = default)
    {
        var c = await OpenConnAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT highest_modseq FROM mail.mailboxes WHERE id = @mb AND tenant_id = @t", c);
        cmd.Parameters.AddWithValue("mb", access.MailboxId);
        cmd.Parameters.AddWithValue("t", access.TenantId);
        return (long)(await cmd.ExecuteScalarAsync(ct))!;
    }

    /// <summary>STATUS (RFC 3501 6.3.10): counts computed from the rows, never stored (PROMPT 2.5).</summary>
    public async Task<ImapFolderStatus> ImapStatusAsync(MailboxAccess access, Guid labelId, CancellationToken ct = default)
    {
        access.Require(MailboxRights.Read);
        var c = await OpenConnAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT count(m.id), count(m.id) FILTER (WHERE NOT m.seen), l.uid_next, l.uid_validity, mb.highest_modseq, coalesce(sum(m.size), 0)
            FROM mail.labels l JOIN mail.mailboxes mb ON mb.id = l.mailbox_id
            LEFT JOIN mail.message_labels ml ON ml.tenant_id = l.tenant_id AND ml.label_id = l.id
            LEFT JOIN mail.messages m ON m.tenant_id = ml.tenant_id AND m.id = ml.message_id AND m.deleted_at IS NULL AND m.expunged_at IS NULL
            WHERE l.id = @l AND l.tenant_id = @t AND l.mailbox_id = @mb
            GROUP BY l.uid_next, l.uid_validity, mb.highest_modseq
            """, c);
        cmd.Parameters.AddWithValue("t", access.TenantId);
        cmd.Parameters.AddWithValue("mb", access.MailboxId);
        cmd.Parameters.AddWithValue("l", labelId);
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        if (!await rd.ReadAsync(ct))
        {
            throw new LabelNotFoundException();
        }

        return new ImapFolderStatus(rd.GetInt64(0), rd.GetInt64(1), rd.GetInt64(2), rd.GetInt64(3), rd.GetInt64(4), rd.GetInt64(5));
    }

    /// <summary>UIDs of messages in a folder (after COPY/MOVE/APPEND: COPYUID / APPENDUID).</summary>
    public async Task<IReadOnlyDictionary<Guid, long>> ImapUidsOfAsync(MailboxAccess access, Guid labelId, IReadOnlyCollection<Guid> messageIds, CancellationToken ct = default)
    {
        var c = await OpenConnAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT message_id, imap_uid FROM mail.message_labels WHERE tenant_id = @t AND label_id = @l AND message_id = ANY(@ids)", c);
        cmd.Parameters.AddWithValue("t", access.TenantId);
        cmd.Parameters.AddWithValue("l", labelId);
        cmd.Parameters.AddWithValue("ids", messageIds.ToArray());
        var map = new Dictionary<Guid, long>();
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            map[rd.GetGuid(0)] = rd.GetInt64(1);
        }

        return map;
    }

    /// <summary>The message with this Message-ID in a folder, if any (APPEND to Sent after SMTP submission: no duplicate).</summary>
    public async Task<Guid?> ImapFindByMessageIdAsync(MailboxAccess access, Guid labelId, string rfcMessageId, CancellationToken ct = default)
    {
        var c = await OpenConnAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT m.id FROM mail.messages m JOIN mail.message_labels ml ON ml.tenant_id = m.tenant_id AND ml.message_id = m.id AND ml.label_id = @l
            WHERE m.tenant_id = @t AND m.mailbox_id = @mb AND m.rfc_message_id = @rid AND m.deleted_at IS NULL AND m.expunged_at IS NULL LIMIT 1
            """, c);
        cmd.Parameters.AddWithValue("t", access.TenantId);
        cmd.Parameters.AddWithValue("mb", access.MailboxId);
        cmd.Parameters.AddWithValue("l", labelId);
        cmd.Parameters.AddWithValue("rid", rfcMessageId);
        return await cmd.ExecuteScalarAsync(ct) as Guid?;
    }

    /// <summary>
    /// A message in the folder that is the same sent mail under another Message-ID: Outlook gives the copy it APPENDs to
    /// Sent a new Message-ID after submitting the original over SMTP (docs/08 BUG-080). Same Date (to the second), sender,
    /// subject and To+Cc addresses, stored within the last hour.
    /// </summary>
    public async Task<Guid?> ImapFindSentTwinAsync(MailboxAccess access, Guid labelId, string? from, string? subject, DateTimeOffset sentAt,
        IReadOnlyCollection<string> recipients, CancellationToken ct = default)
    {
        var c = await OpenConnAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT m.id FROM mail.messages m JOIN mail.message_labels ml ON ml.tenant_id = m.tenant_id AND ml.message_id = m.id AND ml.label_id = @l
            WHERE m.tenant_id = @t AND m.mailbox_id = @mb AND m.deleted_at IS NULL AND m.expunged_at IS NULL
              AND m.created_at > now() - interval '1 hour' AND m.sent_at = @sent
              AND lower(coalesce(m.from_addr, '')) = @from AND coalesce(m.subject, '') = @subject
              AND (SELECT coalesce(array_agg(DISTINCT lower(e->>'address') ORDER BY lower(e->>'address')), '{}')
                   FROM jsonb_array_elements(m.to_addrs || m.cc_addrs) e) = @rcpt
            LIMIT 1
            """, c);
        cmd.Parameters.AddWithValue("t", access.TenantId);
        cmd.Parameters.AddWithValue("mb", access.MailboxId);
        cmd.Parameters.AddWithValue("l", labelId);
        cmd.Parameters.AddWithValue("sent", sentAt.ToUniversalTime());
        cmd.Parameters.AddWithValue("from", (from ?? "").ToLowerInvariant());
        cmd.Parameters.AddWithValue("subject", subject ?? "");
        cmd.Parameters.AddWithValue("rcpt", recipients.Select(r => r.ToLowerInvariant()).Distinct().Order(StringComparer.Ordinal).ToArray());
        return await cmd.ExecuteScalarAsync(ct) as Guid?;
    }

    /// <summary>Envelope fields for IMAP SEARCH (FROM, TO, CC, BCC, SUBJECT, SENT*), from the indexed columns.</summary>
    public async Task<IReadOnlyDictionary<Guid, ImapSearchMeta>> ImapMetaAsync(MailboxAccess access, IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
    {
        access.Require(MailboxRights.Read);
        var c = await OpenConnAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT id, coalesce(from_name, '') || ' <' || coalesce(from_addr, '') || '>', to_addrs::text, cc_addrs::text, bcc_addrs::text, coalesce(subject, ''), sent_at
            FROM mail.messages WHERE tenant_id = @t AND mailbox_id = @mb AND id = ANY(@ids)
            """, c);
        cmd.Parameters.AddWithValue("t", access.TenantId);
        cmd.Parameters.AddWithValue("mb", access.MailboxId);
        cmd.Parameters.AddWithValue("ids", ids.ToArray());
        var map = new Dictionary<Guid, ImapSearchMeta>();
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            map[rd.GetGuid(0)] = new ImapSearchMeta(rd.GetString(1), rd.GetString(2), rd.GetString(3), rd.GetString(4), rd.GetString(5),
                rd.IsDBNull(6) ? null : rd.GetFieldValue<DateTimeOffset>(6));
        }

        return map;
    }

    /// <summary>What THREAD links by (RFC 5256 4): Message-ID, In-Reply-To, References, decoded subject, the Date header.</summary>
    public async Task<IReadOnlyDictionary<Guid, ImapThreadMeta>> ImapThreadMetaAsync(MailboxAccess access, IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
    {
        access.Require(MailboxRights.Read);
        var c = await OpenConnAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT id, rfc_message_id, in_reply_to, "references", coalesce(subject, ''), sent_at
            FROM mail.messages WHERE tenant_id = @t AND mailbox_id = @mb AND id = ANY(@ids)
            """, c);
        cmd.Parameters.AddWithValue("t", access.TenantId);
        cmd.Parameters.AddWithValue("mb", access.MailboxId);
        cmd.Parameters.AddWithValue("ids", ids.ToArray());
        var map = new Dictionary<Guid, ImapThreadMeta>();
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            map[rd.GetGuid(0)] = new ImapThreadMeta(rd.IsDBNull(1) ? null : rd.GetString(1), rd.IsDBNull(2) ? null : rd.GetString(2),
                rd.IsDBNull(3) ? [] : rd.GetFieldValue<string[]>(3), rd.GetString(4), rd.IsDBNull(5) ? null : rd.GetFieldValue<DateTimeOffset>(5));
        }

        return map;
    }

    /// <summary>What SORT compares (RFC 5256 3, RFC 5957): decoded subject, the first From / To / Cc address and name, the Date header.</summary>
    public async Task<IReadOnlyDictionary<Guid, ImapSortMeta>> ImapSortMetaAsync(MailboxAccess access, IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
    {
        access.Require(MailboxRights.Read);
        var c = await OpenConnAsync(ct);
        await using var cmd = new NpgsqlCommand("""
            SELECT id, coalesce(subject, ''), from_addr, from_name, to_addrs->0->>'address', to_addrs->0->>'name', cc_addrs->0->>'address', sent_at, to_group, cc_group
            FROM mail.messages WHERE tenant_id = @t AND mailbox_id = @mb AND id = ANY(@ids)
            """, c);
        cmd.Parameters.AddWithValue("t", access.TenantId);
        cmd.Parameters.AddWithValue("mb", access.MailboxId);
        cmd.Parameters.AddWithValue("ids", ids.ToArray());
        var map = new Dictionary<Guid, ImapSortMeta>();
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            string? Text(int i) => rd.IsDBNull(i) ? null : rd.GetString(i);
            map[rd.GetGuid(0)] = new ImapSortMeta(rd.GetString(1), Text(2), Text(3), Text(4), Text(5), Text(6),
                rd.IsDBNull(7) ? null : rd.GetFieldValue<DateTimeOffset>(7), Text(8), Text(9));
        }

        return map;
    }

    /// <summary>Messages whose indexed text (subject, people, file names, body) contains all the words (SEARCH BODY / TEXT).</summary>
    public async Task<IReadOnlySet<Guid>> ImapTextMatchAsync(MailboxAccess access, IReadOnlyCollection<Guid> ids, string text, CancellationToken ct = default)
    {
        access.Require(MailboxRights.Read);
        // The words as the index has them: raw, a text without spaces was one long word that no index entry equals.
        var words = new List<string>();
        string Word(string w)
        {
            words.Add(w);
            return "@w" + (words.Count - 1);
        }

        var prepared = SearchText.Prepare(text);
        var indexed = string.IsNullOrWhiteSpace(prepared) ? "false" : "search_vector @@ " + Search.SearchSql.Query(prepared, phrase: false, Word);
        var c = await OpenConnAsync(ct);
        await using var cmd = new NpgsqlCommand($"""
            SELECT id FROM mail.messages WHERE tenant_id = @t AND mailbox_id = @mb AND id = ANY(@ids)
              AND ({indexed}
                   OR public.f_unaccent(lower(coalesce(subject, ''))) LIKE '%' || public.f_unaccent(lower(@q)) || '%')
            """, c);
        cmd.Parameters.AddWithValue("t", access.TenantId);
        cmd.Parameters.AddWithValue("mb", access.MailboxId);
        cmd.Parameters.AddWithValue("ids", ids.ToArray());
        cmd.Parameters.AddWithValue("q", text);
        for (var i = 0; i < words.Count; i++)
        {
            cmd.Parameters.AddWithValue("w" + i, words[i]);
        }

        var set = new HashSet<Guid>();
        await using var rd = await cmd.ExecuteReaderAsync(ct);
        while (await rd.ReadAsync(ct))
        {
            set.Add(rd.GetGuid(0));
        }

        return set;
    }

    public async Task SetSubscribedAsync(MailboxAccess access, Guid labelId, bool subscribed, CancellationToken ct = default)
    {
        access.Require(MailboxRights.Write);
        await db.Labels.IgnoreQueryFilters().Where(l => l.Id == labelId && l.MailboxId == access.MailboxId && l.TenantId == access.TenantId)
            .ExecuteUpdateAsync(l => l.SetProperty(x => x.ImapSubscribed, subscribed), ct);
    }

    /// <summary>Most names a mailbox keeps subscribed without a folder; past it, the oldest go first.</summary>
    public const int MaxOrphanSubscriptions = 1000;

    /// <summary>Subscribed names without a folder (RFC 3501 6.3.6), oldest first.</summary>
    public async Task<IReadOnlyList<string>> OrphanSubscriptionsAsync(MailboxAccess access, CancellationToken ct = default) =>
        await db.ImapSubscriptions.IgnoreQueryFilters().Where(s => s.MailboxId == access.MailboxId && s.TenantId == access.TenantId)
            .OrderBy(s => s.CreatedAt).ThenBy(s => s.Name).Select(s => s.Name).ToListAsync(ct);

    /// <summary>Keeps these names subscribed without a folder: deleted folders, or SUBSCRIBE of a name that has none (at most 1000, the oldest go).</summary>
    public async Task AddOrphanSubscriptionsAsync(MailboxAccess access, IEnumerable<string> names, CancellationToken ct = default)
    {
        access.Require(MailboxRights.Write);
        var now = DateTimeOffset.UtcNow;
        foreach (var name in names.Distinct(StringComparer.Ordinal))
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO mail.imap_subscriptions (tenant_id, mailbox_id, name, created_at) VALUES ({access.TenantId}, {access.MailboxId}, {name}, {now}) ON CONFLICT DO NOTHING", ct);
        }

        var excess = await db.ImapSubscriptions.IgnoreQueryFilters().Where(s => s.MailboxId == access.MailboxId && s.TenantId == access.TenantId)
            .OrderByDescending(s => s.CreatedAt).ThenByDescending(s => s.Name).Skip(MaxOrphanSubscriptions).Select(s => s.Name).ToListAsync(ct);
        if (excess.Count > 0)
        {
            await db.ImapSubscriptions.IgnoreQueryFilters().Where(s => s.MailboxId == access.MailboxId && s.TenantId == access.TenantId && excess.Contains(s.Name))
                .ExecuteDeleteAsync(ct);
        }
    }

    /// <summary>
    /// The URLAUTH (RFC 4467) key of a folder: a fresh random one is made when <paramref name="create"/> (GENURLAUTH); null when there
    /// is none (URLFETCH after RESETKEY: every URL signed with the old key is worthless).
    /// </summary>
    public async Task<byte[]?> ImapUrlKeyAsync(MailboxAccess access, Guid labelId, bool create, CancellationToken ct = default)
    {
        access.Require(MailboxRights.Read);
        if (create)
        {
            var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
            var now = DateTimeOffset.UtcNow;
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO mail.urlauth_keys (tenant_id, mailbox_id, label_id, key, created_at)
                SELECT {access.TenantId}, {access.MailboxId}, l.id, {key}, {now} FROM mail.labels l
                WHERE l.id = {labelId} AND l.tenant_id = {access.TenantId} AND l.mailbox_id = {access.MailboxId}
                ON CONFLICT DO NOTHING
                """, ct);
        }

        return await db.UrlAuthKeys.IgnoreQueryFilters()
            .Where(k => k.TenantId == access.TenantId && k.MailboxId == access.MailboxId && k.LabelId == labelId).Select(k => k.Key).FirstOrDefaultAsync(ct);
    }

    /// <summary>The person of the tenant whose address this is (the owner named in an IMAP URL), or null.</summary>
    public async Task<Guid?> ImapUserByEmailAsync(Guid tenantId, string email, CancellationToken ct = default)
    {
        var lower = email.ToLowerInvariant();
        return await db.Users.IgnoreQueryFilters().Where(u => u.TenantId == tenantId && u.PrimaryEmail.ToLower() == lower && u.DeletedAt == null)
            .Select(u => (Guid?)u.Id).FirstOrDefaultAsync(ct);
    }

    /// <summary>RESETKEY (RFC 4467 6.1): drops the URLAUTH key of one folder, or of every folder of the mailbox.</summary>
    public async Task ImapResetUrlKeysAsync(MailboxAccess access, Guid? labelId, CancellationToken ct = default)
    {
        access.Require(MailboxRights.Read);
        await db.UrlAuthKeys.IgnoreQueryFilters()
            .Where(k => k.TenantId == access.TenantId && k.MailboxId == access.MailboxId && (labelId == null || k.LabelId == labelId)).ExecuteDeleteAsync(ct);
    }

    /// <summary>Drops a subscribed name without a folder (UNSUBSCRIBE, or a folder of that name is created again); false if it was not there.</summary>
    public async Task<bool> RemoveOrphanSubscriptionAsync(MailboxAccess access, string name, CancellationToken ct = default)
    {
        access.Require(MailboxRights.Write);
        return await db.ImapSubscriptions.IgnoreQueryFilters().Where(s => s.MailboxId == access.MailboxId && s.TenantId == access.TenantId && s.Name == name)
            .ExecuteDeleteAsync(ct) > 0;
    }

    public async Task<IReadOnlySet<Guid>> UnsubscribedAsync(MailboxAccess access, CancellationToken ct = default) =>
        (await db.Labels.IgnoreQueryFilters().Where(l => l.MailboxId == access.MailboxId && l.TenantId == access.TenantId && !l.ImapSubscribed && l.DeletedAt == null)
            .Select(l => l.Id).ToListAsync(ct)).ToHashSet();
}

public sealed record ImapThreadMeta(string? MessageId, string? InReplyTo, IReadOnlyList<string> References, string Subject, DateTimeOffset? SentAt);

/// <param name="ToGroup">The group name when the first To item is a group: it is the sort key then (RFC 5256 3, RFC 5957).</param>
public sealed record ImapSortMeta(string Subject, string? FromAddr, string? FromName, string? ToAddr, string? ToName, string? CcAddr, DateTimeOffset? SentAt,
    string? ToGroup = null, string? CcGroup = null);

public sealed record ImapSearchMeta(string From, string To, string Cc, string Bcc, string Subject, DateTimeOffset? SentAt);
