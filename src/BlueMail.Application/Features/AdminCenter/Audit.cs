using System.Globalization;
using System.Text;
using System.Text.Json;
using BlueMail.Application.Common;
using BlueMail.Domain.Audit;
using BlueMail.Domain.Common;
using BlueMail.Infrastructure.Persistence;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.AdminCenter;

// BlueAdmin's product admin contract 11 (docs/00 D42): BlueMail's audit rows of the caller's tenant for BlueAdmin's audit search.

public sealed record CenterAuditActorDto(string Type, string? Id, string? DisplayName);

public sealed record CenterAuditTargetDto(string Type, string? Id, string? DisplayName);

public sealed record CenterAuditItemDto(string Id, DateTimeOffset OccurredAt, CenterAuditActorDto Actor, string Action, string ActionLabel, CenterAuditTargetDto? Target,
    string Result, string? Ip, IReadOnlyDictionary<string, string> Details);

public sealed record CenterAuditPageDto(IReadOnlyList<CenterAuditItemDto> Items, string? NextCursor);

public sealed record GetCenterAuditQuery(DateTimeOffset? From, DateTimeOffset? To, string? Actor, string? Action, string? Target, string? Q, int Top, string? Cursor,
    CultureInfo Culture) : IRequest<CenterAuditPageDto>;

public sealed class GetCenterAuditHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<GetCenterAuditQuery, CenterAuditPageDto>
{
    public static readonly TimeSpan MaxRange = TimeSpan.FromDays(90);
    public const int MaxTop = 500;

    /// <summary>Details carry neither secrets nor content (contract 11): only short plain values, never keys that look like secrets.</summary>
    private static readonly string[] SecretWords = ["password", "secret", "token", "key", "hash", "code", "body", "content"];

