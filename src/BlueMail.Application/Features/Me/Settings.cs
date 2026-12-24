using System.Text.Json;
using BlueMail.Application.Common;
using BlueMail.Domain.Common;
using BlueMail.Infrastructure.Localization;
using BlueMail.Infrastructure.Persistence;
using BlueMail.Infrastructure.Security;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.Me;

/// <summary>
/// Account settings (PROMPT 6.11; mail.user_settings). Stored as one JSON document; unknown or invalid values fall
/// back to the defaults below, so an old client can never store something the server cannot read.
/// </summary>
public sealed record MailSettings
{
    public int PageSize { get; init; } = 50;
    public string Density { get; init; } = "DEFAULT";

    /// <summary>Outlook "Text size" of the message list and reading pane: SMALL, MEDIUM, LARGE or XLARGE.</summary>
    public string TextSize { get; init; } = "MEDIUM";
    public string ReadingPane { get; init; } = "RIGHT"; // as Outlook: list and message side by side
    public bool ConversationView { get; init; } = true;

    /// <summary>Outlook View > Message preview: the first words of the text and the attachment names in the list.</summary>
    public bool PreviewText { get; init; } = true;

    /// <summary>Outlook "Preview links in email": a pasted link gets a card with the page's title and description.</summary>
    public bool LinkPreview { get; init; } = true;

    /// <summary>Outlook "Show sender images" in the message list.</summary>
    public bool ShowSenderImages { get; init; } = true;

    public bool PreviewAttachments { get; init; } = true;
    public int UndoSendSeconds { get; init; } = 10;
    public string DefaultReply { get; init; } = "REPLY";
    public string ExternalImages { get; init; } = "ASK";
    public bool KeyboardShortcuts { get; init; }
    public IReadOnlyList<string> InboxCategories { get; init; } = ["PRIMARY", "PROMOTIONS", "SOCIAL", "UPDATES", "FORUMS"];
    public string Theme { get; init; } = "SYSTEM";
    public bool SendAndArchive { get; init; }
    public string AutoAdvance { get; init; } = "LIST";
    public bool DesktopNotifications { get; init; }

    /// <summary>
    /// Outlook "Mark as read": IMMEDIATE when opened, DELAY after <see cref="MarkAsReadSeconds"/> in the reading pane,
    /// ON_LEAVE when the selection changes, NEVER (the user marks it).
    /// </summary>
    public string MarkAsRead { get; init; } = "IMMEDIATE";

    public int MarkAsReadSeconds { get; init; } = 5;

    /// <summary>Outlook calendar options: work days (0 = Sunday … 6 = Saturday) and work hours [start, end) in the user's zone.</summary>
    public IReadOnlyList<int> WorkDays { get; init; } = [1, 2, 3, 4, 5];

    public int WorkStartHour { get; init; } = 8;
    public int WorkEndHour { get; init; } = 17;

    /// <summary>Outlook "Show a second time zone" in the day and week views (an IANA zone), or null.</summary>
    public string? SecondTimeZone { get; init; }

    /// <summary>
    /// Outlook "AutoArchive": read messages in the Inbox older than this many days (not starred, not pinned) leave the
    /// Inbox; null = off.
    /// </summary>
    public int? AutoArchiveDays { get; init; }

    /// <summary>Outlook "Empty my Deleted Items folder when signing out" (the web app starts it on sign-out).</summary>
    public bool EmptyTrashOnSignOut { get; init; }

    /// <summary>Outlook "Play a sound" when new mail arrives (while the web app is open).</summary>
    public bool NewMailSound { get; init; }

    /// <summary>Outlook Trust Center "Read all standard mail in plain text": no HTML is shown unless asked for one message.</summary>
    public bool ReadAsPlainText { get; init; }

    /// <summary>Outlook Trust Center "Add digital signature to outgoing messages" (S/MIME, needs an imported certificate).</summary>
    public bool SmimeSignAll { get; init; }

    /// <summary>Outlook Trust Center "Encrypt contents and attachments for outgoing messages" (S/MIME).</summary>
    public bool SmimeEncryptAll { get; init; }

    /// <summary>Outlook "Message format › font": DEFAULT, SANS, SERIF or MONO for the text of new messages and replies.</summary>
    public string ComposeFontFamily { get; init; } = "DEFAULT";

