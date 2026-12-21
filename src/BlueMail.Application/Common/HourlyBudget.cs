using System.Net;
using StackExchange.Redis;

namespace BlueMail.Application.Common;

/// <summary>
/// How often one person may make BlueMail do one kind of thing in an hour, counted in Valkey: for requests that make BlueMail
/// reach out to a server the person names, where only the API's overall rate would bound them otherwise (BUG-347, BUG-348).
/// </summary>
public static class HourlyBudget
{
    /// <summary>Counts one use; past <paramref name="max"/> in this hour it throws 429 <c>rate_limited</c>.</summary>
    public static async Task TakeAsync(IConnectionMultiplexer valkey, string kind, Guid tenantId, Guid userId, int max)
    {
        var key = $"bm:budget:{kind}:{tenantId:N}:{userId:N}:{DateTimeOffset.UtcNow:yyyyMMddHH}";
        var store = valkey.GetDatabase();
        var count = await store.StringIncrementAsync(key);
        if (count == 1)
        {
            await store.KeyExpireAsync(key, TimeSpan.FromHours(2));
        }

        if (count > max)
        {
            throw new AppException("rate_limited", HttpStatusCode.TooManyRequests);
        }
    }
}
