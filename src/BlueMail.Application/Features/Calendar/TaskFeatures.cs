using BlueMail.Application.Common;
using BlueMail.Application.Features.Mail;
using BlueMail.Domain.Calendar;
using BlueMail.Domain.Common;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.Calendar;

/// <summary>One step of a task (Microsoft To Do "Add step").</summary>
public sealed record TaskStep(string Id, string Title, bool Done);

public static class TaskSteps
{
    public const int Max = 50;
    public static readonly System.Text.Json.JsonSerializerOptions Json = new(System.Text.Json.JsonSerializerDefaults.Web);

    public static IReadOnlyList<TaskStep> Read(string? json)
    {
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<List<TaskStep>>(json ?? "[]", Json) ?? [];
        }
        catch (System.Text.Json.JsonException)
        {
            return [];
        }
    }

    /// <summary>Trimmed titles (at most 255), empty ones dropped, ids kept or made, at most 50.</summary>
    public static IReadOnlyList<TaskStep> Normalize(IEnumerable<TaskStep?>? steps) =>
        (steps ?? []).Where(s => s is not null && !string.IsNullOrWhiteSpace(s.Title))
            .Select(s => new TaskStep(s!.Id is { Length: > 0 and <= 40 } id ? id : Guid.NewGuid().ToString("N"), TextCut.At(s.Title.Trim(), 255), s.Done))
            .DistinctBy(s => s.Id).Take(Max).ToList();
}

public sealed record TaskDto(Guid Id, string Title, string? Notes, DateOnly? DueDate, bool Important, DateTimeOffset? CompletedAt, Guid? MessageId,
    Guid? ThreadId, DateTimeOffset CreatedAt, string? Category = null, string? AssignedTo = null, string? AssignedBy = null, DateTimeOffset? ReminderAt = null, string? Recurrence = null,
    IReadOnlyList<TaskStep>? Steps = null, DateOnly? StartDate = null, string? Status = null, int PercentComplete = 0);

/// <summary>Outlook / To Do "Repeat": when a repeating task is completed, the next one appears with the next due date.</summary>
public static class TaskRecurrence
{
    /// <summary>The simple choices (To Do menu); custom rules use <see cref="Parse"/>'s RRULE subset.</summary>
    public static readonly string[] All = ["DAILY", "WEEKDAYS", "WEEKLY", "MONTHLY", "YEARLY"];

    private static readonly string[] Units = ["DAILY", "WEEKLY", "MONTHLY", "YEARLY"];
    private static readonly string[] DayCodes = ["SU", "MO", "TU", "WE", "TH", "FR", "SA"];

