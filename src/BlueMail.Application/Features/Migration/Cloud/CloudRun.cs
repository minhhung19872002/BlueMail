using System.Text;
using System.Text.Json;
using BlueMail.Application.Common;
using BlueMail.Application.Features.Calendar;
using BlueMail.Application.Features.Contacts;
using BlueMail.Application.Features.Mail;
using BlueMail.Application.Features.Migration.Cloud;
using BlueMail.Application.Features.Rules;
using BlueMail.Domain.Calendar;
using BlueMail.Domain.Common;
using BlueMail.Domain.Contacts;
using BlueMail.Domain.Mail;
using BlueMail.Domain.Migration;
using BlueMail.Infrastructure.Persistence;
using BlueMail.Infrastructure.Security;
using BlueMail.MailStore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BlueMail.Application.Features.Migration;

/// <summary>Counts of one workload of a cloud migration job.</summary>
public sealed class WorkloadCounts
{
    public int Imported { get; set; }
    public int Updated { get; set; }
    public int Skipped { get; set; }
    public int Failed { get; set; }

    /// <summary>Why the whole workload could not be read (migration_access_denied, signatures_not_available), else null.</summary>
    public string? Error { get; set; }
}

/// <summary>Something the source has that BlueMail did not take, with the reason (a rule condition, a forward, a recurrence).</summary>
public sealed record UnmappedItem(string Workload, string Item, string Reason);

public sealed class CloudReport
{
    public const int MaxUnmapped = 500;

    public Dictionary<string, WorkloadCounts> Workloads { get; set; } = [];
    public List<UnmappedItem> Unmapped { get; set; } = [];
    public int UnmappedTotal { get; set; }

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static CloudReport Parse(string? json)
    {
        try
        {
            return string.IsNullOrWhiteSpace(json) || json == "{}" ? new CloudReport() : JsonSerializer.Deserialize<CloudReport>(json, Json) ?? new CloudReport();
        }
        catch (JsonException)
        {
            return new CloudReport();
        }
    }
}

/// <summary>
/// The cloud part of an import job (docs/00 D45): reads one person at Microsoft 365 or Google Workspace and writes mail
/// through the importer (IMailStore, dedup by source id, content and Message-ID), events, contacts, filters and
/// signatures by source id (<see cref="MigratedItem"/>): a later run updates what changed and skips the rest.
/// </summary>
internal sealed partial class ImportRun
{
    public static readonly string[] AllWorkloads = ["MAIL", "CALENDAR", "CONTACTS", "RULES", "SIGNATURES"];

    private CloudReport? _report;

    private string ReportJson() => _report is null ? job.Report : JsonSerializer.Serialize(_report, CloudReport.Json);

    private WorkloadCounts Counts(string workload) => (_report ??= new CloudReport()).Workloads.TryGetValue(workload, out var c) ? c : _report.Workloads[workload] = new WorkloadCounts();

    private void Unmapped(string workload, string item, string reason)
    {
        _report ??= new CloudReport();
        _report.UnmappedTotal++;
        if (_report.Unmapped.Count < CloudReport.MaxUnmapped)
        {
            _report.Unmapped.Add(new UnmappedItem(workload, TextCut.At(item, 200), reason));
        }
    }

    /// <summary>Left at the source because the person has the most BlueMail keeps: told, not counted as moved before (BUG-701).</summary>
    private void Full(string workload, string item, WorkloadCounts counts)
    {
        Unmapped(workload, item, "limit_reached");
        counts.Failed++;
    }

    private async Task RunCloudAsync(MailboxAccess access, ImportLabels labels, CancellationToken ct)
    {
        _report = new CloudReport();
        var connection = await _db.MigrationConnections.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == job.ConnectionId && c.TenantId == job.TenantId && c.DeletedAt == null, ct) ?? throw new ImportFailedException("migration_connection_missing");
        if (connection.SecretCipher is null)
        {
            throw new ImportFailedException("migration_secret_missing");
        }

