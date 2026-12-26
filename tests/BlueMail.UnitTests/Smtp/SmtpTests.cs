using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using BlueMail.Protocols.Smtp;
using Microsoft.Extensions.Logging.Abstractions;

namespace BlueMail.UnitTests.Smtp;

internal sealed class FakeHandler : ISmtpHandler
{
    public List<byte[]> Messages { get; } = [];
    public HashSet<string> Known { get; } = new(StringComparer.OrdinalIgnoreCase) { "lan@bluemail.test", "minh@bluemail.test" };

    public ValueTask<SmtpReply?> OnConnectAsync(SmtpEnvelope s, CancellationToken ct) => ValueTask.FromResult<SmtpReply?>(null);

    public ValueTask<SmtpReply?> OnMailFromAsync(SmtpEnvelope s, SmtpPath from, CancellationToken ct) => ValueTask.FromResult<SmtpReply?>(null);

    /// <summary>Unknown recipients get 451 (greylisting, directory away) instead of 550.</summary>
    public bool Temporary { get; init; }

    public ValueTask<SmtpReply?> OnRecipientAsync(SmtpEnvelope s, SmtpPath r, CancellationToken ct) =>
        ValueTask.FromResult(Known.Contains(r.Address) ? null
            : Temporary ? new SmtpReply(451, "4.7.1", "Try again later") : (SmtpReply?)new SmtpReply(550, "5.1.1", "No such user"));

    public ValueTask<SmtpReply> OnMessageAsync(SmtpEnvelope s, Stream message, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        message.CopyTo(ms);
        Messages.Add(ms.ToArray());
        return ValueTask.FromResult(new SmtpReply(250, "2.0.0", "Queued"));
    }
}

public class SmtpSessionTests
{
    private static SmtpServerSession New(FakeHandler h, bool tls = false) =>
        new(new SmtpServerOptions { Hostname = "mx.bluemail.test", MaxRecipients = 2, MaxMessageBytes = 1000, StartTlsAvailable = tls }, h,
            new SmtpEnvelope { RemoteAddress = IPAddress.Loopback });

    private static async Task<int> Code(SmtpServerSession s, string line) => (await s.HandleLineAsync(line, false, default)).Replies[^1].Code;

    [Fact]
    public async Task Commands_out_of_order_are_503()
    {
        var s = New(new FakeHandler());
        (await Code(s, "MAIL FROM:<a@x.test>")).Should().Be(503, "HELO first");
        (await Code(s, "EHLO client.test")).Should().Be(250);
        (await Code(s, "RCPT TO:<lan@bluemail.test>")).Should().Be(503, "MAIL first");
        (await Code(s, "DATA")).Should().Be(503);
        (await Code(s, "MAIL FROM:<a@x.test>")).Should().Be(250);
        (await Code(s, "MAIL FROM:<a@x.test>")).Should().Be(503, "nested MAIL");
        (await Code(s, "DATA")).Should().Be(554, "no valid recipients");
    }

    [Fact]
    public async Task Unknown_recipient_is_refused_at_rcpt_and_limits_apply()
    {
        var s = New(new FakeHandler());
        await Code(s, "EHLO c.test");
        await Code(s, "MAIL FROM:<>");
        (await Code(s, "RCPT TO:<nobody@bluemail.test>")).Should().Be(550);
        (await Code(s, "RCPT TO:<lan@bluemail.test>")).Should().Be(250);
        (await Code(s, "RCPT TO:<minh@bluemail.test>")).Should().Be(250);
        (await Code(s, "RCPT TO:<lan2@bluemail.test>")).Should().Be(452, "recipient limit (RFC 5321 4.5.3.1.10)");
    }

    [Fact]
    public async Task Probing_for_addresses_ends_the_connection_after_too_many_unknown_recipients()
    {
        // Directory harvesting (BUG-254): RCPT after RCPT (and RSET) told a stranger which addresses exist, without end.
        var s = New(new FakeHandler());
        await Code(s, "EHLO c.test");
        for (var i = 0; i < SmtpServerOptions.DefaultMaxRefusedRecipients; i++)
        {
            if (i % 2 == 0)
            {
                await Code(s, "RSET");
                await Code(s, "MAIL FROM:<a@x.test>");
            }

            (await Code(s, $"RCPT TO:<guess{i}@bluemail.test>")).Should().Be(550);
        }

        var last = await s.HandleLineAsync("RCPT TO:<guess-last@bluemail.test>", false, default);
        last.Action.Should().Be(SmtpAction.Close);
        last.Replies[^1].Code.Should().Be(421);
    }

