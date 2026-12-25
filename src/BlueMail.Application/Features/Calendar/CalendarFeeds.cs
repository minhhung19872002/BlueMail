using System.Security.Cryptography;
using System.Text;
using BlueMail.Application.Common;
using BlueMail.Domain.Calendar;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Persistence;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.Calendar;

/// <param name="Allowed">The details the organisation lets this person publish (none, BUSY, or BUSY and FULL).</param>
public sealed record CalendarFeedDto(bool Active, string? Detail, DateTimeOffset? CreatedAt, string? Url, IReadOnlyList<string> Allowed);

public static class CalendarFeedRules
{
    public const string Busy = "BUSY", Full = "FULL";

    /// <summary>The UID of a busy time in a feed or export: stable per event, unrelated to the meeting's own (BUG-416).</summary>
    public static string BusyUid(Guid id) => id.ToString("N") + "@busy.invalid";
    public static readonly TimeSpan Back = TimeSpan.FromDays(30);
    public static readonly TimeSpan Ahead = TimeSpan.FromDays(366);

    /// <summary>Text of the events one feed serves (titles, places, notes); later events are left out (BUG-372).</summary>
    public const int MaxFeedChars = 2_000_000;

    /// <summary>The events that fit in <see cref="MaxFeedChars"/>, in order; the rest are left out.</summary>
    public static IEnumerable<Domain.Calendar.CalendarItem> WithinBudget(IEnumerable<Domain.Calendar.CalendarItem> items, bool full)
    {
        var budget = (long)MaxFeedChars;
        return items.TakeWhile(e => (budget -= 200 + (full && !e.Private ? e.Summary.Length + (e.Location?.Length ?? 0) + (e.Description?.Length ?? 0) : 0)) >= 0);
    }

    /// <summary>Calendar files are built in memory: a few at once per process, the others wait or try again (BUG-372, BUG-373).</summary>
    public static async Task<T> GatedAsync<T>(Func<Task<T>> build, CancellationToken ct)
    {
        if (!await Gate.WaitAsync(TimeSpan.FromSeconds(10), ct))
        {
            throw new Common.AppException("rate_limited", System.Net.HttpStatusCode.TooManyRequests);
        }

        try
        {
            return await build();
        }
        finally
        {
            Gate.Release();
        }
    }

    private static readonly SemaphoreSlim Gate = new(2);

    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    public static string Url(BmSettings settings, string token) => settings.WebUrl + "/api/v1/calendar/feed/" + token + ".ics";

    /// <summary>The details the policies let the user publish now (read at publishing and at every fetch of the link, BUG-345).</summary>
    public static async Task<IReadOnlyList<string>> AllowedAsync(Admin.Policies.PolicyService policies, Guid tenant, Guid user, CancellationToken ct)
    {
        var unit = await policies.OrgUnitOfAsync(user, ct);
        if (!await policies.BoolAsync(tenant, unit, Admin.Policies.PolicyKeys.CalendarPublishing, ct))
        {
            return [];
        }

        return await policies.BoolAsync(tenant, unit, Admin.Policies.PolicyKeys.CalendarPublishingDetails, ct) ? [Busy, Full] : [Busy];
    }
}

public sealed record GetCalendarFeedQuery : IRequest<CalendarFeedDto>;

public sealed class GetCalendarFeedHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<GetCalendarFeedQuery, CalendarFeedDto>
{
    public async Task<CalendarFeedDto> Handle(GetCalendarFeedQuery q, CancellationToken ct)
    {
        var f = await db.CalendarFeeds.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == me.UserId, ct);
        var allowed = await CalendarFeedRules.AllowedAsync(new Admin.Policies.PolicyService(db), me.TenantId, me.UserId, ct);
        // The link itself is shown once, when made (only its hash is kept).
        return f is null ? new CalendarFeedDto(false, null, null, null, allowed) : new CalendarFeedDto(true, f.Detail, f.CreatedAt, null, allowed);
    }
}

/// <summary>Makes a new secret link (the old one stops working) with BUSY or FULL detail; null Detail removes it.</summary>
public sealed record PublishCalendarCommand(string? Detail) : IRequest<CalendarFeedDto>;

public sealed class PublishCalendarValidator : AbstractValidator<PublishCalendarCommand>
{
    public PublishCalendarValidator() =>
        RuleFor(x => x.Detail).Must(d => d is null or CalendarFeedRules.Busy or CalendarFeedRules.Full).WithErrorCode("invalid_detail");
}

