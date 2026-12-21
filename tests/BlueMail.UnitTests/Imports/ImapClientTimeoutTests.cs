using System.Net;
using System.Net.Sockets;
using BlueMail.Protocols.Imap;
using FluentAssertions;
using Xunit;

namespace BlueMail.UnitTests.Imports;

/// <summary>
/// BUG-371: the import client waited without limit for the TLS handshake and the greeting. A source server the user runs
/// accepted the connection and said nothing; the import worker (one loop per process) waited for good, so every import stopped.
/// </summary>
public sealed class ImapClientTimeoutTests
{
    [Theory]
    [InlineData(ImapTls.Implicit)] // never a ServerHello
    [InlineData(ImapTls.None)] // never a greeting
    public async Task A_source_that_says_nothing_times_out(ImapTls tls)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var done = new TaskCompletionSource();
        var server = Task.Run(async () =>
        {
            using var c = await listener.AcceptTcpClientAsync();
            await done.Task;
            listener.Stop();
        });

        await using var client = new ImapClient(new ImapClientOptions { Tls = tls, CommandTimeout = TimeSpan.FromSeconds(1) });
        var connect = () => client.ConnectAsync("silent.test", IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, default)
            .WaitAsync(TimeSpan.FromSeconds(20));
        await connect.Should().ThrowAsync<ImapProtocolException>();
        done.SetResult();
        await server;
    }
}