        var secret = Encoding.UTF8.GetString(await sp.GetRequiredService<TenantKeyProvider>()
            .DecryptAsync(job.TenantId, MigrationSecrets.Purpose, connection.Id, connection.SecretCipher, ct));
        var http = sp.GetRequiredService<CloudHttp>();
        using ICloudSource source = connection.Kind == MigrationKind.M365
            ? new GraphSource(http, connection.DirectoryId ?? "", connection.ClientId ?? "", secret, job.Username ?? "")
            : new GoogleSource(http, connection.ClientEmail ?? "", secret, job.Username ?? "");
        await source.CheckUserAsync(ct);
        var failed = false;
        foreach (var workload in AllWorkloads.Where(w => job.Workloads.Contains(w)))
        {
            var counts = Counts(workload);
            try
            {
                switch (workload)
                {
                    case "MAIL":
                        await CloudMailAsync(access, labels, source, ct);
                        break;
                    case "CALENDAR":
                        await CloudEventsAsync(source, counts, ct);
                        break;
                    case "CONTACTS":
                        await CloudContactsAsync(source, counts, ct);
                        break;
                    case "RULES":
                        await CloudRulesAsync(access, labels, source, counts, ct);
                        break;
                    case "SIGNATURES":
                        await CloudSignaturesAsync(source, counts, ct);
                        break;
                }
            }
            catch (CloudAccessDeniedException e)
            {
                // The application lacks this permission (or the person this service): the other workloads still move.
                sp.GetRequiredService<ILogger<ImportWorker>>().LogWarning("Import {Job}: {Workload} refused by the source: {Detail}", job.Id, workload, e.Message);
                _db.ChangeTracker.Clear();
                counts.Error = "migration_access_denied";
            }
            catch (Exception e) when (e is not (OperationCanceledException or ImportCancelledException or ImportFailedException or IOException
                                          or HttpRequestException or System.Net.Sockets.SocketException))
            {
                // Something unexpected in this workload: the others still move, and the job says that not everything did (BUG-567).
                sp.GetRequiredService<ILogger<ImportWorker>>().LogError(e, "Import {Job}: {Workload} failed", job.Id, workload);
                _db.ChangeTracker.Clear();
                counts.Error = "import_failed";
                failed = true;
            }

            await BeatAsync(force: true, ct);
        }