    public async Task<CenterAuditPageDto> Handle(GetCenterAuditQuery q, CancellationToken ct)
    {
        var missing = new List<FieldError>();
        if (q.From is null)
        {
            missing.Add(new FieldError("from", "field_required"));
        }

        if (q.To is null)
        {
            missing.Add(new FieldError("to", "field_required"));
        }

        if (q.Top is < 1 or > MaxTop)
        {
            missing.Add(new FieldError("top", "field_invalid"));
        }

        if (missing.Count > 0)
        {
            throw new ValidationFailedException(missing);
        }

        var (from, to) = (q.From!.Value, q.To!.Value);
        if (to <= from || to - from > MaxRange)
        {
            throw AppException.BadRequest("range_too_large");
        }

        long? before = null;
        if (q.Cursor is { Length: > 0 })
        {
            before = Cursor.Read(q.Cursor) ?? throw AppException.BadRequest("cursor_invalid");
        }

        var tenant = me.TenantId;
        var rows = db.AuditLogs.AsNoTracking().Where(a => a.TenantId == tenant && a.OccurredAt >= from && a.OccurredAt < to);
        if (before is { } b)
        {
            rows = rows.Where(a => a.Id < b);
        }

        if (q.Actor is { Length: > 0 })
        {
            var actor = BlueMail.Infrastructure.Configuration.BlueIdKeys.Of(q.Actor); // BlueAdmin names people by BlueID sub (contract 11)
            rows = rows.Where(a => a.UserId == actor);
        }

        if (q.Action is { Length: > 0 })
        {
            rows = rows.Where(a => a.Action == q.Action);
        }

        if (q.Target is { Length: > 0 })
        {
            rows = rows.Where(a => a.EntityId == q.Target);
        }

        if (q.Q is { Length: > 0 } text)
        {
            var like = Common.LikePattern.Contains(text);
            rows = rows.Where(a => EF.Functions.ILike(a.Action, like, Common.LikePattern.Escape) || (a.ActorEmail != null && EF.Functions.ILike(a.ActorEmail, like, Common.LikePattern.Escape))
                                   || (a.EntityId != null && EF.Functions.ILike(a.EntityId, like, Common.LikePattern.Escape))
                                   || db.Users.IgnoreQueryFilters().Any(u => u.Id == a.UserId && EF.Functions.ILike(EF.Functions.Unaccent(u.DisplayName), EF.Functions.Unaccent(like), Common.LikePattern.Escape)));
        }

        var page = await rows.OrderByDescending(a => a.Id).Take(q.Top + 1).ToListAsync(ct);
        var more = page.Count > q.Top;
        if (more)
        {
            page.RemoveAt(page.Count - 1);
        }

        // Names of the people named in the page (actors, and targets that are people), from the tenant's copy of the directory.
        var ids = page.Select(a => a.UserId).OfType<Guid>()
            .Concat(page.Where(a => a.Entity == "user" && Guid.TryParse(a.EntityId, out _)).Select(a => Guid.Parse(a.EntityId!))).Distinct().ToList();
        var names = await db.Users.IgnoreQueryFilters().AsNoTracking().Where(u => u.TenantId == tenant && ids.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => (Name: u.DisplayName.Length > 0 ? u.DisplayName : u.PrimaryEmail, Sub: u.BlueIdSub ?? u.Id.ToString()), ct);

        var items = page.Select(a =>
        {
            var actor = a.UserId is { } uid
                ? new CenterAuditActorDto("user", names.TryGetValue(uid, out var who) ? who.Sub : uid.ToString(), names.TryGetValue(uid, out var n) ? n.Name : a.ActorEmail)
                : a.ActorEmail == CenterNotifications.AppActor
                    ? new CenterAuditActorDto("app", "blueadmin", "BlueAdmin")
                    : new CenterAuditActorDto("system", null, null);
            CenterAuditTargetDto? target = a.Entity is null && a.EntityId is null
                ? null
                : a.Entity == "user" && Guid.TryParse(a.EntityId, out var t) && names.TryGetValue(t, out var person)
                    ? new CenterAuditTargetDto("user", person.Sub, person.Name)
                    : new CenterAuditTargetDto(a.Entity ?? "other", a.EntityId, a.EntityId);
            var labelKey = "mail.center.audit." + a.Action;
            var label = CenterText.Of(labelKey, q.Culture);
            return new CenterAuditItemDto("a_" + a.Id.ToString(CultureInfo.InvariantCulture), a.OccurredAt, actor, a.Action, label == labelKey ? a.Action : label, target,
                a.Result == AuditResult.Success ? "SUCCESS" : "FAILURE", a.Ip, Details(a.NewValue));
        }).ToList();
        return new CenterAuditPageDto(items, more ? Cursor.Write(page[^1].Id) : null);
    }

    /// <summary>The new value's plain top-level fields, as strings (contract 11: a flat string map).</summary>
    public static IReadOnlyDictionary<string, string> Details(string? json)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(json))
        {
            return result;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return result;
            }

            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (SecretWords.Any(w => p.Name.Contains(w, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                var value = p.Value.ValueKind switch
                {
                    JsonValueKind.String => p.Value.GetString(),
                    JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => p.Value.GetRawText(),
                    _ => null,
                };
                if (value is not null)
                {
                    result[p.Name] = TextCut.At(value, 200);
                }
            }
        }
        catch (JsonException)
        {
            // an old row that is not JSON: no details
        }

        return result;
    }

    /// <summary>Opaque to BlueAdmin (contract 1 rule 3): the id of the last row given.</summary>
    private static class Cursor
    {
        public static string Write(long id) => Convert.ToBase64String(Encoding.ASCII.GetBytes("a:" + id.ToString(CultureInfo.InvariantCulture))).TrimEnd('=');

        public static long? Read(string cursor)
        {
            try
            {
                var padded = cursor + new string('=', (4 - cursor.Length % 4) % 4);
                var text = Encoding.ASCII.GetString(Convert.FromBase64String(padded));
                return text.StartsWith("a:", StringComparison.Ordinal) && long.TryParse(text[2..], NumberStyles.None, CultureInfo.InvariantCulture, out var id) ? id : null;
            }
            catch (FormatException)
            {
                return null;
            }
        }
    }
}
