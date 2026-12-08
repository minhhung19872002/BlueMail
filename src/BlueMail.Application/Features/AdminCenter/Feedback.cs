using System.Globalization;
using BlueMail.Application.Common;
using BlueMail.Infrastructure.Persistence;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.AdminCenter;

// BlueAdmin contract 11.1 (P-MAIL-17, docs/00 D47): product feedback for Health › Product feedback.

public sealed record CenterFeedbackUserDto(string Id, string DisplayName, string? UserPrincipalName);

public sealed record CenterFeedbackItemDto(string Id, DateTimeOffset SubmittedAt, string Kind, int? Rating, string Text, string Area, string AreaLabel,
    string Platform, string? AppVersion, bool ContactAllowed, CenterFeedbackUserDto? User);

public sealed record CenterFeedbackPageDto(IReadOnlyList<CenterFeedbackItemDto> Items, string? NextCursor);

public sealed record GetCenterFeedbackQuery(DateTimeOffset? From, DateTimeOffset? To, string? Kind, int Top, string? Cursor, CultureInfo Culture)
    : IRequest<CenterFeedbackPageDto>;

/// <summary>
/// Newest first, at most 90 days a time, paged after the last item (<c>f_&lt;id&gt;</c>). The sender is named only when they allowed contact;
/// the area is labelled in the caller's language.
/// </summary>
public sealed class GetCenterFeedbackHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<GetCenterFeedbackQuery, CenterFeedbackPageDto>
{
    public static readonly TimeSpan MaxRange = TimeSpan.FromDays(90);
    public const int MaxTop = 200;
    private const string CursorPrefix = "f_";

    public async Task<CenterFeedbackPageDto> Handle(GetCenterFeedbackQuery q, CancellationToken ct)
    {
        var errors = new List<FieldError>();
        if (q.From is null)
        {
            errors.Add(new FieldError("from", "field_required"));
        }

        if (q.To is null)
        {
            errors.Add(new FieldError("to", "field_required"));
        }

        if (q.Top is < 1 or > MaxTop)
        {
            errors.Add(new FieldError("top", "field_invalid"));
        }

        if (q.Kind is { Length: > 0 } k && !Me.FeedbackAreas.Kinds.Contains(k))
        {
            errors.Add(new FieldError("kind", "field_invalid"));
        }

        if (errors.Count > 0)
        {
            throw new ValidationFailedException(errors);
        }

        var (from, to) = (q.From!.Value, q.To!.Value);
        if (to <= from || to - from > MaxRange)
        {
            throw AppException.BadRequest("range_too_large");
        }

        var tenant = me.TenantId;
        var rows = db.ProductFeedback.AsNoTracking().Where(f => f.TenantId == tenant && f.CreatedAt >= from && f.CreatedAt < to);
        if (q.Kind is { Length: > 0 } kind)
        {
            rows = rows.Where(f => f.Kind == kind);
        }

        if (q.Cursor is { Length: > 0 } cursor)
        {
            // The cursor is the last item's id: the page goes on with what came before it.
            var last = cursor.StartsWith(CursorPrefix, StringComparison.Ordinal) && Guid.TryParseExact(cursor.AsSpan(CursorPrefix.Length), "N", out var id)
                ? await db.ProductFeedback.AsNoTracking().Where(f => f.TenantId == tenant && f.Id == id).Select(f => new { f.Id, f.CreatedAt }).FirstOrDefaultAsync(ct)
                : null;
            if (last is null)
            {
                throw AppException.BadRequest("cursor_invalid");
            }

            rows = rows.Where(f => f.CreatedAt < last.CreatedAt || (f.CreatedAt == last.CreatedAt && f.Id.CompareTo(last.Id) < 0));
        }

        var page = await rows.OrderByDescending(f => f.CreatedAt).ThenByDescending(f => f.Id).Take(q.Top + 1).ToListAsync(ct);
        var more = page.Count > q.Top;
        if (more)
        {
            page.RemoveAt(page.Count - 1);
        }

        var senderIds = page.Where(f => f.ContactAllowed && f.UserId is not null).Select(f => f.UserId!.Value).Distinct().ToList();
        var senders = await db.Users.IgnoreQueryFilters().AsNoTracking().Where(u => u.TenantId == tenant && senderIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => new CenterFeedbackUserDto(u.BlueIdSub ?? u.Id.ToString(), u.DisplayName.Length > 0 ? u.DisplayName : u.PrimaryEmail,
                u.PrimaryEmail), ct);
        var items = page.Select(f => new CenterFeedbackItemDto(CursorPrefix + f.Id.ToString("N"), f.CreatedAt, f.Kind, f.Rating, f.Text, f.Area,
            CenterText.Of("mail.center.feedback.area." + f.Area, q.Culture), f.Platform, f.AppVersion, f.ContactAllowed,
            f.ContactAllowed && f.UserId is { } who ? senders.GetValueOrDefault(who) : null)).ToList();
        return new CenterFeedbackPageDto(items, more ? CursorPrefix + page[^1].Id.ToString("N") : null);
    }
}
