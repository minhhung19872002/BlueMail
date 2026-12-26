using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using BlueMail.Application.Features.Sending;
using BlueMail.Dns;
using BlueMail.Mime;
using BlueMail.Outbound;
using BlueMail.Protocols.Smtp;
using Microsoft.Extensions.Logging.Abstractions;

namespace BlueMail.UnitTests.Smtp;

public class RoutingTests
{
    [Fact]
    public void Mx_selection_follows_rfc5321_and_rfc7505()
    {
        var r = MxResolver.Select("x.test", DnsStatus.Ok, [new MxData(20, "b.x.test."), new MxData(10, "a.x.test."), new MxData(30, "c.x.test")]);
        r.Hosts.Select(h => h.Host).Should().Equal("a.x.test", "b.x.test", "c.x.test");
        MxResolver.Select("x.test", DnsStatus.NoData, []).Hosts.Single().Host.Should().Be("x.test", "implicit MX");
        MxResolver.Select("x.test", DnsStatus.Ok, [new MxData(0, ".")]).Error.Should().Be(RouteError.NullMx);
        MxResolver.Select("x.test", DnsStatus.Ok, [new MxData(5, string.Concat(Enumerable.Repeat("\\001", 70)) + ".x.test."), new MxData(10, "a.x.test.")]).Hosts
            .Should().ContainSingle("a name with other bytes is no host name, and escaped it is longer than its column").Which.Host.Should().Be("a.x.test");
        MxResolver.Select("x.test", DnsStatus.NxDomain, []).Error.Should().Be(RouteError.NoSuchDomain);
        MxResolver.Select("x.test", DnsStatus.TempFail, []).Error.Should().Be(RouteError.Temporary, "never bounce on a DNS hiccup");
    }

    [Fact]
    public void The_route_of_a_signed_domain_comes_from_the_signed_answer()
    {
        static DnssecResult Mx(DnsRCode code, params MxData[] mx) =>
            new(DnssecStatus.Secure, code, mx.Select(m => new DnsRecord("x.test.", DnsType.MX, 1, 300, m)).ToList());

        MxResolver.Secured("x.test", Mx(DnsRCode.NoError, new MxData(20, "b.x.test."), new MxData(10, "a.x.test."))).Hosts.Select(h => h.Host)
            .Should().Equal("a.x.test", "b.x.test");
        MxResolver.Secured("x.test", Mx(DnsRCode.NoError)).Hosts.Single().Host.Should().Be("x.test", "no MX is proven: the domain itself");
        MxResolver.Secured("x.test", Mx(DnsRCode.NoError, new MxData(0, "."))).Error.Should().Be(RouteError.NullMx);
        MxResolver.Secured("x.test", Mx(DnsRCode.NxDomain)).Error.Should().Be(RouteError.Temporary);
    }

    [Fact]
    public void Mta_sts_policy_parse_and_match()
    {
        var p = StsPolicy.Parse("version: STSv1\r\nmode: enforce\r\nmx: mail.example.com\r\nmx: *.example.net\r\nmax_age: 604800\r\n", "abc")!;
        p.Mode.Should().Be(StsMode.Enforce);
        p.Matches("mail.example.com").Should().BeTrue();
        p.Matches("mx1.example.net").Should().BeTrue();
        p.Matches("a.b.example.net").Should().BeFalse("wildcard covers one label only (RFC 8461 4.1)");
        p.Matches("example.net").Should().BeFalse();
        p.Matches("evil.com").Should().BeFalse();
        StsPolicy.Parse("version: STSv1\nmode: enforce\nmax_age: 10\n", "x").Should().BeNull("enforce without mx");
        StsPolicy.Parse("version: STSv2\nmode: none\nmax_age: 10\n", "x").Should().BeNull();
        StsPolicy.Parse("version: STSv1\nmode: sometimes\nmx: a\nmax_age: 10\n", "x").Should().BeNull();
        MtaStsResolver.ParseTxtId("v=STSv1; id=20261123T01;").Should().Be("20261123T01");
        MtaStsResolver.ParseTxtId("v=STSv1; id=bad-id!").Should().BeNull();
        MtaStsResolver.ParseTxtId("v=spf1 -all").Should().BeNull();
    }