    /// <summary>Outlook default font size: DEFAULT, SMALL, LARGE or HUGE.</summary>
    public string ComposeFontSize { get; init; } = "DEFAULT";

    /// <summary>CSS of the default fonts (the same stacks as the web editor's font menu).</summary>
    public static readonly IReadOnlyDictionary<string, string> ComposeFontFamilies = new Dictionary<string, string>
    {
        ["SANS"] = "system-ui, -apple-system, 'Segoe UI', Roboto, 'Noto Sans', Arial, sans-serif",
        ["SERIF"] = "Georgia, 'Times New Roman', 'Noto Serif', serif",
        ["MONO"] = "ui-monospace, 'Cascadia Mono', Consolas, 'Noto Sans Mono', monospace",
    };

    public static readonly IReadOnlyDictionary<string, string> ComposeFontSizes = new Dictionary<string, string>
    {
        ["SMALL"] = "12px", ["LARGE"] = "18px", ["HUGE"] = "24px",
    };

    /// <summary>Outlook "Compose messages in this format": HTML or PLAIN (new messages start that way).</summary>
    public string ComposeFormat { get; init; } = "HTML";

    /// <summary>Outlook "Events from email": bookings (flights, hotels, tables, tickets…) in authenticated mail go on my calendar.</summary>
    public bool EventsFromEmail { get; init; }

    /// <summary>Outlook "Delete invitations and responses that have been updated": outdated meeting mail goes to Trash.</summary>
    public bool DeleteUpdatedInvitations { get; init; }

    /// <summary>Outlook "Show declined events": meetings I declined stay on my own calendar (struck through, never busy).</summary>
    public bool ShowDeclinedEvents { get; init; }

    /// <summary>Outlook calendar "Time scale": minutes per row of the day and week grid (5, 6, 10, 15, 30 or 60).</summary>
    public int CalendarTimeScale { get; init; } = 30;

    public static readonly int[] CalendarTimeScales = [5, 6, 10, 15, 30, 60];

    /// <summary>Outlook calendar options "Show week numbers" (ISO 8601).</summary>
    public bool ShowWeekNumbers { get; init; }

    /// <summary>Outlook "Add a global calendar" with the Vietnamese lunar calendar: the lunar date under each day.</summary>
    public bool ShowLunarDates { get; init; }

    /// <summary>Outlook "Default reminders": minutes before a new event (0-10080), or null for none.</summary>
    public int? DefaultReminderMinutes { get; init; } = 10;

    /// <summary>Outlook "Conversation settings": NEWEST_FIRST (newest message on top) or OLDEST_FIRST.</summary>
    public string ConversationOrder { get; init; } = "OLDEST_FIRST";

    /// <summary>Outlook "Read receipts" for mail that asks for one: ASK each time, ALWAYS send, NEVER send.</summary>
    public string ReadReceipts { get; init; } = "ASK";

    /// <summary>Outlook Junk options "Also trust email from my Contacts" (only when DMARC passed).</summary>
    public bool TrustContacts { get; init; } = true;

    /// <summary>Outlook "Automatically add people I email to the Safe Senders List": people you wrote to are trusted (DMARC pass).</summary>
    public bool TrustPeopleIEmail { get; init; }

    /// <summary>Outlook Junk options "International › Blocked Top-Level Domain List": mail from these TLDs goes to Spam (safe senders excepted).</summary>
    public IReadOnlyList<string> BlockedTopLevelDomains { get; init; } = [];

    public const int MaxBlockedTopLevelDomains = 100;

    /// <summary>Outlook "International › Blocked Encodings List": groups from <see cref="BlockedEncodings.Groups"/>.</summary>
    public IReadOnlyList<string> BlockedEncodings { get; init; } = [];

    /// <summary>
    /// Outlook "Safe Recipients": mail addressed (To/Cc) to one of these addresses or domains - usually a mailing list the user
    /// is on - is not moved to Spam, unless DMARC failed or the verdict is final.
    /// </summary>
    public IReadOnlyList<string> SafeRecipients { get; init; } = [];

    public const int MaxSafeRecipients = 200;

    /// <summary>Outlook "Add Holidays": a country (VN, US) whose public holidays show on the user's own calendar; null = none.</summary>
    public string? HolidayCountry { get; init; }

