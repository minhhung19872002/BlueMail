using System.Globalization;
using System.Text;
using System.Text.Json;
using BlueMail.Application.Features.Calendar;
using BlueMail.Application.Features.Contacts;
using BlueMail.Application.Features.Rules;
using BlueMail.Domain.Mail;

namespace BlueMail.Application.Features.Migration.Cloud;

/// <summary>An event as both sources give it, in BlueMail's terms. A changed occurrence of a series has its own UID (<see cref="Invites.SplitUid"/>).</summary>
public sealed record MigratedEvent(
    string Key,
    string? Version,
    string Uid,
    string Summary,
    string? Location,
    string? Description,
    DateTimeOffset Start,
    DateTimeOffset End,
    bool AllDay,
    string TimeZone,
    string? RecurrenceRule,
    IReadOnlyList<DateTimeOffset> ExceptionDates,
    string? OrganizerEmail,
    string? OrganizerName,
    bool IsOrganizer,
    IReadOnlyList<MigratedAttendee> Attendees,
    string? MyResponse,
    bool Cancelled,
    int? ReminderMinutes,
    string ShowAs,
    bool Private,
    string? Color = null);

public sealed record MigratedAttendee(string? Name, string Address, string Response);

public sealed record MigratedContact(string Key, string? Version, ContactCard Card, string? Folder);

/// <summary>
/// A source rule in BlueMail's filter terms. <see cref="Unmapped"/> names why it cannot be carried over (whole or in
/// part: <see cref="Dropped"/> lists the actions left out); such rules are reported, never guessed.
/// </summary>
public sealed record MigratedRule(string Key, string? Version, string Name, bool Enabled, string? Criteria, FilterActions Actions,
    IReadOnlyList<IReadOnlyList<string>> LabelPaths, string? Unmapped, IReadOnlyList<string> Dropped);

public sealed record MigratedSignature(string Key, string Name, string Html, string? FromAddress, bool IsDefault);

/// <summary>
/// The pure part of moving from Microsoft 365 and Google Workspace (docs/00 D45): recurrence patterns, rules/filters,
/// answers and time zones. Inputs are the APIs' JSON; anything not understood is reported, not guessed.
/// </summary>
public static partial class CloudMapping
{
    // ---------- Microsoft Graph recurrence (patternedRecurrence) -> RRULE ----------

    private static readonly Dictionary<string, string> GraphDays = new(StringComparer.OrdinalIgnoreCase)
    {
        ["sunday"] = "SU", ["monday"] = "MO", ["tuesday"] = "TU", ["wednesday"] = "WE", ["thursday"] = "TH", ["friday"] = "FR", ["saturday"] = "SA",
    };

    private static readonly Dictionary<string, int> GraphIndex = new(StringComparer.OrdinalIgnoreCase)
    {
        ["first"] = 1, ["second"] = 2, ["third"] = 3, ["fourth"] = 4, ["last"] = -1,
    };

    /// <summary>
    /// RRULE of a Graph patternedRecurrence; null when there is none or it cannot be written (then only the first occurrence
    /// is kept and the caller reports it). An end date becomes UNTIL at the end of that day in <paramref name="zone"/>.
    /// </summary>
    /// <summary>The BlueMail colour nearest to an Outlook category colour (preset0 red … preset24 dark cranberry); null for "none".</summary>
    public static string? OutlookColor(string? preset) => preset switch
    {
        "preset0" or "preset9" or "preset15" or "preset24" => "red",
        "preset1" or "preset2" or "preset3" or "preset16" or "preset17" or "preset18" => "orange",
        "preset4" or "preset6" or "preset19" or "preset21" => "green",
        "preset5" or "preset20" => "teal",
        "preset7" or "preset22" => "blue",
        "preset8" or "preset23" => "purple",
        "preset10" or "preset11" or "preset12" or "preset13" or "preset14" => "gray",
        _ => null,
    };