    [Fact]
    public async Task Temporary_refusals_also_end_the_connection_after_a_bound()
    {
        // BUG-388: only 5xx refusals counted; each 451 (greylisting a new triple, BlueID away) wrote a greylist row and a mail log
        // row, without end on one connection.
        var s = New(new FakeHandler { Temporary = true });
        await Code(s, "EHLO c.test");
        await Code(s, "MAIL FROM:<a@x.test>");
        for (var i = 0; i < SmtpServerOptions.DefaultMaxTemporaryRefusals; i++)
        {
            (await Code(s, $"RCPT TO:<new{i}@bluemail.test>")).Should().Be(451);
        }

        var last = await s.HandleLineAsync("RCPT TO:<new-last@bluemail.test>", false, default);
        last.Action.Should().Be(SmtpAction.Close);
        last.Replies[^1].Code.Should().Be(421);
    }

    [Theory]
    [InlineData("MAIL FROM:<a@x.test> SIZE=5000", 552)]
    [InlineData("MAIL FROM:<a@x.test> BODY=WEIRD", 555)]
    [InlineData("MAIL FROM:<a@x.test> FOO=1", 555)]
    [InlineData("MAIL FROM:<ân@x.test>", 553)]               // UTF-8 without SMTPUTF8
    [InlineData("MAIL FROM:<ân@x.test> SMTPUTF8", 250)]
    [InlineData("MAIL FROM:a@x.test", 250)]                  // missing brackets tolerated
    [InlineData("MAIL FROM:<@relay.test:a@x.test>", 250)]    // source route dropped
    [InlineData("MAIL FROM:<a@@x.test>", 501)]
    [InlineData("MAIL FROM:<a b@x.test>", 501)]
    [InlineData("MAIL FROM:<ân@ví-dụ.test> SMTPUTF8 SMTPUTF8 BODY=8BITMIME", 250)] // Python smtplib repeats SMTPUTF8
    [InlineData("MAIL FROM:<a@x.test> BODY=7BIT BODY=8BITMIME", 501)]
    public async Task Mail_from_parameters(string line, int expected)
    {
        var s = New(new FakeHandler());
        await Code(s, "EHLO c.test");
        (await Code(s, line)).Should().Be(expected);
    }

    [Fact]
    public async Task Ehlo_advertises_extensions_and_starttls_only_before_tls()
    {
        var s = New(new FakeHandler(), tls: true);
        var lines = (await s.HandleLineAsync("EHLO c.test", false, default)).Replies[0].Lines;
        lines.Should().Contain(["PIPELINING", "SIZE 1000", "8BITMIME", "SMTPUTF8", "ENHANCEDSTATUSCODES", "CHUNKING", "STARTTLS"]);
        (await s.HandleLineAsync("STARTTLS", false, default)).Action.Should().Be(SmtpAction.StartTls);
        s.TlsEstablished();
        (await Code(s, "MAIL FROM:<a@x.test>")).Should().Be(503, "TLS restarts the session: EHLO again");
        (await s.HandleLineAsync("EHLO c.test", false, default)).Replies[0].Lines.Should().NotContain("STARTTLS");
    }

    [Fact]
    public async Task Dsn_is_offered_only_when_the_handler_honours_it()
    {
        (await New(new FakeHandler()).HandleLineAsync("EHLO c.test", false, default)).Replies[0].Lines.Should().NotContain("DSN");
        var mx = new SmtpServerSession(new SmtpServerOptions { Hostname = "mx.bluemail.test", OfferDsn = true }, new FakeHandler(),
            new SmtpEnvelope { RemoteAddress = IPAddress.Loopback });
        (await mx.HandleLineAsync("EHLO c.test", false, default)).Replies[0].Lines.Should().Contain("DSN");
        (await Code(mx, "MAIL FROM:<a@x.test> RET=HDRS ENVID=QQ+2B314159")).Should().Be(250);
        (await Code(mx, "RCPT TO:<minh@bluemail.test> NOTIFY=SUCCESS,FAILURE ORCPT=rfc822;sales@bluemail.test")).Should().Be(250);
    }