    [Fact]
    public void Retry_schedule_and_reply_classification()
    {
        RetrySchedule.After(1).Should().Be(TimeSpan.FromMinutes(5));
        RetrySchedule.After(3).Should().Be(TimeSpan.FromMinutes(30));
        RetrySchedule.After(50).Should().Be(TimeSpan.FromHours(4));
        Throttle.IsRateLimit(421, "4.7.0", "Try again later").Should().BeTrue();
        Throttle.IsRateLimit(450, "4.7.28", "rate limited, slow down").Should().BeTrue();
        Throttle.IsRateLimit(451, "4.2.1", "Mailbox busy").Should().BeFalse();
        Throttle.IsUnknownUser(550, "5.1.1").Should().BeTrue();
        Throttle.IsUnknownUser(550, "5.7.1").Should().BeFalse("policy rejection is not a dead address");
    }

    [Theory]
    [InlineData("Báo giá", "Re: Báo giá")]
    [InlineData("Re: Báo giá", "Re: Báo giá")]
    [InlineData("TL: Báo giá", "TL: Báo giá")]
    [InlineData("AW: Angebot", "AW: Angebot")]
    [InlineData("Return policy", "Re: Return policy")]
    public void Reply_prefix_is_added_once(string subject, string expected) =>
        ComposeFromMessageHandler.Prefix("Re:", subject, ["re", "aw", "tl", "trả lời"]).Should().Be(expected);
}

public class DsnTests
{
    [Fact]
    public void Dsn_is_a_valid_multipart_report_in_english_and_vietnamese()
    {
        var raw = DsnBuilder.Build("out1.bluemail.test", "lan@bluemail.test", "vi", "Báo giá", "abc@bluemail.test",
            "From: lan@bluemail.test\r\nSubject: =?utf-8?B?QsOhbyBnacOh?=", [new DsnRecipient("x@partner.test", DsnAction.Failed, "5.1.1", "mx.partner.test",
                "550 5.1.1 No such user", DateTimeOffset.UtcNow)], DateTimeOffset.UtcNow.AddMinutes(-1), "dsn-1@out1.bluemail.test", DateTimeOffset.UtcNow);
        var m = MimeMessage.Parse(raw);
        m.Root.MediaType.Should().Be("multipart/report");
        m.Root.ContentType["report-type"].Should().Be("delivery-status");
        m.InReplyTo.Should().Be("abc@bluemail.test");
        var stream = new MemoryStream(raw);
        var human = m.Root.Children[0].ReadText(stream);
        human.Should().Contain("không gửi được").And.Contain("could not be delivered").And.Contain("x@partner.test");
        var status = DeliveryStatus.Parse(m.Root.Children[1].ReadText(stream));
        status.Single().Action.Should().Be("failed");
        status.Single().Status.Should().Be("5.1.1");
        m.Root.Children[2].MediaType.Should().Be("text/rfc822-headers");
    }

    [Fact]
    public void A_delivered_dsn_carries_the_envelope_id_and_the_original_recipient()
    {
        var raw = DsnBuilder.Build("mx.bluemail.test", "an@doitac.test", null, "Hợp đồng", "h1@doitac.test", "Subject: x",
            [new DsnRecipient("admin@bluemail.test", DsnAction.Delivered, "2.0.0", "mx.bluemail.test", "250 2.0.0 delivered to the mailbox",
                DateTimeOffset.UtcNow, "rfc822;sales@bluemail.test")], DateTimeOffset.UtcNow, "dsn-2@mx.bluemail.test", DateTimeOffset.UtcNow, "envid-7");
        var m = MimeMessage.Parse(raw);
        var text = m.Root.Children[1].ReadText(new MemoryStream(raw)).Replace("\r\n", "\n", StringComparison.Ordinal);
        text.Should().Contain("Reporting-MTA: dns; mx.bluemail.test\nOriginal-Envelope-Id: envid-7\n")
            .And.Contain("\nOriginal-Recipient: rfc822;sales@bluemail.test\nFinal-Recipient: rfc822; admin@bluemail.test\nAction: delivered\n");
        DeliveryStatus.Parse(text).Single().Action.Should().Be("delivered");
    }
}

