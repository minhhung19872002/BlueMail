using System.Globalization;
using System.Text.Json;
using BlueMail.Application.Features.Calendar;
using BlueMail.Application.Features.Contacts;
using BlueMail.Domain.Mail;

namespace BlueMail.Application.Features.Migration.Cloud;

/// <summary>A message's bytes and state at the source.</summary>
internal sealed record CloudMessage(Stream Content, IReadOnlyList<string> System, IReadOnlyList<IReadOnlyList<string>> User, bool Seen, DateTimeOffset? Date);

/// <summary>A message listed at the source; its content is fetched only when it was not moved before.</summary>
internal sealed record CloudMailRef(string Key, string Folder, Func<CancellationToken, Task<CloudMessage?>> LoadAsync);

/// <summary>One person's data at Microsoft 365 or Google Workspace, read only.</summary>
internal interface ICloudSource : IDisposable
{
    /// <summary>Prefix of every source key of this person ("m365:anna@contoso.com:").</summary>
    string KeyPrefix { get; }

    /// <summary>Throws <see cref="ImportFailedException"/> (migration_source_user_not_found / migration_app_refused).</summary>
    Task CheckUserAsync(CancellationToken ct);

    /// <summary>Every message, or only those received at or after <paramref name="since"/> (the source filters).</summary>
    IAsyncEnumerable<CloudMailRef> MailAsync(DateTimeOffset? since, CancellationToken ct);

    IAsyncEnumerable<MigratedEvent> EventsAsync(Action<string, string> unmapped, CancellationToken ct);

    IAsyncEnumerable<MigratedContact> ContactsAsync(CancellationToken ct);

    IAsyncEnumerable<MigratedRule> RulesAsync(CancellationToken ct);

    /// <summary>Null when the source has no way to read signatures (Microsoft Graph).</summary>
    IAsyncEnumerable<MigratedSignature>? SignaturesAsync(CancellationToken ct);
}

// ====================================================================================================================
// Microsoft 365 (Microsoft Graph v1.0, application permissions Mail.Read, Calendars.Read, Contacts.Read,
// MailboxSettings.Read, User.Read.All)
// ====================================================================================================================

internal sealed class GraphSource : ICloudSource
{
    private readonly CloudHttp _http;
    private readonly CloudApi _api;
    private readonly string _user;
    private Dictionary<string, (string? System, IReadOnlyList<string>? Path, string Name)>? _folders;

    public GraphSource(CloudHttp http, string directoryId, string clientId, string secret, string user)
    {
        _http = http;
        _user = user.Trim().ToLowerInvariant();
        _api = new CloudApi(http, ct => http.GraphTokenAsync(directoryId, clientId, secret, ct), http.GraphBase);
        // Ids that survive moves between folders; times in UTC; bodies as text (event descriptions).
        _api.Header("Prefer", "IdType=\"ImmutableId\", outlook.timezone=\"UTC\", outlook.body-content-type=\"text\"");
    }

    public string KeyPrefix => "m365:" + _user + ":";

    private string U => _http.GraphBase + "/users/" + Uri.EscapeDataString(_user);

    private static string? Next(JsonElement root, string _) => CloudMapping.Str(root, "@odata.nextLink");

    public async Task CheckUserAsync(CancellationToken ct)
    {
        using var me = await _api.JsonAsync(U + "?$select=id,userPrincipalName,mail", ct);
        if (me is null)
        {
            throw new ImportFailedException("migration_source_user_not_found");
        }
    }

    // ---------- mail ----------

    private static readonly (string WellKnown, string? System)[] WellKnown =
    [
        ("inbox", SystemLabels.Inbox), ("sentitems", SystemLabels.Sent), ("drafts", SystemLabels.Drafts), ("deleteditems", SystemLabels.Trash),
        ("junkemail", SystemLabels.Spam), ("archive", null), ("outbox", "OUTBOX"),
    ];

    /// <summary>Every mail folder: its system label (or none for Archive), or its path as a user label.</summary>
    private async Task<Dictionary<string, (string? System, IReadOnlyList<string>? Path, string Name)>> FoldersAsync(CancellationToken ct)
    {
        if (_folders is not null)
        {
            return _folders;
        }

        var special = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (name, system) in WellKnown)
        {
            using var f = await _api.JsonAsync(U + "/mailFolders/" + name + "?$select=id", ct);
            if (f is not null && CloudMapping.Str(f.RootElement, "id") is { } id)
            {
                special[id] = system ?? "ARCHIVE";
            }
        }

        var result = new Dictionary<string, (string?, IReadOnlyList<string>?, string)>(StringComparer.Ordinal);
        async Task WalkAsync(string url, IReadOnlyList<string> parent)
        {
            var children = new List<(string Id, IReadOnlyList<string> Path, bool HasChildren)>();
            await foreach (var f in _api.PagesAsync(url, "value", Next, ct))
            {
                var id = CloudMapping.Str(f, "id") ?? "";
                var name = CloudMapping.Str(f, "displayName") ?? id;
                if (f.TryGetProperty("isHidden", out var h) && h.ValueKind == JsonValueKind.True)
                {
                    continue;
                }

                var path = special.ContainsKey(id) ? (IReadOnlyList<string>)[] : [.. parent, name];
                var system = special.GetValueOrDefault(id);
                result[id] = system switch
                {
                    null => (null, path, name),
                    "ARCHIVE" => (null, null, name),
                    _ => (system, null, name),
                };
                var hasChildren = f.TryGetProperty("childFolderCount", out var cc) && cc.TryGetInt32(out var n) && n > 0;
                // A folder deleted in Outlook sits under Deleted Items: it keeps that name above it, as over IMAP. Without it the deleted
                // folder came back among the live ones (BUG-696).
                children.Add((id, system switch { null => path, SystemLabels.Trash or SystemLabels.Spam => [name], _ => [] }, hasChildren));
            }

            foreach (var (id, path, hasChildren) in children.Where(c => c.HasChildren))
            {
                await WalkAsync(U + "/mailFolders/" + Uri.EscapeDataString(id) + "/childFolders?$top=100", path);
            }
        }