    /// <summary>
    /// A parsed rule: every <see cref="Interval"/> days/weeks/months/years, in a week on <see cref="Days"/> (empty = the due
    /// date's weekday), no occurrence after <see cref="Until"/>. Outlook's "Task Recurrence" dialog (recur every N weeks on…, end by).
    /// </summary>
    /// <remarks><see cref="Count"/>: occurrences left counting the current task (Outlook "End after N occurrences"); the next task gets one less.</remarks>
    /// <remarks><see cref="FromCompletion"/>: Outlook "Regenerate new task N … after each task is completed" (FROM=COMPLETION).</remarks>
    /// <remarks><see cref="Day"/>: 29-31, the day a monthly (or 29 February, yearly) series returns to after a shorter month (BUG-675).
    /// <see cref="Nth"/>: for MONTHLY, the Nth (1-4, or -1 = last) of the single day in <see cref="Days"/> ("the second Monday").</remarks>
    public sealed record Rule(string Unit, int Interval, IReadOnlyList<DayOfWeek> Days, DateOnly? Until, int? Count = null, bool FromCompletion = false, int? Nth = null, int? Day = null)
    {
        /// <summary>The stored form: a simple choice when it is one, otherwise "WEEKLY;INTERVAL=2;BYDAY=MO,WE;UNTIL=2027-01-31".</summary>
        public override string ToString()
        {
            var weekdays = Unit == "WEEKLY" && Days.Count == 5 && !Days.Contains(DayOfWeek.Saturday) && !Days.Contains(DayOfWeek.Sunday);
            if (Interval == 1 && Until is null && Count is null && Day is null && !FromCompletion && (Days.Count == 0 || weekdays))
            {
                return weekdays ? "WEEKDAYS" : Unit;
            }

            var parts = new List<string> { Unit };
            if (Interval != 1)
            {
                parts.Add("INTERVAL=" + Interval.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            if (Days.Count > 0)
            {
                parts.Add("BYDAY=" + (Nth is { } nth ? nth.ToString(System.Globalization.CultureInfo.InvariantCulture) : "") + string.Join(',', Days.Select(d => DayCodes[(int)d])));
            }

            if (Until is { } u)
            {
                parts.Add("UNTIL=" + u.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
            }

            if (Count is { } n)
            {
                parts.Add("COUNT=" + n.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            if (Day is { } day)
            {
                parts.Add("DAY=" + day.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            if (FromCompletion)
            {
                parts.Add("FROM=COMPLETION");
            }

            return string.Join(';', parts);
        }
    }

    /// <summary>The rule, or null when it is not one we accept (interval 1-99, BYDAY only for WEEKLY, at most 64 characters).</summary>
    public static Rule? Parse(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Length > 64)
        {
            return null;
        }

        if (text == "WEEKDAYS")
        {
            return new Rule("WEEKLY", 1, [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday], null);
        }

        var parts = text.Split(';');
        if (!Units.Contains(parts[0]))
        {
            return null;
        }

        var interval = 1;
        var days = new List<DayOfWeek>();
        DateOnly? until = null;
        int? count = null;
        var fromCompletion = false;
        int? nth = null;
        int? day = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in parts.Skip(1))
        {
            var eq = part.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0 || !seen.Add(part[..eq]))
            {
                return null;
            }

            var value = part[(eq + 1)..];
            switch (part[..eq])
            {
                case "INTERVAL" when int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= 99:
                    interval = n;
                    break;
                case "BYDAY" when parts[0] == "MONTHLY":
                {
                    // One ordinal day: 1MO..4MO, or -1MO for the last one in the month.
                    var code = value.Length >= 3 ? value[^2..] : "";
                    var d = Array.IndexOf(DayCodes, code);
                    if (d < 0 || value[..^2] is not ("1" or "2" or "3" or "4" or "-1"))
                    {
                        return null;
                    }

                    nth = int.Parse(value[..^2], System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture);
                    days.Add((DayOfWeek)d);
                    break;
                }

                case "BYDAY" when parts[0] == "WEEKLY":
                    foreach (var code in value.Split(','))
                    {
                        var d = Array.IndexOf(DayCodes, code);
                        if (d < 0 || days.Contains((DayOfWeek)d))
                        {
                            return null;
                        }

                        days.Add((DayOfWeek)d);
                    }

                    break;
                case "UNTIL" when DateOnly.TryParseExact(value, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var u)
                                  && u.Year is >= 2000 and <= 2200:
                    until = u;
                    break;
                case "COUNT" when int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var c) && c is >= 1 and <= 999:
                    count = c;
                    break;
                case "DAY" when parts[0] is ("MONTHLY" or "YEARLY") && value is ("29" or "30" or "31"):
                    day = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
                    break;
                case "FROM" when value == "COMPLETION":
                    fromCompletion = true;
                    break;
                default:
                    return null;
            }
        }

        // Stored Monday first (ISO 8601), whatever day the person's week starts on.
        // An end date or a number of occurrences, not both (as in Outlook's "Range of recurrence").
        // Counting from the completion day has no week days (Outlook offers only "N units after").
        return (until is not null && count is not null) || (fromCompletion && days.Count > 0) || (day is not null && (nth is not null || fromCompletion)) ? null
            : new Rule(parts[0], interval, days.OrderBy(Offset).ToList(), until, count, fromCompletion, nth, day);
    }

    /// <summary>
    /// The next due date after <paramref name="due"/> (from the due date, not the completion day, as To Do; from
    /// <paramref name="completedOn"/> for FROM=COMPLETION rules), or null when the series has ended. "Every 2 weeks" counts weeks from
    /// <paramref name="weekStart"/>.
    /// </summary>
    public static DateOnly? Next(DateOnly due, string text, DateOnly? completedOn = null, DayOfWeek weekStart = DayOfWeek.Monday)
    {
        var r = Parse(text) ?? throw new ArgumentOutOfRangeException(nameof(text));
        if (r.Count == 1)
        {
            return null; // this was the last occurrence
        }

        if (r.FromCompletion && completedOn is { } done)
        {
            due = done;
        }

        var next = r.Unit switch
        {
            "DAILY" => due.AddDays(r.Interval),
            "WEEKLY" when r.Days.Count > 0 => NextWeekday(due, r, weekStart),
            "WEEKLY" => due.AddDays(7 * r.Interval),
            "MONTHLY" when r.Nth is { } nth => NthWeekday(due.AddDays(1 - due.Day).AddMonths(r.Interval), r.Days[0], nth),
            "MONTHLY" => OnDay(due.AddMonths(r.Interval), r.Day),
            _ => OnDay(due.AddYears(r.Interval), r.Day),
        };
        return r.Until is { } until && next > until ? null : next;
    }

    private static DateOnly OnDay(DateOnly date, int? day) =>
        day is { } d ? new DateOnly(date.Year, date.Month, Math.Min(d, DateTime.DaysInMonth(date.Year, date.Month))) : date;

    /// <summary>
    /// The rule the task after the one due on <paramref name="due"/> carries: the same, with one occurrence less when the series is
    /// counted, and the day it returns to when a shorter month cannot have it (BUG-675).
    /// </summary>
    public static string Following(string text, DateOnly? due = null)
    {
        if (Parse(text) is not { } r)
        {
            return text;
        }

        var keeps = r is { FromCompletion: false, Nth: null, Day: null } && due is { Day: > 28 } d && (r.Unit == "MONTHLY" || (r.Unit == "YEARLY" && d.Month == 2));
        return (r with { Count = r.Count - 1, Day = keeps ? due!.Value.Day : r.Day }).ToString();
    }

    /// <summary>The one stored form of a rule; a task moved to another day repeats on that day from now on.</summary>
    public static string? Stored(string? text, DateOnly? due) =>
        Parse(text) is not { } r ? null : (r.Day is { } day && (due is not { } d || OnDay(d, day) != d) ? r with { Day = null } : r).ToString();

    /// <summary>A reminder some days on, at the same time of the person's clock: it moved by an hour when summer time began or ended (BUG-709).</summary>
    public static DateTimeOffset SameTime(DateTimeOffset at, int days, TimeZoneInfo zone)
    {
        var local = DateTime.SpecifyKind(TimeZoneInfo.ConvertTime(at, zone).DateTime.AddDays(days), DateTimeKind.Unspecified);
        return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
    }

    private static int Offset(DayOfWeek d) => Offset(d, DayOfWeek.Monday);

    private static int Offset(DayOfWeek d, DayOfWeek weekStart) => ((int)d - (int)weekStart + 7) % 7;

    /// <summary>The <paramref name="nth"/> (1-4, or -1 = last) <paramref name="day"/> of the month that starts on <paramref name="first"/>.</summary>
    public static DateOnly NthWeekday(DateOnly first, DayOfWeek day, int nth)
    {
        if (nth < 0)
        {
            var last = first.AddMonths(1).AddDays(-1);
            return last.AddDays(-(((int)last.DayOfWeek - (int)day + 7) % 7));
        }

        return first.AddDays(((int)day - (int)first.DayOfWeek + 7) % 7 + 7 * (nth - 1));
    }

    // A later chosen day in the same week, else the first chosen day N weeks on.
    private static DateOnly NextWeekday(DateOnly due, Rule r, DayOfWeek weekStart)
    {
        var today = Offset(due.DayOfWeek, weekStart);
        var week = due.AddDays(-today);
        var days = r.Days.Select(d => Offset(d, weekStart)).Order().ToList();
        foreach (var d in days)
        {
            if (d > today)
            {
                return week.AddDays(d);
            }
        }

        return week.AddDays(7 * r.Interval + days[0]);
    }
}

public static class TaskViews
{
    /// <summary>Outlook To Do smart lists: all open tasks, important, with a due date, completed.</summary>
    public static readonly string[] All = ["my", "important", "planned", "completed"];
    public const int MaxOpen = 2000;

    /// <summary>Text of the tasks one list answer carries (titles, notes, steps); later tasks are left out (BUG-376).</summary>
    public const int MaxListChars = 4_000_000;

    /// <summary>Open tasks one person has assigned to one other: assigned tasks count for the assignee's <see cref="MaxOpen"/> (BUG-365).</summary>
    public const int MaxAssignedByOne = 100;

    public static TaskDto Dto(TaskItem t, IReadOnlyDictionary<Guid, string>? names = null) =>
        new(t.Id, t.Title, t.Notes, t.DueDate, t.Important, t.CompletedAt, t.MessageId, t.ThreadId, t.CreatedAt, t.Category,
            t.AssignedToId is { } to ? names?.GetValueOrDefault(to) : null, t.AssignedById is { } by ? names?.GetValueOrDefault(by) : null, t.ReminderAt, t.Recurrence, TaskSteps.Read(t.Steps),
            t.StartDate, t.CompletedAt is null ? t.Status : "COMPLETED", t.CompletedAt is null ? t.PercentComplete : 100);

    /// <summary>Display names (or addresses) of the people tasks were assigned to or by, in the user's organisation.</summary>
    public static async Task<IReadOnlyDictionary<Guid, string>> NamesAsync(BlueMailDbContext db, IEnumerable<TaskItem> tasks, CancellationToken ct)
    {
        var ids = tasks.SelectMany(t => new[] { t.AssignedToId, t.AssignedById }).OfType<Guid>().Distinct().ToList();
        if (ids.Count == 0)
        {
            return new Dictionary<Guid, string>();
        }

        var rows = await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).Select(u => new { u.Id, u.DisplayName, u.PrimaryEmail }).ToListAsync(ct);
        return rows.ToDictionary(u => u.Id, u => string.IsNullOrWhiteSpace(u.DisplayName) ? u.PrimaryEmail : u.DisplayName);
    }
}

public sealed record ListTasksQuery(string View) : IRequest<IReadOnlyList<TaskDto>>;

public sealed class ListTasksValidator : AbstractValidator<ListTasksQuery>
{
    public ListTasksValidator() => RuleFor(x => x.View).Must(TaskViews.All.Contains).WithErrorCode("invalid_view");
}

public sealed class ListTasksHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<ListTasksQuery, IReadOnlyList<TaskDto>>
{
    public async Task<IReadOnlyList<TaskDto>> Handle(ListTasksQuery q, CancellationToken ct)
    {
        var mine = db.Tasks.AsNoTracking().Where(t => t.UserId == me.UserId);
        var rows = q.View switch
        {
            "completed" => await mine.Where(t => t.CompletedAt != null).OrderByDescending(t => t.CompletedAt).Take(500).ToListAsync(ct),
            "important" => await mine.Where(t => t.CompletedAt == null && t.Important).OrderBy(t => t.DueDate == null).ThenBy(t => t.DueDate)
                .ThenByDescending(t => t.CreatedAt).Take(TaskViews.MaxOpen).ToListAsync(ct),
            "planned" => await mine.Where(t => t.CompletedAt == null && t.DueDate != null).OrderBy(t => t.DueDate).ThenByDescending(t => t.CreatedAt)
                .Take(TaskViews.MaxOpen).ToListAsync(ct),
            _ => await mine.Where(t => t.CompletedAt == null).OrderByDescending(t => t.Important).ThenBy(t => t.DueDate == null).ThenBy(t => t.DueDate)
                .ThenByDescending(t => t.CreatedAt).Take(TaskViews.MaxOpen).ToListAsync(ct),
        };
        var budget = (long)TaskViews.MaxListChars; // BUG-376
        rows = rows.TakeWhile(t => (budget -= 200 + t.Title.Length + (t.Notes?.Length ?? 0) + t.Steps.Length) >= 0).ToList();
        var names = await TaskViews.NamesAsync(db, rows, ct);
        return rows.Select(t => TaskViews.Dto(t, names)).ToList();
    }
}

public sealed record SaveTaskCommand(Guid? Id, string? Title, string? Notes, DateOnly? DueDate, bool Important, bool Completed, Guid? MessageId,
    string? Category = null, DateTimeOffset? ReminderAt = null, string? Recurrence = null, IReadOnlyList<TaskStep>? Steps = null,
    DateOnly? StartDate = null, string? Status = null, int PercentComplete = 0) : IRequest<TaskDto>;

/// <summary>Outlook task statuses kept while a task is open (Completed is the completed flag).</summary>
public static class TaskStatuses
{
    public static readonly string[] Open = ["IN_PROGRESS", "WAITING", "DEFERRED"];
}

public sealed class SaveTaskValidator : AbstractValidator<SaveTaskCommand>
{
    public SaveTaskValidator()
    {
        RuleFor(x => x.Title).NotEmpty().MaximumLength(500).When(x => x.MessageId is null || x.Id is not null);
        RuleFor(x => x.Title).MaximumLength(500);
        RuleFor(x => x.Notes).MaximumLength(8000);
        RuleFor(x => x.DueDate).Must(d => d is null || (d.Value.Year >= 2000 && d.Value.Year <= 2200)).WithErrorCode("invalid_date");
        RuleFor(x => x.Category).Must(c => c is null || CalendarLimits.Colors.Contains(c)).WithErrorCode("invalid_color");
        RuleFor(x => x.ReminderAt).Must(r => r is null || (r.Value.Year >= 2000 && r.Value.Year <= 2200)).WithErrorCode("invalid_date");
        RuleFor(x => x.Recurrence).Must(r => r is null || TaskRecurrence.Parse(r) is not null).WithErrorCode("invalid_option");
        RuleFor(x => x.DueDate).NotNull().When(x => x.Recurrence is not null).WithErrorCode("task_repeat_needs_due");
        RuleFor(x => x.Steps).Must(s => s is null || s.Count <= TaskSteps.Max).WithErrorCode(ValidationCodes.TooMany);
        RuleFor(x => x.Status).Must(s => s is null or "NOT_STARTED" or "COMPLETED" || TaskStatuses.Open.Contains(s)).WithErrorCode("invalid_option");
        RuleFor(x => x.PercentComplete).InclusiveBetween(0, 100).WithErrorCode("invalid_option");
        RuleFor(x => x.StartDate).Must((c, s) => s is null || c.DueDate is null || s <= c.DueDate).WithErrorCode("task_start_after_due");
    }
}

public sealed class SaveTaskHandler(BlueMailDbContext db, ICurrentUser me, MailboxOpener opener, PgMailStore store,
    Microsoft.Extensions.Logging.ILogger<SaveTaskHandler> log) : IRequestHandler<SaveTaskCommand, TaskDto>
{
    public async Task<TaskDto> Handle(SaveTaskCommand c, CancellationToken ct)
    {
        TaskItem t;
        // Open tasks are counted and added under the person's lock, also by those who assign them tasks (BUG-312).
        await using var tx = c.Id is null ? await Common.PersonLock.BeginAsync(db, "tasks", me.UserId, ct) : null;
        if (c.Id is { } id)
        {
            t = await db.Tasks.FirstOrDefaultAsync(x => x.Id == id && x.UserId == me.UserId, ct) ?? throw AppException.NotFound("task_not_found");
        }
        else
        {
            var open = await db.Tasks.CountAsync(x => x.UserId == me.UserId && x.CompletedAt == null, ct);
            if (open >= TaskViews.MaxOpen)
            {
                throw AppException.BadRequest("too_many_tasks");
            }

            t = new TaskItem { Id = Guid.NewGuid(), TenantId = me.TenantId, UserId = me.UserId };
            if (c.MessageId is { } messageId)
            {
                // "Add to To Do" from a message of the user's own mailbox: the subject is the default title.
                var access = await opener.OpenAsync(null, ct);
                var m = await store.GetMessageAsync(access, messageId, ct) ?? throw AppException.NotFound("message_not_found");
                t.MessageId = m.Id;
                t.ThreadId = m.ThreadId;
                t.Title = string.IsNullOrWhiteSpace(c.Title) ? (string.IsNullOrWhiteSpace(m.Subject) ? "(?)" : m.Subject!.Trim()) : "";
            }

            db.Tasks.Add(t);
        }

        if (!string.IsNullOrWhiteSpace(c.Title))
        {
            t.Title = c.Title.Trim();
        }

        t.Title = TextCut.At(t.Title, 500);
        t.Notes = string.IsNullOrWhiteSpace(c.Notes) ? null : c.Notes.Trim();
        t.DueDate = c.DueDate;
        t.Important = c.Important;
        t.Category = c.Category;
        t.ReminderAt = c.ReminderAt?.ToUniversalTime();
        t.Recurrence = TaskRecurrence.Stored(c.Recurrence, c.DueDate);
        if (c.Steps is not null)
        {
            t.Steps = System.Text.Json.JsonSerializer.Serialize(TaskSteps.Normalize(c.Steps), TaskSteps.Json); // null = leave the steps as they are
        }

        // Outlook: 100 % or the Completed status completes the task; a completed task is 100 %.
        var completed = c.Completed || c.PercentComplete == 100 || c.Status == "COMPLETED";
        t.StartDate = c.StartDate;
        t.Status = completed || c.Status is null or "NOT_STARTED" ? null : c.Status;
        t.PercentComplete = completed ? 100 : c.PercentComplete;
        var completing = completed && t.CompletedAt is null;
        var reopening = !completed && t.CompletedAt is not null;
        t.CompletedAt = completed ? t.CompletedAt ?? DateTimeOffset.UtcNow : null;
        if (!completed && t.PercentComplete == 100)
        {
            t.PercentComplete = 0; // reopened
        }
        // An assigned task reports its progress to the assigner's copy (Outlook "status report").
        var theirs = t.OriginTaskId is { } origin ? await db.Tasks.FirstOrDefaultAsync(x => x.Id == origin && x.AssignedToId == me.UserId, ct) : null;
        var theirsCompleting = completed && theirs is { CompletedAt: null };
        var theirsReopening = !completed && theirs is { CompletedAt: not null };
        if (theirs is not null)
        {
            theirs.CompletedAt = t.CompletedAt;
            theirs.Status = t.Status;
            theirs.PercentComplete = t.PercentComplete;
        }

        var next = completing ? await NextAsync(t, ct) : null;
        // The assigner's series goes on as well: it ended without a word when somebody else completed the task (BUG-709).
        var theirsNext = theirsCompleting ? await NextAsync(theirs!, ct) : null;

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when ((next is not null || theirsNext is not null) && e.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            // The next occurrence exists already (completed at the same time elsewhere, or reopened and completed again):
            // keep this change without making another one.
            foreach (var n in new[] { next, theirsNext }.OfType<TaskItem>())
            {
                if (await db.Tasks.IgnoreQueryFilters().AnyAsync(x => x.PreviousTaskId == n.PreviousTaskId, ct))
                {
                    db.Entry(n).State = EntityState.Detached;
                }
            }

            await db.SaveChangesAsync(ct);
        }

        if (tx is not null)
        {
            await tx.CommitAsync(ct);
        }

        // Outlook: the follow-up of a flagged message is that flag; completing the task completes the flag (and reopening flags it
        // again), unless the next occurrence of a repeating task still follows the message.
        if ((completing && next is null) || reopening)
        {
            await FlagMessageAsync(t, flagged: reopening, ct);
        }

        // The assigner's task was completed (or opened again) with this one: the flag of their message follows as well.
        if (theirs is not null && ((theirsCompleting && theirsNext is null) || theirsReopening))
        {
            await FlagMessageAsync(theirs, flagged: theirsReopening, ct);
        }

        return TaskViews.Dto(t, await TaskViews.NamesAsync(db, [t], ct));
    }

    /// <summary>
    /// The next occurrence of a completed repeating task (added, not saved): it carries everything over, shifted to the next due date
    /// (reminder too); none after "end by".
    /// </summary>
    private async Task<TaskItem?> NextAsync(TaskItem t, CancellationToken ct)
    {
        if (t.Recurrence is not { } rule || t.DueDate is not { } due)
        {
            return null;
        }

        var owner = await db.Users.Where(u => u.Id == t.UserId).Select(u => new { u.TimeZone, u.WeekStart }).FirstOrDefaultAsync(ct);
        var zone = CalendarLimits.Zone(owner?.TimeZone);
        if (TaskRecurrence.Next(due, rule, DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime), (DayOfWeek)(owner?.WeekStart ?? 1)) is not { } nextDue)
        {
            return null;
        }

        var days = nextDue.DayNumber - due.DayNumber;
        var next = new TaskItem
        {
            Id = Guid.NewGuid(), TenantId = t.TenantId, UserId = t.UserId, Title = t.Title, Notes = t.Notes, DueDate = nextDue, Important = t.Important,
            Category = t.Category, MessageId = t.MessageId, ThreadId = t.ThreadId, Recurrence = TaskRecurrence.Following(rule, due), PreviousTaskId = t.Id,
            Steps = System.Text.Json.JsonSerializer.Serialize(TaskSteps.Read(t.Steps).Select(s => s with { Id = Guid.NewGuid().ToString("N"), Done = false }), TaskSteps.Json),
            ReminderAt = t.ReminderAt is { } at ? TaskRecurrence.SameTime(at, days, zone) : null,
            StartDate = t.StartDate?.AddDays(days),
        };
        db.Tasks.Add(next);
        return next;
    }