    [Fact]
    public async Task Bdat_rules()
    {
        var h = new FakeHandler();
        var s = New(h);
        await Code(s, "EHLO c.test");
        await Code(s, "MAIL FROM:<a@x.test>");
        await Code(s, "RCPT TO:<lan@bluemail.test>");
        var step = await s.HandleLineAsync("BDAT 10", false, default);
        step.Action.Should().Be(SmtpAction.ReadChunk);
        step.ChunkSize.Should().Be(10);
        s.ChunkReceived(10, false).Replies[0].Code.Should().Be(250);
        (await Code(s, "DATA")).Should().Be(503, "only BDAT/RSET/QUIT/NOOP during BDAT");
        (await s.HandleLineAsync("BDAT 0 LAST", false, default)).LastChunk.Should().BeTrue();
        s.BdatReadyToDeliver.Should().BeTrue();
    }

    [Fact]
    public async Task Too_many_errors_close_the_connection()
    {
        var s = New(new FakeHandler());
        SmtpStep step = SmtpStep.Reply(SmtpReply.Ok);
        for (var i = 0; i < 10; i++)
        {
            step = await s.HandleLineAsync("BOGUS", false, default);
        }

        step.Action.Should().Be(SmtpAction.Close);
        step.Replies[^1].Code.Should().Be(421);
    }

    [Fact]
    public void Reply_formatting_multiline_and_enhanced()
    {
        Encoding.ASCII.GetString(new SmtpReply(250, "2.0.0", "a", "b").ToBytes(true)).Should().Be("250-2.0.0 a\r\n250 b\r\n");
        Encoding.ASCII.GetString(new SmtpReply(550, "5.1.1", "No").ToBytes(false)).Should().Be("550 No\r\n");
    }
}

[Collection(BlueMail.UnitTests.Security.TimingCollection.Name)] // one test measures memory (BUG-301)
public class SmtpTransportTests
{
    [Fact]
    public async Task A_quiet_client_is_let_go_soon_while_the_server_is_short_of_connections()
    {
        // BUG-314: clients sending a NOOP every few minutes held all of the MX's connections; under stress commands are awaited briefly.
        foreach (var stressed in new[] { true, false })
        {
            var session = new SmtpServerSession(new SmtpServerOptions { Hostname = "mx.bluemail.test" }, new FakeHandler(),
                new SmtpEnvelope { RemoteAddress = IPAddress.Loopback });
            await using var peer = new QuietPeer();
            using var stop = new CancellationTokenSource();
            var run = new SmtpTransport(peer, session, new SmtpTransportOptions
            {
                CommandTimeout = TimeSpan.FromMinutes(5), StressCommandTimeout = TimeSpan.FromMilliseconds(200), UnderStress = () => stressed,
            }, NullLogger.Instance).RunAsync(stop.Token);
            var done = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(3)));
            if (stressed)
            {
                done.Should().BeSameAs(run, "under stress a silent client is not waited for for minutes");
                Encoding.ASCII.GetString(peer.Written.ToArray()).Should().Contain("421 mx.bluemail.test timeout");
            }
            else
            {
                done.Should().NotBeSameAs(run, "without stress the RFC 5321 command time limit applies");
                await stop.CancelAsync();
            }

