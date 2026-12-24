using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using BlueMail.Domain.Calendar;
using BlueMail.Domain.Common;
using BlueMail.Infrastructure.Localization;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.Calendar;

/// <summary>A booking read from a message: what the calendar event shows.</summary>
public sealed record Reservation(string Kind, IReadOnlyDictionary<string, object?> Args, string? Location, DateTimeOffset Start, DateTimeOffset End, string? Number);

/// <summary>
/// Outlook "Events from email": bookings described with schema.org JSON-LD (the markup airlines, hotels and ticket sites
/// put in their confirmations, as Gmail and Outlook read it) become events on the recipient's calendar. Only data is read
/// (no script runs); sizes and counts are capped; a time without an offset is taken in the user's time zone.
/// </summary>
public static partial class ReservationParser
{
    public const int MaxBlocks = 5;
    public const int MaxBlockLength = 64 * 1024;
    public const int MaxReservations = 10;

    public static IReadOnlyList<Reservation> Parse(string html, TimeZoneInfo zone)
    {
        var list = new List<Reservation>();
        foreach (Match m in JsonLd().Matches(html).Take(MaxBlocks))
        {
            var json = m.Groups[1].Value.Trim();
            if (json.Length == 0 || json.Length > MaxBlockLength)
            {
                continue;
            }

            try
            {
                using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16, AllowTrailingCommas = true });
                foreach (var item in Items(doc.RootElement))
                {
                    if (list.Count < MaxReservations && ReadOrSkip(item, zone) is { } r)
                    {
                        list.Add(r);
                    }
                }
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException)
            {
                // Not JSON (or a name that is not Unicode): a page's script, not a booking.
            }
        }

        return list;
    }

    private static IEnumerable<JsonElement> Items(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var x in root.EnumerateArray())
            {
                yield return x;
            }
        }
        else if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("@graph", out var graph) && graph.ValueKind == JsonValueKind.Array)
            {
                foreach (var x in graph.EnumerateArray())
                {
                    yield return x;
                }
            }
            else
            {
                yield return root;
            }
        }
    }

    /// <summary>One broken booking (half a surrogate pair in a text) is left out; the others of the message stay (BUG-472).</summary>
    private static Reservation? ReadOrSkip(JsonElement r, TimeZoneInfo zone)
    {
        try
        {
            return Read(r, zone);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static Reservation? Read(JsonElement r, TimeZoneInfo zone)
    {
        if (r.ValueKind != JsonValueKind.Object || Str(r, "@type") is not { } type)
        {
            return null;
        }

        var status = Str(r, "reservationStatus") ?? "";
        if (status.EndsWith("ReservationCancelled", StringComparison.Ordinal))
        {
            return null;
        }

        var f = r.TryGetProperty("reservationFor", out var x) && x.ValueKind == JsonValueKind.Object ? x : default;
        var number = Str(r, "reservationNumber");
        switch (type)
        {
            case "FlightReservation":
            {
                var from = Place(f, "departureAirport");
                var to = Place(f, "arrivalAirport");
                var airline = f.ValueKind == JsonValueKind.Object && f.TryGetProperty("airline", out var a) ? Str(a, "iataCode") ?? "" : "";
                var flight = (airline + (Str(f, "flightNumber") ?? "")).Trim();
                return Make("flight", new() { ["flight"] = flight, ["from"] = from.Code ?? from.Name ?? "", ["to"] = to.Code ?? to.Name ?? "" },
                    from.Name, Time(f, "departureTime", zone), Time(f, "arrivalTime", zone), TimeSpan.FromHours(2), number);
            }

            case "TrainReservation":
            case "BusReservation":
            {
                var from = Place(f, type == "TrainReservation" ? "departureStation" : "departureBusStop");
                var to = Place(f, type == "TrainReservation" ? "arrivalStation" : "arrivalBusStop");
                return Make(type == "TrainReservation" ? "train" : "bus", new() { ["from"] = from.Name ?? "", ["to"] = to.Name ?? "" },
                    from.Name, Time(f, "departureTime", zone), Time(f, "arrivalTime", zone), TimeSpan.FromHours(2), number);
            }

            case "LodgingReservation":
                return Make("lodging", new() { ["name"] = Str(f, "name") ?? "" }, Address(f) ?? Str(f, "name"),
                    Time(r, "checkinTime", zone) ?? Time(r, "checkinDate", zone), Time(r, "checkoutTime", zone) ?? Time(r, "checkoutDate", zone), TimeSpan.FromDays(1), number);

            case "FoodEstablishmentReservation":
                return Make("food", new() { ["name"] = Str(f, "name") ?? "" }, Address(f) ?? Str(f, "name"),
                    Time(r, "startTime", zone), Time(r, "endTime", zone), TimeSpan.FromHours(2), number);

            case "EventReservation":
            {
                var place = f.ValueKind == JsonValueKind.Object && f.TryGetProperty("location", out var l) ? Address(l) ?? Str(l, "name") : null;
                return Make("event", new() { ["name"] = Str(f, "name") ?? "" }, place, Time(f, "startDate", zone), Time(f, "endDate", zone), TimeSpan.FromHours(2), number);
            }

            case "RentalCarReservation":
                return Make("car", new() { ["name"] = r.TryGetProperty("provider", out var p) ? Str(p, "name") ?? "" : "" },
                    r.TryGetProperty("pickupLocation", out var pl) ? Address(pl) ?? Str(pl, "name") : null,
                    Time(r, "pickupTime", zone), Time(r, "dropoffTime", zone), TimeSpan.FromHours(1), number);

            default:
                return null;
        }
    }

    private static Reservation? Make(string kind, Dictionary<string, object?> args, string? location, DateTimeOffset? start, DateTimeOffset? end, TimeSpan fallback,
        string? number)
    {
        if (start is not { } s)
        {
            return null; // no time, nothing to put on a calendar
        }

        var e = end is { } x && x > s && x - s <= TimeSpan.FromDays(60) ? x : s + fallback;
        return new Reservation(kind, args.ToDictionary(k => k.Key, k => (object?)Cut(k.Value as string ?? "", 120)), Cut(location, 300), s.ToUniversalTime(),
            e.ToUniversalTime(), Cut(number, 64));
    }

    private static (string? Code, string? Name) Place(JsonElement f, string name) =>
        f.ValueKind == JsonValueKind.Object && f.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Object ? (Str(p, "iataCode"), Str(p, "name")) : (null, null);

    private static string? Address(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("address", out var a))
        {
            return null;
        }

        if (a.ValueKind == JsonValueKind.String)
        {
            return Text(a);
        }

        var parts = new[] { Str(a, "streetAddress"), Str(a, "addressLocality"), Str(a, "addressCountry") }.Where(p => !string.IsNullOrWhiteSpace(p));
        var text = string.Join(", ", parts);
        return text.Length == 0 ? null : text;
    }

    private static DateTimeOffset? Time(JsonElement e, string name, TimeZoneInfo zone)
    {
        if (Str(e, name) is not { } v)
        {
            return null;
        }

        // With an offset (2027-03-02T08:30:00+07:00) it is exact; without one, a local time of the reader.
        if (DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) && HasOffset(v))
        {
            return Plausible(t.Year) ? t : null;
        }

        if (DateTime.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local) && Plausible(local.Year))
        {
            local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
            return new DateTimeOffset(local, zone.GetUtcOffset(local));
        }

        return null;
    }

    // An unset date of the sender's program (year 1) or the last one there is cannot be moved to another zone or be given a length.
    private static bool Plausible(int year) => year is >= 1900 and < 2200;

    private static bool HasOffset(string v) => v.EndsWith('Z') || OffsetSuffix().IsMatch(v);

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && Text(v) is { Length: > 0 } s
            ? s.Trim()
            : null;

    // U+0000 (written \u0000 in JSON) cannot be stored in PostgreSQL (BUG-486).
    private static string Text(JsonElement v) => v.GetString()!.Replace("\0", "", StringComparison.Ordinal);

    private static string? Cut(string? s, int max) => TextCut.At(s, max);

    [GeneratedRegex(@"<script[^>]*type\s*=\s*[""']application/ld\+json[""'][^>]*>(.*?)</script>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.NonBacktracking, matchTimeoutMilliseconds: 1000)]
    private static partial Regex JsonLd();

    [GeneratedRegex(@"[+-]\d{2}:?\d{2}$")]
    private static partial Regex OffsetSuffix();
}

/// <summary>Puts the bookings of a delivered message on the owner's calendar (once per message).</summary>
public sealed class ReservationImporter(BlueMailDbContext db, PgMailStore store)
{
    /// <summary>
    /// Events added from mail per person in 24 hours: any domain with DMARC can send booking mail, and without a bound it
    /// could fill a calendar (BUG-186). Real trips and tickets stay far below it.
    /// </summary>
    public const int MaxPerDay = 20;

    public async Task<int> ImportAsync(MailboxAccess access, Guid messageId, CancellationToken ct)
    {
        var content = await store.GetContentAsync(access, messageId, ct);
        if (content?.Html is not { } html || !html.Contains("ld+json", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        var user = await db.Users.IgnoreQueryFilters().AsNoTracking().FirstAsync(u => u.Id == access.ActorUserId, ct);
        var tenantZone = await db.Tenants.IgnoreQueryFilters().AsNoTracking().Where(t => t.Id == access.TenantId).Select(t => t.DefaultTimeZone).FirstOrDefaultAsync(ct);
        var zoneId = user.TimeZone ?? tenantZone ?? "UTC";
        var culture = CultureInfo.GetCultureInfo(user.Locale ?? "en");
        var found = ReservationParser.Parse(html, CalendarLimits.Zone(zoneId));
        if (found.Count == 0)
        {
            return 0;
        }

        // The day's room is counted and filled under the person's lock: messages delivered at once each saw all of it (BUG-394).
        await using var tx = await Common.PersonLock.BeginAsync(db, "reservations", access.ActorUserId, ct);
        var since = DateTimeOffset.UtcNow.AddDays(-1);
        var room = MaxPerDay - await db.CalendarItems.IgnoreQueryFilters()
            .CountAsync(x => x.UserId == access.ActorUserId && x.Uid.StartsWith("reservation-") && x.CreatedAt > since, ct);
        var added = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in found)
        {
            if (added >= room)
            {
                break;
            }

            // The same booking sent again (a resent confirmation) is the same event: the UID comes from what it is, not the mail.
            var key = $"{r.Kind}|{r.Number ?? string.Join("|", r.Args.Values)}|{r.Start:O}";
            var uid = "reservation-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)))[..32] + "@bluemail";
            if (!seen.Add(uid))
            {
                continue; // one booking named once for each passenger (BUG-587)
            }

            if (await db.CalendarItems.IgnoreQueryFilters().AnyAsync(x => x.UserId == access.ActorUserId && x.Uid == uid && x.DeletedAt == null, ct))
            {
                continue; // already on the calendar
            }

            if (!await CalendarLimits.HasRoomAsync(db, access.ActorUserId, ct))
            {
                break; // a full calendar takes no more (BUG-327)
            }

            var summary = JsonStringLocalizerFactory.Format(JsonStringLocalizerFactory.Get("reservation." + r.Kind, culture), culture, r.Args).Trim();
            var number = r.Number is null ? "" : JsonStringLocalizerFactory.Format(JsonStringLocalizerFactory.Get("reservation.number", culture), culture,
                new Dictionary<string, object?> { ["number"] = r.Number }) + "\n";
            db.CalendarItems.Add(new CalendarItem
            {
                Id = Guid.NewGuid(), TenantId = access.TenantId, UserId = access.ActorUserId, Uid = uid, IsOrganizer = true,
                OrganizerEmail = user.PrimaryEmail, OrganizerName = user.DisplayName,
                Summary = TextCut.At(summary, 500), Location = r.Location,
                Description = number + JsonStringLocalizerFactory.Get("reservation.fromMail", culture),
                StartAt = r.Start, EndAt = r.End, TimeZone = zoneId, ShowAs = ShowAs.Busy, Private = true, ReminderMinutes = null,
            });
            added++;
        }

        if (added > 0)
        {
            await db.SaveChangesAsync(ct);
        }

        await tx.CommitAsync(ct);
        return added;
    }
}
