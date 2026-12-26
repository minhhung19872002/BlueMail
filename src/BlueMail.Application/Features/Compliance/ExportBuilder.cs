using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueMail.Application.Features.Calendar;
using BlueMail.Application.Features.Contacts;
using BlueMail.Domain.Common;
using BlueMail.Domain.Compliance;
using BlueMail.Domain.Identity;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using BlueMail.Mime;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.Compliance;

/// <summary>
/// Writes export ZIP files (PROMPT 7.5, 7.7) to a local file: mbox per label (mboxrd, readable by Python's mailbox and
/// Thunderbird), contacts as vCard, settings as JSON, and for eDiscovery a manifest with the SHA-256 of every message.
/// </summary>
public sealed class ExportBuilder(BlueMailDbContext db, PgMailStore store, BlobStore blobs)
{
    /// <summary>Upper bound of messages in one eDiscovery export; the file says so when it is reached (INCOMPLETE.txt).</summary>
    public const int MaxEDiscoveryMessages = 200_000;

    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public sealed record Progress(Func<int, Task> Report);

    /// <summary>So many messages in a row that cannot be read are storage that is away, not damaged messages: the export fails.</summary>
    public const int MaxUnreadableInARow = 20;

    /// <summary>What the export lacks, for INCOMPLETE.txt; empty for a complete one.</summary>
    private readonly StringBuilder _missing = new();

    private int _unreadableInARow;

    public bool Incomplete => _missing.Length > 0;

    /// <summary>
    /// The message in a temporary file, or null when it cannot be read: one lost or damaged message made every export of its mailbox and its
    /// organisation fail, each time (BUG-520). It is named in INCOMPLETE.txt instead.
    /// </summary>
    private async Task<FileStream?> ReadAsync(Guid tenantId, byte[] sha, string place, Guid id, DateTimeOffset receivedAt, CancellationToken ct)
    {
        // A temporary file, not memory: imported messages go up to 150 MB, the worker has a few hundred (BUG-282).
        var raw = BlobStore.TempFile();
        try
        {
            await blobs.ReadAsync(tenantId, sha, raw, ct: ct);
            raw.Position = 0;
            _unreadableInARow = 0;
            return raw;
        }
        catch (Exception e)
        {
            await raw.DisposeAsync();
            if (!BlobStore.IsReadFailure(e) || ++_unreadableInARow >= MaxUnreadableInARow)
            {
                throw;
            }

            _missing.Append(CultureInfo.InvariantCulture, $"Not in this export, its content could not be read: {place}, received {receivedAt.UtcDateTime:u}, message {id}\r\n");
            return null;
        }
    }

    /// <summary>INCOMPLETE.txt, when something is missing. The last entry of the file.</summary>
    public Task FinishAsync(ZipArchive zip, CancellationToken ct) => Incomplete ? TextAsync(zip, "INCOMPLETE.txt", _missing.ToString(), ct) : Task.CompletedTask;