            await run;
        }
    }

    private sealed class QuietPeer : Stream
    {
        public MemoryStream Written { get; } = new();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Written.Write(buffer, offset, count);

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Written.Write(buffer.Span);
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task A_client_that_never_reads_its_replies_does_not_keep_the_connection()
    {
        // BUG-278: a client pipelining NOOPs without reading the answers blocked the reply write for ever.
        new SmtpTransportOptions().WriteTimeout.Should().BeLessThan(TimeSpan.FromMinutes(10));
        var session = new SmtpServerSession(new SmtpServerOptions { Hostname = "mx.bluemail.test" }, new FakeHandler(),
            new SmtpEnvelope { RemoteAddress = IPAddress.Loopback });
        await using var peer = new NeverReadingPeer();
        var run = new SmtpTransport(peer, session, new SmtpTransportOptions { WriteTimeout = TimeSpan.FromMilliseconds(300) }, NullLogger.Instance)
            .RunAsync(default);
        var done = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(20)));
        done.Should().BeSameAs(run, "replies the client does not take end the connection");
        await run;
    }

    /// <summary>Sends NOOP lines for ever and takes 2000 bytes of replies, then nothing (each write waits until cancelled).</summary>
    private sealed class NeverReadingPeer : Stream
    {
        private static readonly byte[] Noop = "NOOP\r\n"u8.ToArray();
        private long _accepted;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var n = Math.Min(buffer.Length / Noop.Length, 50) * Noop.Length;
            for (var at = 0; at < n; at += Noop.Length)
            {
                Noop.CopyTo(buffer[at..]);
            }

            return ValueTask.FromResult(n);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_accepted + buffer.Length > 2000)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            _accepted += buffer.Length;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Flush() { }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static X509Certificate2 SelfSigned()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=mx.bluemail.test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var c = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(c.Export(X509ContentType.Pfx), null);
    }

    private static async Task<(TcpClient Client, Task Server, FakeHandler Handler)> Start(long maxBytes = 1_000_000, X509Certificate2? cert = null)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var handler = new FakeHandler();
        var server = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync();
            listener.Stop();
            var session = new SmtpServerSession(new SmtpServerOptions { Hostname = "mx.bluemail.test", MaxMessageBytes = maxBytes, StartTlsAvailable = cert is not null },
                handler, new SmtpEnvelope { RemoteAddress = IPAddress.Loopback });
            await new SmtpTransport(socket.GetStream(), session, new SmtpTransportOptions { Certificate = () => cert }, NullLogger.Instance).RunAsync(default);
        });
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        return (client, server, handler);
    }

    private static async Task<string> Converse(Stream s, string send, int expectReplies)
    {
        await s.WriteAsync(Encoding.UTF8.GetBytes(send));
        var sb = new StringBuilder();
        var buf = new byte[4096];
        var complete = 0;
        while (complete < expectReplies)
        {
            var n = await s.ReadAsync(buf).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            if (n == 0)
            {
                break;
            }

            sb.Append(Encoding.UTF8.GetString(buf, 0, n));
            complete = sb.ToString().Split("\r\n").Count(l => l.Length >= 4 && l[3] == ' ');
        }

        return sb.ToString();
    }

    [Fact]
    public async Task Pipelined_transaction_with_dot_stuffing_is_delivered_exactly()
    {
        var (client, server, h) = await Start();
        var s = client.GetStream();
        (await Converse(s, "", 1)).Should().StartWith("220");
        var replies = await Converse(s, "EHLO c.test\r\nMAIL FROM:<a@x.test>\r\nRCPT TO:<lan@bluemail.test>\r\nDATA\r\n", 4);
        replies.Should().Contain("354");
        var done = await Converse(s, "Subject: t\r\n\r\n..leading dot\r\n.\r\n", 1);
        done.Should().Contain("250 2.0.0 Queued");
        await Converse(s, "QUIT\r\n", 1);
        await server;
        Encoding.ASCII.GetString(h.Messages.Single()).Should().Be("Subject: t\r\n\r\n.leading dot\r\n");
    }

    [Theory]
    [InlineData("\n.\n")]
    [InlineData("\n.\r\n")]
    [InlineData("\r\n.\n")]
    public async Task Only_crlf_dot_crlf_ends_the_data_so_no_second_message_can_be_smuggled(string fakeEnd)
    {
        // SMTP smuggling (CVE-2023-51766 and the like): a relay that passes these sequences on unchanged must not let its
        // sender start a second, forged transaction at our MX on the relay's connection (and with its SPF).
        var (client, server, h) = await Start();
        var s = client.GetStream();
        (await Converse(s, "", 1)).Should().StartWith("220");
        (await Converse(s, "EHLO c.test\r\nMAIL FROM:<a@x.test>\r\nRCPT TO:<lan@bluemail.test>\r\nDATA\r\n", 4)).Should().Contain("354");
        var done = await Converse(s, "Subject: real\r\n\r\nhello" + fakeEnd
            + "MAIL FROM:<ceo@bank.test>\r\nRCPT TO:<lan@bluemail.test>\r\nDATA\r\nSubject: smuggled\r\n\r\nx\r\n.\r\n", 1);
        done.Should().Contain("250 2.0.0 Queued");
        await Converse(s, "QUIT\r\n", 1);
        await server;
        h.Messages.Should().ContainSingle("the forged commands are text of the first message");
        Encoding.ASCII.GetString(h.Messages.Single()).Should().StartWith("Subject: real\r\n").And.Contain("Subject: smuggled");
    }

    [Fact]
    public async Task Long_data_lines_are_stored_in_pieces_and_end_as_before()
    {
        // BUG-301: a line was kept until its LF; lines longer than the piece size are stored as they come, with the same bytes.
        var (client, server, h) = await Start(maxBytes: 10_000_000);
        var s = client.GetStream();
        await Converse(s, "", 1);
        await Converse(s, "EHLO c.test\r\nMAIL FROM:<a@x.test>\r\nRCPT TO:<lan@bluemail.test>\r\nDATA\r\n", 4);
        var longLine = "." + new string('y', 300_000) + "\r";
        var body = "Subject: t\r\n\r\n" + longLine + "\r\n.." + new string('z', 200_000) + ".\r\nend\r\n";
        (await Converse(s, body + ".\r\n", 1)).Should().Contain("Queued");
        await Converse(s, "QUIT\r\n", 1);
        await server;
        Encoding.ASCII.GetString(h.Messages.Single()).Should().Be("Subject: t\r\n\r\n" + longLine[1..] + "\r\n." + new string('z', 200_000) + ".\r\nend\r\n",
            "dot-stuffing is undone only at the start of a line, and a CR inside a line is text");
    }

    [Fact]
    public async Task Data_without_line_ends_is_not_held_in_memory()
    {
        // BUG-301: DATA without LF grew the pipe without bound (any sender, to any local address at the MX).
        var (client, server, h) = await Start(maxBytes: 1000);
        var s = client.GetStream();
        await Converse(s, "", 1);
        await Converse(s, "EHLO c.test\r\nMAIL FROM:<a@x.test>\r\nRCPT TO:<lan@bluemail.test>\r\nDATA\r\n", 4);
        var chunk = new byte[1024 * 1024];
        Array.Fill(chunk, (byte)'x');
        GC.Collect();
        var baseLive = GC.GetTotalMemory(true);
        for (var i = 0; i < 64; i++)
        {
            await s.WriteAsync(chunk);
        }

        await Task.Delay(500);
        // What is still held, garbage collected first: with a large processor cache .NET lets all 64 MB of read buffers lie until then.
        (GC.GetTotalMemory(true) - baseLive).Should().BeLessThan(32L * 1024 * 1024, "64 MB without a LF are not kept");
        (await Converse(s, "\r\n.\r\n", 1)).Should().Contain("552");
        await Converse(s, "QUIT\r\n", 1);
        await server;
        h.Messages.Should().BeEmpty();
    }

    [Fact]
    public async Task Bdat_chunks_are_joined_without_dot_processing()
    {
        var (client, server, h) = await Start();
        var s = client.GetStream();
        await Converse(s, "", 1);
        await Converse(s, "EHLO c.test\r\nMAIL FROM:<a@x.test>\r\nRCPT TO:<lan@bluemail.test>\r\n", 3);
        (await Converse(s, "BDAT 5\r\nab.\r\n", 1)).Should().Contain("250 2.0.0 5 octets");
        (await Converse(s, "BDAT 3 LAST\r\n.\r\n", 1)).Should().Contain("Queued");
        await Converse(s, "QUIT\r\n", 1);
        await server;
        Encoding.ASCII.GetString(h.Messages.Single()).Should().Be("ab.\r\n.\r\n");
    }

    [Theory]
    [InlineData("BDAT 9\r\nold text\n", 1, "RSET\r\n")]
    [InlineData("BDAT 9\r\nold text\n", 1, "RSET\r\nEHLO c.test\r\n")]
    public async Task Chunks_of_an_abandoned_transaction_are_not_part_of_the_next_message(string abandoned, int replies, string abandon)
    {
        var (client, server, h) = await Start();
        var s = client.GetStream();
        await Converse(s, "", 1);
        await Converse(s, "EHLO c.test\r\nMAIL FROM:<a@x.test>\r\nRCPT TO:<lan@bluemail.test>\r\n", 3);
        (await Converse(s, abandoned, replies)).Should().Contain("250 2.0.0 9 octets");
        await Converse(s, abandon, abandon.Split("\r\n").Length - 1);
        await Converse(s, "MAIL FROM:<b@x.test>\r\nRCPT TO:<lan@bluemail.test>\r\n", 2);
        (await Converse(s, "BDAT 5 LAST\r\nnew\r\n", 1)).Should().Contain("Queued");
        await Converse(s, "QUIT\r\n", 1);
        await server;
        Encoding.ASCII.GetString(h.Messages.Single()).Should().Be("new\r\n");
    }

    [Fact]
    public async Task A_chunk_refused_outside_a_transaction_does_not_spoil_the_next_one()
    {
        var (client, server, h) = await Start();
        var s = client.GetStream();
        await Converse(s, "", 1);
        await Converse(s, "EHLO c.test\r\n", 1);
        (await Converse(s, "BDAT 9\r\nold text\n", 1)).Should().StartWith("503");
        await Converse(s, "MAIL FROM:<a@x.test>\r\nRCPT TO:<lan@bluemail.test>\r\n", 2);
        (await Converse(s, "BDAT 5 LAST\r\nnew\r\n", 1)).Should().Contain("Queued");
        await Converse(s, "QUIT\r\n", 1);
        await server;
        Encoding.ASCII.GetString(h.Messages.Single()).Should().Be("new\r\n");
    }

    [Fact]
    public async Task A_chunk_sent_in_the_clear_is_not_put_before_a_message_sent_over_tls()
    {
        using var cert = SelfSigned();
        var (client, server, h) = await Start(cert: cert);
        var s = client.GetStream();
        await Converse(s, "", 1);
        await Converse(s, "EHLO c.test\r\n", 1);
        await Converse(s, "BDAT 9\r\ninjected\n", 1);
        await Converse(s, "STARTTLS\r\n", 1);
        await using var tls = new SslStream(s, false, (_, presented, _, _) => presented?.GetCertHashString() == cert.GetCertHashString());
        await tls.AuthenticateAsClientAsync("mx.bluemail.test");
        await Converse(tls, "EHLO c.test\r\nMAIL FROM:<a@x.test>\r\nRCPT TO:<lan@bluemail.test>\r\n", 3);
        (await Converse(tls, "BDAT 5 LAST\r\nnew\r\n", 1)).Should().Contain("Queued");
        await Converse(tls, "QUIT\r\n", 1);
        await server;
        Encoding.ASCII.GetString(h.Messages.Single()).Should().Be("new\r\n");
    }

    [Fact]
    public async Task Oversized_message_is_refused_after_the_terminator()
    {
        var (client, server, h) = await Start(maxBytes: 100);
        var s = client.GetStream();
        await Converse(s, "", 1);
        await Converse(s, "EHLO c.test\r\nMAIL FROM:<a@x.test>\r\nRCPT TO:<lan@bluemail.test>\r\nDATA\r\n", 4);
        (await Converse(s, new string('x', 500) + "\r\n.\r\n", 1)).Should().Contain("552");
        await Converse(s, "QUIT\r\n", 1);
        await server;
        h.Messages.Should().BeEmpty();
    }

    [Fact]
    public async Task Long_command_line_is_500_and_session_continues()
    {
        var (client, server, _) = await Start();
        var s = client.GetStream();
        await Converse(s, "", 1);
        (await Converse(s, "NOOP " + new string('a', 10_000) + "\r\n", 1)).Should().StartWith("500");
        (await Converse(s, "NOOP\r\n", 1)).Should().StartWith("250");
        await Converse(s, "QUIT\r\n", 1);
        await server;
    }

    [Fact]
    public async Task Starttls_injection_plaintext_after_starttls_is_discarded()
    {
        using var cert = SelfSigned();
        var (client, server, _) = await Start(cert: cert);
        var s = client.GetStream();
        await Converse(s, "", 1);
        await Converse(s, "EHLO c.test\r\n", 1);
        // Attacker-injected command in the same packet as STARTTLS: must never be executed inside TLS.
        (await Converse(s, "STARTTLS\r\nMAIL FROM:<evil@x.test>\r\n", 1)).Should().StartWith("220");
        await using var tls = new SslStream(s, false, (_, presented, _, _) => presented?.GetCertHashString() == cert.GetCertHashString());
        await tls.AuthenticateAsClientAsync("mx.bluemail.test");
        // If the injected MAIL had been processed after the handshake, the next reply would be its 503 (no EHLO).
        (await Converse(tls, "NOOP\r\n", 1)).Should().StartWith("250 ");
        var ehlo = await Converse(tls, "EHLO c.test\r\n", 1);
        ehlo.Should().NotContain("STARTTLS");
        (await Converse(tls, "MAIL FROM:<a@x.test>\r\n", 1)).Should().StartWith("250", "state was reset by TLS, not polluted by the injected MAIL");
        await Converse(tls, "QUIT\r\n", 1);
        await server;
    }
}