        await WalkAsync(U + "/mailFolders?$top=100", []);
        return _folders = result;
    }

    public async IAsyncEnumerable<CloudMailRef> MailAsync(DateTimeOffset? since, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        // OData: a DateTimeOffset literal is unquoted; Graph keeps the filter in @odata.nextLink.
        var filter = since is { } s
            ? "&$filter=" + Uri.EscapeDataString("receivedDateTime ge " + s.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture))
            : "";
        foreach (var (folderId, (system, path, name)) in await FoldersAsync(ct))
        {
            if (system == "OUTBOX")
            {
                continue; // not sent yet at the source: not carried over
            }

            var url = U + "/mailFolders/" + Uri.EscapeDataString(folderId) + "/messages?$select=id,isRead,flag,receivedDateTime,isDraft,categories&$top=100" + filter;
            await foreach (var m in _api.PagesAsync(url, "value", Next, ct))
            {
                var id = CloudMapping.Str(m, "id") ?? "";
                var seen = m.TryGetProperty("isRead", out var r) && r.ValueKind == JsonValueKind.True;
                var flagged = m.TryGetProperty("flag", out var fl) && CloudMapping.Str(fl, "flagStatus") == "flagged";
                var date = DateTimeOffset.TryParse(CloudMapping.Str(m, "receivedDateTime"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : (DateTimeOffset?)null;
                var labels = new List<string>();
                if (system is not null)
                {
                    labels.Add(system);
                }

                if (flagged)
                {
                    labels.Add(SystemLabels.Starred);
                }

                // The folder, and each Outlook category as a label of that name (as rules' "assign category" are mapped).
                var categories = m.TryGetProperty("categories", out var cats) && cats.ValueKind == JsonValueKind.Array
                    ? cats.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => CloudMapping.Text(x)!.Trim()).Where(x => x.Length is > 0 and <= 200)
                        .Distinct(StringComparer.Ordinal).Take(20).Select(x => (IReadOnlyList<string>)[x])
                    : [];
                IReadOnlyList<IReadOnlyList<string>> user = [.. (path is { Count: > 0 } ? [path] : Enumerable.Empty<IReadOnlyList<string>>()), .. categories];
                yield return new CloudMailRef(KeyPrefix + id, name, async c =>
                {
                    var file = await _api.DownloadAsync(U + "/messages/" + Uri.EscapeDataString(id) + "/$value", MailImporter.MaxMessageBytes, c);
                    return file is null ? null : new CloudMessage(file, labels, user, seen, date);
                });
            }
        }
    }

    // ---------- calendar ----------

    public async IAsyncEnumerable<MigratedEvent> EventsAsync(Action<string, string> unmapped, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        // An event's colour is its first category's (MailboxSettings.Read, which the connection already needs).
        await foreach (var c in _api.PagesAsync(U + "/outlook/masterCategories", "value", Next, ct))
        {
            if (CloudMapping.Str(c, "displayName") is { Length: > 0 } name && CloudMapping.OutlookColor(CloudMapping.Str(c, "color")) is { } color)
            {
                _categoryColors[name] = color;
            }
        }

        await foreach (var e in _api.PagesAsync(U + "/calendar/events?$top=100", "value", Next, ct))
        {
            var master = Event(e, null);
            if (master is null)
            {
                continue;
            }

            if (CloudMapping.Str(e, "type") != "seriesMaster")
            {
                yield return master;
                continue;
            }

            var zoneName = e.TryGetProperty("recurrence", out var rec) && rec.TryGetProperty("range", out var range) ? CloudMapping.Str(range, "recurrenceTimeZone") : null;
            var written = CalendarLimits.Zone(CloudMapping.Zone(zoneName ?? CloudMapping.Str(e, "originalStartTimeZone")));
            var zone = master.AllDay ? TimeZoneInfo.Utc : written; // dates, whatever the zone (BUG-607)
            var rrule = CloudMapping.GraphRecurrence(rec, zone);
            if (rrule is null)
            {
                unmapped(CloudMapping.Str(e, "subject") ?? "", "recurrence_unsupported");
                yield return master with { RecurrenceRule = null };
                continue;
            }

            // Changed and removed occurrences: the series' instances against what its rule produces.
            var rule = RecurrenceRule.Parse(rrule);
            var duration = master.End - master.Start;
            // Year by year up to the coming years: one expansion ends after 1000 occurrences, so of a daily meeting that began years ago the
            // moved and cancelled ones of today were never asked for and came back at their old times (BUG-711).
            var ahead = new DateTimeOffset(Math.Max(DateTimeOffset.UtcNow.UtcTicks, master.Start.UtcTicks), TimeSpan.Zero);
            var windowEnd = rule!.Until is null && rule.Count is null ? ahead.AddYears(2) : ahead.AddYears(5);
            if (rule.Until is { } until && until < windowEnd)
            {
                windowEnd = until.AddDays(1);
            }

            var expected = new List<DateTimeOffset>();
            var seen = new HashSet<DateTimeOffset>();
            var exceptions = new List<MigratedEvent>();
            var changedAt = new List<DateTimeOffset>();
            for (var from = master.Start.AddDays(-1); from < windowEnd; from = from.AddDays(365))
            {
                var to = from.AddDays(365) < windowEnd ? from.AddDays(365) : windowEnd;
                var times = Recurrence.Expand(master.Start, duration, rule, zone, from, to);
                if (times.Count == 0 && Recurrence.Expand(master.Start, duration, rule, zone, from, windowEnd).Count == 0)
                {
                    break; // the series is over
                }

                expected.AddRange(times);
                var url = U + "/events/" + Uri.EscapeDataString(CloudMapping.Str(e, "id") ?? "") + "/instances?startDateTime="
                          + Uri.EscapeDataString(from.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)) + "&endDateTime="
                          + Uri.EscapeDataString(to.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)) + "&$top=100";
                await foreach (var i in _api.PagesAsync(url, "value", Next, ct))
                {
                    if (!DateTimeOffset.TryParse(CloudMapping.Str(i, "originalStart"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var original))
                    {
                        continue;
                    }

                    // An all-day occurrence is a date here: midnight of its own zone is not another day.
                    original = master.AllDay && original.UtcDateTime.TimeOfDay != TimeSpan.Zero
                        ? new DateTimeOffset(TimeZoneInfo.ConvertTime(original, written).Date, TimeSpan.Zero) : Minute(original);
                    if (seen.Add(original) && CloudMapping.Str(i, "type") == "exception" && Event(i, null) is { } changed)
                    {
                        changedAt.Add(original);
                        exceptions.Add(changed with
                        {
                            Key = master.Key + ":" + original.UtcTicks.ToString(CultureInfo.InvariantCulture), Uid = Invites.SplitUid(master.Uid, original),
                            RecurrenceRule = null, ExceptionDates = [],
                        });
                    }
                }
            }

            var removed = expected.Select(Minute).Where(x => !seen.Contains(x));
            var exdates = removed.Concat(changedAt).Distinct().Order().ToList();
            yield return CloudMapping.WithExceptions(master with { RecurrenceRule = rrule }, exdates);
            foreach (var x in exceptions)
            {
                yield return x;
            }
        }

        // The person's other calendars are not moved (BlueMail keeps one per person): said, not left out silently (BUG-700).
        var calendars = new List<(string Name, string? Owner, bool Main, bool CanEdit)>();
        await foreach (var c in _api.PagesAsync(U + "/calendars?$select=id,name,isDefaultCalendar,canEdit,owner&$top=100", "value", Next, ct))
        {
            bool Is(string p) => c.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.True;
            calendars.Add((CloudMapping.Str(c, "name") ?? "", c.TryGetProperty("owner", out var ow) && ow.ValueKind == JsonValueKind.Object ? CloudMapping.Str(ow, "address") : null,
                Is("isDefaultCalendar"), Is("canEdit")));
        }

        var own = calendars.FirstOrDefault(c => c.Main).Owner;
        foreach (var c in calendars.Where(c => !c.Main && c.CanEdit && (own is null || string.Equals(c.Owner, own, StringComparison.OrdinalIgnoreCase))))
        {
            unmapped(c.Name, "calendar_not_moved");
        }
    }

    private static DateTimeOffset Minute(DateTimeOffset t) => new(t.UtcTicks - (t.UtcTicks % TimeSpan.TicksPerMinute), TimeSpan.Zero);

    private MigratedEvent? Event(JsonElement e, string? uidOverride)
    {
        var id = CloudMapping.Str(e, "id");
        var uid = uidOverride ?? CloudMapping.Str(e, "iCalUId") ?? id;
        if (id is null || uid is null || !e.TryGetProperty("start", out var s) || !e.TryGetProperty("end", out var en))
        {
            return null;
        }

        var allDay = e.TryGetProperty("isAllDay", out var ad) && ad.ValueKind == JsonValueKind.True;
        if (Time(s, allDay) is not { } start || Time(en, allDay) is not { } end)
        {
            return null;
        }

        var attendees = new List<MigratedAttendee>();
        if (e.TryGetProperty("attendees", out var att) && att.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in att.EnumerateArray())
            {
                if (a.TryGetProperty("emailAddress", out var ea) && CloudMapping.Str(ea, "address") is { Length: > 0 } address)
                {
                    attendees.Add(new MigratedAttendee(CloudMapping.Str(ea, "name"), address,
                        CloudMapping.GraphResponse(a.TryGetProperty("status", out var st) ? CloudMapping.Str(st, "response") : null)));
                }
            }
        }

        var organizer = e.TryGetProperty("organizer", out var o) && o.TryGetProperty("emailAddress", out var oe) ? oe : default;
        var isOrganizer = e.TryGetProperty("isOrganizer", out var io) && io.ValueKind == JsonValueKind.True;
        var my = e.TryGetProperty("responseStatus", out var rs) ? CloudMapping.Str(rs, "response") : null;
        var reminder = e.TryGetProperty("isReminderOn", out var ro) && ro.ValueKind == JsonValueKind.True && e.TryGetProperty("reminderMinutesBeforeStart", out var rm)
                       && rm.TryGetInt32(out var minutes) ? minutes : (int?)null;
        return new MigratedEvent(
            KeyPrefix + "event:" + id, CloudMapping.Str(e, "changeKey") ?? CloudMapping.Version(e.GetRawText()), uid, CloudMapping.Str(e, "subject") ?? "",
            e.TryGetProperty("location", out var loc) ? CloudMapping.Str(loc, "displayName") is { Length: > 0 } l ? l : null : null,
            CloudMapping.WithMeetingLink(e.TryGetProperty("body", out var body) ? CloudMapping.Str(body, "content") is { Length: > 0 } b ? b.Trim() : null : null,
                (e.TryGetProperty("onlineMeeting", out var om) ? CloudMapping.Str(om, "joinUrl") : null) ?? CloudMapping.Str(e, "onlineMeetingUrl")),
            start, end, allDay, CloudMapping.Zone(CloudMapping.Str(e, "originalStartTimeZone")), null, [],
            organizer.ValueKind == JsonValueKind.Object ? CloudMapping.Str(organizer, "address") : null,
            organizer.ValueKind == JsonValueKind.Object ? CloudMapping.Str(organizer, "name") : null,
            isOrganizer, attendees, isOrganizer ? null : my is "none" or "notResponded" or null ? null : CloudMapping.GraphResponse(my),
            e.TryGetProperty("isCancelled", out var ic) && ic.ValueKind == JsonValueKind.True, reminder,
            CloudMapping.GraphShowAs(CloudMapping.Str(e, "showAs")), CloudMapping.Str(e, "sensitivity") is "private" or "confidential",
            e.TryGetProperty("categories", out var cats) && cats.ValueKind == JsonValueKind.Array
                ? cats.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? _categoryColors.GetValueOrDefault(CloudMapping.Text(x)!) : null).FirstOrDefault(x => x is not null)
                : null);
    }

    private readonly Dictionary<string, string> _categoryColors = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A Graph dateTimeTimeZone (UTC, as asked in Prefer); all-day events keep their date at midnight UTC.</summary>
    private static DateTimeOffset? Time(JsonElement t, bool allDay)
    {
        if (!DateTime.TryParse(CloudMapping.Str(t, "dateTime"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
        {
            return null;
        }

        if (allDay)
        {
            return new DateTimeOffset(dt.Date, TimeSpan.Zero);
        }

        var zone = CalendarLimits.Zone(CloudMapping.Zone(CloudMapping.Str(t, "timeZone")));
        var local = DateTime.SpecifyKind(dt, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
    }

    // ---------- contacts ----------

    public async IAsyncEnumerable<MigratedContact> ContactsAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var c in _api.PagesAsync(U + "/contacts?$top=100", "value", Next, ct))
        {
            yield return Contact(c, null);
        }

        var folders = new List<(string Id, string Name)>();
        async Task WalkAsync(string url)
        {
            var from = folders.Count;
            await foreach (var f in _api.PagesAsync(url, "value", Next, ct))
            {
                if (CloudMapping.Str(f, "id") is { Length: > 0 } id)
                {
                    folders.Add((id, CloudMapping.Str(f, "displayName") ?? ""));
                }
            }

            // Folders inside folders too: only the first level was read (BUG-700).
            foreach (var (id, _) in folders.Skip(from).ToList())
            {
                await WalkAsync(U + "/contactFolders/" + Uri.EscapeDataString(id) + "/childFolders?$top=100");
            }
        }

        await WalkAsync(U + "/contactFolders?$top=100");

        foreach (var (id, name) in folders)
        {
            await foreach (var c in _api.PagesAsync(U + "/contactFolders/" + Uri.EscapeDataString(id) + "/contacts?$top=100", "value", Next, ct))
            {
                yield return Contact(c, name);
            }
        }
    }

    private static readonly string[] AddressParts = ["street", "city", "state", "postalCode", "countryOrRegion"];

    private MigratedContact Contact(JsonElement c, string? folder)
    {
        var emails = c.TryGetProperty("emailAddresses", out var ea) && ea.ValueKind == JsonValueKind.Array
            ? ea.EnumerateArray().Select(e => CloudMapping.Str(e, "address")).Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => new LabeledValue(a!, null)).ToList()
            : [];
        var phones = new List<LabeledValue>();
        if (CloudMapping.Str(c, "mobilePhone") is { Length: > 0 } mobile)
        {
            phones.Add(new LabeledValue(mobile, "mobile"));
        }

        foreach (var (prop, label) in new[] { ("businessPhones", "work"), ("homePhones", "home") })
        {
            if (c.TryGetProperty(prop, out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                phones.AddRange(arr.EnumerateArray().Select(p => CloudMapping.Text(p)).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => new LabeledValue(p!, label)));
            }
        }

        var addresses = new List<LabeledValue>();
        foreach (var (prop, label) in new[] { ("businessAddress", "work"), ("homeAddress", "home"), ("otherAddress", (string?)null) })
        {
            if (c.TryGetProperty(prop, out var a) && a.ValueKind == JsonValueKind.Object)
            {
                var text = string.Join(", ", AddressParts.Select(k => CloudMapping.Str(a, k))
                    .Where(v => !string.IsNullOrWhiteSpace(v)));
                if (text.Length > 0)
                {
                    addresses.Add(new LabeledValue(text, label));
                }
            }
        }

        var birthday = DateTimeOffset.TryParse(CloudMapping.Str(c, "birthday"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var bd)
            ? bd.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;
        var name = CloudMapping.Str(c, "displayName") is { Length: > 0 } dn ? dn
            : string.Join(' ', new[] { CloudMapping.Str(c, "givenName"), CloudMapping.Str(c, "surname") }.Where(x => !string.IsNullOrWhiteSpace(x)));
        var card = new ContactCard
        {
            DisplayName = name, Emails = emails, Phones = phones, Org = CloudMapping.Str(c, "companyName"), Title = CloudMapping.Str(c, "jobTitle"),
            Department = CloudMapping.Str(c, "department"), Notes = CloudMapping.Str(c, "personalNotes"), Website = CloudMapping.Str(c, "businessHomePage"),
            Addresses = addresses, Birthday = birthday, Nickname = CloudMapping.Str(c, "nickName"), Manager = CloudMapping.Str(c, "manager"),
            // Outlook categories of the contact become groups, as its contact folder does.
            Categories = VCard.Categories(c.TryGetProperty("categories", out var cats) && cats.ValueKind == JsonValueKind.Array
                ? cats.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => CloudMapping.Text(x)!) : []),
        };
        return new MigratedContact(KeyPrefix + "contact:" + CloudMapping.Str(c, "id"), CloudMapping.Str(c, "changeKey"), card, folder);
    }

    // ---------- rules ----------

    public async IAsyncEnumerable<MigratedRule> RulesAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var folders = await FoldersAsync(ct);
        var rules = new List<JsonElement>();
        await foreach (var r in _api.PagesAsync(U + "/mailFolders/inbox/messageRules", "value", Next, ct))
        {
            rules.Add(r);
        }

        foreach (var r in rules.OrderBy(r => r.TryGetProperty("sequence", out var s) && s.TryGetInt32(out var n) ? n : int.MaxValue))
        {
            var rule = CloudMapping.GraphRule(r, id => folders.TryGetValue(id, out var f) ? (f.System ?? (f.Path is null ? CloudMapping.Archive : null), f.Path) : (null, null));
            yield return rule with { Key = KeyPrefix + "rule:" + rule.Key, Version = CloudMapping.Version(r.GetRawText()) };
        }
    }

    /// <summary>Microsoft Graph has no API for Outlook signatures (they live in the mailbox's roaming settings).</summary>
    public IAsyncEnumerable<MigratedSignature>? SignaturesAsync(CancellationToken ct) => null;

    public void Dispose() => _api.Dispose();
}