public sealed class PublishCalendarHandler(BlueMailDbContext db, ICurrentUser me, BmSettings settings, BlueMail.Infrastructure.Audit.AuditWriter audit)
    : IRequestHandler<PublishCalendarCommand, CalendarFeedDto>
{
    public async Task<CalendarFeedDto> Handle(PublishCalendarCommand c, CancellationToken ct)
    {
        var allowed = await CalendarFeedRules.AllowedAsync(new Admin.Policies.PolicyService(db), me.TenantId, me.UserId, ct);
        if (c.Detail is not null && !allowed.Contains(c.Detail))
        {
            throw AppException.Forbidden(allowed.Count == 0 ? "calendar_publishing_off" : "calendar_publishing_details_off");
        }

        var old = await db.CalendarFeeds.FirstOrDefaultAsync(x => x.UserId == me.UserId, ct);
        if (old is not null)
        {
            old.DeletedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
        }

        if (c.Detail is null)
        {
            if (old is not null)
            {
                await Audit("calendar.unpublish", null, ct);
            }

            return new CalendarFeedDto(false, null, null, null, allowed);
        }

        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var feed = new CalendarFeed { Id = Guid.NewGuid(), TenantId = me.TenantId, UserId = me.UserId, TokenHash = CalendarFeedRules.Hash(token), Detail = c.Detail };
        db.CalendarFeeds.Add(feed);
        await db.SaveChangesAsync(ct);
        // A link anyone can read with: recorded, as the other ways a person's data leaves (BUG-405).
        await Audit("calendar.publish", feed.Detail, ct);
        return new CalendarFeedDto(true, feed.Detail, feed.CreatedAt, CalendarFeedRules.Url(settings, token), allowed);
    }

    private Task Audit(string action, string? detail, CancellationToken ct) =>
        audit.WriteAsync(new BlueMail.Infrastructure.Audit.AuditEntry(action, BlueMail.Domain.Audit.AuditResult.Success, me.TenantId, me.UserId, me.Email, me.Ip,
            me.UserAgent, "calendar", me.UserId.ToString(), NewValueJson: detail is null ? null : System.Text.Json.JsonSerializer.Serialize(new { detail })), ct);
}

/// <summary>The ICS of a published calendar (anonymous: the secret token is the credential). Null for an unknown token.</summary>
public sealed record CalendarFeedIcsQuery(string Token) : IRequest<string?>;

public sealed class CalendarFeedIcsHandler(BlueMailDbContext db) : IRequestHandler<CalendarFeedIcsQuery, string?>
{
    public async Task<string?> Handle(CalendarFeedIcsQuery q, CancellationToken ct)
    {
        if (q.Token.Length is < 20 or > 100)
        {
            return null;
        }

        var hash = CalendarFeedRules.Hash(q.Token);
        // No signed-in user here: every query names the tenant and user of the feed explicitly.
        var feed = await db.CalendarFeeds.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(f => f.TokenHash == hash && f.DeletedAt == null, ct);
        if (feed is null || await Admin.Tenants.TenantState.IsSuspendedAsync(db, feed.TenantId, ct))
        {
            return null;
        }

        var user = await db.Users.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == feed.UserId && u.TenantId == feed.TenantId && u.DeletedAt == null && u.Status == Domain.Identity.UserStatus.Active, ct);
        // A link made before the organisation narrowed publishing follows the policy of now: off serves nothing, details off serves busy only.
        IReadOnlyList<string> allowed = user is null ? [] : await CalendarFeedRules.AllowedAsync(new Admin.Policies.PolicyService(db), feed.TenantId, feed.UserId, ct);
        if (user is null || allowed.Count == 0)
        {
            return null;
        }