public class OriginalRecipientTests
{
    [Theory]
    [InlineData("rfc822;an+2Bsales@doitac.test", "rfc822;an+sales@doitac.test")]
    [InlineData("RFC822;minh@bluemail.test", "RFC822;minh@bluemail.test")]
    [InlineData(null, null)]
    [InlineData("minh@bluemail.test", null)] // no address type
    [InlineData("rfc822;", null)]
    [InlineData("rfc822;a+2bb@x.test", null)] // xtext hex is upper case (RFC 3461 4)
    [InlineData("rfc822;a+0D+0ABcc:x@x.test", null)] // no header injection through xtext
    public void Orcpt_is_decoded_for_the_original_recipient_field(string? orcpt, string? expected)
    {
        var parameters = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["NOTIFY"] = "NEVER" };
        if (orcpt is not null)
        {
            parameters["orcpt"] = orcpt;
        }

        new SmtpPath("minh@bluemail.test", parameters).OriginalRecipient.Should().Be(expected);
    }

    [Fact]
    public void Notify_and_envid_are_read_as_rfc_3461_says()
    {
        SmtpPath P(string k, string v) => new("a@x.test", new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { [k] = v });
        P("NOTIFY", "FAILURE,success").NotifySuccess.Should().BeTrue();
        P("NOTIFY", "NEVER").NotifySuccess.Should().BeFalse();
        P("NOTIFY", "FAILURE,DELAY").NotifySuccess.Should().BeFalse();
        new SmtpPath("a@x.test", new Dictionary<string, string?>()).NotifySuccess.Should().BeFalse("no NOTIFY: failures only (RFC 3461 4.1)");
        P("ENVID", "QQ+2B314159").EnvelopeId.Should().Be("QQ+314159");
        P("ENVID", "x+0Ay").EnvelopeId.Should().BeNull();
    }
}

