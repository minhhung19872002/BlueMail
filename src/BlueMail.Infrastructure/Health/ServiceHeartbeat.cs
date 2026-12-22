using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace BlueMail.Infrastructure.Health;

/// <summary>
/// The mail services a status page shows (BlueAdmin contract 13, docs/00 D42). Each server process says it is alive in Valkey
/// (<see cref="ServiceHeartbeat"/>); the API reads who answered lately (<see cref="ServiceHeartbeats"/>).
/// </summary>
public static class MailComponents
{
    public const string SmtpInbound = "smtpInbound";
    public const string SmtpSubmission = "smtpSubmission";
    public const string Delivery = "delivery";
    public const string Imap = "imap";

    public static readonly IReadOnlyList<string> Heartbeating = [SmtpInbound, SmtpSubmission, Delivery, Imap];
}

/// <summary>
/// Every <see cref="Interval"/> a server process records itself in a sorted set per component (member: the instance, score: when).
/// An instance that stopped falls out after <see cref="ServiceHeartbeats.Fresh"/>. Instance names stay inside BlueMail: the status
/// page counts them, it never shows them.
/// </summary>
public sealed class ServiceHeartbeat(string component, IConnectionMultiplexer valkey, ILogger<ServiceHeartbeat> log) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(20);

    private readonly string _instance = Environment.MachineName + ":" + Environment.ProcessId;

    public static string Key(string component) => "bm:hb:" + component;

    public Task BeatAsync()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var db = valkey.GetDatabase();
        var key = Key(component);
        return Task.WhenAll(
            db.SortedSetAddAsync(key, _instance, now),
            db.SortedSetRemoveRangeByScoreAsync(key, double.NegativeInfinity, now - ServiceHeartbeats.Fresh.TotalSeconds * 10),
            db.KeyExpireAsync(key, ServiceHeartbeats.Fresh * 10));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                await BeatAsync();
            }
            catch (Exception e) when (e is RedisException or TimeoutException)
            {
                // RedisTimeoutException is a TimeoutException, no RedisException: Valkey slow for one beat stopped every mail process (BUG-466).
                log.LogWarning(e, "Heartbeat of {Component} not written", component);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>On a clean stop the instance leaves at once, so a status page does not count it for the next minute.</summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        try
        {
            await valkey.GetDatabase().SortedSetRemoveAsync(Key(component), _instance);
        }
        catch (Exception e) when (e is RedisException or TimeoutException)
        {
            log.LogWarning(e, "Heartbeat of {Component} not removed", component);
        }
    }
}

/// <summary>Reads how many instances of each component answered within <see cref="Fresh"/>.</summary>
public sealed class ServiceHeartbeats(IConnectionMultiplexer valkey)
{
    /// <summary>Three missed beats: the component is taken as stopped.</summary>
    public static readonly TimeSpan Fresh = ServiceHeartbeat.Interval * 3;

    public async Task<int> AliveAsync(string component)
    {
        var since = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - Fresh.TotalSeconds;
        return (int)await valkey.GetDatabase().SortedSetLengthAsync(ServiceHeartbeat.Key(component), since, double.PositiveInfinity);
    }
}