    /// <summary>Lists pinned at the top of the folder pane (Outlook "Favorites"): web paths /mail/inbox, /mail/label/{id}.</summary>
    public IReadOnlyList<string> Favorites { get; init; } = ["/mail/inbox", "/mail/sent", "/mail/drafts"];

    public const int MaxFavorites = 20;

    /// <summary>Outlook "Quick Steps": named sequences of mail actions run with one click.</summary>
    public IReadOnlyList<QuickStep> QuickSteps { get; init; } = [];

    /// <summary>Outlook "Customize actions": the buttons shown when hovering a conversation in the list, in order.</summary>
    public IReadOnlyList<string> HoverActions { get; init; } = ["archive", "trash", "pin", "read"];

    public static readonly IReadOnlySet<string> HoverActionNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "archive", "trash", "pin", "read", "flag", "snooze", "spam",
    };

    public const int MaxHoverActions = 4;

    public const int MaxQuickSteps = 20;
    public const int MaxQuickStepActions = 5;

    /// <summary>Outlook "Calendar groups": named sets of calendars shared with the user, opened together.</summary>
    public IReadOnlyList<CalendarGroup> CalendarGroups { get; init; } = [];

    public const int MaxCalendarGroups = 20;
    public const int MaxCalendarGroupMembers = 30;

    /// <summary>Outlook "Search Folders": named saved searches shown in the folder pane (the query language of the search box).</summary>
    public IReadOnlyList<SearchFolder> SearchFolders { get; init; } = [];

    public const int MaxSearchFolders = 20;

    /// <summary>
    /// Outlook calendar "Conditional formatting": rules, in order, that show matching events in a colour (the first match wins;
    /// the event keeps its own colour).
    /// </summary>
    public IReadOnlyList<CalendarFormatRule> CalendarFormatting { get; init; } = [];

    public const int MaxCalendarFormatRules = 20;
    public static readonly string[] CalendarFormatFields = ["SUBJECT", "ORGANIZER", "LOCATION"];

    /// <summary>What a Quick Step may do: reversible actions only (no delete forever, no spam/phishing reports).</summary>
    public static readonly IReadOnlySet<string> QuickStepActions = new HashSet<string>(StringComparer.Ordinal)
    {
        "markRead", "markUnread", "star", "unstar", "important", "notImportant", "archive", "moveToInbox", "trash", "addLabel", "removeLabel", "moveTo", "mute",
    };

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static string Cut(string s, int max) => TextCut.At(s, max);

    /// <summary>
    /// <see cref="Normalize"/> drops what does not fit, as it must for what is stored: a change that would lose something is refused
    /// instead. The 21st calendar group, a mistyped safe recipient were "saved" and gone (BUG-689).
    /// </summary>
    public static void RefuseWhatWouldBeLost(string name, JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var max = name switch
        {
            "favorites" => MaxFavorites,
            "quickSteps" => MaxQuickSteps,
            "calendarGroups" => MaxCalendarGroups,
            "searchFolders" => MaxSearchFolders,
            "calendarFormatting" => MaxCalendarFormatRules,
            "safeRecipients" => MaxSafeRecipients,
            "blockedTopLevelDomains" => MaxBlockedTopLevelDomains,
            _ => int.MaxValue,
        };
        if (value.GetArrayLength() > max)
        {
            throw AppException.BadRequest("settings_list_full", new Dictionary<string, object?> { ["max"] = max });
        }

        Func<string, bool>? valid = name switch
        {
            "safeRecipients" => x => x.Length <= 320 && Rules.BlockSenderHandler.IsValid(x),
            "blockedTopLevelDomains" => IsTopLevelDomain,
            _ => null,
        };
        if (valid is not null && value.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).FirstOrDefault(x => !valid(x)) is { } wrong)
        {
            throw AppException.BadRequest("settings_entry_invalid", new Dictionary<string, object?> { ["value"] = Cut(wrong, 100) });
        }
    }

    private static bool IsTopLevelDomain(string value)
    {
        var x = value.Trim().TrimStart('.');
        return x.Length is >= 2 and <= 63 && x.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') && char.IsAsciiLetter(x[0]);
    }

    public static MailSettings Parse(string? json)
    {
        try
        {
            return Normalize(json is null ? new MailSettings() : JsonSerializer.Deserialize<MailSettings>(json, Json) ?? new MailSettings());
        }
        catch (JsonException)
        {
            return new MailSettings();
        }
    }

    public static readonly string[] Categories = ["PRIMARY", "PROMOTIONS", "SOCIAL", "UPDATES", "FORUMS"];

    /// <summary>Syntax only (UTC): dates are read in the user's zone when the folder is opened.</summary>
    private static bool ParsesAsSearch(string? query)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Length > MailStore.Search.SearchParser.MaxLength)
        {
            return false;
        }

        try
        {
            return MailStore.Search.SearchParser.Parse(query, MailStore.Search.SearchContext.Utc()) is not null;
        }
        catch (MailStore.Search.SearchSyntaxException)
        {
            return false;
        }
    }

    public static MailSettings Normalize(MailSettings s)
    {
        var d = new MailSettings();
        return s with
        {
            PageSize = s.PageSize is 25 or 50 or 100 ? s.PageSize : d.PageSize,
            Density = s.Density is "DEFAULT" or "COMFORTABLE" or "COMPACT" ? s.Density : d.Density,
            TextSize = s.TextSize is "SMALL" or "MEDIUM" or "LARGE" or "XLARGE" ? s.TextSize : d.TextSize,
            ComposeFontFamily = ComposeFontFamilies.ContainsKey(s.ComposeFontFamily ?? "") ? s.ComposeFontFamily! : d.ComposeFontFamily,
            ComposeFontSize = ComposeFontSizes.ContainsKey(s.ComposeFontSize ?? "") ? s.ComposeFontSize! : d.ComposeFontSize,
            CalendarTimeScale = CalendarTimeScales.Contains(s.CalendarTimeScale) ? s.CalendarTimeScale : d.CalendarTimeScale,
            ReadingPane = s.ReadingPane is "NONE" or "RIGHT" or "BELOW" ? s.ReadingPane : d.ReadingPane,
            UndoSendSeconds = s.UndoSendSeconds is 5 or 10 or 20 or 30 ? s.UndoSendSeconds : d.UndoSendSeconds,
            DefaultReply = s.DefaultReply is "REPLY" or "REPLY_ALL" ? s.DefaultReply : d.DefaultReply,
            ExternalImages = s.ExternalImages is "ASK" or "ALWAYS" ? s.ExternalImages : d.ExternalImages,
            // Primary is always there; the order is fixed (as Gmail).
            InboxCategories = Categories.Where(c => c == "PRIMARY" || (s.InboxCategories ?? []).Contains(c)).ToList(),
            Theme = s.Theme is "SYSTEM" or "LIGHT" or "DARK" ? s.Theme : d.Theme,
            AutoAdvance = s.AutoAdvance is "LIST" or "NEWER" or "OLDER" ? s.AutoAdvance : d.AutoAdvance,
            ReadReceipts = s.ReadReceipts is "ASK" or "ALWAYS" or "NEVER" ? s.ReadReceipts : d.ReadReceipts,
            MarkAsRead = s.MarkAsRead is "IMMEDIATE" or "DELAY" or "ON_LEAVE" or "NEVER" ? s.MarkAsRead : d.MarkAsRead,
            MarkAsReadSeconds = Math.Clamp(s.MarkAsReadSeconds, 1, 60),
            WorkDays = (s.WorkDays ?? d.WorkDays).Where(x => x is >= 0 and <= 6).Distinct().Order().ToList() is { Count: > 0 } days ? days : d.WorkDays,
            WorkStartHour = s.WorkStartHour is >= 0 and <= 23 && s.WorkEndHour > s.WorkStartHour && s.WorkEndHour <= 24 ? s.WorkStartHour : d.WorkStartHour,
            WorkEndHour = s.WorkStartHour is >= 0 and <= 23 && s.WorkEndHour > s.WorkStartHour && s.WorkEndHour <= 24 ? s.WorkEndHour : d.WorkEndHour,
            HolidayCountry = s.HolidayCountry is { } hc && Calendar.PublicHolidays.Countries.Contains(hc) ? hc : null,
            BlockedEncodings = (s.BlockedEncodings ?? []).Where(Me.BlockedEncodings.Groups.ContainsKey).Distinct().ToList(),
            SafeRecipients = (s.SafeRecipients ?? []).Where(x => x is { Length: > 0 and <= 320 } && Rules.BlockSenderHandler.IsValid(x))
                .Select(Rules.BlockSenderHandler.Normalize).Distinct().Take(MaxSafeRecipients).ToList(),
            BlockedTopLevelDomains = (s.BlockedTopLevelDomains ?? []).Where(IsTopLevelDomain).Select(x => x.Trim().TrimStart('.').ToLowerInvariant())
                .Distinct().Take(MaxBlockedTopLevelDomains).ToList(),
            ComposeFormat = s.ComposeFormat is "HTML" or "PLAIN" ? s.ComposeFormat : d.ComposeFormat,
            AutoArchiveDays = s.AutoArchiveDays is >= 1 and <= 3650 ? s.AutoArchiveDays : null,
            DefaultReminderMinutes = s.DefaultReminderMinutes is null or (>= 0 and <= 10_080) ? s.DefaultReminderMinutes : d.DefaultReminderMinutes,
            SecondTimeZone = s.SecondTimeZone is { Length: > 0 and <= 64 } z && TimeZoneInfo.TryFindSystemTimeZoneById(z, out _) ? z : null,
            ConversationOrder = s.ConversationOrder is "NEWEST_FIRST" or "OLDEST_FIRST" ? s.ConversationOrder : d.ConversationOrder,
            HoverActions = (s.HoverActions ?? d.HoverActions).Where(HoverActionNames.Contains).Distinct(StringComparer.Ordinal).Take(MaxHoverActions).ToList(),
            Favorites = (s.Favorites ?? d.Favorites).Where(f => f is { Length: > 6 and <= 64 } && f.StartsWith("/mail/", StringComparison.Ordinal))
                .Distinct(StringComparer.Ordinal).Take(MaxFavorites).ToList(),
            QuickSteps = (s.QuickSteps ?? []).Where(q => q is not null && !string.IsNullOrWhiteSpace(q.Name))
                .Select(q => new QuickStep(q.Id is { Length: > 0 and <= 40 } id ? id : Guid.NewGuid().ToString("N"),
                    TextCut.At(q.Name.Trim(), 40),
                    (q.Actions ?? []).Where(a => a is not null && QuickStepActions.Contains(a.Action)
                                                 && (a.Action is not ("addLabel" or "removeLabel" or "moveTo") || a.LabelId is not null))
                        .Select(a => new QuickStepAction(a.Action, a.Action is "addLabel" or "removeLabel" or "moveTo" ? a.LabelId : null))
                        .Take(MaxQuickStepActions).ToList()))
                .Where(q => q.Actions.Count > 0).DistinctBy(q => q.Id).Take(MaxQuickSteps).ToList(),
            // Members are user ids; who may be seen is checked when the calendar is read (CalendarPermissions).
            CalendarGroups = (s.CalendarGroups ?? []).Where(g => g is not null && !string.IsNullOrWhiteSpace(g.Name))
                .Select(g => new CalendarGroup(g.Id is { Length: > 0 and <= 40 } id ? id : Guid.NewGuid().ToString("N"),
                    TextCut.At(g.Name.Trim(), 40),
                    (g.Members ?? []).Where(m => m != Guid.Empty).Distinct().Take(MaxCalendarGroupMembers).ToList()))
                .Where(g => g.Members.Count > 0).DistinctBy(g => g.Id).Take(MaxCalendarGroups).ToList(),
            // A query that does not parse is dropped: the folder could never be opened.
            SearchFolders = (s.SearchFolders ?? []).Where(f => f is not null && !string.IsNullOrWhiteSpace(f.Name) && ParsesAsSearch(f.Query))
                .Select(f => new SearchFolder(f.Id is { Length: > 0 and <= 40 } id ? id : Guid.NewGuid().ToString("N"),
                    TextCut.At(f.Name.Trim(), 40), f.Query.Trim()))
                .DistinctBy(f => f.Id).Take(MaxSearchFolders).ToList(),
            // A rule needs a known field, some text to look for and one of the event colours.
            CalendarFormatting = (s.CalendarFormatting ?? []).Where(r => r is not null && !string.IsNullOrWhiteSpace(r.Contains)
                    && CalendarFormatFields.Contains(r.Field?.Trim().ToUpperInvariant()) && Calendar.CalendarLimits.Colors.Contains(r.Color))
                .Select(r => new CalendarFormatRule(r.Id is { Length: > 0 and <= 40 } id ? id : Guid.NewGuid().ToString("N"),
                    Cut(string.IsNullOrWhiteSpace(r.Name) ? r.Contains.Trim() : r.Name.Trim(), 40), r.Field.Trim().ToUpperInvariant(), Cut(r.Contains.Trim(), 100), r.Color,
                    r.Enabled))
                .DistinctBy(r => r.Id).Take(MaxCalendarFormatRules).ToList(),
        };
    }
}

