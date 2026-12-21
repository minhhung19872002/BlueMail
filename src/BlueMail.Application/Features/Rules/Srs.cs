using System.Security.Cryptography;
using System.Text;
using BlueMail.Infrastructure.Configuration;

namespace BlueMail.Application.Features.Rules;

/// <summary>
/// Sender Rewriting Scheme (PROMPT 6.8): a forwarded message leaves with MAIL FROM
/// <c>SRS0=HHHHHHHH=TT=orig-domain=orig-local@our-domain</c>, so SPF of the next hop checks our server, and a bounce to
/// that address can be returned to the original sender. HHHHHHHH is an HMAC (key derived from the master key) over
/// the rest, 40 bits: the MX answers every RCPT, so a shorter one could be found by trying (BUG-212); TT is the day; addresses older than <see cref="MaxAgeDays"/> or with a wrong hash are refused, so the
/// scheme cannot be used as an open relay.
/// A sender that is already an SRS address of another forwarder becomes <c>SRS1=HHHHHHHH=first-hop==opaque@our-domain</c>
/// (the libsrs2 scheme): the address does not grow at each hop, and a bounce goes back to the first forwarder, which
/// alone can check its own SRS0 hash.
/// </summary>
public sealed class Srs
{
    public const int MaxAgeDays = 21;
    public const int HashLength = 8;
    private const string Base32 = "abcdefghijklmnopqrstuvwxyz234567";
    private readonly byte[] _key;
    private readonly Func<DateTimeOffset> _clock;

    public Srs(BmSettings settings) : this(Convert.FromBase64String(settings.MasterKeyBase64), () => DateTimeOffset.UtcNow)
    {
    }