public class SmtpClientTests
{
    private sealed class Capture : ISmtpHandler
    {
        public List<byte[]> Messages { get; } = [];
        public ValueTask<SmtpReply?> OnConnectAsync(SmtpEnvelope s, CancellationToken ct) => ValueTask.FromResult<SmtpReply?>(null);
        public ValueTask<SmtpReply?> OnMailFromAsync(SmtpEnvelope s, SmtpPath f, CancellationToken ct) => ValueTask.FromResult<SmtpReply?>(null);

        public ValueTask<SmtpReply?> OnRecipientAsync(SmtpEnvelope s, SmtpPath r, CancellationToken ct) =>
            ValueTask.FromResult(r.Address.StartsWith("no", StringComparison.Ordinal) ? new SmtpReply(550, "5.1.1", "nope") : (SmtpReply?)null);

        public ValueTask<SmtpReply> OnMessageAsync(SmtpEnvelope s, Stream m, CancellationToken ct)
        {
            using var ms = new MemoryStream();
            m.CopyTo(ms);
            Messages.Add(ms.ToArray());
            return ValueTask.FromResult(new SmtpReply(250, "2.0.0", "ok"));
        }
    }

    private static X509Certificate2 Cert()
    {
        using var rsa = RSA.Create(2048);
        using var c = new CertificateRequest("CN=mx.test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(c.Export(X509ContentType.Pfx), null);
    }

    private static async Task<(int Port, Task Server, Capture Handler)> Serve(X509Certificate2? cert, int connections = 1)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var h = new Capture();
        var server = Task.Run(async () =>
        {
            for (var i = 0; i < connections; i++)
            {
                using var c = await listener.AcceptTcpClientAsync();
                var session = new SmtpServerSession(new SmtpServerOptions { Hostname = "mx.test", StartTlsAvailable = cert is not null, MaxMessageBytes = 1_000_000 }, h,
                    new SmtpEnvelope { RemoteAddress = IPAddress.Loopback });
                await new SmtpTransport(c.GetStream(), session, new SmtpTransportOptions { Certificate = () => cert }, NullLogger.Instance).RunAsync(default);
            }

            listener.Stop();
        });
        await Task.Yield();
        return (((IPEndPoint)listener.LocalEndpoint).Port, server, h);
    }