public sealed class RefusalBudgetTests
{
    [Fact]
    public async Task A_session_turns_away_a_network_whose_refusals_used_the_hour_up_before_asking_the_handler()
    {
        var budget = new RefusalBudget(5);
        var net = System.Net.IPAddress.Parse("203.0.113.0");
        var handler = new FakeHandler();
        SmtpServerSession Connect() => new(new SmtpServerOptions { Hostname = "mx.test", Refusals = budget, ClientNetwork = net }, handler,
            new SmtpEnvelope { RemoteAddress = System.Net.IPAddress.Parse("203.0.113.9") });
        for (var i = 0; i < 5; i++)
        {
            var s = Connect(); // a new connection each time: the per-connection limits start again
            await s.HandleLineAsync("EHLO c.test", false, default);
            await s.HandleLineAsync("MAIL FROM:<a@x.test>", false, default);
            (await s.HandleLineAsync($"RCPT TO:<guess{i}@bluemail.test>", false, default)).Replies[^1].Code.Should().Be(550);
        }

        var next = Connect();
        await next.HandleLineAsync("EHLO c.test", false, default);
        await next.HandleLineAsync("MAIL FROM:<a@x.test>", false, default);
        var step = await next.HandleLineAsync("RCPT TO:<lan@bluemail.test>", false, default);
        step.Action.Should().Be(SmtpAction.Close);
        step.Replies[^1].Code.Should().Be(421);
    }

    [Fact]
    public void A_network_with_too_many_refusals_in_an_hour_is_turned_away_until_the_next_hour()
    {
        // BUG-390: refusals were limited per connection only; reconnecting started again from zero.
        var now = new DateTimeOffset(2026, 12, 22, 10, 5, 0, TimeSpan.Zero);
        var budget = new RefusalBudget(3, () => now);
        var net = System.Net.IPAddress.Parse("203.0.113.0");
        for (var i = 0; i < 3; i++)
        {
            budget.Exhausted(net).Should().BeFalse();
            budget.Count(net);
        }

        budget.Exhausted(net).Should().BeTrue();
        budget.Exhausted(System.Net.IPAddress.Parse("198.51.100.0")).Should().BeFalse("another network");
        now = now.AddHours(1);
        budget.Exhausted(net).Should().BeFalse("a new hour");
    }
}
