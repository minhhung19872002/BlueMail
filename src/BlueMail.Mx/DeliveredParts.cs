using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace BlueMail.Mx;

/// <summary>
/// What of a message is already delivered when the rest failed. The sender is told "try later" and sends the whole message again; every
/// mailbox that had its copy got one more at each try, for days (BUG-501). Kept only after such a failure, by the bytes received and the
/// envelope sender, so a message sent twice on purpose still arrives twice. Without Valkey there is no memory: twice is better than never.
/// </summary>
internal sealed class DeliveredParts
{
    /// <summary>Senders give up after four or five days (RFC 5321 4.5.4.1).</summary>
    private static readonly TimeSpan Keep = TimeSpan.FromDays(6);

    private readonly IDatabase? _valkey;
    private readonly RedisKey _key;
    private readonly ILogger _log;
    private readonly HashSet<string> _before = new(StringComparer.Ordinal);
    private readonly HashSet<string> _now = new(StringComparer.Ordinal);

    private DeliveredParts(IDatabase? valkey, RedisKey key, ILogger log) => (_valkey, _key, _log) = (valkey, key, log);

    public static async Task<DeliveredParts> LoadAsync(IConnectionMultiplexer? valkey, Stream message, string? mailFrom, ILogger log, CancellationToken ct)
    {
        message.Position = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        for (int n; (n = await message.ReadAsync(buffer, ct)) > 0;)
        {
            hash.AppendData(buffer, 0, n);
        }

        hash.AppendData(Encoding.UTF8.GetBytes("\n" + mailFrom));
        var parts = new DeliveredParts(valkey?.GetDatabase(), "bm:mx:part:" + Convert.ToHexStringLower(hash.GetHashAndReset()), log);
        if (parts._valkey is { } db)
        {
            try
            {
                parts._before.UnionWith((await db.SetMembersAsync(parts._key)).Select(v => v.ToString()));
            }
            catch (Exception e) when (e is RedisException or TimeoutException)
            {
                log.LogWarning(e, "Not known whether parts of this message were delivered before");
            }
        }

        return parts;
    }

    public bool Has(string part) => _before.Contains(part) || _now.Contains(part);

    public void Add(string part) => _now.Add(part);

    /// <summary>Some of it failed: the next try leaves out what is delivered.</summary>
    public async Task SaveAsync()
    {
        if (_valkey is null || _now.Count == 0)
        {
            return;
        }

        try
        {
            await _valkey.SetAddAsync(_key, [.. _now.Select(p => (RedisValue)p)]);
            await _valkey.KeyExpireAsync(_key, Keep);
        }
        catch (Exception e) when (e is RedisException or TimeoutException)
        {
            _log.LogWarning(e, "The delivered parts of a message are not kept: they may arrive twice");
        }
    }

    /// <summary>All of it is delivered: the same message sent again is a new one.</summary>
    public async Task ForgetAsync(IEnumerable<string> parts)
    {
        if (_valkey is null || _before.Count == 0)
        {
            return;
        }

        try
        {
            await _valkey.SetRemoveAsync(_key, [.. parts.Select(p => (RedisValue)p)]);
        }
        catch (Exception e) when (e is RedisException or TimeoutException)
        {
            _log.LogWarning(e, "The delivered parts of a message were not forgotten");
        }
    }
}