    public Srs(byte[] masterKey, Func<DateTimeOffset> clock)
    {
        _key = HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, 32, info: Encoding.ASCII.GetBytes("bluemail-srs-v1"));
        _clock = clock;
    }

    public static bool IsSrs(string address) =>
        address.StartsWith("SRS0=", StringComparison.OrdinalIgnoreCase) || address.StartsWith("SRS1=", StringComparison.OrdinalIgnoreCase);

    /// <summary>Rewrites <paramref name="original"/> (local@domain) to an address at <paramref name="ourDomain"/>. Null sender stays null.</summary>
    public string Forward(string original, string ourDomain)
    {
        if (string.IsNullOrEmpty(original))
        {
            return "";
        }

        var at = original.LastIndexOf('@');
        var local = original[..at];
        var domain = original[(at + 1)..].ToLowerInvariant();
        if (local.Length > 5 && local.StartsWith("SRS0", StringComparison.OrdinalIgnoreCase) && local[4] is '=' or '+' or '-')
        {
            // Another forwarder's SRS0: keep its opaque part (with its separator) and name that forwarder.
            var opaque = local[4..];
            return $"SRS1={Hash1(domain, opaque)}={domain}={opaque}@{ourDomain.ToLowerInvariant()}";
        }

        if (local.StartsWith("SRS1=", StringComparison.OrdinalIgnoreCase) && local.Split('=', 4) is [_, _, { Length: > 0 } firstHop, { Length: > 0 } rest])
        {
            // Already SRS1: keep the first forwarder, sign again with our key.
            var hop = firstHop.ToLowerInvariant();
            return $"SRS1={Hash1(hop, rest)}={hop}={rest}@{ourDomain.ToLowerInvariant()}";
        }

        var tt = Day(_clock());
        return $"SRS0={Hash(tt, domain, local)}={tt}={domain}={local}@{ourDomain.ToLowerInvariant()}";
    }

    /// <summary>
    /// The original address of a valid, recent SRS0 address; for a valid SRS1 address the first forwarder's SRS0 address
    /// (SRS1 carries no time: that forwarder checks the age). Null otherwise.
    /// </summary>
    public string? Reverse(string address)
    {
        var at = address.LastIndexOf('@');
        if (at < 0 || !IsSrs(address))
        {
            return null;
        }

        if (address.StartsWith("SRS1=", StringComparison.OrdinalIgnoreCase))
        {
            if (address[..at].Split('=', 4) is not [_, { Length: HashLength } h1, { Length: > 0 } firstHop, { Length: > 1 } opaque] || opaque[0] is not ('=' or '+' or '-'))
            {
                return null;
            }

            var hop = firstHop.ToLowerInvariant();
            return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(h1.ToLowerInvariant()), Encoding.ASCII.GetBytes(Hash1(hop, opaque)))
                ? "SRS0" + opaque + "@" + hop
                : null;
        }

        var parts = address[..at].Split('=', 5);
        if (parts.Length != 5 || parts[1].Length != HashLength || parts[2].Length != 2 || parts[3].Length == 0 || parts[4].Length == 0)
        {
            return null;
        }

        var (hash, tt, domain, local) = (parts[1].ToLowerInvariant(), parts[2].ToLowerInvariant(), parts[3].ToLowerInvariant(), parts[4]);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(hash), Encoding.ASCII.GetBytes(Hash(tt, domain, local))))
        {
            return null;
        }

        var day = Decode(tt);
        var age = (DayNumber(_clock()) - day + 1024) % 1024;
        return day >= 0 && age <= MaxAgeDays ? local + "@" + domain : null;
    }

    private string Hash(string tt, string domain, string local)
    {
        var mac = HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(tt + "=" + domain + "=" + local.ToLowerInvariant()));
        var sb = new StringBuilder(HashLength);
        for (var i = 0; i < HashLength; i++)
        {
            sb.Append(Base32[mac[i] & 31]);
        }

        return sb.ToString();
    }

    /// <summary>The SRS1 hash: over the first forwarder and its opaque part, kept apart from SRS0 hashes by a prefix.</summary>
    private string Hash1(string hop, string opaque) => Hash("1", hop, opaque);

    private static int DayNumber(DateTimeOffset t) => (int)(t.ToUnixTimeSeconds() / 86400 % 1024);

    private static string Day(DateTimeOffset t)
    {
        var d = DayNumber(t);
        return new string([Base32[d >> 5], Base32[d & 31]]);
    }

    private static int Decode(string tt)
    {
        var hi = Base32.IndexOf(tt[0], StringComparison.Ordinal);
        var lo = Base32.IndexOf(tt[1], StringComparison.Ordinal);
        return hi < 0 || lo < 0 ? -1 : (hi << 5) | lo;
    }
}

/// <summary>
/// Bounces to an SRS address go back to the original sender, unchanged (PROMPT 6.8). Whoever receives the forwarded mail sees that
/// address for <see cref="Srs.MaxAgeDays"/> days: without a bound, any message from the null sender to it was sent on from our
/// servers, as often as they liked (BUG-364). A day's bounces to one original sender stop at <see cref="MaxPerDay"/>.
/// </summary>
public sealed class SrsBounces(SystemMail mail, StackExchange.Redis.IConnectionMultiplexer valkey, Microsoft.Extensions.Logging.ILogger<SrsBounces> log)
{
    public const int MaxPerDay = 10;

    public async Task<bool> RelayAsync(Guid tenant, string original, byte[] raw, string? rfcMessageId, CancellationToken ct)
    {
        var key = $"bm:srsbounce:{DateTime.UtcNow:yyyyMMdd}:{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(original.ToLowerInvariant())))}";
        var db = valkey.GetDatabase();
        var n = await db.StringIncrementAsync(key);
        if (n == 1)
        {
            await db.KeyExpireAsync(key, TimeSpan.FromDays(2));
        }

        if (n > MaxPerDay)
        {
            Microsoft.Extensions.Logging.LoggerExtensions.LogWarning(log, "Bounce to {Original} not sent on: {Max} today already", original, MaxPerDay);
            return false;
        }

        return await mail.SendAsync(tenant, null, "", original, raw, notification: true, null, rfcMessageId, ct);
    }
}