// ====================================================================================================================
// Google Workspace (service account with domain-wide delegation; gmail.readonly, calendar.readonly, contacts.readonly)
// ====================================================================================================================

internal sealed class GoogleSource : ICloudSource
{
    private readonly CloudHttp _http;
    private readonly CloudApi _api;
    private readonly string _user;
    private readonly string _clientEmail;
    private readonly string _key;
    private Dictionary<string, IReadOnlyList<string>>? _labels;

    public GoogleSource(CloudHttp http, string clientEmail, string privateKeyPem, string user)
    {
        _http = http;
        _user = user.Trim().ToLowerInvariant();
        _clientEmail = clientEmail;
        _key = privateKeyPem;
        _api = new CloudApi(http, ct => http.GoogleTokenAsync(clientEmail, privateKeyPem, _user, ct), http.GmailBase, http.CalendarBase, http.PeopleBase);
    }

    public string KeyPrefix => "google:" + _user + ":";

    private string G => _http.GmailBase + "/users/me";

    private static Func<JsonElement, string, string?> Next => (root, url) => CloudMapping.Str(root, "nextPageToken") is { Length: > 0 } t ? PageToken(url, t) : null;

    internal static string PageToken(string url, string token)
    {
        var at = url.IndexOf("&pageToken=", StringComparison.Ordinal);
        var bare = at < 0 ? url : url[..at];
        return bare + (bare.Contains('?', StringComparison.Ordinal) ? "&" : "?") + "pageToken=" + Uri.EscapeDataString(token);
    }

