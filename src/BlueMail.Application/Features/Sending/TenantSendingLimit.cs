using BlueMail.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using StackExchange.Redis;

namespace BlueMail.Application.Features.Sending;

/// <summary>
/// The organisation's sending limit per UTC day (docs/02 "giới hạn gửi/ngày", set by the platform: tenants.outbound_daily_limit), counted in
/// recipients across the web, mail programs (SMTP submission) and notification mail. 0 = no limit for people's own mail. The count lives
/// in Valkey (one key per tenant and day), so parallel sends never both slip past the limit.
/// </summary>
public sealed class TenantSendingLimit(BlueMailDbContext db, IConnectionMultiplexer valkey)
{
    /// <summary>
    /// Recipients one person sends to in a day, whatever the organisation's limit (Exchange Online's recipient rate limit): with
    /// no organisation limit set, a stolen app password sent without end until bounces or complaints locked it (BUG-341).
    /// </summary>
    public const int MaxRecipientsPerPersonPerDay = 10_000;

    /// <summary>
    /// Reserves <paramref name="recipients"/> of the person's and the organisation's allowance for today. Null when reserved, else the
    /// error code: <c>personal_daily_send_limit</c> or <c>daily_send_limit</c> (nothing is reserved then).
    /// </summary>
    public async Task<string?> ReserveAsync(Guid tenant, Guid? person, int recipients, int whenUnset, CancellationToken ct)
    {
        string? personKey = null;
        var redis = valkey.GetDatabase();
        if (person is { } p)
        {
            personKey = PersonKey(p);
            var mine = await redis.StringIncrementAsync(personKey, recipients);
            if (mine == recipients)
            {
                await redis.KeyExpireAsync(personKey, TimeSpan.FromHours(48));
            }

            if (mine > MaxRecipientsPerPersonPerDay)
            {
                await redis.StringDecrementAsync(personKey, recipients);
                return "personal_daily_send_limit";
            }
        }

        if (!await TryReserveAsync(tenant, recipients, whenUnset, ct))
        {
            if (personKey is not null)
            {
                await redis.StringDecrementAsync(personKey, recipients);
            }

            return "daily_send_limit";
        }

        return null;
    }

    /// <summary>What <see cref="ReserveAsync"/> would answer, without taking anything: asked before something is saved whose mail follows.</summary>
    public async Task<string?> WouldExceedAsync(Guid tenant, Guid person, int recipients, CancellationToken ct)
    {
        var redis = valkey.GetDatabase();
        if ((long)await redis.StringGetAsync(PersonKey(person)) + recipients > MaxRecipientsPerPersonPerDay)
        {
            return "personal_daily_send_limit";
        }

        var limit = await db.Tenants.IgnoreQueryFilters().Where(t => t.Id == tenant).Select(t => t.OutboundDailyLimit).FirstOrDefaultAsync(ct);
        return limit > 0 && (long)await redis.StringGetAsync(TenantKey(tenant)) + recipients > limit ? "daily_send_limit" : null;
    }

    /// <summary>Gives back what was reserved today for a send that does not happen.</summary>
    public async Task ReleaseAsync(Guid tenant, Guid person, int recipients)
    {
        var redis = valkey.GetDatabase();
        foreach (var key in new[] { PersonKey(person), TenantKey(tenant) })
        {
            if (await redis.KeyExistsAsync(key)) // midnight passed: a new day has nothing to give back
            {
                await redis.StringDecrementAsync(key, recipients);
            }
        }
    }

    private static string PersonKey(Guid person) => $"bm:sendlimit:person:{DateTime.UtcNow:yyyyMMdd}:{person:N}";

    private static string TenantKey(Guid tenant) => $"bm:sendlimit:{DateTime.UtcNow:yyyyMMdd}:{tenant:N}";

    /// <summary>Reserves <paramref name="recipients"/> of today's allowance; false (nothing reserved) when that would pass the limit.</summary>
    /// <param name="whenUnset">The limit to apply when the platform set none (0 = unlimited).</param>
    public async Task<bool> TryReserveAsync(Guid tenant, int recipients, int whenUnset, CancellationToken ct)
    {
        var limit = await db.Tenants.IgnoreQueryFilters().Where(t => t.Id == tenant).Select(t => t.OutboundDailyLimit).FirstOrDefaultAsync(ct);
        if (limit <= 0)
        {
            limit = whenUnset;
        }

        var key = TenantKey(tenant);
        var redis = valkey.GetDatabase();
        var used = await redis.StringIncrementAsync(key, recipients);
        if (used == recipients)
        {
            await redis.KeyExpireAsync(key, TimeSpan.FromHours(48));
        }

        if (limit > 0 && used > limit)
        {
            await redis.StringDecrementAsync(key, recipients);
            return false;
        }

        return true;
    }
}