    /// <summary>The BlueMail colour nearest to a Google Calendar event colorId (1 lavender … 11 tomato).</summary>
    public static string? GoogleColor(string? colorId) => colorId switch
    {
        "1" or "3" => "purple",
        "2" or "10" => "green",
        "4" or "11" => "red",
        "5" or "6" => "orange",
        "7" => "teal",
        "8" => "gray",
        "9" => "blue",
        _ => null,
    };

    public static string? GraphRecurrence(JsonElement recurrence, TimeZoneInfo zone)
    {
        if (recurrence.ValueKind != JsonValueKind.Object || !recurrence.TryGetProperty("pattern", out var p) || p.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var type = Str(p, "type");
        var interval = p.TryGetProperty("interval", out var iv) && iv.TryGetInt32(out var i) && i > 0 ? i : 1;
        var days = p.TryGetProperty("daysOfWeek", out var dw) && dw.ValueKind == JsonValueKind.Array
            ? dw.EnumerateArray().Select(d => GraphDays.GetValueOrDefault(Text(d) ?? "")).ToList()
            : [];
        if (days.Any(d => d is null))
        {
            return null;
        }

        var index = GraphIndex.GetValueOrDefault(Str(p, "index") ?? "first", 1);
        var dayOfMonth = p.TryGetProperty("dayOfMonth", out var dm) && dm.TryGetInt32(out var d1) ? d1 : 0;
        var month = p.TryGetProperty("month", out var mo) && mo.TryGetInt32(out var m1) ? m1 : 0;
        var sb = new StringBuilder();
        switch (type)
        {
            case "daily":
                sb.Append("FREQ=DAILY");
                break;
            case "weekly":
                if (days.Count == 0)
                {
                    return null;
                }

                sb.Append("FREQ=WEEKLY;BYDAY=").Append(string.Join(',', days));
                if (Str(p, "firstDayOfWeek") is { } wkst && GraphDays.TryGetValue(wkst, out var w) && w != "MO")
                {
                    sb.Append(";WKST=").Append(w);
                }

                break;
            case "absoluteMonthly":
                if (dayOfMonth is < 1 or > 31)
                {
                    return null;
                }

                sb.Append("FREQ=MONTHLY;").Append(DayOrLast(dayOfMonth, null));
                break;
            case "relativeMonthly":
                if (days.Count == 0)
                {
                    return null;
                }

                sb.Append("FREQ=MONTHLY;").Append(NthOf(days, index));
                break;
            case "absoluteYearly":
                if (dayOfMonth is < 1 or > 31 || month is < 1 or > 12)
                {
                    return null;
                }

                sb.Append("FREQ=YEARLY;BYMONTH=").Append(month.ToString(CultureInfo.InvariantCulture)).Append(';')
                    .Append(DayOrLast(dayOfMonth, month));
                break;
            case "relativeYearly":
                if (days.Count == 0 || month is < 1 or > 12)
                {
                    return null;
                }

                sb.Append("FREQ=YEARLY;BYMONTH=").Append(month.ToString(CultureInfo.InvariantCulture)).Append(';').Append(NthOf(days, index));
                break;
            default:
                return null;
        }

        if (interval > 1)
        {
            sb.Append(";INTERVAL=").Append(interval.ToString(CultureInfo.InvariantCulture));
        }

        if (recurrence.TryGetProperty("range", out var r) && r.ValueKind == JsonValueKind.Object)
        {
            switch (Str(r, "type"))
            {
                case "endDate" when DateOnly.TryParse(Str(r, "endDate"), CultureInfo.InvariantCulture, out var end):
                    // The last day counts whole: UNTIL is the end of that day in the series' zone.
                    var last = end.ToDateTime(new TimeOnly(23, 59, 59));
                    var utc = new DateTimeOffset(last, zone.GetUtcOffset(last)).UtcDateTime;
                    sb.Append(";UNTIL=").Append(utc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture));
                    break;
                case "numbered" when r.TryGetProperty("numberOfOccurrences", out var n) && n.TryGetInt32(out var count) && count > 0:
                    sb.Append(";COUNT=").Append(Math.Min(count, 10_000).ToString(CultureInfo.InvariantCulture));
                    break;
            }
        }

        var rule = sb.ToString();
        return Calendar.RecurrenceRule.Parse(rule) is null ? null : rule;
    }

