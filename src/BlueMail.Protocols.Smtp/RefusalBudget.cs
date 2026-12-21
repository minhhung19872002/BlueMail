using System.Collections.Concurrent;
using System.Net;

namespace BlueMail.Protocols.Smtp;

/// <summary>
/// Refused recipients per client network and hour, across connections (BUG-390): each refusal writes a mail log row, and a client
/// that reconnects after every closed connection was not limited. Kept in memory (one MX process); the caller passes the network
/// (an IPv6 /64 counts as one client).
/// </summary>
public sealed class RefusalBudget(int perHour, Func<DateTimeOffset>? clock = null)
{
    /// <summary>Networks remembered at most; past it the entries of earlier hours are dropped.</summary>
    public const int MaxNetworks = 50_000;

    private readonly ConcurrentDictionary<IPAddress, (long Hour, int Count)> _counts = new();
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);

    public int PerHour => perHour;

    private long Hour => _clock().ToUnixTimeSeconds() / 3600;

    public bool Exhausted(IPAddress network) =>
        _counts.TryGetValue(network, out var c) && c.Hour == Hour && c.Count >= perHour;

    public void Count(IPAddress network)
    {
        var hour = Hour;
        if (_counts.Count >= MaxNetworks)
        {
            foreach (var old in _counts.Where(kv => kv.Value.Hour != hour).Select(kv => kv.Key).ToList())
            {
                _counts.TryRemove(old, out _);
            }

            if (_counts.Count >= MaxNetworks && !_counts.ContainsKey(network))
            {
                return; // full of this hour's networks: the per-connection limits still hold
            }
        }

        _counts.AddOrUpdate(network, _ => (hour, 1), (_, c) => c.Hour == hour ? (hour, c.Count + 1) : (hour, 1));
    }
}
