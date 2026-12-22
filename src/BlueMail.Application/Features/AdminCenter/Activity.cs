using BlueMail.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace BlueMail.Application.Features.AdminCenter;

/// <summary>
/// Marks that a person used their mail today (UTC): web/API requests, IMAP and SMTP sign-ins (docs/00 D42, usage reports). Valkey
/// remembers who was already marked today, so the database sees one insert per person and day, not one per request.
/// </summary>
public sealed class ActivityRecorder(BlueMailDbContext db, IConnectionMultiplexer valkey, ILogger<ActivityRecorder> log)
{
    public async Task RecordAsync(Guid tenantId, Guid userId, CancellationToken ct)
    {
        if (tenantId == Guid.Empty || userId == Guid.Empty)
        {
            return;
        }

        var day = DateOnly.FromDateTime(DateTime.UtcNow);
        try
        {
            var first = await valkey.GetDatabase().StringSetAsync($"bm:act:{day:yyyyMMdd}:{userId:N}", "1", TimeSpan.FromHours(48), When.NotExists);
            if (!first)
            {
                return;
            }
        }
        catch (Exception e) when (e is RedisException or TimeoutException)
        {
            log.LogDebug(e, "Activity of {User} not recorded (Valkey)", userId);
            return; // a report missing a day is better than a database write on every request
        }

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO mail.user_activity_days (user_id, day, tenant_id) VALUES ({userId}, {day}, {tenantId}) ON CONFLICT DO NOTHING", ct);
    }
}