    /// <summary>
    /// Outlook's "day 31 of every month" is the last day of a shorter month; BYMONTHDAY=31 leaves such months out (RFC 5545), and the
    /// monthly closing was on the calendar 7 times a year (BUG-710). <paramref name="month"/>: the one month of a yearly rule.
    /// </summary>
    private static string DayOrLast(int day, int? month) =>
        day <= (month is { } m ? DateTime.DaysInMonth(2001, m) : 28) ? "BYMONTHDAY=" + day.ToString(CultureInfo.InvariantCulture)
        : month is not null || day == 31 ? "BYMONTHDAY=-1"
        : "BYMONTHDAY=" + string.Join(',', Enumerable.Range(28, day - 27).Select(d => d.ToString(CultureInfo.InvariantCulture))) + ";BYSETPOS=-1";

    /// <summary>"The second Tuesday", or with several days "the first weekday" (BUG-710).</summary>
    private static string NthOf(IReadOnlyList<string?> days, int index)
    {
        var n = index.ToString(CultureInfo.InvariantCulture);
        return days.Count == 1 ? "BYDAY=" + n + days[0] : "BYDAY=" + string.Join(',', days) + ";BYSETPOS=" + n;
    }

    // ---------- time zones ----------

    /// <summary>An IANA zone for a Windows (Graph) or IANA (Google) zone name; UTC when unknown.</summary>
    public static string Zone(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "UTC";
        }

        if (TimeZoneInfo.TryConvertWindowsIdToIanaId(name, out var iana))
        {
            return iana;
        }

