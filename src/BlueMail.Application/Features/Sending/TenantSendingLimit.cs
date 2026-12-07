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
    /// <summary>Reserves <paramref name="recipients"/> of today's allowance; false (nothing reserved) when that would pass the limit.</summary>
    /// <param name="whenUnset">The limit to apply when the platform set none (0 = unlimited).</param>
    public async Task<bool> TryReserveAsync(Guid tenant, int recipients, int whenUnset, CancellationToken ct)
    {
        var limit = await db.Tenants.IgnoreQueryFilters().Where(t => t.Id == tenant).Select(t => t.OutboundDailyLimit).FirstOrDefaultAsync(ct);
        if (limit <= 0)
        {
            limit = whenUnset;
        }

        var key = $"bm:sendlimit:{DateTime.UtcNow:yyyyMMdd}:{tenant:N}";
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