    private async Task FlagMessageAsync(TaskItem t, bool flagged, CancellationToken ct)
    {
        if (t.MessageId is not { } messageId || t.AssignedById is not null)
        {
            return;
        }

        try
        {
            var access = t.UserId == me.UserId ? await opener.OpenAsync(null, ct) : await store.OpenAsync(t.TenantId, t.UserId, null, ct);
            await store.ApplyAsync(access, [messageId], new MessageChange { Starred = flagged }, ct);
        }
        catch (Exception ex) when (ex is MailboxAccessDeniedException or AppException)
        {
            // The message is gone or not in the user's own mailbox: the task alone changes.
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The task is saved: an error here said it was not (BUG-677).
            Microsoft.Extensions.Logging.LoggerExtensions.LogError(log, ex, "The flag of message {Message} did not follow its task", messageId);
        }
    }
}

/// <summary>
/// Changes the fields given and leaves the others as they are now: a list opened long ago sent the whole task back at a tick of a box
/// and undid the notes or the date changed elsewhere (BUG-546).
/// </summary>
public sealed record ChangeTaskCommand(Guid Id, System.Text.Json.JsonElement Changes) : IRequest<TaskDto>;

public sealed class ChangeTaskHandler(BlueMailDbContext db, ICurrentUser me, ISender mediator) : IRequestHandler<ChangeTaskCommand, TaskDto>
{
    private sealed record Fields(string? Title, string? Notes, DateOnly? DueDate, bool Important, bool Completed, string? Category, DateTimeOffset? ReminderAt,
        string? Recurrence, IReadOnlyList<TaskStep>? Steps, DateOnly? StartDate, string? Status, int PercentComplete);