    public async Task CheckUserAsync(CancellationToken ct)
    {
        if (await _http.GoogleTokenAsync(_clientEmail, _key, _user, ct) is null)
        {
            // The account itself signs in but not as this person: the address is not in the Workspace (or delegation is missing).
            throw new ImportFailedException(await _http.GoogleTokenAsync(_clientEmail, _key, null, ct) is null ? "migration_app_refused" : "migration_source_user_not_found");
        }
    }

    private async Task<Dictionary<string, IReadOnlyList<string>>> LabelsAsync(CancellationToken ct)
    {
        if (_labels is not null)
        {
            return _labels;
        }

        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        using var doc = await _api.JsonAsync(G + "/labels", ct);
        if (doc is not null && doc.RootElement.TryGetProperty("labels", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var l in arr.EnumerateArray().Where(l => CloudMapping.Str(l, "type") == "user"))
            {
                if (CloudMapping.Str(l, "id") is { } id && CloudMapping.Str(l, "name") is { Length: > 0 } name)
                {
                    result[id] = name.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                }
            }
        }

        return _labels = result;
    }

    /// <summary>
    /// The message of a Gmail <c>format=raw</c> answer (JSON with the base64url string "raw"), decoded into a temporary file
    /// piece by piece: never the whole string in memory (BUG-283).
    /// </summary>
    internal static async Task<FileStream> RawMessageAsync(Stream json, CancellationToken ct)
    {
        var output = CloudApi.Temp();
        try
        {
            var buffer = new byte[81920];
            var head = new List<byte>();
            var pending = new byte[buffer.Length + 4];
            var pendingLength = 0;
            var decoded = new byte[pending.Length];
            var inValue = false;
            int n;
            while ((n = await json.ReadAsync(buffer, ct)) > 0)
            {
                for (var i = 0; i < n; i++)
                {
                    var b = buffer[i];
                    if (!inValue)
                    {
                        // Before the value: find "raw" : " (the answer is small up to there).
                        head.Add(b);
                        if (head.Count > 64 * 1024)
                        {
                            throw new FormatException("No raw message in the answer");
                        }

                        inValue = b == '"' && RawValueStarts(head);
                        continue;
                    }

                    if (b == '"')
                    {
                        while (pendingLength % 4 != 0)
                        {
                            pending[pendingLength++] = (byte)'=';
                        }

                        await DecodeAsync(true);
                        output.Position = 0;
                        return output;
                    }

                    pending[pendingLength++] = b switch
                    {
                        (byte)'-' => (byte)'+',
                        (byte)'_' => (byte)'/',
                        (byte)'=' or (>= (byte)'A' and <= (byte)'Z') or (>= (byte)'a' and <= (byte)'z') or (>= (byte)'0' and <= (byte)'9') => b,
                        _ => throw new FormatException("Not base64url"),
                    };
                    if (pendingLength == buffer.Length)
                    {
                        await DecodeAsync(false);
                    }
                }
            }

            throw new FormatException("The raw message ends early");

            async Task DecodeAsync(bool final)
            {
                var whole = final ? pendingLength : Math.Max(0, pendingLength - (pendingLength % 4) - 4); // the last quad may hold padding
                var status = System.Buffers.Text.Base64.DecodeFromUtf8(pending.AsSpan(0, whole), decoded, out var consumed, out var written, final);
                if (status is not (System.Buffers.OperationStatus.Done or System.Buffers.OperationStatus.NeedMoreData))
                {
                    throw new FormatException("Not base64url");
                }

                await output.WriteAsync(decoded.AsMemory(0, written), ct);
                pending.AsSpan(consumed, pendingLength - consumed).CopyTo(pending);
                pendingLength -= consumed;
            }
        }
        catch
        {
            await output.DisposeAsync();
            throw;
        }
    }

