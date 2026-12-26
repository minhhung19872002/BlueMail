using System.Collections.Concurrent;
using System.Net;
using BlueMail.Infrastructure.Net;
using BlueMail.Protocols.Smtp;
using Microsoft.AspNetCore.Connections;

namespace BlueMail.Mx;

public sealed record MxListenerOptions
{
    public int MaxConnections { get; init; } = 2000;
    public int MaxConnectionsPerIp { get; init; } = 20;
    public TimeSpan PreGreetDelay { get; init; } = TimeSpan.FromSeconds(2);
}

/// <summary>Kestrel connection handler: one SMTP session per TCP connection, with global and per-IP limits.</summary>
public sealed class SmtpConnectionHandler(
    IServiceProvider services,
    MxOptions mx,
    MxListenerOptions limits,
    ServerCertificate certificates,
    RefusalBudget refusals,
    ILogger<SmtpConnectionHandler> log) : ConnectionHandler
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
            if (total > limits.MaxConnections || mine > limits.MaxConnectionsPerIp)
            {
                await stream.WriteAsync(new SmtpReply(421, "4.7.0", mx.Hostname + " too many connections, try later").ToBytes(true));
                await stream.FlushAsync();
                return;
            }

            var handler = ActivatorUtilities.CreateInstance<MxHandler>(services);
            var session = new SmtpServerSession(new SmtpServerOptions
            {
                Hostname = mx.Hostname,
                MaxMessageBytes = mx.MaxMessageBytes,
                MaxRecipients = mx.MaxRecipients,
                StartTlsAvailable = true,
                OfferDsn = true,
                Refusals = refusals, // across connections of the network (BUG-390)
                ClientNetwork = net,
            }, handler, new SmtpEnvelope { RemoteAddress = ip });
            var transport = new SmtpTransport(stream, session, new SmtpTransportOptions
            {
                Certificate = certificates.Get,
                PreGreetDelay = limits.PreGreetDelay,
                UnderStress = () => Volatile.Read(ref _active) > limits.MaxConnections * 3 / 4, // BUG-314
            }, log);
            await transport.RunAsync(connection.ConnectionClosed);
        }
        finally
        {
            Interlocked.Decrement(ref _active);
            PerIp.AddOrUpdate(net, 0, (_, n) => n - 1);
            PerIp.TryRemove(new KeyValuePair<IPAddress, int>(net, 0));
        }
    }
}