        return TimeZoneInfo.TryFindSystemTimeZoneById(name, out var z) ? (z.HasIanaId ? z.Id : TimeZoneInfo.TryConvertWindowsIdToIanaId(z.Id, out var i2) ? i2 : "UTC") : "UTC";
    }

    // ---------- answers and availability ----------

    public static string GraphResponse(string? response) => response switch
    {
        "accepted" or "organizer" => "ACCEPTED",
        "tentativelyAccepted" => "TENTATIVE",
        "declined" => "DECLINED",
        _ => "NEEDS-ACTION",
    };

    public static string GoogleResponse(string? response) => response switch
    {
        "accepted" => "ACCEPTED",
        "tentative" => "TENTATIVE",
        "declined" => "DECLINED",
        _ => "NEEDS-ACTION",
    };

    public static string GraphShowAs(string? showAs) => showAs switch
    {
        "free" => ShowAs.Free,
        "tentative" => ShowAs.Tentative,
        "oof" => ShowAs.OutOfOffice,
        "workingElsewhere" => ShowAs.WorkingElsewhere,
        _ => ShowAs.Busy,
    };

    // ---------- Outlook inbox rules (Graph messageRule) -> filters ----------

    /// <summary>What a rule's folder is when it is Outlook's Archive: no system label here, mail out of the Inbox.</summary>
    public const string Archive = "ARCHIVE";

    private static readonly HashSet<string> KnownGraphConditions = new(StringComparer.Ordinal)
    {
        "fromAddresses", "senderContains", "subjectContains", "bodyContains", "bodyOrSubjectContains", "sentToAddresses", "recipientContains",
        "hasAttachments", "sentToMe", "sentCcMe", "headerContains",
    };

    /// <summary>
    /// A Graph inbox rule as a filter: conditions (AND; values of one condition OR) become a search query, exceptions are
    /// negated; folders are named by <paramref name="folderPath"/> (null for a folder that is not known).
    /// </summary>
    public static MigratedRule GraphRule(JsonElement rule, Func<string, (string? System, IReadOnlyList<string>? Path)> folderPath)
    {
        var key = Str(rule, "id") ?? "";
        var name = Str(rule, "displayName") ?? "";
        var enabled = !rule.TryGetProperty("isEnabled", out var en) || en.ValueKind != JsonValueKind.False;
        var version = Str(rule, "sequence") ?? (rule.TryGetProperty("sequence", out var sq) ? sq.ToString() : null);
        var dropped = new List<string>();
        MigratedRule Unmapped(string why) => new(key, version, name, enabled, null, new FilterActions(), [], why, dropped);

        if (rule.TryGetProperty("hasError", out var he) && he.ValueKind == JsonValueKind.True)
        {
            return Unmapped("rule_has_error");
        }

        var (query, problem) = GraphConditions(rule.TryGetProperty("conditions", out var c) ? c : default, " ");
        if (problem is not null)
        {
            return Unmapped(problem);
        }

        // Any one exception keeps the rule from the message (Outlook), as every condition is needed for it.
        var (except, exceptProblem) = GraphConditions(rule.TryGetProperty("exceptions", out var x) ? x : default, " OR ");
        if (exceptProblem is not null)
        {
            return Unmapped(exceptProblem);
        }

        if (query.Length == 0)
        {
            return Unmapped("rule_no_condition"); // Outlook "apply to all messages": a filter needs a query
        }

        var criteria = except.Length > 0 ? $"{query} -({except})" : query;
        var actions = new FilterActions();
        var labels = new List<IReadOnlyList<string>>();
        if (!rule.TryGetProperty("actions", out var a) || a.ValueKind != JsonValueKind.Object)
        {
            return Unmapped("rule_no_action");
        }

        foreach (var p in a.EnumerateObject().Where(p => p.Value.ValueKind is not JsonValueKind.Null))
        {
            switch (p.Name)
            {
                case "moveToFolder" or "copyToFolder":
                    var (system, path) = folderPath(Text(p.Value) ?? "");
                    if (system == SystemLabels.Trash && p.Name == "moveToFolder")
                    {
                        actions = actions with { Trash = true };
                    }
                    else if (system == SystemLabels.Inbox)
                    {
                        // moving to the Inbox changes nothing
                    }
                    else if (system == Archive)
                    {
                        actions = p.Name == "moveToFolder" ? actions with { SkipInbox = true } : actions; // archived mail has no folder here (BUG-697)
                    }
                    else if (path is not null)
                    {
                        labels.Add(path);
                        actions = p.Name == "moveToFolder" ? actions with { SkipInbox = true } : actions;
                    }
                    else if (system is null && path is null)
                    {
                        dropped.Add("folder_unknown");
                    }
                    else
                    {
                        dropped.Add("folder_" + system!.ToLowerInvariant());
                    }

                    break;
                case "delete" when p.Value.ValueKind == JsonValueKind.True:
                    actions = actions with { Trash = true };
                    break;
                case "permanentDelete" when p.Value.ValueKind == JsonValueKind.True:
                    // BlueMail never deletes for good from a rule (holds, D22): to the Trash instead, and reported.
                    actions = actions with { Trash = true };
                    dropped.Add("permanent_delete");
                    break;
                case "markAsRead" when p.Value.ValueKind == JsonValueKind.True:
                    actions = actions with { MarkRead = true };
                    break;
                case "markImportance":
                    actions = Text(p.Value) switch
                    {
                        "high" => actions with { Important = "ALWAYS" },
                        "low" => actions with { Important = "NEVER" },
                        _ => actions,
                    };
                    break;
                case "assignCategories" when p.Value.ValueKind == JsonValueKind.Array:
                    labels.AddRange(p.Value.EnumerateArray().Select(v => Text(v)).Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => (IReadOnlyList<string>)[v!]));
                    break;
                case "stopProcessingRules" when p.Value.ValueKind == JsonValueKind.True:
                    actions = actions with { StopProcessing = true };
                    break;
                case "forwardTo" or "redirectTo" or "forwardAsAttachmentTo" when p.Value.ValueKind == JsonValueKind.Array && p.Value.GetArrayLength() > 0:
                    // Forwarding needs an address the person confirmed in BlueMail (PROMPT 6.8).
                    dropped.Add("forward_not_verified");
                    break;
                case "delete" or "permanentDelete" or "markAsRead" or "stopProcessingRules" or "forwardTo" or "redirectTo" or "forwardAsAttachmentTo" or "assignCategories":
                    break;
                default:
                    dropped.Add("action_" + p.Name);
                    break;
            }
        }

        if (actions.IsEmpty && labels.Count == 0)
        {
            return Unmapped(dropped.FirstOrDefault() ?? "rule_no_action");
        }

        return new MigratedRule(key, version, name, enabled && !SwitchedOff(actions, labels, dropped), criteria, actions, labels, null, dropped);
    }

    private static (string Query, string? Problem) GraphConditions(JsonElement c, string join)
    {
        if (c.ValueKind != JsonValueKind.Object)
        {
            return ("", null);
        }

        var parts = new List<string>();
        foreach (var p in c.EnumerateObject())
        {
            if (p.Value.ValueKind is JsonValueKind.Null || (p.Value.ValueKind == JsonValueKind.Array && p.Value.GetArrayLength() == 0)
                || p.Value.ValueKind == JsonValueKind.False)
            {
                continue;
            }

            if (!KnownGraphConditions.Contains(p.Name))
            {
                return ("", "condition_" + p.Name);
            }

            // A value that cannot be read (blank, a recipient without an address) left out would make the rule act on other mail (BUG-433).
            if (p.Value.ValueKind == JsonValueKind.Array
                && (p.Name is "fromAddresses" or "sentToAddresses" ? Addresses(p.Value) : Strings(p.Value)).Count(v => Quote(v).Length > 0) != p.Value.GetArrayLength())
            {
                return ("", "condition_" + p.Name);
            }

            switch (p.Name)
            {
                case "fromAddresses":
                    parts.Add(Any("from", Addresses(p.Value)));
                    break;
                case "sentToAddresses":
                    parts.Add(Any("to", Addresses(p.Value)));
                    break;
                case "senderContains":
                    parts.Add(Any("from", Strings(p.Value)));
                    break;
                case "recipientContains":
                    var r = Strings(p.Value);
                    parts.Add("(" + Any("to", r) + " OR " + Any("cc", r) + ")");
                    break;
                case "subjectContains":
                    parts.Add(Any("subject", Strings(p.Value)));
                    break;
                case "bodyContains" or "bodyOrSubjectContains":
                    parts.Add(Any(null, Strings(p.Value)));
                    break;
                case "hasAttachments":
                    parts.Add("has:attachment");
                    break;
                case "sentToMe":
                    parts.Add("to:me");
                    break;
                case "sentCcMe":
                    parts.Add("cc:me");
                    break;
                default:
                    return ("", "condition_" + p.Name);
            }
        }

        return (string.Join(join, parts), null);
    }

    private static IReadOnlyList<string> Addresses(JsonElement v) => v.EnumerateArray()
        .Select(e => e.TryGetProperty("emailAddress", out var ea) ? Str(ea, "address") : null).Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a!).ToList();

    private static IReadOnlyList<string> Strings(JsonElement v) => v.EnumerateArray().Select(e => Text(e)).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList();

    /// <summary>field:(a OR b), with phrases quoted.</summary>
    private static string Any(string? field, IReadOnlyList<string> values)
    {
        if (values.Count == 0)
        {
            return "";
        }

        var terms = values.Select(Quote).ToList();
        var inner = terms.Count == 1 ? terms[0] : "(" + string.Join(" OR ", terms) + ")";
        return field is null ? inner : field + ":" + inner;
    }

    public static string Quote(string v)
    {
        var t = v.Trim().Replace("\"", "", StringComparison.Ordinal);
        return t is "OR" or "AND" || t.Any(ch => char.IsWhiteSpace(ch) || ch is '(' or ')' or ':' or '-' or '{' or '}') ? "\"" + t + "\"" : t;
    }

    // ---------- Gmail filters (settings.filters) -> filters ----------

    private static readonly Dictionary<string, string> GmailCategories = new(StringComparer.Ordinal)
    {
        ["CATEGORY_PERSONAL"] = "PRIMARY", ["CATEGORY_SOCIAL"] = "SOCIAL", ["CATEGORY_PROMOTIONS"] = "PROMOTIONS", ["CATEGORY_UPDATES"] = "UPDATES",
        ["CATEGORY_FORUMS"] = "FORUMS",
    };

    /// <summary>A Gmail API filter as a filter; <paramref name="labelPath"/> names a user label id ("Label_12") by its path.</summary>
    public static MigratedRule GmailFilter(JsonElement filter, Func<string, IReadOnlyList<string>?> labelPath)
    {
        var key = Str(filter, "id") ?? "";
        var dropped = new List<string>();
        var parts = new List<string>();
        if (filter.TryGetProperty("criteria", out var c) && c.ValueKind == JsonValueKind.Object)
        {
            foreach (var (field, op) in new[] { ("from", "from"), ("to", "to"), ("subject", "subject") })
            {
                if (Str(c, field) is { Length: > 0 } v)
                {
                    parts.Add(op + ":(" + v.Trim() + ")");
                }
            }

            if (Str(c, "query") is { Length: > 0 } q)
            {
                parts.Add("(" + q.Trim() + ")");
            }

            if (Str(c, "negatedQuery") is { Length: > 0 } nq)
            {
                parts.Add("-(" + nq.Trim() + ")");
            }

            if (c.TryGetProperty("hasAttachment", out var ha) && ha.ValueKind == JsonValueKind.True)
            {
                parts.Add("has:attachment");
            }

            if (c.TryGetProperty("size", out var size) && size.TryGetInt64(out var bytes) && bytes > 0)
            {
                parts.Add((Str(c, "sizeComparison") == "smaller" ? "smaller:" : "larger:") + bytes.ToString(CultureInfo.InvariantCulture));
            }
        }

        var actions = new FilterActions();
        var labels = new List<IReadOnlyList<string>>();
        if (filter.TryGetProperty("action", out var a) && a.ValueKind == JsonValueKind.Object)
        {
            foreach (var id in Ids(a, "addLabelIds"))
            {
                switch (id)
                {
                    case "STARRED":
                        actions = actions with { Star = true };
                        break;
                    case "IMPORTANT":
                        actions = actions with { Important = "ALWAYS" };
                        break;
                    case "TRASH":
                        actions = actions with { Trash = true };
                        break;
                    case "SPAM":
                        dropped.Add("to_spam");
                        break;
                    default:
                        if (GmailCategories.TryGetValue(id, out var cat))
                        {
                            actions = actions with { Category = cat };
                        }
                        else if (labelPath(id) is { } path)
                        {
                            labels.Add(path);
                        }
                        else
                        {
                            dropped.Add("label_unknown");
                        }

                        break;
                }
            }

            foreach (var id in Ids(a, "removeLabelIds"))
            {
                actions = id switch
                {
                    "INBOX" => actions with { SkipInbox = true },
                    "UNREAD" => actions with { MarkRead = true },
                    "SPAM" => actions with { NeverSpam = true },
                    "IMPORTANT" => actions with { Important = "NEVER" },
                    _ => actions,
                };
            }

            if (Str(a, "forward") is { Length: > 0 })
            {
                dropped.Add("forward_not_verified");
            }
        }

        var criteria = string.Join(' ', parts);
        if (criteria.Length == 0)
        {
            return new MigratedRule(key, null, "", true, null, actions, labels, "rule_no_condition", dropped);
        }

        if (actions.IsEmpty && labels.Count == 0)
        {
            return new MigratedRule(key, null, "", true, null, actions, labels, dropped.FirstOrDefault() ?? "rule_no_action", dropped);
        }

        return new MigratedRule(key, Version(filter.GetRawText()), "", !SwitchedOff(actions, labels, dropped), criteria, actions, labels, null, dropped);
    }

    /// <summary>"Forward and delete" without the forward would only delete: it comes switched off, and is reported (BUG-692).</summary>
    private static bool SwitchedOff(FilterActions actions, List<IReadOnlyList<string>> labels, List<string> dropped)
    {
        if (!dropped.Contains("forward_not_verified") || !actions.HidesMailWithoutForward(labels.Count > 0))
        {
            return false;
        }

        dropped.Add("forward_rule_off");
        return true;
    }

    private static IEnumerable<string> Ids(JsonElement a, string name) =>
        a.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().Select(x => Text(x) ?? "").Where(x => x.Length > 0) : [];

    // ---------- Gmail labels ----------

    /// <summary>System labels and user label paths of a Gmail message; CATEGORY_*, CHAT and UNREAD are not labels here.</summary>
    public static (List<string> System, List<IReadOnlyList<string>> User, bool Seen) GmailLabels(IEnumerable<string> labelIds, Func<string, IReadOnlyList<string>?> userLabel)
    {
        var system = new List<string>();
        var user = new List<IReadOnlyList<string>>();
        var seen = true;
        foreach (var id in labelIds)
        {
            switch (id)
            {
                case "INBOX": system.Add(SystemLabels.Inbox); break;
                case "SENT": system.Add(SystemLabels.Sent); break;
                case "DRAFT": system.Add(SystemLabels.Drafts); break;
                case "TRASH": system.Add(SystemLabels.Trash); break;
                case "SPAM": system.Add(SystemLabels.Spam); break;
                case "STARRED": system.Add(SystemLabels.Starred); break;
                case "IMPORTANT": system.Add(SystemLabels.Important); break;
                case "UNREAD": seen = false; break;
                default:
                    if (!id.StartsWith("CATEGORY_", StringComparison.Ordinal) && id != "CHAT" && userLabel(id) is { } path)
                    {
                        user.Add(path);
                    }

                    break;
            }
        }

        return (system, user, seen);
    }

    /// <summary>A short hash of what was taken, for sources without a change marker.</summary>
    public static string Version(string text) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..32];

    /// <summary>
    /// A text of the source as it can be stored: half an emoji (a title a program cut) becomes U+FFFD, where reading it threw and ended
    /// the whole move (BUG-567), and U+0000 is left out.
    /// </summary>
    internal static string? Text(JsonElement v)
    {
        string? text;
        try
        {
            text = v.GetString();
        }
        catch (InvalidOperationException) when (v.ValueKind == JsonValueKind.String)
        {
            text = JsonSerializer.Deserialize<string>(Escapes().Replace(v.GetRawText(), m => m.Groups[1].Success ? m.Value : "\\uFFFD"));
        }

        return text?.Replace("\0", "", StringComparison.Ordinal);
    }

    /// <summary>What may stay (an escaped backslash, a whole surrogate pair) in group 1; else half a pair.</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"(\\\\|\\u[dD][89abAB][0-9a-fA-F]{2}\\u[dD][c-fC-F][0-9a-fA-F]{2})|\\u[dD][89a-fA-F][0-9a-fA-F]{2}")]
    private static partial System.Text.RegularExpressions.Regex Escapes();

    /// <summary>
    /// A series with its cancelled and changed occurrences. They are events of their own at the source and leave the change marker of
    /// the series as it is, so a later run kept an occurrence that is off (BUG-577).
    /// </summary>
    /// <summary>
    /// The description with the address of the online meeting, which Google keeps in a field of its own (Microsoft sometimes): the meeting
    /// moved without the way into it (BUG-712).
    /// </summary>
    internal static string? WithMeetingLink(string? description, string? link) =>
        link is not { Length: > 0 and <= 2000 } || description?.Contains(link, StringComparison.OrdinalIgnoreCase) == true ? description
        : string.IsNullOrWhiteSpace(description) ? link : link + "\n\n" + description;

    internal static MigratedEvent WithExceptions(MigratedEvent series, IReadOnlyList<DateTimeOffset> dates) => dates.Count == 0 ? series : series with
    {
        ExceptionDates = dates,
        Version = series.Version + ":" + Version(string.Join(',', dates.Select(d => d.UtcTicks))),
    };

    internal static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? Text(v) : null;
}