    public async Task UserDataAsync(ZipArchive zip, Guid tenantId, Guid userId, string prefix, Func<Task> tick, CancellationToken ct)
    {
        var mailbox = await db.Mailboxes.IgnoreQueryFilters().AsNoTracking()
            .Where(m => m.TenantId == tenantId && m.OwnerId == userId && m.DeletedAt == null).Select(m => (Guid?)m.Id).FirstOrDefaultAsync(ct);
        if (mailbox is { } mb)
        {
            await MailboxAsync(zip, tenantId, mb, prefix + "mail/", tick, ct);
            // The filters as BlueMail and Gmail import them, with the labels' names: settings.json has only our own ids of them (BUG-705).
            var owner = await db.Users.IgnoreQueryFilters().AsNoTracking().Where(u => u.Id == userId).Select(u => new { u.DisplayName, u.PrimaryEmail }).FirstAsync(ct);
            await TextAsync(zip, prefix + "filters.xml", Rules.GmailFilters.Export(await Rules.ExportFiltersHandler.PortableAsync(db, tenantId, mb, userId, ct),
                owner.DisplayName, owner.PrimaryEmail, DateTimeOffset.UtcNow), ct);
        }

        // Contacts (vCard 4.0) and settings: what the user set up, in formats other programs read.
        var contacts = await db.Contacts.IgnoreQueryFilters().AsNoTracking()
            .Where(c => c.TenantId == tenantId && c.UserId == userId && c.DeletedAt == null && !c.IsAutoSaved).OrderBy(c => EF.Functions.Collate(c.DisplayName, NameOrder.Collation)).ToListAsync(ct);
        var contactIds = contacts.Select(c => c.Id).ToList();
        var groupNames = (await db.ContactGroupMembers.IgnoreQueryFilters().AsNoTracking().Where(m => contactIds.Contains(m.ContactId))
                .Join(db.ContactGroups.IgnoreQueryFilters().Where(g => g.UserId == userId && g.DeletedAt == null), m => m.GroupId, g => g.Id, (m, g) => new { m.ContactId, g.Name })
                .ToListAsync(ct))
            .ToLookup(x => x.ContactId, x => x.Name);
        await using (var entry = zip.CreateEntry(prefix + "contacts.vcf", CompressionLevel.Optimal).Open())
        await using (var writer = new StreamWriter(entry, new UTF8Encoding(false), 65536))
        {
            await VCard.WriteAsync(writer, ContactExport.CardsAsync(contacts, groupNames, blobs, tenantId, ct), ct);
        }

        var user = await db.Users.IgnoreQueryFilters().AsNoTracking().FirstAsync(u => u.Id == userId, ct);
        await CalendarAsync(zip, tenantId, user, prefix, ct);
        var settings = await db.UserSettings.IgnoreQueryFilters().AsNoTracking().Where(s => s.UserId == userId).Select(s => s.Settings).FirstOrDefaultAsync(ct);
        var filters = await db.Filters.IgnoreQueryFilters().AsNoTracking().Where(f => f.UserId == userId && f.DeletedAt == null)
            .Select(f => new { f.Criteria, f.Actions, f.IsEnabled }).ToListAsync(ct);
        var signatures = await db.Signatures.IgnoreQueryFilters().AsNoTracking().Where(s => s.UserId == userId && s.DeletedAt == null)
            .Select(s => new { s.Name, s.Html }).ToListAsync(ct);
        var templates = await db.Templates.IgnoreQueryFilters().AsNoTracking().Where(t => t.UserId == userId && t.DeletedAt == null)
            .Select(t => new { t.Name, t.Subject, t.Html }).ToListAsync(ct);
        var blocked = await db.BlockedSenders.IgnoreQueryFilters().AsNoTracking().Where(b => b.UserId == userId && b.DeletedAt == null).Select(b => b.AddressOrDomain).ToListAsync(ct);
        var safe = await db.SafeSenders.IgnoreQueryFilters().AsNoTracking().Where(b => b.UserId == userId && b.DeletedAt == null).Select(b => b.AddressOrDomain).ToListAsync(ct);
        var forwarding = await db.ForwardingAddresses.IgnoreQueryFilters().AsNoTracking().Where(f => f.UserId == userId && f.DeletedAt == null)
            .Select(f => new { address = f.TargetEmail, verified = f.VerifiedAt != null, active = f.IsActive }).ToListAsync(ct);
        var autoReply = await db.Vacations.IgnoreQueryFilters().AsNoTracking().Where(v => v.UserId == userId)
            .Select(v => new { v.Enabled, v.StartAt, v.EndAt, v.Subject, v.Html, v.ExternalHtml }).FirstOrDefaultAsync(ct);
        await TextAsync(zip, prefix + "settings.json", JsonSerializer.Serialize(new
        {
            profile = new { email = user.PrimaryEmail, name = user.DisplayName, user.Locale, user.TimeZone },
            settings = settings is null ? (JsonElement?)null : JsonDocument.Parse(settings).RootElement,
            filters = filters.Select(f => new { criteria = f.Criteria, actions = JsonDocument.Parse(f.Actions).RootElement, enabled = f.IsEnabled }),
            signatures,
            templates,
            blockedSenders = blocked,
            safeSenders = safe,
            forwarding,
            autoReply,
        }, Pretty), ct);
    }

