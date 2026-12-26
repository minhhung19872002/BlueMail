using BlueMail.Domain.Identity;
using BlueMail.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace BlueMail.Application.Features.AdminCenter;

/// <summary>
/// Marks that a person used their mail today (UTC): web/API requests, IMAP and SMTP sign-ins (docs/00 D42, usage reports). Valkey
/// remembers who was already marked today, so the database sees one write per person, day and way in, not one per request.
/// </summary>
public sealed class ActivityRecorder(BlueMailDbContext db, IConnectionMultiplexer valkey, ILogger<ActivityRecorder> log)
{
    /// <summary>
    /// Never fails what the person is doing, and is not given up with it: the day's first request is often one the browser cancels, and
    /// Valkey remembered it as marked while the database never heard of it: the day was missing from the reports (BUG-756).
    /// </summary>
    public async Task RecordAsync(Guid tenantId, Guid userId, LoginProtocol with)
    {
        if (tenantId == Guid.Empty || userId == Guid.Empty)
        {
            return;
        }

        var day = DateOnly.FromDateTime(DateTime.UtcNow);
        var mark = $"bm:act:{day:yyyyMMdd}:{userId:N}:{with}";
        try
        {
            var first = await valkey.GetDatabase().StringSetAsync(mark, "1", TimeSpan.FromHours(48), When.NotExists);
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

        var (web, imap, smtp) = (with == LoginProtocol.Web, with == LoginProtocol.Imap, with == LoginProtocol.Smtp);
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO mail.user_activity_days AS a (user_id, day, tenant_id, web, imap, smtp) VALUES ({userId}, {day}, {tenantId}, {web}, {imap}, {smtp})
                ON CONFLICT (user_id, day) DO UPDATE SET web = a.web OR excluded.web, imap = a.imap OR excluded.imap, smtp = a.smtp OR excluded.smtp
                """, CancellationToken.None);
        }
        catch (Exception e)
        {
            log.LogWarning(e, "Activity of {User} not recorded", userId);
            try
            {
                await valkey.GetDatabase().KeyDeleteAsync(mark); // the next request tries again
            }
            catch (Exception v) when (v is RedisException or TimeoutException)
            {
                log.LogDebug(v, "The activity mark of {User} stays", userId);
            }
        }
    }
}
