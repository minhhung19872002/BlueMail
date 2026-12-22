using System.Collections.Concurrent;
using System.Net;
using BlueMail.Application.Features.MailAccess;
using BlueMail.Infrastructure.Net;
using BlueMail.MailStore;
using BlueMail.Protocols.Smtp;
using Microsoft.AspNetCore.Connections;
using StackExchange.Redis;

namespace BlueMail.Imap;

/// <summary>
/// Open sessions by user and by selected mailbox: closes a user's connections when access is revoked (the same Valkey
/// channel as the web, PROMPT 8.1) and wakes IDLE when a mailbox changes (the store's events, "bm:mbx:*").
/// </summary>
public sealed class ImapSessionRegistry
{
    private readonly ConcurrentDictionary<ImapSession, Guid> _byUser = new();
    private readonly ConcurrentDictionary<ImapSession, Guid> _watching = new();

    public ImapSessionRegistry(MailLoginService logins, IConnectionMultiplexer? valkey = null)
    {
        logins.OnUserInvalidated(user =>
        {
            foreach (var s in _byUser.Where(kv => kv.Value == user).Select(kv => kv.Key).ToList())
            {
                _ = s.RecheckAsync();
            }
        });
        valkey?.GetSubscriber().Subscribe(RedisChannel.Pattern(ValkeyMailEvents.ChannelPrefix + "*"), (channel, _) =>
        {
            var text = channel.ToString();
            if (Guid.TryParseExact(text[ValkeyMailEvents.ChannelPrefix.Length..], "N", out var mailbox))
            {
                foreach (var s in _watching.Where(kv => kv.Value == mailbox).Select(kv => kv.Key))
                {
                    s.MailboxChanged();
                }
            }
        });
    }

    private readonly object _sync = new();

    /// <summary>
    /// Registers a signed-in session unless the account has <paramref name="maxPerUser"/> already: one account signing in from
    /// many addresses (50 each) took every connection of the process from everyone else (BUG-313).
    /// </summary>
    internal bool TryAdd(ImapSession s, Guid user, int maxPerUser)
    {
        lock (_sync)
        {
            if (_byUser.Count(kv => kv.Value == user && kv.Key != s) >= maxPerUser)
            {
                return false;
            }

            _byUser[s] = user;
            return true;
        }
    }

    /// <summary>Signed-in sessions of one account (tests).</summary>
    public int CountOf(Guid user) => _byUser.Count(kv => kv.Value == user);

    internal void Watch(ImapSession s, Guid mailbox) => _watching[s] = mailbox;

    internal void Unwatch(ImapSession s) => _watching.TryRemove(s, out _);

    internal void Remove(ImapSession s)
    {
        _byUser.TryRemove(s, out _);
        _watching.TryRemove(s, out _);
    }

    public int Count => _byUser.Count;

    /// <summary>
    /// Every signed-in session checks its access again, one after the other (a few queries each). Run every few minutes besides
    /// the Valkey message: a missed message left a client that keeps talking with access it no longer has (BUG-383).
    /// </summary>
    public async Task RecheckAllAsync()
    {
        Exception? failure = null;
        foreach (var s in _byUser.Keys.ToList())
        {
            try
            {
                await s.RecheckAsync();
            }
            catch (Exception e)
            {
                failure = e; // the others are still asked: one may belong to someone whose access was taken away
            }
        }

        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        }
    }
}

/// <summary>Runs <see cref="ImapSessionRegistry.RecheckAllAsync"/> every five minutes (BUG-383).</summary>
public sealed class ImapRecheckService(ImapSessionRegistry registry, Microsoft.Extensions.Logging.ILogger<ImapRecheckService> log)
    : Microsoft.Extensions.Hosting.BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await registry.RecheckAllAsync();
            }
            catch (Exception e)
            {
                log.LogWarning(e, "Checking open IMAP sessions again failed");
            }
        }
    }
}

public sealed record ImapLimits(int MaxConnections, int MaxPerIp);

/// <summary>Port 143 (STARTTLS) or 993 (implicit TLS); global and per-IP connection limits.</summary>
public abstract class ImapConnectionHandler(IServiceProvider services, ImapServerOptions options, ServerCertificate certificate, MailLoginService logins,
    ImapSessionRegistry registry, ILogger log, bool implicitTls, ImapLimits limits) : ConnectionHandler
{
    private static int _active;
    private static readonly ConcurrentDictionary<IPAddress, int> PerIp = new();

    public override async Task OnConnectedAsync(ConnectionContext connection)
    {
        var ip = (connection.RemoteEndPoint as IPEndPoint)?.Address ?? IPAddress.None;
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        await using var stream = new DuplexPipeStream(connection.Transport);
        var total = Interlocked.Increment(ref _active);
        var net = ClientNetwork.Of(ip); // an IPv6 /64 counts as one client (BUG-178)
        var mine = PerIp.AddOrUpdate(net, 1, (_, n) => n + 1);
        try
        {
            if (total > limits.MaxConnections || mine > limits.MaxPerIp)
            {
                if (!implicitTls)
                {
                    await stream.WriteAsync("* BYE Too many connections, try later\r\n"u8.ToArray());
                }

                return;
            }

            var session = new ImapSession(stream, implicitTls, ip, services, options, certificate.Get, logins, registry, log);
            await session.RunAsync(connection.ConnectionClosed);
        }
        finally
        {
            Interlocked.Decrement(ref _active);
            PerIp.AddOrUpdate(net, 0, (_, n) => n - 1);
            PerIp.TryRemove(new KeyValuePair<IPAddress, int>(net, 0));
        }
    }
}

public sealed class StartTlsImap(IServiceProvider s, ImapServerOptions o, ServerCertificate c, MailLoginService l, ImapSessionRegistry r, ImapLimits lim,
    ILogger<StartTlsImap> log) : ImapConnectionHandler(s, o, c, l, r, log, implicitTls: false, lim);

public sealed class ImplicitTlsImap(IServiceProvider s, ImapServerOptions o, ServerCertificate c, MailLoginService l, ImapSessionRegistry r, ImapLimits lim,
    ILogger<ImplicitTlsImap> log) : ImapConnectionHandler(s, o, c, l, r, log, implicitTls: true, lim);