    /// <summary>The person's calendar as iCalendar, with private events (it is their own data), and their tasks as JSON (BUG-569).</summary>
    private async Task CalendarAsync(ZipArchive zip, Guid tenantId, User user, string prefix, CancellationToken ct)
    {
        await using (var entry = zip.CreateEntry(prefix + "calendar.ics", CompressionLevel.Optimal).Open())
        await using (var writer = new StreamWriter(entry, new UTF8Encoding(false), 65536))
        {
            var events = db.CalendarItems.IgnoreQueryFilters().AsNoTracking()
                .Where(e => e.TenantId == tenantId && e.UserId == user.Id && e.DeletedAt == null).OrderBy(e => e.StartAt).AsAsyncEnumerable()
                .Select(e => (Calendars.ToEvent(e, "PUBLISH", Calendars.People(e.Attendees)), CalendarLimits.Zone(e.TimeZone)));
            await ICalendar.WriteAsync(writer, user.PrimaryEmail, events, DateTimeOffset.UtcNow, ct);
        }

        var tasks = await db.Tasks.IgnoreQueryFilters().AsNoTracking().Where(t => t.TenantId == tenantId && t.UserId == user.Id && t.DeletedAt == null).OrderBy(t => t.CreatedAt)
            .Select(t => new { t.Title, t.Notes, t.StartDate, t.DueDate, t.Status, t.PercentComplete, t.Important, t.CompletedAt, t.ReminderAt, t.Recurrence, t.Category, t.Steps }).ToListAsync(ct);
        await TextAsync(zip, prefix + "tasks.json", JsonSerializer.Serialize(tasks.Select(t => new
        {
            title = t.Title, notes = t.Notes, startDate = t.StartDate, dueDate = t.DueDate, status = t.Status, percentComplete = t.PercentComplete, important = t.Important, completedAt = t.CompletedAt, reminderAt = t.ReminderAt,
            recurrence = t.Recurrence, category = t.Category, steps = JsonDocument.Parse(t.Steps).RootElement,
        }), Pretty), ct);
    }

    /// <summary>Labels without a file of their own; mail that has only these goes to Archive.mbox.</summary>
    private static readonly string[] NoFile = [.. SystemLabels.All.Where(k => k is SystemLabels.Snoozed or SystemLabels.Scheduled or SystemLabels.AllMail || k.StartsWith("CATEGORY_", StringComparison.Ordinal))];

    /// <summary>One mbox per label of the mailbox; mail in none of them (archived, snoozed) goes to "Archive.mbox".</summary>
    public async Task MailboxAsync(ZipArchive zip, Guid tenantId, Guid mailboxId, string prefix, Func<Task> tick, CancellationToken ct)
    {
        var access = PgMailStore.SystemAccess(tenantId, mailboxId);
        var labels = await store.GetLabelsAsync(access, ct);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var label in labels.Where(l => !NoFile.Contains(l.SystemKey)))
        {
            var ids = await (from ml in db.MessageLabels.IgnoreQueryFilters()
                             join m in db.Messages.IgnoreQueryFilters() on ml.MessageId equals m.Id
                             where ml.TenantId == tenantId && ml.LabelId == label.Id && m.ExpungedAt == null && m.DeletedAt == null
                             orderby m.ReceivedAt
                             select new Row(m.Id, m.BlobSha256, m.FromAddr, m.ReceivedAt, m.Seen, m.Flagged, m.Answered)).ToListAsync(ct);
            if (ids.Count == 0)
            {
                continue;
            }

            await MboxEntryAsync(zip, prefix + Unique(names, FileName(LabelPath(label, labels))) + ".mbox", tenantId, ids, tick, ct);
        }