    [Fact]
    public async Task An_implicit_tls_client_that_never_finishes_the_handshake_ends_quietly()
    {
        // BUG-243: port 465 (and STARTTLS) gave up the handshake after its time limit with an OperationCanceledException that
        // left RunAsync as an unhandled connection error, like BUG-238 on IMAP.
        using var cert = Cert();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var silent = new TcpClient();
        await silent.ConnectAsync(IPAddress.Loopback, port);
        using var accepted = await listener.AcceptTcpClientAsync();
        listener.Stop();
        var session = new SmtpServerSession(new SmtpServerOptions { Hostname = "smtp.test", MaxMessageBytes = 1_000_000 }, new Capture(),
            new SmtpEnvelope { RemoteAddress = IPAddress.Loopback });
        var run = new SmtpTransport(accepted.GetStream(), session,
            new SmtpTransportOptions { Certificate = () => cert, ImplicitTls = true, TlsHandshakeTimeout = TimeSpan.FromSeconds(1) }, NullLogger.Instance).RunAsync(default);
        var done = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(20)));
        done.Should().BeSameAs(run, "the handshake has a time limit");
        await run; // no exception: a client that left is not a server fault
    }

    [Fact]
    public async Task Our_client_and_server_agree_byte_for_byte_with_tls_bdat_and_per_recipient_results()
    {
        using var cert = Cert();
        var (port, server, h) = await Serve(cert);
        var message = Encoding.UTF8.GetBytes("Subject: t\r\n\r\n.leading dot\r\nTiếng Việt\r\n..two dots\r\n");
        await using (var client = new SmtpClient(new SmtpClientOptions { Helo = "out.test" }))
        {
            await client.ConnectAsync("mx.test", IPAddress.Loopback, port, default);
            client.TlsActive.Should().BeTrue("STARTTLS is used whenever offered");
            client.Extensions.Should().Contain("CHUNKING").And.NotContain("STARTTLS");
            var (rcpts, final) = await client.SendAsync("a@out.test", ["yes@mx.test", "no@mx.test"], message, smtpUtf8: false, eightBit: true, default);
            rcpts.Single(r => r.Recipient == "no@mx.test").Response.Code.Should().Be(550);
            final!.Code.Should().Be(250);
            await client.QuitAsync(default);
        }

        await server;
        h.Messages.Single().Should().Equal(message);
    }

    [Theory]
    [InlineData("a@out.test\r\nRSET", "b@x.test")]
    [InlineData("a@out.test", "b@x.test>\r\nDATA")]
    [InlineData("a@out.test", "b@x.test\n")]
    [InlineData("a b@out.test", "b@x.test")]
    [InlineData("a@out.test", "<b@x.test")]
    public async Task A_path_that_would_break_the_command_line_is_refused_before_anything_is_sent(string from, string rcpt)
    {
        // BUG-163: MAIL FROM/RCPT TO took the address as given; a line break would add SMTP commands. Every caller checks its
        // addresses today; the client refuses on its own so a new path cannot reopen it.
        await using var client = new SmtpClient(new SmtpClientOptions { Helo = "out.test" });
        var send = () => client.SendAsync(from, [rcpt], "Subject: x\r\n\r\nx\r\n"u8.ToArray(), false, false, default);
        (await send.Should().ThrowAsync<SmtpClientException>()).Which.Transient.Should().BeFalse();
    }

    [Fact]
    public async Task A_server_silent_after_starttls_times_out_instead_of_holding_the_sender()
    {
        // BUG-371: the TLS handshake had no time limit: a stranger's MX that says "220 go" and then nothing held a delivery
        // slot (and the delivery worker's whole pass, so everyone's mail) for good.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var done = new TaskCompletionSource();
        var server = Task.Run(async () =>
        {
            using var c = await listener.AcceptTcpClientAsync();
            var s = c.GetStream();
            var r = new StreamReader(s, Encoding.ASCII);
            async Task Say(string l) => await s.WriteAsync(Encoding.ASCII.GetBytes(l + "\r\n"));
            await Say("220 slow.test ESMTP");
            await r.ReadLineAsync();
            await Say("250-slow.test");
            await Say("250 STARTTLS");
            await r.ReadLineAsync();
            await Say("220 go ahead");
            await done.Task; // never a ServerHello
            listener.Stop();
        });

        await using var client = new SmtpClient(new SmtpClientOptions { Helo = "out.test", CommandTimeout = TimeSpan.FromSeconds(1) });
        var connect = () => client.ConnectAsync("slow.test", IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, default).WaitAsync(TimeSpan.FromSeconds(20));
        await connect.Should().ThrowAsync<SmtpClientException>();
        done.SetResult();
        await server;
    }

    /// <summary>A server that says its lines in turn: "" reads one line of the client. Then it closes the connection.</summary>
    private static (int Port, Task Server) Script(bool reset, params string[] lines)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = Task.Run(async () =>
        {
            using var c = await listener.AcceptTcpClientAsync();
            listener.Stop();
            var s = c.GetStream();
            var r = new StreamReader(s, Encoding.ASCII);
            foreach (var line in lines)
            {
                if (line.Length == 0)
                {
                    await r.ReadLineAsync();
                }
                else
                {
                    await s.WriteAsync(Encoding.ASCII.GetBytes(line + "\r\n"));
                }
            }

            if (reset)
            {
                c.LingerState = new LingerOption(true, 0); // RST in place of FIN
            }
        });
        return (((IPEndPoint)listener.LocalEndpoint).Port, server);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_server_that_drops_the_connection_in_the_tls_handshake_fails_like_any_other_host(bool reset)
    {
        // The IOException of the handshake left the attempt: the other MX hosts were never tried, and the mail bounced after five days.
        var (port, server) = Script(reset, "220 broken.test", "", "250-broken.test", "250 STARTTLS", "", "220 go ahead");
        await using var client = new SmtpClient(new SmtpClientOptions { Helo = "out.test" });
        var connect = () => client.ConnectAsync("broken.test", IPAddress.Loopback, port, default).WaitAsync(TimeSpan.FromSeconds(20));
        var e = (await connect.Should().ThrowAsync<SmtpClientException>()).Which;
        e.Transient.Should().BeTrue();
        e.Message.Should().Contain("TLS", "the TLS report counts it");
        await server;
    }

    [Fact]
    public async Task A_server_that_closes_after_refusing_every_recipient_has_refused_them()
    {
        // The RSET after the answers failed and took them along: "no such user" was tried again for five days.
        var (port, server) = Script(false, "220 strict.test", "", "250 strict.test", "", "250 sender ok", "", "550 5.1.1 no such user");
        await using var client = new SmtpClient(new SmtpClientOptions { Helo = "out.test" });
        await client.ConnectAsync("strict.test", IPAddress.Loopback, port, default);
        var (rcpts, final) = await client.SendAsync("a@out.test", ["gone@strict.test"], "x\r\n"u8.ToArray(), false, false, default);
        rcpts.Single().Response.Should().Match<SmtpResponse>(r => r.Code == 550 && r.Enhanced == "5.1.1");
        final.Should().BeNull();
        await server;
    }

    [Fact]
    public async Task With_pipelining_a_server_that_closes_after_refusing_the_sender_has_refused_it()
    {
        // Its missing answers to the RCPTs hid the refusal behind "connection closed", and the mail was tried again for five days.
        var (port, server) = Script(false, "220 strict.test", "", "250-strict.test", "250 PIPELINING", "", "", "", "554 5.7.1 not from you");
        await using var client = new SmtpClient(new SmtpClientOptions { Helo = "out.test" });
        await client.ConnectAsync("strict.test", IPAddress.Loopback, port, default);
        var send = () => client.SendAsync("a@out.test", ["b@strict.test", "c@strict.test"], "x\r\n"u8.ToArray(), false, false, default);
        var e = (await send.Should().ThrowAsync<SmtpClientException>()).Which;
        e.Transient.Should().BeFalse();
        e.Response!.Code.Should().Be(554);
        await server;
    }

    [Theory]
    [InlineData("192.0.2.1")] // not an address of this host
    [InlineData("::1")] // of the other family
    public async Task A_sending_address_that_cannot_be_used_is_told_apart_from_a_server_that_fails(string local)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await using var client = new SmtpClient(new SmtpClientOptions { Helo = "out.test", LocalAddress = IPAddress.Parse(local) });
        var connect = () => client.ConnectAsync("mx.test", IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, default);
        var e = (await connect.Should().ThrowAsync<SmtpClientException>()).Which;
        e.LocalAddressUnusable.Should().BeTrue();
        e.Transient.Should().BeTrue();
        listener.Stop();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_quit_without_an_answer_neither_holds_the_outcome_nor_loses_it(bool stopping)
    {
        // The outcome of the message waited five minutes for the answer to QUIT, and a stop in that time lost it: the message went out again.
        var (port, server) = Script(false, "220 lazy.test", "", "250 lazy.test", "", ""); // the last read ends when the client closes
        await using var client = new SmtpClient(new SmtpClientOptions { Helo = "out.test", QuitTimeout = TimeSpan.FromSeconds(1) });
        await client.ConnectAsync("lazy.test", IPAddress.Loopback, port, default);
        using var stop = new CancellationTokenSource();
        if (stopping)
        {
            await stop.CancelAsync();
        }

        await client.QuitAsync(stop.Token).WaitAsync(TimeSpan.FromSeconds(20));
        await client.DisposeAsync();
        await server;
    }

    [Fact]
    public async Task With_pipelining_mail_and_every_rcpt_go_in_one_group_and_replies_match_in_order()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var group = new TaskCompletionSource<string[]>();
        var server = Task.Run(async () =>
        {
            // RFC 2920: this server answers nothing until it has read MAIL and both RCPTs (a client waiting per command would hang).
            using var c = await listener.AcceptTcpClientAsync();
            var s = c.GetStream();
            var r = new StreamReader(s, Encoding.UTF8);
            async Task Say(string l) => await s.WriteAsync(Encoding.UTF8.GetBytes(l + "\r\n"));
            await Say("220 pipe.test ESMTP");
            await r.ReadLineAsync();
            await Say("250-pipe.test");
            await Say("250 PIPELINING");
            var lines = new[] { (await r.ReadLineAsync())!, (await r.ReadLineAsync())!, (await r.ReadLineAsync())! };
            group.SetResult(lines);
            await Say("250 sender ok");
            await Say("550 5.1.1 no such user");
            await Say("250 recipient ok");
            await r.ReadLineAsync(); // DATA
            await Say("354 go");
            while (await r.ReadLineAsync() != ".")
            {
            }

            await Say("250 queued");
            await r.ReadLineAsync();
            await Say("221 bye");
            listener.Stop();
        });

        await using var client = new SmtpClient(new SmtpClientOptions { Helo = "out.test" });
        await client.ConnectAsync("pipe.test", IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, default);
        var send = client.SendAsync("a@out.test", ["gone@pipe.test", "here@pipe.test"], Encoding.UTF8.GetBytes("Subject: p\r\n\r\nx\r\n"), false, false, default);
        (await send.WaitAsync(TimeSpan.FromSeconds(10))).Final!.Code.Should().Be(250);
        (await group.Task).Should().Equal("MAIL FROM:<a@out.test>", "RCPT TO:<gone@pipe.test>", "RCPT TO:<here@pipe.test>");
        var (rcpts, _) = await send;
        rcpts.Select(x => (x.Recipient, x.Response.Code)).Should().Equal(("gone@pipe.test", 550), ("here@pipe.test", 250));
        await client.QuitAsync(default);
        await server;
    }

    [Fact]
    public async Task With_pipelining_a_refused_sender_still_reads_every_reply_and_fails_the_transaction()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = Task.Run(async () =>
        {
            using var c = await listener.AcceptTcpClientAsync();
            var s = c.GetStream();
            var r = new StreamReader(s, Encoding.UTF8);
            async Task Say(string l) => await s.WriteAsync(Encoding.UTF8.GetBytes(l + "\r\n"));
            await Say("220 pipe.test ESMTP");
            await r.ReadLineAsync();
            await Say("250-pipe.test");
            await Say("250 PIPELINING");
            await r.ReadLineAsync();
            await r.ReadLineAsync();
            await Say("550 5.7.1 sender refused");
            await Say("503 5.5.1 no sender");
            (await r.ReadLineAsync()).Should().Be("RSET", "the next command is read as a command, not as a stray reply");
            await Say("250 reset");
            listener.Stop();
        });

        await using var client = new SmtpClient(new SmtpClientOptions { Helo = "out.test" });
        await client.ConnectAsync("pipe.test", IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, default);
        var act = () => client.SendAsync("a@out.test", ["b@pipe.test"], Encoding.UTF8.GetBytes("x\r\n"), false, false, default);
        (await act.Should().ThrowAsync<SmtpClientException>()).Which.Transient.Should().BeFalse();
        await client.ResetAsync(default);
        await server;
    }

    [Fact]
    public async Task Dot_stuffing_path_without_chunking_round_trips()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var received = new TaskCompletionSource<string>();
        var server = Task.Run(async () =>
        {
            // Minimal server without CHUNKING, so the client must use DATA with dot-stuffing.
            using var c = await listener.AcceptTcpClientAsync();
            var s = c.GetStream();
            var r = new StreamReader(s, Encoding.UTF8);
            async Task Say(string l) => await s.WriteAsync(Encoding.UTF8.GetBytes(l + "\r\n"));
            await Say("220 plain.test ESMTP");
            await r.ReadLineAsync();
            await Say("250-plain.test");
            await Say("250 8BITMIME");
            await r.ReadLineAsync();
            await Say("250 ok");
            await r.ReadLineAsync();
            await Say("250 ok");
            await r.ReadLineAsync();
            await Say("354 go");
            var sb = new StringBuilder();
            string? line;
            while ((line = await r.ReadLineAsync()) != ".")
            {
                sb.Append(line).Append('\n');
            }

            received.SetResult(sb.ToString());
            await Say("250 done");
            await r.ReadLineAsync();
            await Say("221 bye");
            listener.Stop();
        });

        await using var client = new SmtpClient(new SmtpClientOptions { Helo = "out.test" });
        await client.ConnectAsync("plain.test", IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, default);
        client.TlsActive.Should().BeFalse("no STARTTLS offered: opportunistic TLS continues in plaintext");
        var (_, final) = await client.SendAsync("a@x.test", ["b@plain.test"], Encoding.UTF8.GetBytes("Subject: s\r\n\r\n.x\r\nend"), false, true, default);
        final!.Code.Should().Be(250);
        await client.QuitAsync(default);
        await server;
        (await received.Task).Should().Be("Subject: s\n\n..x\nend\n", "leading dots doubled; a final CRLF added");
    }

    [Fact]
    public async Task Data_sent_out_has_crlf_line_ends_only_so_no_receiver_reads_a_smuggled_end()
    {
        // A stored message may hold a lone CR (our MX splits lines at LF only); some receivers end DATA at <CR>.<CR> (SMTP
        // smuggling, BUG-250): what goes out has every CR followed by LF and every LF after a CR.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var received = new TaskCompletionSource<byte[]>();
        var server = Task.Run(async () =>
        {
            using var c = await listener.AcceptTcpClientAsync();
            var s = c.GetStream();
            async Task Say(string l) => await s.WriteAsync(Encoding.ASCII.GetBytes(l + "\r\n"));
            async Task<string> Line()
            {
                var sb = new StringBuilder();
                var one = new byte[1];
                while (await s.ReadAsync(one) == 1 && one[0] != (byte)'\n')
                {
                    sb.Append((char)one[0]);
                }

                return sb.ToString();
            }

            await Say("220 plain.test ESMTP");
            await Line();
            await Say("250-plain.test");
            await Say("250 8BITMIME");
            for (var i = 0; i < 2; i++)
            {
                await Line();
                await Say("250 ok");
            }

            await Line();
            await Say("354 go");
            var data = new List<byte>();
            var b = new byte[1];
            while (await s.ReadAsync(b) == 1)
            {
                data.Add(b[0]);
                if (data.Count >= 5 && data.Skip(data.Count - 5).SequenceEqual("\r\n.\r\n"u8.ToArray()))
                {
                    break;
                }
            }

            received.SetResult([.. data]);
            await Say("250 done");
            await Line();
            await Say("221 bye");
            listener.Stop();
        });

        await using var client = new SmtpClient(new SmtpClientOptions { Helo = "out.test" });
        await client.ConnectAsync("plain.test", IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, default);
        var (_, final) = await client.SendAsync("a@x.test", ["b@plain.test"],
            Encoding.ASCII.GetBytes("Subject: s\r\n\r\nhello\r.\rMAIL FROM:<ceo@bank.test>\rtail\r\n"), false, true, default);
        final!.Code.Should().Be(250);
        await client.QuitAsync(default);
        await server;
        var sent = await received.Task;
        for (var i = 0; i < sent.Length; i++)
        {
            if (sent[i] == (byte)'\r')
            {
                sent.Should().HaveCountGreaterThan(i + 1);
                sent[i + 1].Should().Be((byte)'\n', "a CR at {0} is not part of a CRLF", i);
            }
            else if (sent[i] == (byte)'\n')
            {
                sent[i - 1].Should().Be((byte)'\r', "an LF at {0} is not part of a CRLF", i);
            }
        }

        Encoding.ASCII.GetString(sent).Should().Contain("\r\n..\r\n", "the dot on its own line is stuffed");
    }

    [Fact]
    public async Task Required_tls_fails_closed_against_an_untrusted_certificate()
    {
        using var cert = Cert(); // self-signed: not trusted
        var (port, server, _) = await Serve(cert);
        await using var client = new SmtpClient(new SmtpClientOptions { Helo = "out.test", Tls = TlsRequirement.Required, ValidCertificateNames = ["mx.test"] });
        var act = () => client.ConnectAsync("mx.test", IPAddress.Loopback, port, default);
        await act.Should().ThrowAsync<SmtpClientException>("MTA-STS enforce never falls back to an unauthenticated or plaintext session");
        await Task.WhenAny(server, Task.Delay(3000));
    }

    [Theory]
    [InlineData("250 2.0.0 queued as x", "250 2.0.0")]
    [InlineData("550 no such user", "550")]
    [InlineData("250", "250")]
    [InlineData("odd words", "")]
    [InlineData("", "")]
    public void The_codes_of_a_reply_without_its_words(string reply, string codes) => DeliveryWorker.CodesOf(reply).Should().Be(codes);

    // docs/08 BUG-333: a stranger's domains filled the outbound process with policies of thousands of mx lines, kept up to a year.
    [Fact]
    public void Mta_sts_policies_keep_a_bounded_number_of_mx_lines_and_domains()
    {
        var text = "version: STSv1\nmode: enforce\nmax_age: 31557600\n" + string.Concat(Enumerable.Range(0, 5000).Select(i => $"mx: mx{i}.evil.test\n"));
        var policy = StsPolicy.Parse(text, "1")!;
        policy.Mx.Should().HaveCount(StsPolicy.MaxMx);
        policy.Mx[0].Should().Be("mx0.evil.test", "the first lines are the ones kept");

        var resolver = new MtaStsResolver(new BlueMail.Dns.DnsClient(new BlueMail.Dns.DnsClientOptions { Servers = [new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 9)] }), new HttpClient());
        for (var i = 0; i < MtaStsResolver.MaxCachedPolicies + 50; i++)
        {
            resolver.Keep($"d{i}.evil.test", policy);
        }

        resolver.CachedPolicies.Should().BeLessThanOrEqualTo(MtaStsResolver.MaxCachedPolicies);
    }

    [Fact]
    public void A_full_stranger_keyed_cache_drops_expired_entries_first_then_the_oldest()
    {
        var cache = new System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>();
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < 10; i++)
        {
            cache[$"k{i}"] = i < 3 ? now.AddMinutes(-1) : now.AddMinutes(i); // three expired
        }

        BlueMail.Dns.CacheBound.MakeRoom(cache, "new", 10, v => v <= now, v => v);
        cache.Keys.Should().NotContain(["k0", "k1", "k2"]).And.HaveCount(7, "the expired ones made room");

        for (var i = 3; i < 6; i++)
        {
            cache[$"x{i}"] = now.AddHours(1);
        }

        BlueMail.Dns.CacheBound.MakeRoom(cache, "new", 10, v => v <= now, v => v);
        cache.Should().HaveCount(9).And.NotContainKey("k3", "nothing expired: the oldest tenth goes");
    }

    // docs/08 BUG-334: the delivery worker tracked every domain it ever sent to, for good.
    [Fact]
    public void The_delivery_worker_forgets_idle_domains_past_its_bound()
    {
        var now = DateTimeOffset.UtcNow;
        var backoff = new System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>(
            Enumerable.Range(0, 10).ToDictionary(i => $"d{i}", i => i < 8 ? now.AddMinutes(-1) : now.AddMinutes(5)));
        var rate = new System.Collections.Concurrent.ConcurrentDictionary<string, Queue<DateTimeOffset>>(
            Enumerable.Range(0, 10).ToDictionary(i => $"d{i}", i => new Queue<DateTimeOffset>([i < 8 ? now.AddMinutes(-2) : now])));
        var slots = new System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim>(
            Enumerable.Range(0, 10).ToDictionary(i => $"d{i}", _ => new SemaphoreSlim(2)));
        slots["d9"].Wait(); // one connection open there

        DeliveryWorker.ForgetIdleDomains(backoff, rate, slots, _ => 2, now, max: 10);
        backoff.Keys.Should().BeEquivalentTo(["d8", "d9"], "a backoff still running stays");
        rate.Keys.Should().BeEquivalentTo(["d8", "d9"], "a domain sent to in the last minute stays");
        slots.Keys.Should().BeEquivalentTo(["d9"], "a slot in use stays");

        var few = new System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset>(new Dictionary<string, DateTimeOffset> { ["old"] = now.AddDays(-1) });
        DeliveryWorker.ForgetIdleDomains(few, new(), new(), _ => 2, now, max: 10);
        few.Should().ContainKey("old", "below the bound nothing is scanned");
    }
}