    /// <summary>Whether the bytes end with the start of the raw value: "raw", spaces, ':', spaces, '"'.</summary>
    private static bool RawValueStarts(List<byte> head)
    {
        var i = head.Count - 2;
        while (i >= 0 && head[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            i--;
        }

        if (i < 0 || head[i] != ':')
        {
            return false;
        }

        i--;
        while (i >= 0 && head[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
        {
            i--;
        }

        return i >= 4 && head[i] == '"' && head[i - 1] == 'w' && head[i - 2] == 'a' && head[i - 3] == 'r' && head[i - 4] == '"';
    }

    public async IAsyncEnumerable<CloudMailRef> MailAsync(DateTimeOffset? since, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var labels = await LabelsAsync(ct);
        // Gmail search: after:<seconds since 1970> is an exact moment (a date would be read in Pacific time).
        var query = since is { } s ? "&q=" + Uri.EscapeDataString("after:" + (s.ToUnixTimeSeconds() - 1).ToString(CultureInfo.InvariantCulture)) : "";
        await foreach (var m in _api.PagesAsync(G + "/messages?maxResults=500&includeSpamTrash=true" + query, "messages", Next, ct))
        {
            var id = CloudMapping.Str(m, "id") ?? "";
            yield return new CloudMailRef(KeyPrefix + id, "Gmail", async c =>
            {
                // The size, labels and date first (format=minimal): the raw message comes as one base64 JSON string, which was read
                // whole into memory several times before its size was known (a 50 MB message took about 800 MB, BUG-283).
                var url = G + "/messages/" + Uri.EscapeDataString(id);
                using var doc = await _api.JsonAsync(url + "?format=minimal", c);
                if (doc is null)
                {
                    return null;
                }

                var root = doc.RootElement;
                if (root.TryGetProperty("sizeEstimate", out var se) && se.TryGetInt64(out var size) && size > MailImporter.MaxMessageBytes)
                {
                    throw new CloudTooLargeException();
                }

                var ids = root.TryGetProperty("labelIds", out var li) && li.ValueKind == JsonValueKind.Array ? li.EnumerateArray().Select(x => CloudMapping.Text(x) ?? "").ToList() : [];
                var (system, user, seen) = CloudMapping.GmailLabels(ids, x => labels.GetValueOrDefault(x));
                var date = long.TryParse(CloudMapping.Str(root, "internalDate"), NumberStyles.None, CultureInfo.InvariantCulture, out var ms)
                    && ms <= 253_402_300_799_999 ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : (DateTimeOffset?)null;
                await using var json = await _api.DownloadAsync(url + "?format=raw&fields=raw", MailImporter.MaxMessageBytes / 3 * 4 + 64 * 1024, c);
                if (json is null)
                {
                    return null;
                }

                return new CloudMessage(await RawMessageAsync(json, c), system, user, seen, date);
            });
        }
    }

    public async IAsyncEnumerable<MigratedEvent> EventsAsync(Action<string, string> unmapped, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        // The reminders of events that keep the calendar's own (most of them), and the person's other calendars, which are not moved: said (BUG-699, BUG-700).
        await foreach (var c in _api.PagesAsync(_http.CalendarBase + "/users/me/calendarList?maxResults=250&minAccessRole=owner", "items", Next, ct))
        {
            if (c.TryGetProperty("primary", out var main) && main.ValueKind == JsonValueKind.True)
            {
                _defaultReminder = c.TryGetProperty("defaultReminders", out var dr) ? Nearest(dr) : null;
            }
            else
            {
                unmapped(CloudMapping.Str(c, "summaryOverride") ?? CloudMapping.Str(c, "summary") ?? "", "calendar_not_moved");
            }
        }

        // Masters, single events and the changed or cancelled occurrences of series come in any order: collect, then match.
        var all = new List<JsonElement>();
        await foreach (var e in _api.PagesAsync(_http.CalendarBase + "/calendars/primary/events?maxResults=250&singleEvents=false&showDeleted=false", "items", Next, ct))
        {
            all.Add(e);
        }

        var masters = all.Where(e => CloudMapping.Str(e, "recurringEventId") is null && CloudMapping.Str(e, "status") != "cancelled")
            .Select(e => (Raw: e, Event: Event(e, unmapped))).Where(x => x.Event is not null)
            .GroupBy(x => CloudMapping.Str(x.Raw, "id")!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last().Event!, StringComparer.Ordinal); // listed twice when the list moved between two pages
        // Dates added to a series are meetings of their own here: they were left out without a word (BUG-712).
        var added = new Dictionary<string, List<DateTimeOffset>>(StringComparer.Ordinal);
        foreach (var e in all.Where(e => CloudMapping.Str(e, "id") is { } id && masters.ContainsKey(id)))
        {
            var id = CloudMapping.Str(e, "id")!;
            added[id] = AddedDates(e, masters[id].TimeZone);
        }

        var extra = new Dictionary<string, List<DateTimeOffset>>(StringComparer.Ordinal);
        var changed = new List<MigratedEvent>();
        foreach (var e in all.Where(e => CloudMapping.Str(e, "recurringEventId") is not null))
        {
            var seriesId = CloudMapping.Str(e, "recurringEventId")!;
            if (!e.TryGetProperty("originalStartTime", out var ost) || Time(ost) is not { } original)
            {
                continue;
            }

            if (!masters.TryGetValue(seriesId, out var master))
            {
                // Invited to this one occurrence only: the series is not in the calendar, the meeting is (BUG-698).
                if (CloudMapping.Str(e, "status") != "cancelled" && Event(e, unmapped) is { } alone)
                {
                    changed.Add(alone with { Uid = Invites.SplitUid(alone.Uid, original.Time), RecurrenceRule = null, ExceptionDates = [] });
                }

                continue;
            }

            (extra.TryGetValue(seriesId, out var list) ? list : extra[seriesId] = []).Add(original.Time);
            if (CloudMapping.Str(e, "status") != "cancelled" && Event(e, unmapped) is { } x)
            {
                changed.Add(x with { Uid = Invites.SplitUid(master.Uid, original.Time), RecurrenceRule = null, ExceptionDates = [] });
            }
        }

        foreach (var (id, master) in masters)
        {
            yield return extra.TryGetValue(id, out var dates) ? CloudMapping.WithExceptions(master, master.ExceptionDates.Concat(dates).Distinct().Order().ToList()) : master;
            foreach (var at in added[id].Where(at => at != master.Start && !master.ExceptionDates.Contains(at) && dates?.Contains(at) != true))
            {
                yield return master with
                {
                    Key = master.Key + ":" + at.UtcTicks.ToString(CultureInfo.InvariantCulture), Uid = Invites.SplitUid(master.Uid, at), Start = at, End = at + (master.End - master.Start),
                    RecurrenceRule = null, ExceptionDates = [],
                };
            }
        }

        foreach (var x in changed)
        {
            yield return x;
        }
    }

    private int? _defaultReminder;

    /// <summary>The reminder nearest the start of a Google list of reminders.</summary>
    private static int? Nearest(JsonElement reminders) => reminders.ValueKind != JsonValueKind.Array ? null
        : reminders.EnumerateArray().Select(r => r.TryGetProperty("minutes", out var m) && m.TryGetInt32(out var n) ? n : (int?)null).Where(n => n is not null).Min();

    private MigratedEvent? Event(JsonElement e, Action<string, string> unmapped)
    {
        var id = CloudMapping.Str(e, "id");
        if (id is null || !e.TryGetProperty("start", out var s) || !e.TryGetProperty("end", out var en) || Time(s) is not { } start || Time(en) is not { } end)
        {
            return null;
        }

        string? rrule = null;
        var exdates = new List<DateTimeOffset>();
        if (e.TryGetProperty("recurrence", out var rec) && rec.ValueKind == JsonValueKind.Array)
        {
            foreach (var line in rec.EnumerateArray().Select(l => CloudMapping.Text(l) ?? ""))
            {
                if (line.StartsWith("RRULE:", StringComparison.OrdinalIgnoreCase))
                {
                    rrule = line[6..];
                }
                else if (line.StartsWith("EXDATE", StringComparison.OrdinalIgnoreCase))
                {
                    exdates.AddRange(ExDates(line, start.Zone));
                }
            }

            if (rrule is not null && RecurrenceRule.Parse(rrule) is null)
            {
                unmapped(CloudMapping.Str(e, "summary") ?? "", "recurrence_unsupported");
                rrule = null;
            }
        }

        var attendees = new List<MigratedAttendee>();
        string? my = null;
        if (e.TryGetProperty("attendees", out var att) && att.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in att.EnumerateArray())
            {
                if (CloudMapping.Str(a, "email") is not { Length: > 0 } address)
                {
                    continue;
                }

                var response = CloudMapping.GoogleResponse(CloudMapping.Str(a, "responseStatus"));
                attendees.Add(new MigratedAttendee(CloudMapping.Str(a, "displayName"), address, response));
                if (a.TryGetProperty("self", out var self) && self.ValueKind == JsonValueKind.True)
                {
                    my = response == "NEEDS-ACTION" ? null : response;
                }
            }
        }

        var organizer = e.TryGetProperty("organizer", out var o) ? o : default;
        var isOrganizer = organizer.ValueKind == JsonValueKind.Object && organizer.TryGetProperty("self", out var os) && os.ValueKind == JsonValueKind.True;
        int? reminder = null;
        if (e.TryGetProperty("reminders", out var rem) && rem.ValueKind == JsonValueKind.Object)
        {
            // The calendar's defaults are for events with a time; Google does not give those of all-day events.
            reminder = rem.TryGetProperty("useDefault", out var ud) && ud.ValueKind == JsonValueKind.True ? (start.AllDay ? null : _defaultReminder)
                : rem.TryGetProperty("overrides", out var ov) ? Nearest(ov) : null;
        }

        return new MigratedEvent(
            KeyPrefix + "event:" + id, CloudMapping.Str(e, "etag") ?? CloudMapping.Version(e.GetRawText()), CloudMapping.Str(e, "iCalUID") ?? id, CloudMapping.Str(e, "summary") ?? "",
            CloudMapping.Str(e, "location"), CloudMapping.WithMeetingLink(CloudMapping.Str(e, "description"), CloudMapping.Str(e, "hangoutLink") ?? VideoLink(e)), start.Time, end.Time, start.AllDay, start.Zone, rrule, exdates,
            organizer.ValueKind == JsonValueKind.Object ? CloudMapping.Str(organizer, "email") : null,
            organizer.ValueKind == JsonValueKind.Object ? CloudMapping.Str(organizer, "displayName") : null,
            isOrganizer, attendees, isOrganizer ? null : my, CloudMapping.Str(e, "status") == "cancelled", reminder,
            CloudMapping.Str(e, "transparency") == "transparent" ? ShowAs.Free : CloudMapping.Str(e, "eventType") == "outOfOffice" ? ShowAs.OutOfOffice : ShowAs.Busy,
            CloudMapping.Str(e, "visibility") is "private" or "confidential", CloudMapping.GoogleColor(CloudMapping.Str(e, "colorId")));
    }

    /// <summary>The video address of another conference program (Zoom, Teams) added to a Google event.</summary>
    private static string? VideoLink(JsonElement e) =>
        e.TryGetProperty("conferenceData", out var c) && c.ValueKind == JsonValueKind.Object && c.TryGetProperty("entryPoints", out var points) && points.ValueKind == JsonValueKind.Array
            ? points.EnumerateArray().Where(p => CloudMapping.Str(p, "entryPointType") == "video").Select(p => CloudMapping.Str(p, "uri")).FirstOrDefault(u => u is not null) : null;

    /// <summary>The dates added to a series by hand (RDATE), which its rule does not give.</summary>
    private static List<DateTimeOffset> AddedDates(JsonElement e, string zone) =>
        e.TryGetProperty("recurrence", out var rec) && rec.ValueKind == JsonValueKind.Array
            ? [.. rec.EnumerateArray().Select(l => CloudMapping.Text(l) ?? "").Where(l => l.StartsWith("RDATE", StringComparison.OrdinalIgnoreCase)).SelectMany(l => ExDates(l, zone)).Distinct().Take(1000)]
            : [];

    /// <summary>A Google EventDateTime: dateTime (RFC 3339) with its zone, or an all-day date (midnight UTC, as BlueMail keeps them).</summary>
    private static (DateTimeOffset Time, bool AllDay, string Zone)? Time(JsonElement t)
    {
        var zone = CloudMapping.Zone(CloudMapping.Str(t, "timeZone"));
        if (CloudMapping.Str(t, "dateTime") is { } dt && DateTimeOffset.TryParse(dt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
        {
            return (at.ToUniversalTime(), false, zone);
        }

        return DateOnly.TryParseExact(CloudMapping.Str(t, "date"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? (new DateTimeOffset(d.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), true, zone)
            : null;
    }

    /// <summary>EXDATE lines: "EXDATE;TZID=Asia/Ho_Chi_Minh:20261210T090000,…", "EXDATE:20261210T020000Z", "EXDATE;VALUE=DATE:20261210".</summary>
    internal static IEnumerable<DateTimeOffset> ExDates(string line, string defaultZone)
    {
        var colon = line.IndexOf(':', StringComparison.Ordinal);
        if (colon < 0)
        {
            yield break;
        }

        var head = line[..colon];
        var tz = head.Split(';').FirstOrDefault(p => p.StartsWith("TZID=", StringComparison.OrdinalIgnoreCase))?[5..] ?? defaultZone;
        var zone = CalendarLimits.Zone(CloudMapping.Zone(tz));
        foreach (var v in line[(colon + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (v.EndsWith('Z') && DateTime.TryParseExact(v, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var u))
            {
                yield return new DateTimeOffset(u, TimeSpan.Zero);
            }
            else if (DateTime.TryParseExact(v, "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            {
                yield return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
            }
            else if (DateTime.TryParseExact(v, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day))
            {
                yield return new DateTimeOffset(day, TimeSpan.Zero);
            }
        }
    }

    public async IAsyncEnumerable<MigratedContact> ContactsAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        const string fields = "names,emailAddresses,phoneNumbers,organizations,biographies,birthdays,urls,addresses,nicknames,memberships";
        // Group names by resource name: the person's own groups by name, system ones (friends, family…) as Google shows them.
        var groupNames = new Dictionary<string, string>(StringComparer.Ordinal);
        await foreach (var g in _api.PagesAsync(_http.PeopleBase + "/contactGroups?pageSize=1000&groupFields=name,groupType", "contactGroups", Next, ct))
        {
            if (CloudMapping.Str(g, "resourceName") is { Length: > 0 } rn && (CloudMapping.Str(g, "formattedName") ?? CloudMapping.Str(g, "name")) is { Length: > 0 } gn)
            {
                groupNames[rn] = gn;
            }
        }

        await foreach (var p in _api.PagesAsync(_http.PeopleBase + "/people/me/connections?pageSize=1000&personFields=" + fields, "connections", Next, ct))
        {
            string? First(string list, string field) => p.TryGetProperty(list, out var arr) && arr.ValueKind == JsonValueKind.Array
                ? arr.EnumerateArray().Select(x => CloudMapping.Str(x, field)).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) : null;
            List<LabeledValue> All(string list, string field) => p.TryGetProperty(list, out var arr) && arr.ValueKind == JsonValueKind.Array
                ? arr.EnumerateArray().Where(x => !string.IsNullOrWhiteSpace(CloudMapping.Str(x, field)))
                    .Select(x => new LabeledValue(CloudMapping.Str(x, field)!, CloudMapping.Str(x, "type") is { Length: > 0 } t ? t.ToLowerInvariant() : null)).ToList()
                : [];
            string? birthday = null;
            if (p.TryGetProperty("birthdays", out var bds) && bds.ValueKind == JsonValueKind.Array && bds.EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.Object } bd
                && bd.TryGetProperty("date", out var date))
            {
                int Part(string n) => date.TryGetProperty(n, out var v) && v.TryGetInt32(out var i) ? i : 0;
                var (y, m, d) = (Part("year"), Part("month"), Part("day"));
                birthday = m is >= 1 and <= 12 && d is >= 1 and <= 31
                    ? (y > 0 ? y.ToString("D4", CultureInfo.InvariantCulture) : "-") + "-" + m.ToString("D2", CultureInfo.InvariantCulture) + "-" + d.ToString("D2", CultureInfo.InvariantCulture)
                    : null;
            }

            var org = p.TryGetProperty("organizations", out var orgs) && orgs.ValueKind == JsonValueKind.Array ? orgs.EnumerateArray().FirstOrDefault() : default;
            var card = new ContactCard
            {
                DisplayName = First("names", "displayName") ?? "", Emails = All("emailAddresses", "value"), Phones = All("phoneNumbers", "value"),
                Org = org.ValueKind == JsonValueKind.Object ? CloudMapping.Str(org, "name") : null,
                Title = org.ValueKind == JsonValueKind.Object ? CloudMapping.Str(org, "title") : null,
                Department = org.ValueKind == JsonValueKind.Object ? CloudMapping.Str(org, "department") : null,
                Notes = First("biographies", "value"), Website = First("urls", "value"), Addresses = All("addresses", "formattedValue"), Birthday = birthday,
                Nickname = First("nicknames", "value"),
            };
            var memberOf = p.TryGetProperty("memberships", out var ms) && ms.ValueKind == JsonValueKind.Array
                ? ms.EnumerateArray().Select(m => m.TryGetProperty("contactGroupMembership", out var cg) ? CloudMapping.Str(cg, "contactGroupResourceName") : null)
                    .OfType<string>().ToList()
                : [];
            card = card with
            {
                Favorite = memberOf.Contains("contactGroups/starred"),
                Categories = VCard.Categories(memberOf.Where(r => r is not ("contactGroups/starred" or "contactGroups/myContacts" or "contactGroups/all"))
                    .Select(r => groupNames.GetValueOrDefault(r)).OfType<string>()),
            };
            yield return new MigratedContact(KeyPrefix + "contact:" + CloudMapping.Str(p, "resourceName"), CloudMapping.Str(p, "etag"), card, null);
        }
    }

    public async IAsyncEnumerable<MigratedRule> RulesAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var labels = await LabelsAsync(ct);
        using var doc = await _api.JsonAsync(G + "/settings/filters", ct);
        if (doc is null || !doc.RootElement.TryGetProperty("filter", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (var f in arr.EnumerateArray())
        {
            var rule = CloudMapping.GmailFilter(f, id => labels.GetValueOrDefault(id));
            yield return rule with { Key = KeyPrefix + "rule:" + rule.Key, Version = CloudMapping.Version(f.GetRawText()) };
        }
    }

    public async IAsyncEnumerable<MigratedSignature>? SignaturesAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        using var doc = await _api.JsonAsync(G + "/settings/sendAs", ct);
        if (doc is null || !doc.RootElement.TryGetProperty("sendAs", out var arr) || arr.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (var s in arr.EnumerateArray())
        {
            if (CloudMapping.Str(s, "signature") is not { Length: > 0 } html || CloudMapping.Str(s, "sendAsEmail") is not { Length: > 0 } email)
            {
                continue;
            }

            var primary = s.TryGetProperty("isPrimary", out var ip) && ip.ValueKind == JsonValueKind.True;
            var isDefault = s.TryGetProperty("isDefault", out var id) && id.ValueKind == JsonValueKind.True;
            yield return new MigratedSignature(KeyPrefix + "signature:" + email.ToLowerInvariant(), "Gmail" + (primary ? "" : " - " + email), html,
                primary ? null : email.ToLowerInvariant(), isDefault || primary);
        }
    }

    public void Dispose() => _api.Dispose();
}