        var archived = await (from m in db.Messages.IgnoreQueryFilters()
                              where m.TenantId == tenantId && m.MailboxId == mailboxId && m.ExpungedAt == null && m.DeletedAt == null
                                    && !(from ml in db.MessageLabels.IgnoreQueryFilters()
                                       join l in db.Labels.IgnoreQueryFilters() on ml.LabelId equals l.Id
                                       where ml.TenantId == tenantId && ml.MessageId == m.Id && (l.SystemKey == null || !NoFile.Contains(l.SystemKey)) // D51, BUG-568
                                       select ml).Any()
                              orderby m.ReceivedAt
                              select new Row(m.Id, m.BlobSha256, m.FromAddr, m.ReceivedAt, m.Seen, m.Flagged, m.Answered)).ToListAsync(ct);
        if (archived.Count > 0)
        {
            await MboxEntryAsync(zip, prefix + Unique(names, "Archive") + ".mbox", tenantId, archived, tick, ct);
        }
    }

    private sealed record Row(Guid Id, byte[] Sha, string? From, DateTimeOffset ReceivedAt, bool Seen, bool Flagged, bool Answered)
    {
        /// <summary>Read, starred and answered as mbox files carry them (Status, X-Status: mutt, Python's mailbox and our own import read them).
        /// Without them every message was unread, or every one read, where the file was opened (BUG-705).</summary>
        public byte[] StateHeaders => Encoding.ASCII.GetBytes("Status: " + (Seen ? "RO" : "O") + "\r\n"
            + (Flagged || Answered ? "X-Status: " + (Answered ? "A" : "") + (Flagged ? "F" : "") + "\r\n" : ""));
    }

    private async Task MboxEntryAsync(ZipArchive zip, string name, Guid tenantId, IReadOnlyList<Row> rows, Func<Task> tick, CancellationToken ct)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Fastest);
        await using var output = entry.Open();
        foreach (var r in rows)
        {
            await using var raw = await ReadAsync(tenantId, r.Sha, name, r.Id, r.ReceivedAt, ct);
            if (raw is not null)
            {
                await Mbox.WriteMessageAsync(output, r.From, r.ReceivedAt, raw, ct, r.StateHeaders);
            }

            await tick();
        }
    }

    /// <summary>
    /// eDiscovery: the messages found, per mailbox as mbox or one .eml each, and manifest.csv listing mailbox, ids, date,
    /// subject and the SHA-256 of the exported bytes. Returns how many messages were written.
    /// </summary>
    public async Task<int> EDiscoveryAsync(ZipArchive zip, DataExport export, IReadOnlyList<ComplianceHit> hits, bool more, Func<Task> tick, CancellationToken ct)
    {
        var mailboxes = await MailboxNamesAsync(export.TenantId, hits.Select(h => h.MailboxId).Distinct().ToList(), ct);
        var manifest = new StringBuilder("﻿mailbox,message_id,rfc_message_id,received_at,from,subject,hidden_from_user,file,sha256\r\n");
        var written = 0;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in hits.GroupBy(h => h.MailboxId))
        {
            var mailboxName = mailboxes.GetValueOrDefault(group.Key, group.Key.ToString());
            var ids = group.Select(h => h.MessageId).ToList();
            var rows = await db.Messages.IgnoreQueryFilters().AsNoTracking()
                .Where(m => m.TenantId == export.TenantId && ids.Contains(m.Id) && m.ExpungedAt == null)
                .Select(m => new { m.Id, m.BlobSha256, m.FromAddr, m.ReceivedAt, m.RfcMessageId, m.Subject }).ToListAsync(ct);
            var byId = rows.ToDictionary(r => r.Id);
            Stream? mbox = null;
            var file = "";
            if (export.Format == "MBOX")
            {
                file = Unique(names, FileName(mailboxName)) + ".mbox"; // the manifest names the file the message is in, also when two names are the same
                mbox = zip.CreateEntry(file, CompressionLevel.Fastest).Open();
            }

            try
            {
                foreach (var hit in group.OrderBy(h => h.ReceivedAt))
                {
                    if (!byId.TryGetValue(hit.MessageId, out var m))
                    {
                        continue;
                    }

                    await using var raw = await ReadAsync(export.TenantId, m.BlobSha256, mailboxName, m.Id, m.ReceivedAt, ct);
                    var sha = "";
                    if (raw is not null)
                    {
                        sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(raw, ct));
                        raw.Position = 0;
                    }

                    if (raw is null)
                    {
                        // In the manifest all the same, without a file.
                    }
                    else if (mbox is not null)
                    {
                        await Mbox.WriteMessageAsync(mbox, m.FromAddr, m.ReceivedAt, raw, ct);
                    }
                    else
                    {
                        file = FileName(mailboxName) + "/" + m.ReceivedAt.UtcDateTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + m.Id.ToString("N")[..12] + ".eml";
                        await using var eml = zip.CreateEntry(file, CompressionLevel.Fastest).Open();
                        await raw.CopyToAsync(eml, ct);
                    }

                    manifest.Append(string.Join(',', new[]
                    {
                        mailboxName, m.Id.ToString(), m.RfcMessageId ?? "", m.ReceivedAt.UtcDateTime.ToString("u", CultureInfo.InvariantCulture), m.FromAddr ?? "",
                        m.Subject ?? "", hit.HiddenFromUser ? "yes" : "no", raw is null ? "" : file, sha,
                    }.Select(Csv))).Append("\r\n");
                    written += raw is null ? 0 : 1;
                    await tick();
                }
            }
            finally
            {
                if (mbox is not null)
                {
                    await mbox.DisposeAsync();
                }
            }
        }

        await TextAsync(zip, "manifest.csv", manifest.ToString(), ct);
        if (more)
        {
            // Whoever relies on the export must not take the newest part for all of it (BUG-463).
            _missing.Append(CultureInfo.InvariantCulture,
                $"More messages match the query than one export holds. This file has the {hits.Count} newest, back to {hits[^1].ReceivedAt.UtcDateTime:u}.\r\nExport the older ones with a query for earlier dates.\r\n");
        }

        await FinishAsync(zip, ct);
        return written;
    }

    /// <summary>The whole tenant at the end of a contract: every user's data, shared mailboxes, users and domains lists.</summary>
    public async Task TenantAsync(ZipArchive zip, Guid tenantId, Func<Task> tick, CancellationToken ct)
    {
        var users = await db.Users.IgnoreQueryFilters().AsNoTracking().Where(u => u.TenantId == tenantId && u.DeletedAt == null).OrderBy(u => u.PrimaryEmail).ToListAsync(ct);
        var quotas = await db.Mailboxes.IgnoreQueryFilters().AsNoTracking()
            .Where(m => m.TenantId == tenantId && m.OwnerKind == MailboxOwnerKind.User && m.DeletedAt == null)
            .ToDictionaryAsync(m => m.OwnerId, m => m.QuotaBytes, ct);
        var csv = new StringBuilder("﻿email,name,status,admin,quota_bytes,created_at\r\n");
        foreach (var u in users)
        {
            csv.Append(string.Join(',', new[]
            {
                u.PrimaryEmail, u.DisplayName, u.Status.ToString(), u.IsTenantAdmin ? "yes" : "no",
                (quotas.TryGetValue(u.Id, out var quota) ? quota : 0).ToString(CultureInfo.InvariantCulture),
                u.CreatedAt.UtcDateTime.ToString("u", CultureInfo.InvariantCulture),
            }.Select(Csv))).Append("\r\n");
            await UserDataAsync(zip, tenantId, u.Id, "users/" + FileName(u.PrimaryEmail) + "/", tick, ct);
        }

        await TextAsync(zip, "users.csv", csv.ToString(), ct);
        var shared = await db.SharedMailboxes.IgnoreQueryFilters().AsNoTracking().Where(s => s.TenantId == tenantId && s.DeletedAt == null).ToListAsync(ct);
        foreach (var s in shared)
        {
            var mb = await db.Mailboxes.IgnoreQueryFilters().AsNoTracking().Where(m => m.TenantId == tenantId && m.OwnerId == s.Id && m.DeletedAt == null)
                .Select(m => (Guid?)m.Id).FirstOrDefaultAsync(ct);
            if (mb is { } id)
            {
                await MailboxAsync(zip, tenantId, id, "shared/" + FileName(s.Email) + "/", tick, ct);
            }
        }

        var domains = await db.Domains.IgnoreQueryFilters().AsNoTracking().Where(d => d.TenantId == tenantId && d.DeletedAt == null).Select(d => d.Domain).ToListAsync(ct);
        await TextAsync(zip, "domains.txt", string.Join("\n", domains) + "\n", ct);
    }

    private async Task<Dictionary<Guid, string>> MailboxNamesAsync(Guid tenantId, List<Guid> ids, CancellationToken ct)
    {
        var rows = await (from m in db.Mailboxes.IgnoreQueryFilters()
                          where m.TenantId == tenantId && ids.Contains(m.Id)
                          select new
                          {
                              m.Id,
                              Email = db.Users.IgnoreQueryFilters().Where(u => u.Id == m.OwnerId).Select(u => u.PrimaryEmail).FirstOrDefault()
                                      ?? db.SharedMailboxes.IgnoreQueryFilters().Where(s => s.Id == m.OwnerId).Select(s => s.Email).FirstOrDefault(),
                          }).ToListAsync(ct);
        return rows.ToDictionary(r => r.Id, r => r.Email ?? r.Id.ToString());
    }

    public static async Task TextAsync(ZipArchive zip, string name, string text, CancellationToken ct)
    {
        await using var s = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
        await s.WriteAsync(Encoding.UTF8.GetBytes(text), ct);
    }

    private static string LabelPath(LabelSummary l, IReadOnlyList<LabelSummary> all)
    {
        var parts = new List<string> { l.SystemKey ?? l.Name };
        var parent = l.ParentId;
        for (var guard = 0; parent is { } p && guard < 20; guard++)
        {
            var pl = all.FirstOrDefault(x => x.Id == p);
            if (pl is null)
            {
                break;
            }

            parts.Insert(0, pl.Name);
            parent = pl.ParentId;
        }

        return string.Join(" - ", parts);
    }

    /// <summary>A file name safe on Windows, macOS and Linux; Vietnamese letters kept.</summary>
    internal static string FileName(string name)
    {
        var bad = Path.GetInvalidFileNameChars().Concat(['/', '\\', ':', '*', '?', '"', '<', '>', '|']).ToHashSet();
        var s = new string(name.Select(c => bad.Contains(c) || char.IsControl(c) ? '_' : c).ToArray()).Trim().TrimEnd('.');
        return s.Length == 0 ? "_" : TextCut.At(s, 120);
    }

    private static string Unique(HashSet<string> used, string name)
    {
        var candidate = name;
        for (var i = 2; !used.Add(candidate); i++)
        {
            candidate = name + " (" + i.ToString(CultureInfo.InvariantCulture) + ")";
        }

        return candidate;
    }

    internal static string Csv(string v)
    {
        if (v.Length > 0 && v[0] is '=' or '+' or '-' or '@' or '\t' or '\r') // OWASP CSV injection: tab and CR start one too
        {
            v = "'" + v;
        }

        return "\"" + v.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }
}