        return await CalendarFeedRules.GatedAsync(() => BuildAsync(feed, user.DisplayName, allowed, ct), ct);
    }

    private async Task<string> BuildAsync(Domain.Calendar.CalendarFeed feed, string displayName, IReadOnlyList<string> allowed, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var from = now - CalendarFeedRules.Back;
        var to = now + CalendarFeedRules.Ahead;
        var full = feed.Detail == CalendarFeedRules.Full && allowed.Contains(CalendarFeedRules.Full);
        // Time shown as free is not a busy time, but one of the details (BUG-720; as when mailing the calendar, BUG-608).
        var items = await db.CalendarItems.IgnoreQueryFilters().AsNoTracking()
            .Where(e => e.TenantId == feed.TenantId && e.UserId == feed.UserId && e.DeletedAt == null && e.Status != "CANCELLED" && e.MyResponse != "DECLINED" && (full || !ShowAs.Available.Contains(e.ShowAs))
                        && e.StartAt < to && (e.RecurrenceRule != null || e.EndAt > from))
            .OrderBy(e => e.StartAt).Take(5000).ToListAsync(ct);
        var events = CalendarFeedRules.WithinBudget(items, full).Select(e =>
        {
            var ev = Calendars.ToEvent(e, "PUBLISH", []) with
            {
                Organizer = null,
                Uid = full && !e.Private ? e.Uid : CalendarFeedRules.BusyUid(e.Id),
                Summary = full && !e.Private ? e.Summary : "Busy",
                Location = full && !e.Private ? e.Location : null,
                Description = full && !e.Private ? e.Description : null,
            };
            return (ev, CalendarLimits.Zone(e.TimeZone));
        });
        return ICalendar.Publish(displayName, events, now);
    }
}

/// <summary>
/// Outlook "E-mail Calendar": the signed-in user's events of a date range as an ICS file to attach to a message
/// (busy times only, or with titles, places and notes). Attendees are never included.
/// </summary>
public sealed record ExportCalendarQuery(DateTimeOffset From, DateTimeOffset To, string Detail) : IRequest<string>;

public sealed class ExportCalendarValidator : AbstractValidator<ExportCalendarQuery>
{
    public static readonly TimeSpan MaxRange = TimeSpan.FromDays(62);

    public ExportCalendarValidator()
    {
        RuleFor(x => x.Detail).Must(d => d is CalendarFeedRules.Busy or CalendarFeedRules.Full).WithErrorCode("invalid_detail");
        RuleFor(x => x).Must(x => x.To > x.From && x.To - x.From <= MaxRange).WithErrorCode("invalid_period");
    }
}

public sealed class ExportCalendarHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<ExportCalendarQuery, string>
{
    public Task<string> Handle(ExportCalendarQuery q, CancellationToken ct) => CalendarFeedRules.GatedAsync(() => BuildAsync(q, ct), ct);

    private async Task<string> BuildAsync(ExportCalendarQuery q, CancellationToken ct)
    {
        var (from, to) = (q.From.ToUniversalTime(), q.To.ToUniversalTime());
        var user = await db.Users.AsNoTracking().Where(u => u.Id == me.UserId).Select(u => u.DisplayName).FirstAsync(ct);
        var full = q.Detail == CalendarFeedRules.Full;
        // Busy times only: time shown as free is not one of them, as in the published calendar (BUG-608).
        var items = await db.CalendarItems.AsNoTracking()
            .Where(e => e.UserId == me.UserId && e.Status != "CANCELLED" && e.MyResponse != "DECLINED" && (full || !ShowAs.Available.Contains(e.ShowAs))
                        && e.StartAt < to && (e.RecurrenceRule != null || e.EndAt > from))
            .OrderBy(e => e.StartAt).Take(2000).ToListAsync(ct);
        // A series goes in only when one of its occurrences falls on the chosen days (one expansion budget for the request, BUG-310).
        var budget = new ExpansionBudget(ExpansionBudget.PerRequest);
        items = items.Where(e => e.RecurrenceRule is null
                                 || Recurrence.Expand(e.StartAt, e.EndAt - e.StartAt, RecurrenceRule.Parse(e.RecurrenceRule), CalendarLimits.SeriesZone(e.TimeZone, e.AllDay), from, to, e.ExceptionDates, budget).Count > 0)
            .ToList();
        var events = CalendarFeedRules.WithinBudget(items, full).Select(e => (Calendars.ToEvent(e, "PUBLISH", []) with
        {
            Organizer = null,
            // A busy time carries no handle on the real meeting: its UID let a reader forge a copy (BUG-416).
            Uid = full && !e.Private ? e.Uid : CalendarFeedRules.BusyUid(e.Id),
            Summary = full && !e.Private ? e.Summary : "Busy",
            Location = full && !e.Private ? e.Location : null,
            Description = full && !e.Private ? e.Description : null,
        }, CalendarLimits.Zone(e.TimeZone)));
        return ICalendar.Publish(user, events, DateTimeOffset.UtcNow);
    }
}