    public async Task<TaskDto> Handle(ChangeTaskCommand c, CancellationToken ct)
    {
        if (c.Changes.ValueKind != System.Text.Json.JsonValueKind.Object)
        {
            throw new ValidationFailedException([new FieldError("", ValidationCodes.InvalidFormat)]);
        }

        // Tracked: the save below works on this same copy and writes only the columns that differ from it, so changes of other fields
        // made at the same moment stay too.
        var t = await db.Tasks.FirstOrDefaultAsync(x => x.Id == c.Id && x.UserId == me.UserId, ct) ?? throw AppException.NotFound("task_not_found");
        var merged = System.Text.Json.JsonSerializer.SerializeToNode(new Fields(t.Title, t.Notes, t.DueDate, t.Important, t.CompletedAt is not null, t.Category,
            t.ReminderAt, t.Recurrence, null, t.StartDate, t.Status, t.PercentComplete), TaskSteps.Json)!.AsObject();
        Fields f;
        try
        {
            foreach (var p in c.Changes.EnumerateObject())
            {
                merged[p.Name] = System.Text.Json.JsonSerializer.SerializeToNode(p.Value);
            }

            f = System.Text.Json.JsonSerializer.Deserialize<Fields>(merged, TaskSteps.Json)!;
        }
        catch (System.Text.Json.JsonException e)
        {
            throw new ValidationFailedException([new FieldError(e.Path?.TrimStart('$', '.') ?? "", ValidationCodes.InvalidFormat)]);
        }

        // Reopened: 100 % would complete it again (Outlook rule), so it starts from 0 %.
        var percent = !f.Completed && f.PercentComplete == 100 && !c.Changes.TryGetProperty("percentComplete", out _) ? 0 : f.PercentComplete;
        return await mediator.Send(new SaveTaskCommand(c.Id, f.Title, f.Notes, f.DueDate, f.Important, f.Completed, null, f.Category, f.ReminderAt, f.Recurrence,
            f.Steps, f.StartDate, f.Status, percent), ct);
    }
}

public sealed record DeleteTaskCommand(Guid Id) : IRequest<bool>;

public sealed class DeleteTaskHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<DeleteTaskCommand, bool>
{
    public async Task<bool> Handle(DeleteTaskCommand c, CancellationToken ct)
    {
        var t = await db.Tasks.FirstOrDefaultAsync(x => x.Id == c.Id && x.UserId == me.UserId, ct) ?? throw AppException.NotFound("task_not_found");
        t.DeletedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return true;
    }
}

/// <summary>
/// Outlook "Assign task", within the organisation: the assignee gets their own copy in To Do; the assigner keeps the task
/// (marked with the assignee) and it completes when the assignee completes theirs.
/// </summary>
public sealed record AssignTaskCommand(Guid Id, string Email) : IRequest<TaskDto>;

public sealed class AssignTaskValidator : AbstractValidator<AssignTaskCommand>
{
    public AssignTaskValidator() => RuleFor(x => x.Email).NotEmpty().MaximumLength(320).EmailAddress();
}

public sealed class AssignTaskHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<AssignTaskCommand, TaskDto>
{
    public async Task<TaskDto> Handle(AssignTaskCommand c, CancellationToken ct)
    {
        var t = await db.Tasks.FirstOrDefaultAsync(x => x.Id == c.Id && x.UserId == me.UserId, ct) ?? throw AppException.NotFound("task_not_found");
        if (t.AssignedToId is not null || t.CompletedAt is not null)
        {
            throw AppException.BadRequest("task_not_assignable");
        }

        // Same organisation only (tenant query filter); other tenants look like unknown addresses.
        var assignee = await Colleagues.FindAsync(db, c.Email, toUse: true, ct);
        if (assignee == me.UserId)
        {
            throw AppException.BadRequest("cannot_assign_to_self");
        }

        await using var tx = await Common.PersonLock.BeginAsync(db, "tasks", assignee, ct); // the assignee's bound (BUG-312)
        if (await db.Tasks.CountAsync(x => x.UserId == assignee && x.CompletedAt == null, ct) >= TaskViews.MaxOpen)
        {
            throw AppException.BadRequest("too_many_tasks");
        }

        if (await db.Tasks.CountAsync(x => x.UserId == assignee && x.AssignedById == me.UserId && x.CompletedAt == null, ct) >= TaskViews.MaxAssignedByOne)
        {
            throw AppException.BadRequest("too_many_assigned_tasks");
        }

        // Taken in the database: asked twice at once, both had seen it unassigned (BUG-548).
        if (await db.Tasks.Where(x => x.Id == t.Id && x.AssignedToId == null && x.CompletedAt == null)
                .ExecuteUpdateAsync(x => x.SetProperty(i => i.AssignedToId, assignee), ct) == 0)
        {
            throw AppException.BadRequest("task_not_assignable");
        }

        db.Tasks.Add(new TaskItem
        {
            Id = Guid.NewGuid(), TenantId = me.TenantId, UserId = assignee, Title = t.Title, Notes = t.Notes, DueDate = t.DueDate,
            Important = t.Important, Category = t.Category, AssignedById = me.UserId, OriginTaskId = t.Id,
        });
        t.AssignedToId = assignee;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return TaskViews.Dto(t, await TaskViews.NamesAsync(db, [t], ct));
    }
}