        if (failed)
        {
            throw new ImportFailedException("import_failed");
        }
    }

    // ---------- mail ----------

    /// <summary>So many messages in a row that the source refuses are an outage of the source, not unreadable messages.</summary>
    private const int MaxUnreadableInARow = 5;

    private async Task CloudMailAsync(MailboxAccess access, ImportLabels labels, ICloudSource source, CancellationToken ct)
    {
        var prefix = source.KeyPrefix;
        var done = (await _db.ImportedMessages.IgnoreQueryFilters()
            .Where(x => x.TenantId == access.TenantId && x.MailboxId == access.MailboxId && x.SourceKey.StartsWith(prefix)).Select(x => x.SourceKey).ToListAsync(ct))
            .ToHashSet(StringComparer.Ordinal);
        var counts = Counts("MAIL");
        var unreadable = 0;
        await foreach (var m in source.MailAsync(job.MailSince, ct))
        {
            _total++;
            _folder = m.Folder;
            if (done.Contains(m.Key) || !_settled.Add(m.Key))
            {
                _skipped++;
                Sync(counts);
                await BeatAsync(force: false, ct);
                continue;
            }

            CloudMessage? message;
            try
            {
                message = await m.LoadAsync(ct);
            }
            catch (CloudTooLargeException)
            {
                await ErrorAsync(m.Folder, null, "too_large", m.Key[prefix.Length..], ct);
                Sync(counts);
                continue;
            }
            catch (HttpRequestException e) when (e.StatusCode is { } status and not System.Net.HttpStatusCode.TooManyRequests && ++unreadable < MaxUnreadableInARow)
            {
                // The source fails at this one message (after the retries): it ended the job there at every run, and nothing after it was moved.
                sp.GetRequiredService<ILogger<ImportWorker>>().LogWarning("Import {Job}: a message is unreadable at the source ({Status})", job.Id, (int)status);
                await ErrorAsync(m.Folder, null, "source_unreadable", m.Key[prefix.Length..], ct);
                Sync(counts);
                await BeatAsync(force: false, ct);
                continue;
            }

            unreadable = 0;
            if (message is null)
            {
                await ErrorAsync(m.Folder, null, "source_unreadable", m.Key[prefix.Length..], ct);
                Sync(counts);
                continue;
            }

            await using (message.Content)
            {
                await ImportOneAsync(access, labels, m.Folder, null,
                    new ImportItem(m.Key, message.Content, message.Date, message.System, message.User, message.Seen, MergeOnMessageId: true), ct);
            }

            Sync(counts);
            await BeatAsync(force: false, ct);
        }
    }

    /// <summary>Mail counts are the job's own counters (the mail list and the errors file show them).</summary>
    private void Sync(WorkloadCounts counts)
    {
        counts.Imported = _imported;
        counts.Skipped = _skipped;
        counts.Failed = _failed;
    }

    // ---------- items by source id ----------

    /// <summary>The earlier record of this source item, if any.</summary>
    private Task<MigratedItem?> MigratedAsync(string kind, string key, CancellationToken ct)
    {
        var stored = StoredKey(key);
        return _db.MigratedItems.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.TenantId == job.TenantId && x.UserId == job.UserId && x.Kind == kind && x.SourceKey == stored, ct);
    }

    /// <summary>The key as its column holds it: looked up uncut, an item with a longer one was never known again.</summary>
    private static string StoredKey(string key) => TextCut.ForIndex(key, 1500)!;

    /// <summary>After the item is stored: one that fails is counted as failed only.</summary>
    private static void Count(WorkloadCounts counts, bool isNew)
    {
        if (isNew)
        {
            counts.Imported++;
        }
        else
        {
            counts.Updated++;
        }
    }

    private void Remember(MigratedItem? item, string kind, string key, Guid target, string? version)
    {
        var now = DateTimeOffset.UtcNow;
        if (item is null)
        {
            _db.MigratedItems.Add(new MigratedItem
            {
                TenantId = job.TenantId, UserId = job.UserId, Kind = kind, SourceKey = StoredKey(key), TargetId = target,
                Version = TextCut.At(version, 512), CreatedAt = now, UpdatedAt = now,
            });
        }
        else
        {
            item.TargetId = target;
            item.Version = TextCut.At(version, 512);
            item.UpdatedAt = now;
        }
    }

    private static string? Clip(string? s, int max) => string.IsNullOrEmpty(s) ? null : TextCut.At(s, max);

    // ---------- calendar ----------

    private async Task CloudEventsAsync(ICloudSource source, WorkloadCounts counts, CancellationToken ct)
    {
        _folder = "Calendar";
        await foreach (var e in source.EventsAsync((item, reason) => Unmapped("CALENDAR", item, reason), ct))
        {
            try
            {
                var known = await MigratedAsync("EVENT", e.Key, ct);
                CalendarItem? target = known is null ? null : await _db.CalendarItems.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.Id == known.TargetId && x.UserId == job.UserId, ct);
                if (known is not null && (target is null || target.DeletedAt is not null))
                {
                    counts.Skipped++; // deleted in BlueMail after the first run: the person's choice stands
                    continue;
                }

                if (known is not null && known.Version is not null && known.Version == e.Version)
                {
                    counts.Skipped++;
                    continue;
                }

                var uid = TextCut.At(e.Uid, 255);
                var isNew = target is null;
                if (target is null)
                {
                    var same = await _db.CalendarItems.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.UserId == job.UserId && x.Uid == uid && x.DeletedAt == null, ct);
                    if (same is not null)
                    {
                        // Already in BlueMail (an invitation answered here during the move): linked, not copied.
                        Remember(known, "EVENT", e.Key, same.Id, e.Version);
                        await _db.SaveChangesAsync(ct);
                        _db.ChangeTracker.Clear();
                        counts.Skipped++;
                        continue;
                    }

                    if (!await CalendarLimits.HasRoomAsync(_db, job.UserId, ct))
                    {
                        Full("CALENDAR", e.Summary, counts); // BUG-327, as the web
                        continue;
                    }

                    target = _db.CalendarItems.Add(new CalendarItem { Id = Guid.NewGuid(), TenantId = job.TenantId, UserId = job.UserId, Uid = uid, CreatedAt = DateTimeOffset.UtcNow }).Entity;
                }
                else
                {
                    target.Sequence++;
                }

                ApplyEvent(target, e);
                Remember(known, "EVENT", e.Key, target.Id, e.Version);
                await _db.SaveChangesAsync(ct);
                Count(counts, isNew);
            }
            catch (DbUpdateException ex)
            {
                sp.GetRequiredService<ILogger<ImportWorker>>().LogWarning(ex, "Import {Job}: event not stored", job.Id);
                counts.Failed++;
            }
            finally
            {
                _db.ChangeTracker.Clear();
            }

            await BeatAsync(force: false, ct);
        }
    }

    private static void ApplyEvent(CalendarItem t, MigratedEvent e)
    {
        t.Summary = Clip(e.Summary, 500) ?? "";
        t.Location = Clip(e.Location, 500);
        t.Description = Clip(e.Description, 8000);
        t.AllDay = e.AllDay;
        t.StartAt = e.Start.ToUniversalTime();
        t.EndAt = e.End > e.Start ? e.End.ToUniversalTime() : t.StartAt.AddDays(e.AllDay ? 1 : 0).AddMinutes(e.AllDay ? 0 : 30);
        t.TimeZone = e.TimeZone.Length <= 64 ? e.TimeZone : "UTC";
        t.RecurrenceRule = e.RecurrenceRule is { Length: <= 500 } r ? r.ToUpperInvariant() : null;
        t.ExceptionDates = [.. e.ExceptionDates.Select(d => d.ToUniversalTime()).OrderDescending().Take(1000).Order()];
        t.OrganizerEmail = Clip(e.OrganizerEmail?.ToLowerInvariant(), 320);
        t.OrganizerName = Clip(e.OrganizerName, 200);
        t.IsOrganizer = e.IsOrganizer || e.OrganizerEmail is null;
        t.Attendees = JsonSerializer.Serialize(e.Attendees.DistinctBy(a => a.Address.ToLowerInvariant()).Take(CalendarLimits.MaxAttendees)
            .Select(a => new AttendeeDto(Clip(a.Name, 200), a.Address.Trim().ToLowerInvariant(), a.Response)).ToList(), Calendars.Json);
        t.MyResponse = e.MyResponse;
        t.Status = e.Cancelled ? "CANCELLED" : "CONFIRMED";
        // Reminders are one of BlueMail's choices: the nearest one not later than the source's.
        t.ReminderMinutes = e.ReminderMinutes is { } m ? CalendarLimits.Reminders.Where(x => x <= m).DefaultIfEmpty(0).Max() : null;
        t.ShowAs = e.ShowAs;
        t.Private = e.Private;
        t.Color = e.Color ?? t.Color;
        t.UpdatedAt = DateTimeOffset.UtcNow;
    }

    // ---------- contacts ----------

    private async Task CloudContactsAsync(ICloudSource source, WorkloadCounts counts, CancellationToken ct)
    {
        _folder = "Contacts";
        var groups = new Dictionary<string, Guid?>(StringComparer.OrdinalIgnoreCase);
        await foreach (var c in source.ContactsAsync(ct))
        {
            try
            {
                if (c.Card.DisplayName.Trim().Length == 0 && c.Card.Emails.Count == 0 && c.Card.Phones.Count == 0)
                {
                    counts.Skipped++;
                    continue;
                }

                var known = await MigratedAsync("CONTACT", c.Key, ct);
                Contact? target = known is null ? null : await _db.Contacts.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.Id == known.TargetId && x.UserId == job.UserId, ct);
                if (known is not null && (target is null || target.DeletedAt is not null || (known.Version is not null && known.Version == c.Version)))
                {
                    counts.Skipped++;
                    continue;
                }

                // One contact with its groups is stored whole or not at all, so a later run takes one that failed again (BUG-514).
                await using var tx = await _db.Database.BeginTransactionAsync(ct);
                var isNew = target is null;
                if (target is null)
                {
                    if (await _db.Contacts.IgnoreQueryFilters().CountAsync(x => x.UserId == job.UserId && x.DeletedAt == null, ct) >= SaveContactHandler.MaxContacts)
                    {
                        Full("CONTACTS", c.Card.DisplayName, counts); // BUG-224, as the web
                        continue;
                    }

                    target = _db.Contacts.Add(new Contact { Id = Guid.NewGuid(), TenantId = job.TenantId, UserId = job.UserId, CreatedAt = DateTimeOffset.UtcNow }).Entity;
                }

                ContactMapping.Apply(target, c.Card);
                target.IsFavorite |= c.Card.Favorite;
                target.UpdatedAt = DateTimeOffset.UtcNow;
                Remember(known, "CONTACT", c.Key, target.Id, c.Version);
                await _db.SaveChangesAsync(ct);
                // The contact folder (first run only) and the source's own groups (categories, Google labels) become groups.
                var groupNames = (c.Folder is { Length: > 0 } folder && known is null ? [folder] : Enumerable.Empty<string>()).Concat(c.Card.Categories);
                foreach (var folderOrGroup in groupNames.Distinct(StringComparer.Ordinal))
                {
                    if (!groups.TryGetValue(folderOrGroup, out var found))
                    {
                        var name = TextCut.At(folderOrGroup, 100);
                        found = await _db.ContactGroups.IgnoreQueryFilters()
                            .Where(g => g.UserId == job.UserId && g.DeletedAt == null && g.Name.ToLower() == name.ToLower()).Select(g => (Guid?)g.Id).FirstOrDefaultAsync(ct);
                        if (found is null && await _db.ContactGroups.IgnoreQueryFilters().CountAsync(g => g.UserId == job.UserId && g.DeletedAt == null, ct)
                                < SaveContactGroupHandler.MaxGroups)
                        {
                            found = _db.ContactGroups.Add(new ContactGroup { Id = Guid.NewGuid(), TenantId = job.TenantId, UserId = job.UserId, Name = name, CreatedAt = DateTimeOffset.UtcNow }).Entity.Id;
                        }

                        groups[folderOrGroup] = found;
                    }

                    if (found is not { } groupId)
                    {
                        continue; // at the most groups (BUG-237): the contact comes without this one
                    }

                    if (!await _db.ContactGroupMembers.AnyAsync(m => m.GroupId == groupId && m.ContactId == target.Id, ct))
                    {
                        _db.ContactGroupMembers.Add(new ContactGroupMember { TenantId = job.TenantId, GroupId = groupId, ContactId = target.Id });
                    }

                    await _db.SaveChangesAsync(ct);
                }

                await tx.CommitAsync(ct);
                Count(counts, isNew);
            }
            catch (DbUpdateException ex)
            {
                groups.Clear(); // a group made for this contact went with it: looked up again, never used by its old id
                sp.GetRequiredService<ILogger<ImportWorker>>().LogWarning(ex, "Import {Job}: contact not stored", job.Id);
                counts.Failed++;
            }
            finally
            {
                _db.ChangeTracker.Clear();
            }

            await BeatAsync(force: false, ct);
        }
    }

    // ---------- rules ----------

    private async Task CloudRulesAsync(MailboxAccess access, ImportLabels labels, ICloudSource source, WorkloadCounts counts, CancellationToken ct)
    {
        _folder = "Rules";
        labels.Forget(); // the mail may have taken hours: a label deleted meanwhile is not used by its old id (BUG-566)
        var owner = await new SearchContexts(_db).ForMailboxAsync(access.TenantId, access.MailboxId, job.UserId, ct);
        await foreach (var r in source.RulesAsync(ct))
        {
            var label = r.Name.Length > 0 ? r.Name : r.Criteria ?? r.Key[source.KeyPrefix.Length..];
            if (r.Unmapped is { } why)
            {
                Unmapped("RULES", label, why);
                counts.Failed++;
                continue;
            }

            try
            {
                SearchContexts.ParseRule(r.Criteria, owner);
            }
            catch (AppException e)
            {
                Unmapped("RULES", label, "criteria_" + e.Code);
                counts.Failed++;
                continue;
            }

            try
            {
                var known = await MigratedAsync("RULE", r.Key, ct);
                var target = known is null ? null : await _db.Filters.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.Id == known.TargetId && x.UserId == job.UserId, ct);
                if (known is not null && (target is null || target.DeletedAt is not null || known.Version == r.Version))
                {
                    counts.Skipped++;
                    continue;
                }

                var labelIds = new List<Guid>();
                var dropped = r.Dropped.ToList();
                foreach (var path in r.LabelPaths)
                {
                    if (await labels.ResolveAsync(path, ct) is { } labelId)
                    {
                        labelIds.Add(labelId);
                    }
                    else
                    {
                        dropped.Add("too_many_labels");
                    }
                }

                // "File under this label" without the label would only take the mail out of the Inbox (BUG-715).
                var enabled = r.Enabled;
                if (enabled && labelIds.Count == 0 && r.LabelPaths.Count > 0 && r.Actions.HidesMailWithoutForward(hasLabels: false))
                {
                    enabled = false;
                    dropped.Add("label_rule_off");
                }

                foreach (var reason in dropped.Distinct())
                {
                    Unmapped("RULES", label, reason); // carried over without this part
                }

                var isNew = target is null;
                if (target is null)
                {
                    if (await _db.Filters.IgnoreQueryFilters().CountAsync(f => f.MailboxId == access.MailboxId && f.DeletedAt == null, ct) >= FilterRules.MaxFilters)
                    {
                        Full("RULES", label, counts); // the same bound as the web (BUG-444)
                        continue;
                    }

                    var next = await _db.Filters.IgnoreQueryFilters().Where(f => f.MailboxId == access.MailboxId && f.DeletedAt == null).MaxAsync(f => (int?)f.SortOrder, ct) ?? 0;
                    target = _db.Filters.Add(new MailFilter
                    {
                        Id = Guid.NewGuid(), TenantId = job.TenantId, UserId = job.UserId, MailboxId = access.MailboxId, SortOrder = next + 1, CreatedAt = DateTimeOffset.UtcNow,
                    }).Entity;
                }

                target.Criteria = r.Criteria!;
                target.Actions = (r.Actions with { LabelIds = labelIds }).ToJson();
                target.IsEnabled = enabled;
                target.UpdatedAt = DateTimeOffset.UtcNow;
                Remember(known, "RULE", r.Key, target.Id, r.Version);
                await _db.SaveChangesAsync(ct);
                Count(counts, isNew);
            }
            catch (DbUpdateException ex)
            {
                sp.GetRequiredService<ILogger<ImportWorker>>().LogWarning(ex, "Import {Job}: rule not stored", job.Id);
                counts.Failed++;
            }
            finally
            {
                _db.ChangeTracker.Clear();
            }
        }
    }

    // ---------- signatures ----------

    private async Task CloudSignaturesAsync(ICloudSource source, WorkloadCounts counts, CancellationToken ct)
    {
        var list = source.SignaturesAsync(ct);
        if (list is null)
        {
            counts.Error = "signatures_not_available";
            return;
        }

        _folder = "Signatures";
        await foreach (var s in list)
        {
            try
            {
                var known = await MigratedAsync("SIGNATURE", s.Key, ct);
                var html = MailHtml.Sanitize(s.Html, _ => null, u => u, showRemote: true).Html;
                var version = CloudMapping.Version(html);
                var target = known is null ? null : await _db.Signatures.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.Id == known.TargetId && x.UserId == job.UserId, ct);
                if (known is not null && (target is null || target.DeletedAt is not null || known.Version == version))
                {
                    counts.Skipped++;
                    continue;
                }

                var isNew = target is null;
                if (target is null)
                {
                    var names = await _db.Signatures.IgnoreQueryFilters().Where(x => x.UserId == job.UserId && x.DeletedAt == null).Select(x => x.Name).ToListAsync(ct);
                    if (names.Count >= Sending.SaveSignatureHandler.MaxSignatures)
                    {
                        Full("SIGNATURES", s.Name, counts); // the same bound as the web (BUG-219)
                        continue;
                    }

                    var name = TextCut.At(s.Name, 90);
                    for (var n = 2; names.Contains(name, StringComparer.OrdinalIgnoreCase); n++)
                    {
                        name = TextCut.At(s.Name, 90) + " (" + n + ")";
                    }

                    var hasDefault = await _db.Signatures.IgnoreQueryFilters().AnyAsync(x => x.UserId == job.UserId && x.DeletedAt == null && (x.IsDefaultNew || x.IsDefaultReply), ct);
                    target = _db.Signatures.Add(new Signature
                    {
                        Id = Guid.NewGuid(), TenantId = job.TenantId, UserId = job.UserId, Name = name, FromAddress = s.FromAddress,
                        IsDefaultNew = s.IsDefault && !hasDefault, IsDefaultReply = s.IsDefault && !hasDefault, CreatedAt = DateTimeOffset.UtcNow,
                    }).Entity;
                }

                target.Html = html;
                target.UpdatedAt = DateTimeOffset.UtcNow;
                Remember(known, "SIGNATURE", s.Key, target.Id, version);
                await _db.SaveChangesAsync(ct);
                Count(counts, isNew);
            }
            catch (DbUpdateException ex)
            {
                sp.GetRequiredService<ILogger<ImportWorker>>().LogWarning(ex, "Import {Job}: signature not stored", job.Id);
                counts.Failed++;
            }
            finally
            {
                _db.ChangeTracker.Clear();
            }
        }
    }
}

/// <summary>Encryption purpose of migration connection secrets (owner = the connection id).</summary>
public static class MigrationSecrets
{
    public const string Purpose = "migration-secret";
}