public sealed record GetSettingsQuery : IRequest<MailSettings>;

public sealed class GetSettingsHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<GetSettingsQuery, MailSettings>
{
    public async Task<MailSettings> Handle(GetSettingsQuery q, CancellationToken ct) =>
        MailSettings.Parse(await db.UserSettings.AsNoTracking().Where(s => s.UserId == me.UserId).Select(s => s.Settings).FirstOrDefaultAsync(ct));
}

public sealed record SaveSettingsCommand(MailSettings Settings) : IRequest<MailSettings>;

public sealed class SaveSettingsHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<SaveSettingsCommand, MailSettings>
{
    public async Task<MailSettings> Handle(SaveSettingsCommand c, CancellationToken ct)
    {
        var s = MailSettings.Normalize(c.Settings);
        var row = await db.UserSettings.FirstOrDefaultAsync(x => x.UserId == me.UserId, ct);
        if (row is null)
        {
            row = new Domain.Mail.UserSettings { UserId = me.UserId, TenantId = me.TenantId };
            db.UserSettings.Add(row);
        }

        row.Settings = JsonSerializer.Serialize(s, MailSettings.Json);
        row.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return s;
    }
}

/// <summary>
/// Changes the settings given and leaves the others as they are now. With the whole document sent back at each change, a page opened long
/// ago, or two changes in a row, undid what was set elsewhere, "do not load outside images" included (BUG-529).
/// </summary>
public sealed record ChangeSettingsCommand(JsonElement Changes) : IRequest<MailSettings>;

public sealed class ChangeSettingsHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<ChangeSettingsCommand, MailSettings>
{
    public async Task<MailSettings> Handle(ChangeSettingsCommand c, CancellationToken ct)
    {
        if (c.Changes.ValueKind != JsonValueKind.Object)
        {
            throw new ValidationFailedException([new FieldError("", ValidationCodes.InvalidFormat)]);
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($$"""
            INSERT INTO mail.user_settings (user_id, tenant_id, settings, updated_at) VALUES ({{me.UserId}}, {{me.TenantId}}, '{}'::jsonb, now())
            ON CONFLICT (user_id) DO NOTHING
            """, ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM mail.user_settings WHERE user_id = {me.UserId} FOR UPDATE", ct); // changes take turns
        var row = await db.UserSettings.FirstAsync(x => x.UserId == me.UserId, ct);
        var merged = JsonSerializer.SerializeToNode(MailSettings.Parse(row.Settings), MailSettings.Json)!.AsObject();
        MailSettings s;
        try
        {
            foreach (var p in c.Changes.EnumerateObject())
            {
                merged[p.Name] = JsonSerializer.SerializeToNode(p.Value);
                MailSettings.RefuseWhatWouldBeLost(p.Name, p.Value);
            }

            s = MailSettings.Normalize(merged.Deserialize<MailSettings>(MailSettings.Json)!);
        }
        catch (JsonException e)
        {
            throw new ValidationFailedException([new FieldError(e.Path?.TrimStart('$', '.') ?? "", ValidationCodes.InvalidFormat)]);
        }

        row.Settings = JsonSerializer.Serialize(s, MailSettings.Json);
        row.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return s;
    }
}

/// <summary>
/// Language, time zone, clock and week start of the account (PROMPT 6.11 "Chung"). The name is BlueID's (docs/13), changed in its
/// portal; language and time zone chosen here win over BlueID's profile from then on (BUG-107).
/// </summary>
public sealed record SaveProfileCommand(string? Locale, string? TimeZone, string? HourCycle, int? WeekStart) : IRequest<Unit>;

public sealed class SaveProfileValidator : AbstractValidator<SaveProfileCommand>
{
    public SaveProfileValidator()
    {
        RuleFor(x => x.Locale).Must(l => l is null || JsonStringLocalizerFactory.Languages.Contains(l)).WithErrorCode("invalid_option");
        RuleFor(x => x.TimeZone).Must(tz => tz is null || TimeZoneInfo.TryFindSystemTimeZoneById(tz, out _)).WithErrorCode(ValidationCodes.InvalidFormat);
        RuleFor(x => x.HourCycle).Must(h => h is null or "h12" or "h23").WithErrorCode("invalid_option");
        RuleFor(x => x.WeekStart).InclusiveBetween(0, 6).When(x => x.WeekStart is not null);
    }
}

public sealed class SaveProfileHandler(BlueMailDbContext db, ICurrentUser me, ISessionValidator sessions, BlueMail.Application.Features.BlueId.BlueIdDirectoryMirror mirror)
    : IRequestHandler<SaveProfileCommand, Unit>
{
    public async Task<Unit> Handle(SaveProfileCommand c, CancellationToken ct)
    {
        var u = await db.Users.FirstAsync(x => x.Id == me.UserId, ct);
        u.Locale = c.Locale;
        u.TimeZone = c.TimeZone;
        u.RegionalSettingsChosenAt = DateTimeOffset.UtcNow;
        u.HourCycle = c.HourCycle;
        u.WeekStart = c.WeekStart;
        await db.SaveChangesAsync(ct);
        mirror.Forget(me.UserId); // the next request reads the new language and time zone
        await sessions.InvalidateUserAsync(me.UserId); // cached session state carries the locale
        return Unit.Value;
    }
}

public sealed record QuickStepAction(string Action, Guid? LabelId);

public sealed record QuickStep(string Id, string Name, IReadOnlyList<QuickStepAction> Actions);

public sealed record CalendarGroup(string Id, string Name, IReadOnlyList<Guid> Members);

public sealed record SearchFolder(string Id, string Name, string Query);

/// <summary>One Outlook "Conditional formatting" rule: events whose <paramref name="Field"/> contains the text show in <paramref name="Color"/>.</summary>
public sealed record CalendarFormatRule(string Id, string Name, string Field, string Contains, string Color, bool Enabled = true);

/// <summary>
/// Language groups of Outlook's "Blocked Encodings List" and the MIME charsets (RFC 2046 / IANA names) each one covers.
/// Unicode (UTF-8) and Western encodings are never blocked: everyone uses them.
/// </summary>
public static class BlockedEncodings
{
    public static readonly IReadOnlyDictionary<string, string[]> Groups = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["ARABIC"] = ["windows-1256", "iso-8859-6", "iso-8859-6-i", "iso-8859-6-e", "asmo-708"],
        ["BALTIC"] = ["windows-1257", "iso-8859-4", "iso-8859-13"],
        ["CENTRAL_EUROPEAN"] = ["windows-1250", "iso-8859-2"],
        ["CHINESE_SIMPLIFIED"] = ["gb2312", "gbk", "gb18030", "hz-gb-2312", "x-gbk", "euc-cn"],
        ["CHINESE_TRADITIONAL"] = ["big5", "big5-hkscs", "x-big5", "cp950"],
        ["CYRILLIC"] = ["koi8-r", "koi8-u", "windows-1251", "iso-8859-5", "ibm866", "cp866", "x-mac-cyrillic"],
        ["GREEK"] = ["windows-1253", "iso-8859-7"],
        ["HEBREW"] = ["windows-1255", "iso-8859-8", "iso-8859-8-i"],
        ["JAPANESE"] = ["shift_jis", "shift-jis", "sjis", "windows-31j", "cp932", "iso-2022-jp", "euc-jp"],
        ["KOREAN"] = ["euc-kr", "ks_c_5601-1987", "iso-2022-kr", "cp949"],
        ["THAI"] = ["windows-874", "tis-620", "iso-8859-11"],
        ["TURKISH"] = ["windows-1254", "iso-8859-9"],
    };

    /// <summary>Whether one of the message's text charsets belongs to a blocked group.</summary>
    public static bool Matches(IEnumerable<string?> charsets, IReadOnlyList<string> blockedGroups)
    {
        if (blockedGroups.Count == 0)
        {
            return false;
        }

        var blocked = blockedGroups.SelectMany(g => Groups.GetValueOrDefault(g) ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return charsets.Any(c => c is not null && blocked.Contains(c.Trim().Trim('"')));
    }
}

