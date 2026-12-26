using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BlueMail.Application.Features.Sending;
using BlueMail.Dns;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Persistence;
using BlueMail.IntegrationTests.Infrastructure;
using BlueMail.MailStore;
using BlueMail.Outbound;
using BlueMail.Protocols.Smtp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BlueMail.IntegrationTests;

/// <summary>Phase 12: VERP return paths and late bounces, complaints, the abuse self-lock, confidential mode, warm-up caps.</summary>
[Collection(StackCollection.Name)]
public partial class DeliverabilityTests(StackFixture stack)
{
    private async Task<HttpClient> Client(string email) => OidcLogin.ApiClient(stack, await OidcLogin.LoginAsync(stack, email, StackFixture.UserPassword));

    private static async Task<JsonElement> Data(HttpResponseMessage r)
    {
        var body = await r.Content.ReadAsStringAsync();
        r.IsSuccessStatusCode.Should().BeTrue(body);
        return JsonDocument.Parse(body).RootElement.GetProperty("data").Clone();
    }

    private async Task<T> Db<T>(Func<BlueMailDbContext, Task<T>> f)
    {
        await using var scope = stack.ApiScope();
        return await f(scope.ServiceProvider.GetRequiredService<BlueMailDbContext>());
    }

    private OutgoingDispatcher Dispatcher => stack.Api.Services.GetRequiredService<OutgoingDispatcher>();

    /// <summary>Saves and sends a draft, then runs the dispatcher; returns the outgoing row.</summary>
    private async Task<Outgoing> SendAsync(HttpClient api, object state)
    {
        var d = await Data(await api.PostAsJsonAsync("/api/v1/mail/drafts", new { state }));
        var draftId = d.GetProperty("id").GetGuid();
        var s = await Data(await api.PostAsJsonAsync($"/api/v1/mail/drafts/{draftId}/send", new { undoSeconds = 0 }));
        var outgoingId = s.GetProperty("outgoingId").GetGuid();
        await Db(db => db.Outgoing.IgnoreQueryFilters().Where(o => o.Id == outgoingId).ExecuteUpdateAsync(o => o.SetProperty(x => x.SendAt, DateTimeOffset.UtcNow.AddSeconds(-1))));
        await Dispatcher.RunOnceAsync(default);
        return await Db(db => db.Outgoing.IgnoreQueryFilters().AsNoTracking().SingleAsync(o => o.Id == outgoingId));
    }

    private DeliveryWorker Worker(FakeMx mx)
    {
        var dns = new DnsClient(new DnsClientOptions { Servers = [new IPEndPoint(IPAddress.Loopback, 9)], Timeout = TimeSpan.FromMilliseconds(200), Attempts = 1 });
        var scopes = stack.Api.Services.GetRequiredService<IServiceScopeFactory>();
        var options = new OutboundOptions { Helo = "out1.acme.test", Smarthost = "127.0.0.1:" + mx.Port };
        return new DeliveryWorker(scopes, new MxResolver(dns), new MtaStsResolver(dns, new HttpClient()), dns, options,
            new SendingIps(scopes, dns, options, NullLogger<SendingIps>.Instance), stack.Api.Services.GetRequiredService<Verp>(), new DnssecValidator(dns),
            NullLogger<DeliveryWorker>.Instance);
    }

    private static byte[] Crlf(string s) => Encoding.UTF8.GetBytes(s.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal));

    [Fact]
    public async Task Report_counters_are_reported_once_and_dropped_after_a_month()
    {
        var domain = $"r{Guid.NewGuid():N}"[..12] + ".test";
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        DmarcReportRow Dmarc(int daysAgo, bool reported, string ip) => new()
        {
            Day = today.AddDays(-daysAgo), PolicyDomain = domain, Policy = "none;;r;r;100", HeaderFrom = domain, SourceIp = ip, EnvelopeFrom = domain,
            Disposition = "none", SpfDomain = domain, SpfResult = "pass", Count = 1, ReportedAt = reported ? DateTimeOffset.UtcNow.AddDays(-daysAgo + 1) : null,
        };
        TlsResult Tls(int daysAgo, bool reported, string ip) => new()
        {
            Day = today.AddDays(-daysAgo), PolicyDomain = domain, PolicyType = "no-policy-found", SendingIp = ip, Count = 1,
            ReportedAt = reported ? DateTimeOffset.UtcNow.AddDays(-daysAgo + 1) : null,
        };
        await Db(async db =>
        {
            db.DmarcReportRows.AddRange(Dmarc(40, true, "192.0.2.1"), Dmarc(5, true, "192.0.2.2"), Dmarc(2, false, "192.0.2.3"), Dmarc(0, false, "192.0.2.4"));
            db.TlsResults.AddRange(Tls(40, true, "192.0.2.1"), Tls(5, true, "192.0.2.2"), Tls(2, false, "192.0.2.3"), Tls(0, false, "192.0.2.4"));
            return await db.SaveChangesAsync();
        });

        // No DNS answers here: nothing can be sent, but the rows are settled all the same.
        var dns = new DnsClient(new DnsClientOptions { Servers = [new IPEndPoint(IPAddress.Loopback, 9)], Timeout = TimeSpan.FromMilliseconds(200), Attempts = 1 });
        var scopes = stack.Api.Services.GetRequiredService<IServiceScopeFactory>();
        var options = new OutboundOptions { Helo = "out1.acme.test" };
        (await new DmarcReportSender(scopes, dns, options, NullLogger<DmarcReportSender>.Instance).RunOnceAsync(default)).Should().Be(0);
        (await new TlsReportSender(scopes, dns, stack.Api.Services.GetRequiredService<IHttpClientFactory>(), options, NullLogger<TlsReportSender>.Instance)
            .RunOnceAsync(default)).Should().Be(0);

        var dmarc = await Db(db => db.DmarcReportRows.AsNoTracking().Where(r => r.PolicyDomain == domain).OrderBy(r => r.SourceIp).ToListAsync());
        dmarc.Select(r => (r.SourceIp, r.ReportedAt != null)).Should().Equal(("192.0.2.2", true), ("192.0.2.3", true), ("192.0.2.4", false));
        var tls = await Db(db => db.TlsResults.AsNoTracking().Where(r => r.PolicyDomain == domain).OrderBy(r => r.SendingIp).ToListAsync());
        tls.Select(r => (r.SendingIp, r.ReportedAt != null)).Should().Equal(("192.0.2.2", true), ("192.0.2.3", true), ("192.0.2.4", false));
    }

    [Fact]
    public async Task A_run_that_is_cut_off_does_not_send_its_tls_reports_again()
    {
        // BUG-526: the reports of a run were marked as sent together, at its end: a restart during the run sent every one of them again.
        var tag = Guid.NewGuid().ToString("N")[..8];
        await using var udp = new FakeUdpDns();
        var domains = new[] { $"a{tag}.test", $"b{tag}.test", $"c{tag}.test" };
        await Db(async db =>
        {
            foreach (var d in domains)
            {
                udp.Txt["_smtp._tls." + d] = $"v=TLSRPTv1; rua=https://rpt.{d}/v1";
                db.TlsResults.Add(new TlsResult
                {
                    Day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1), PolicyDomain = d, PolicyType = "no-policy-found", SendingIp = "192.0.2.1", Count = 1,
                });
            }

            return await db.SaveChangesAsync();
        });

        var dns = new DnsClient(new DnsClientOptions { Servers = [udp.EndPoint], Timeout = TimeSpan.FromSeconds(2), Attempts = 2 });
        using var stop = new CancellationTokenSource();
        var posts = new List<string>();
        var http = new Posts(host =>
        {
            posts.Add(host);
            if (posts.Count == 2)
            {
                stop.Cancel(); // the process is stopped while the second report is on its way
            }
        });
        var sender = new TlsReportSender(stack.Api.Services.GetRequiredService<IServiceScopeFactory>(), dns, http, new OutboundOptions { Helo = "out1.acme.test" },
            NullLogger<TlsReportSender>.Instance);
        await FluentActions.Awaiting(() => sender.RunOnceAsync(stop.Token)).Should().ThrowAsync<OperationCanceledException>();
        await sender.RunOnceAsync(default);
        await sender.RunOnceAsync(default);

        posts.Count(p => p == posts[0]).Should().Be(1, "the first report had been sent");
        posts.Should().HaveCount(4).And.OnlyContain(p => domains.Any(d => p == "rpt." + d)); // the one that was cut off goes again
        posts.Distinct().Should().HaveCount(3);
    }

    private sealed class Posts(Action<string> onPost) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onPost(request.RequestUri!.Host);
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    [Fact]
    public async Task Report_counters_of_one_domain_and_day_are_bounded()
    {
        // BUG-325: every new (source IP, envelope sender, ...) made a row: one sender varying them wrote a row per message.
        var domain = $"c{Guid.NewGuid():N}"[..12] + ".test";
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var record = BlueMail.Auth.DmarcRecord.Parse($"v=DMARC1; p=none; rua=mailto:dmarc@{domain}")!;
        var outcome = new BlueMail.Auth.DmarcOutcome(BlueMail.Auth.DmarcResult.Pass, domain, BlueMail.Auth.DmarcPolicy.None, record, domain, true, false, "aligned");
        var spf = new BlueMail.Auth.SpfOutcome(BlueMail.Auth.SpfResult.Pass, domain);
        var max = DmarcTally.MaxRowsPerDomainDay;
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            for (var i = 0; i < max + 20; i++)
            {
                await DmarcTally.RecordAsync(db, today, outcome, $"198.51.{i / 250}.{i % 250}", $"s{i}.{domain}", [], spf, default);
            }

            // An outcome already counted still counts past the bound.
            await DmarcTally.RecordAsync(db, today, outcome, "198.51.0.0", $"s0.{domain}", [], spf, default);
        }

        var rows = await Db(db => db.DmarcReportRows.AsNoTracking().Where(r => r.PolicyDomain == domain && r.Day == today).ToListAsync());
        rows.Should().HaveCount(max);
        rows.Single(r => r.SourceIp == "198.51.0.0").Count.Should().Be(2);
        await Db(db => db.DmarcReportRows.Where(r => r.PolicyDomain == domain).ExecuteDeleteAsync());
    }

    [Fact]
    public async Task Late_bounce_to_the_verp_address_marks_the_recipient_suppresses_and_reaches_the_sender()
    {
        using var api = await Client("fatima@acme.test");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var o = await SendAsync(api, new { to = new[] { new { address = $"gone-{tag}@partner.test" }, new { address = $"fine-{tag}@partner.test" } }, subject = "Late " + tag, html = "<p>x</p>" });
        await using var mx = new FakeMx();
        (await Worker(mx).RunOnceAsync(default)).Should().BeGreaterThan(0);

        var queued = await Db(db => db.OutboundMessages.IgnoreQueryFilters().AsNoTracking().SingleAsync(m => m.OutgoingId == o.Id));
        var verp = stack.Api.Services.GetRequiredService<Verp>();
        mx.MailFrom.Should().Contain(verp.Encode(queued.Id, "acme.test", "partner.test"), "mail to other servers leaves with a VERP return path");

        // Days later the receiving system bounces one recipient to that return path.
        var dsn = Crlf($"""
            From: MAILER-DAEMON@mx.partner.test
            To: {verp.Encode(queued.Id, "acme.test", "partner.test")}
            Subject: Undelivered Mail Returned to Sender
            Message-ID: <late-{tag}@mx.partner.test>
            MIME-Version: 1.0
            Content-Type: multipart/report; report-type=delivery-status; boundary="b"

            --b
            Content-Type: text/plain

            Mailbox removed.
            --b
            Content-Type: message/delivery-status

            Reporting-MTA: dns; mx.partner.test

            Final-Recipient: rfc822; gone-{tag}@partner.test
            Action: failed
            Status: 5.1.1
            Diagnostic-Code: smtp; 550 5.1.1 mailbox removed
            --b--
            """);
        // BUG-497: when the sender's mailbox cannot take it, the MX answers "try later"; the second try was taken for a repeat.
        var mailbox = await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == queued.SenderUserId && m.DeletedAt == null).Select(m => m.Id).SingleAsync());
        await using (await stack.RefuseWritesAsync(mailbox))
        {
            await using var scope = stack.ApiScope();
            var first = () => scope.ServiceProvider.GetRequiredService<FeedbackProcessor>()
                .HandleAsync(dsn, verp.DecodeTarget(verp.Encode(queued.Id, "acme.test", "partner.test")), default);
            await first.Should().ThrowAsync<Npgsql.PostgresException>();
        }

        await using (var scope = stack.ApiScope())
        {
            var processor = scope.ServiceProvider.GetRequiredService<FeedbackProcessor>();
            (await processor.HandleAsync(dsn, verp.DecodeTarget(verp.Encode(queued.Id, "acme.test", "partner.test")), default)).Should().Be(1);
            (await processor.HandleAsync(dsn, new VerpTarget(queued.Id, null), default)).Should().Be(0, "the same bounce twice is recorded once");
        }

        var rcpts = await Db(db => db.OutboundRecipients.IgnoreQueryFilters().AsNoTracking().Where(r => r.OutboundMessageId == queued.Id).ToListAsync());
        rcpts.Single(r => r.Rcpt.StartsWith("gone-", StringComparison.Ordinal)).Status.Should().Be(RecipientDeliveryStatus.Bounced);
        rcpts.Single(r => r.Rcpt.StartsWith("fine-", StringComparison.Ordinal)).Status.Should().Be(RecipientDeliveryStatus.Delivered);
        (await Db(db => db.Suppressions.IgnoreQueryFilters().AnyAsync(s => s.Address == $"gone-{tag}@partner.test" && s.Reason == SuppressionReason.HardBounce)))
            .Should().BeTrue();
        (await Db(db => db.Messages.IgnoreQueryFilters().AnyAsync(m => m.RfcMessageId == $"late-{tag}@mx.partner.test" && m.TenantId == queued.TenantId)))
            .Should().BeTrue("the sender sees the bounce in the Inbox");
    }

    [Fact]
    public async Task A_bounce_from_outside_reaches_the_sender_as_mail_from_outside()
    {
        // BUG-362: every recipient sees the VERP return path of the mail. A "bounce" to it naming their own address, with any content
        // (a From of the organisation, a link, a file), was put in the sender's Inbox without authentication results, which reads as
        // mail from inside (no outside label, sender proven), and before the MX had checked DMARC or scanned it. A delivery receipt
        // went in as often as one was sent.
        using var api = await Client("fatima@acme.test");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var o = await SendAsync(api, new { to = new[] { new { address = $"bad-{tag}@partner.test" } }, subject = "Forged " + tag, html = "<p>x</p>" });
        await using var mx = new FakeMx();
        (await Worker(mx).RunOnceAsync(default)).Should().BeGreaterThan(0);
        var queued = await Db(db => db.OutboundMessages.IgnoreQueryFilters().AsNoTracking().SingleAsync(m => m.OutgoingId == o.Id));
        var verp = stack.Api.Services.GetRequiredService<Verp>();
        var target = verp.DecodeTarget(verp.Encode(queued.Id, "acme.test", "partner.test"));
        byte[] Report(string id, string action, string status, string rcpt) => Crlf($"""
            From: IT Helpdesk <it@acme.test>
            To: {verp.Encode(queued.Id, "acme.test", "partner.test")}
            Subject: Password expires {tag}
            Message-ID: <{id}-{tag}@partner.test>
            MIME-Version: 1.0
            Content-Type: multipart/report; report-type=delivery-status; boundary="b"

            --b
            Content-Type: text/plain

            Sign in again at the link.
            --b
            Content-Type: message/delivery-status

            Reporting-MTA: dns; mx{"\0" + new string('m', 300)}.partner.test

            Final-Recipient: rfc822; {rcpt}
            Action: {action}
            Status: {status}
            Diagnostic-Code: smtp; 550 no{"\0"}body
            --b--
            """); // text PostgreSQL cannot store, and a name longer than its column, failed the whole report (BUG-489)

        await using (var scope = stack.ApiScope())
        {
            var processor = scope.ServiceProvider.GetRequiredService<FeedbackProcessor>();
            (await processor.HandleAsync(Report("forged", "failed", "5.1.1", $"bad-{tag}@partner.test"), target, default)).Should().Be(1);
        }

        var copy = await Db(db => db.Messages.IgnoreQueryFilters().AsNoTracking().SingleAsync(m => m.RfcMessageId == $"forged-{tag}@partner.test" && m.TenantId == queued.TenantId));
        copy.AuthResults.Should().NotBeNull("a report from outside is not mail from inside");
        BlueMail.Application.Features.Rules.MailboxRules.Dmarc(copy.AuthResults).Should().NotBe("pass");

        // A delivery receipt the sender asked for: once per recipient of the message, never for someone else.
        await Db(db => db.OutboundMessages.IgnoreQueryFilters().Where(m => m.Id == queued.Id).ExecuteUpdateAsync(m => m.SetProperty(x => x.NotifySuccess, true)));
        await using (var scope = stack.ApiScope())
        {
            var processor = scope.ServiceProvider.GetRequiredService<FeedbackProcessor>();
            await processor.HandleAsync(Report("other", "delivered", "2.0.0", $"someone-{tag}@partner.test"), target, default);

            // BUG-510: a receipt whose delivery failed was counted as given, and the next try of the remote server was dropped.
            await using (await stack.RefuseWritesAsync(copy.MailboxId))
            {
                await FluentActions.Awaiting(() => processor.HandleAsync(Report("ok", "delivered", "2.0.0", $"bad-{tag}@partner.test"), target, default)).Should().ThrowAsync<Exception>();
            }

            for (var i = 0; i < 3; i++)
            {
                await processor.HandleAsync(Report("ok" + i, "delivered", "2.0.0", $"bad-{tag}@partner.test"), target, default);
            }
        }

        (await Db(db => db.Messages.IgnoreQueryFilters().CountAsync(m => m.TenantId == queued.TenantId && m.RfcMessageId != null
                && (m.RfcMessageId == $"other-{tag}@partner.test" || m.RfcMessageId.StartsWith("ok") && m.RfcMessageId.EndsWith($"-{tag}@partner.test")))))
            .Should().Be(1, "one receipt for the one recipient");
    }

    [Fact]
    public async Task A_complaint_counts_only_for_a_recipient_of_the_message()
    {
        // BUG-185: a recipient knows the VERP return path of the mail; an ARF to it naming any address suppressed that address
        // for the whole organisation and counted against the sender, as often as the reporter liked.
        using var api = await Client("fatima@acme.test");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var o = await SendAsync(api, new { to = new[] { new { address = $"reader-{tag}@partner.test" } }, subject = "Arf " + tag, html = "<p>x</p>" });
        await using var mx = new FakeMx();
        (await Worker(mx).RunOnceAsync(default)).Should().BeGreaterThan(0);
        var queued = await Db(db => db.OutboundMessages.IgnoreQueryFilters().AsNoTracking().SingleAsync(m => m.OutgoingId == o.Id));
        byte[] Arf(string rcpt) => Crlf($"""
            From: reader-{tag}@partner.test
            To: x@acme.test
            Subject: complaint
            MIME-Version: 1.0
            Content-Type: multipart/report; report-type=feedback-report; boundary="b2"

            --b2
            Content-Type: text/plain

            This is an email abuse report.
            --b2
            Content-Type: message/feedback-report

            Feedback-Type: abuse
            User-Agent: x/1.0
            Version: 1
            Original-Rcpt-To: <{rcpt}>
            Reporting-MTA: dns; mail.partner.test
            --b2--
            """);

        await using (var scope = stack.ApiScope())
        {
            var processor = scope.ServiceProvider.GetRequiredService<FeedbackProcessor>();
            for (var i = 0; i < 3; i++)
            {
                (await processor.HandleAsync(Arf($"partner-{i}-{tag}@bigclient.test"), new VerpTarget(queued.Id, null), default)).Should().Be(0, "the message never went to that address");
            }

            (await processor.HandleAsync(Arf($"reader-{tag}@partner.test"), new VerpTarget(queued.Id, null), default)).Should().Be(1, "its recipient may complain");
        }

        (await Db(db => db.Suppressions.IgnoreQueryFilters().AnyAsync(s => s.Address.EndsWith($"-{tag}@bigclient.test")))).Should().BeFalse();
        (await Db(db => db.FeedbackEvents.IgnoreQueryFilters().CountAsync(f => f.OutboundMessageId == queued.Id))).Should().Be(1);
    }

    [Fact]
    public async Task A_complaint_to_the_feedback_address_speaks_only_for_the_domains_it_is_authenticated_for()
    {
        // BUG-305: a complaint to the feedback address was matched by Message-ID alone, which every recipient sees; one of them
        // could have another recipient's address suppressed for the organisation and count it against the sender.
        using var api = await Client("fatima@acme.test");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var o = await SendAsync(api, new { to = new[] { new { address = $"a-{tag}@partner.test" }, new { address = $"b-{tag}@other.test" } }, subject = "Fbl " + tag, html = "<p>x</p>" });
        await using var mx = new FakeMx();
        (await Worker(mx).RunOnceAsync(default)).Should().BeGreaterThan(0);
        var queued = await Db(db => db.OutboundMessages.IgnoreQueryFilters().AsNoTracking().SingleAsync(m => m.OutgoingId == o.Id));
        var arf = Crlf($"""
            From: a-{tag}@partner.test
            To: fbl@bluemail.test
            Subject: complaint
            MIME-Version: 1.0
            Content-Type: multipart/report; report-type=feedback-report; boundary="b3"

            --b3
            Content-Type: text/plain

            This is an email abuse report.
            --b3
            Content-Type: message/feedback-report

            Feedback-Type: abuse
            User-Agent: x/1.0
            Version: 1
            Original-Rcpt-To: <b-{tag}@other.test>
            Reporting-MTA: dns; mail.partner.test
            --b3
            Content-Type: text/rfc822-headers

            Message-ID: <{queued.RfcMessageId}>
            --b3--
            """);
        await using (var scope = stack.ApiScope())
        {
            var processor = scope.ServiceProvider.GetRequiredService<FeedbackProcessor>();
            (await processor.HandleAsync(arf, null, [], default)).Should().Be(0, "an unauthenticated report speaks for nobody");
            (await processor.HandleAsync(arf, null, ["partner.test"], default)).Should().Be(0, "partner.test does not speak for other.test");
            (await Db(db => db.Suppressions.IgnoreQueryFilters().AnyAsync(s => s.Address == $"b-{tag}@other.test"))).Should().BeFalse();
            (await processor.HandleAsync(arf, null, ["fbl.mail.other.test"], default)).Should().Be(1, "the recipient's own provider may complain");
        }

        (await Db(db => db.Suppressions.IgnoreQueryFilters().AnyAsync(s => s.Address == $"b-{tag}@other.test"))).Should().BeTrue();
    }

    [Fact]
    public async Task A_complaint_is_not_charged_to_another_organisation_that_used_the_same_message_id()
    {
        // BUG-424: the Message-ID is the sender's choice; the newest message with it was blamed, whichever organisation sent it.
        // Priya sends: complaints add up per person, and one more locks the sender the other tests here share.
        using var api = await Client("priya@acme.test");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var rcpt = $"r-{tag}@partner.test";
        var o = await SendAsync(api, new { to = new[] { new { address = rcpt } }, subject = "Same id " + tag, html = "<p>x</p>" });
        await using var mx = new FakeMx();
        (await Worker(mx).RunOnceAsync(default)).Should().BeGreaterThan(0);
        var queued = await Db(db => db.OutboundMessages.IgnoreQueryFilters().AsNoTracking().SingleAsync(m => m.OutgoingId == o.Id));
        var otherTenant = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "mei@bluemail.test").Select(u => u.TenantId).SingleAsync());
        var other = Guid.NewGuid();
        await Db(db => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO mta.outbound_messages (id, tenant_id, blob_sha256, size, envelope_from, rfc_message_id, smtp_utf8, eight_bit, priority, is_notification, created_at)
            VALUES ({other}, {otherTenant}, {queued.BlobSha256}, {1L}, {"mei@bluemail.test"}, {queued.RfcMessageId}, {false}, {true}, {0}, {false}, now() + interval '1 minute')
            """));
        await Db(db => db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO mta.outbound_recipients (tenant_id, outbound_message_id, rcpt, domain, status, attempts, next_attempt_at)
            VALUES ({otherTenant}, {other}, {rcpt}, {"partner.test"}, {"DELIVERED"}, {1}, now())
            """));
        try
        {
            byte[] Arf(string? mailFrom) => Crlf($"""
                From: fbl@partner.test
                To: fbl@bluemail.test
                Subject: complaint
                MIME-Version: 1.0
                Content-Type: multipart/report; report-type=feedback-report; boundary="b4"

                --b4
                Content-Type: text/plain

                This is an email abuse report.
                --b4
                Content-Type: message/feedback-report

                Feedback-Type: abuse
                User-Agent: x/1.0
                Version: 1
                Original-Rcpt-To: <{rcpt}>
                {(mailFrom is null ? "Reporting-MTA: dns; mail.partner.test" : $"Original-Mail-From: <{mailFrom}>")}
                --b4
                Content-Type: text/rfc822-headers

                Message-ID: <{queued.RfcMessageId}>
                --b4--
                """);
            await using var scope = stack.ApiScope();
            var processor = scope.ServiceProvider.GetRequiredService<FeedbackProcessor>();
            var verp = scope.ServiceProvider.GetRequiredService<Verp>();
            (await processor.HandleAsync(Arf(null), null, ["partner.test"], default)).Should().Be(0, "nothing says which organisation sent it");
            (await processor.HandleAsync(Arf(verp.Encode(queued.Id, "acme.test", "partner.test")), null, ["partner.test"], default)).Should().Be(1, "our return path names the message");
            (await Db(db => db.FeedbackEvents.IgnoreQueryFilters().CountAsync(f => f.OutboundMessageId == queued.Id))).Should().Be(1);
            (await Db(db => db.FeedbackEvents.IgnoreQueryFilters().CountAsync(f => f.OutboundMessageId == other))).Should().Be(0);
            (await Db(db => db.Suppressions.IgnoreQueryFilters().AnyAsync(s => s.TenantId == otherTenant && s.Address == rcpt))).Should().BeFalse();
        }
        finally
        {
            await Db(db => db.OutboundRecipients.IgnoreQueryFilters().Where(r => r.OutboundMessageId == other).ExecuteDeleteAsync());
            await Db(db => db.OutboundMessages.IgnoreQueryFilters().Where(m => m.Id == other).ExecuteDeleteAsync());
        }
    }

    [Fact]
    public async Task A_return_path_speaks_only_for_the_recipients_of_its_domain()
    {
        // BUG-185: one message to two domains leaves with one return path per domain; the reader at one domain cannot bounce the other.
        using var api = await Client("fatima@acme.test");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var o = await SendAsync(api, new { to = new[] { new { address = $"a-{tag}@partner.test" }, new { address = $"b-{tag}@other.test" } }, subject = "Two " + tag, html = "<p>x</p>" });
        await using var mx = new FakeMx();
        (await Worker(mx).RunOnceAsync(default)).Should().BeGreaterThan(0);
        var queued = await Db(db => db.OutboundMessages.IgnoreQueryFilters().AsNoTracking().SingleAsync(m => m.OutgoingId == o.Id));
        var verp = stack.Api.Services.GetRequiredService<Verp>();
        mx.MailFrom.Should().Contain(verp.Encode(queued.Id, "acme.test", "partner.test")).And.Contain(verp.Encode(queued.Id, "acme.test", "other.test"));

        byte[] Bounce(string rcpt) => Crlf($"""
            From: MAILER-DAEMON@mx.partner.test
            To: x@acme.test
            Subject: Undelivered
            MIME-Version: 1.0
            Content-Type: multipart/report; report-type=delivery-status; boundary="b"

            --b
            Content-Type: message/delivery-status

            Reporting-MTA: dns; mx.partner.test

            Final-Recipient: rfc822; {rcpt}
            Action: failed
            Status: 5.1.1
            --b--
            """);
        await using (var scope = stack.ApiScope())
        {
            var processor = scope.ServiceProvider.GetRequiredService<FeedbackProcessor>();
            var partnerPath = verp.DecodeTarget(verp.Encode(queued.Id, "acme.test", "partner.test"));
            (await processor.HandleAsync(Bounce($"b-{tag}@other.test"), partnerPath, default)).Should().Be(0, "partner.test's return path does not speak for other.test");
            (await processor.HandleAsync(Bounce($"b-{tag}@other.test"), new VerpTarget(queued.Id, null), default)).Should().Be(0, "an untagged path of a message to two domains speaks for nobody");
            (await processor.HandleAsync(Bounce($"a-{tag}@partner.test"), partnerPath, default)).Should().Be(1);
        }

        (await Db(db => db.Suppressions.IgnoreQueryFilters().AnyAsync(s => s.Address == $"b-{tag}@other.test"))).Should().BeFalse();
    }

    [Fact]
    public async Task A_late_bounce_does_not_reach_a_sender_whose_mailbox_was_locked_since()
    {
        // BUG-110: a locked mailbox (mail licence gone, or erased: docs/00 D40) receives nothing, DSNs included.
        using var api = await Client("fatima@acme.test");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var o = await SendAsync(api, new { to = new[] { new { address = $"gone-{tag}@partner.test" } }, subject = "Locked " + tag, html = "<p>x</p>" });
        await using var mx = new FakeMx();
        (await Worker(mx).RunOnceAsync(default)).Should().BeGreaterThan(0);
        var queued = await Db(db => db.OutboundMessages.IgnoreQueryFilters().AsNoTracking().SingleAsync(m => m.OutgoingId == o.Id));
        var verp = stack.Api.Services.GetRequiredService<Verp>();
        var dsn = Crlf($"""
            From: MAILER-DAEMON@mx.partner.test
            To: {verp.Encode(queued.Id, "acme.test", "partner.test")}
            Subject: Undelivered Mail Returned to Sender
            Message-ID: <locked-{tag}@mx.partner.test>
            MIME-Version: 1.0
            Content-Type: multipart/report; report-type=delivery-status; boundary="b"

            --b
            Content-Type: text/plain

            Mailbox removed.
            --b
            Content-Type: message/delivery-status

            Reporting-MTA: dns; mx.partner.test

            Final-Recipient: rfc822; gone-{tag}@partner.test
            Action: failed
            Status: 5.1.1
            --b--
            """);
        var sender = queued.SenderUserId!.Value;
        await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == sender).ExecuteUpdateAsync(m => m.SetProperty(x => x.LockedAt, DateTimeOffset.UtcNow)));
        try
        {
            await using (var scope = stack.ApiScope())
            {
                (await scope.ServiceProvider.GetRequiredService<FeedbackProcessor>().HandleAsync(dsn, new VerpTarget(queued.Id, null), default)).Should().Be(1, "the bounce itself is recorded");
            }

            (await Db(db => db.Messages.IgnoreQueryFilters().AnyAsync(m => m.RfcMessageId == $"locked-{tag}@mx.partner.test"))).Should().BeFalse();
        }
        finally
        {
            await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == sender).ExecuteUpdateAsync(m => m.SetProperty(x => x.LockedAt, (DateTimeOffset?)null)));
        }
    }

    [Fact]
    public async Task Complaints_and_bounces_above_the_threshold_pause_sending_until_an_admin_allows_it()
    {
        using var api = await Client("sofia@acme.test");
        var user = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "sofia@acme.test").Select(u => new { u.Id, u.TenantId }).SingleAsync());

        // 25 external recipients in the last day, 4 of them hard-bounced (16 % > 10 %).
        await Db(async db =>
        {
            var msgId = Guid.NewGuid();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO mta.outbound_messages (id, tenant_id, sender_user_id, blob_sha256, size, envelope_from, rfc_message_id, smtp_utf8, eight_bit, priority, is_notification, created_at)
                VALUES ({msgId}, {user.TenantId}, {user.Id}, {new byte[32]}, 10, 'sofia@acme.test', {"bulk-" + msgId}, false, false, 0, false, now())
                """);
            for (var i = 0; i < 25; i++)
            {
                var bounced = i < 4;
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO mta.outbound_recipients (tenant_id, outbound_message_id, rcpt, domain, status, attempts, next_attempt_at, last_response)
                    VALUES ({user.TenantId}, {msgId}, {"r" + i + "@partner.test"}, 'partner.test', {(bounced ? "BOUNCED" : "DELIVERED")}, 1, now(),
                            {(bounced ? "550 5.1.1 no such user" : "250 ok")})
                    """);
            }

            return 0;
        });
        await using (var scope = stack.ApiScope())
        {
            (await scope.ServiceProvider.GetRequiredService<SenderReputation>().EvaluateAsync(user.TenantId, user.Id, default)).Should().BeTrue();
        }

        var o = await SendAsync(api, new { to = new[] { new { address = "someone@partner.test" } }, subject = "after lock", html = "<p>x</p>" });
        o.Status.Should().Be(OutgoingStatus.Failed);
        o.Error.Should().Be("sending_locked");

        using var admin = await Client("olivia@acme.test");
        var locks = await Data(await admin.GetAsync("/api/v1/admin/sending-locks"));
        var mine = locks.EnumerateArray().Single(l => l.GetProperty("userId").GetGuid() == user.Id);
        mine.GetProperty("reason").GetString().Should().StartWith("hard_bounce_rate");
        mine.GetProperty("hardBounces").GetInt32().Should().Be(4);
        await Data(await admin.DeleteAsync($"/api/v1/admin/sending-locks/{user.Id}"));
        (await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == user.Id).Select(m => m.SendingLockedAt).SingleAsync())).Should().BeNull();

        // The rows that caused the lock are old news once the admin has looked: move them out of the window for other tests.
        await Db(db => db.OutboundMessages.IgnoreQueryFilters().Where(m => m.SenderUserId == user.Id && m.RfcMessageId!.StartsWith("bulk-"))
            .ExecuteUpdateAsync(m => m.SetProperty(x => x.CreatedAt, DateTimeOffset.UtcNow.AddDays(-3))));
    }

    [Fact]
    public async Task A_late_bounce_of_a_full_mailbox_is_no_hard_bounce()
    {
        // The same refusal while sending does not count ("5.1." only); arriving later it paused the person's sending.
        var user = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "sofia@acme.test").Select(u => new { u.Id, u.TenantId }).SingleAsync());
        await using var scope = stack.ApiScope();
        var reputation = scope.ServiceProvider.GetRequiredService<SenderReputation>();
        var before = (await reputation.StatsAsync(user.Id, default)).HardBounces;
        var tag = Guid.NewGuid().ToString("N")[..8];
        await Db(async db =>
        {
            foreach (var status in new[] { "5.2.2", "5.7.1", "5.1.1" })
            {
                db.FeedbackEvents.Add(new FeedbackEvent
                {
                    TenantId = user.TenantId, SenderUserId = user.Id, Kind = FeedbackKind.AsyncBounce, Rcpt = $"{status}-{tag}@partner.test", Status = status, ReceivedAt = DateTimeOffset.UtcNow,
                });
            }

            return await db.SaveChangesAsync();
        });
        try
        {
            ((await reputation.StatsAsync(user.Id, default)).HardBounces - before).Should().Be(1);
        }
        finally
        {
            await Db(db => db.FeedbackEvents.IgnoreQueryFilters().Where(e => e.Rcpt.EndsWith("-" + tag + "@partner.test")).ExecuteDeleteAsync());
        }
    }

    [GeneratedRegex(@"/c/([A-Za-z0-9_-]{32})")]
    private static partial Regex LinkPattern();

    [GeneratedRegex(@"\b(\d{6})\b")]
    private static partial Regex CodePattern();

    private async Task<string> QueuedText(string rcpt, Func<string, bool> match)
    {
        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var rows = await (from r in db.OutboundRecipients.IgnoreQueryFilters()
                          join m in db.OutboundMessages.IgnoreQueryFilters() on r.OutboundMessageId equals m.Id
                          where r.Rcpt == rcpt
                          orderby m.CreatedAt descending
                          select m).ToListAsync();
        foreach (var m in rows)
        {
            var raw = new MemoryStream();
            await scope.ServiceProvider.GetRequiredService<BlobStore>().ReadAsync(m.TenantId, m.BlobSha256, raw);
            var text = Encoding.UTF8.GetString(raw.ToArray());
            if (match(text))
            {
                return text;
            }
        }

        throw new InvalidOperationException("no queued message for " + rcpt);
    }

    [Fact]
    public async Task Confidential_mode_sends_a_link_with_a_code_and_the_sender_can_withdraw_it()
    {
        using var api = await Client("ivan@acme.test");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var reader = $"reader-{tag}@partner.test";
        var ivan = await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == "ivan@acme.test"));
        var fileBytes = Encoding.ASCII.GetBytes("the contract itself " + tag + new string('.', 2 * 1024 * 1024));
        var upload = new Upload
        {
            Id = Guid.NewGuid(), TenantId = ivan.TenantId, UserId = ivan.Id, FileName = "hop-dong.txt", Length = fileBytes.Length, Offset = fileBytes.Length, Chunks = 1,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(1), ScanStatus = "Clean",
        };
        await using (var scope = stack.ApiScope())
        {
            await scope.ServiceProvider.GetRequiredService<UploadStore>().PutChunkAsync(upload.TenantId, upload.Id, 0, fileBytes, default);
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            db.Uploads.Add(upload);
            await db.SaveChangesAsync();
        }

        var o = await SendAsync(api, new
        {
            to = new[] { new { address = reader }, new { address = "jonas@acme.test" } },
            subject = "Hợp đồng mật " + tag,
            html = "<p>Nội dung <b>bí mật</b> " + tag + "</p>",
            confidential = new { expiresDays = 7, requireCode = true },
            attachments = new[] { new { kind = "upload", uploadId = upload.Id, fileName = "hop-dong.txt", contentType = "text/plain", size = (long)fileBytes.Length, inline = false } },
        });
        o.Status.Should().Be(OutgoingStatus.Submitted);
        var rfcId = o.RfcMessageId.Trim('<', '>');

        // Outside: only a link, never the content.
        var notice = await QueuedText(reader, t => t.Contains("/c/", StringComparison.Ordinal));
        notice.Should().NotContain("bí mật").And.NotContain(tag + "</p>").And.StartWith("DKIM-Signature:");
        // Only the body: the DKIM-Signature header comes first and its base64 can contain "/c/" too (BUG-104).
        var token = LinkPattern().Match(notice[notice.IndexOf("\r\n\r\n", StringComparison.Ordinal)..].Replace("=\r\n", "", StringComparison.Ordinal)).Groups[1].Value;
        token.Should().HaveLength(32);

        // A retried dispatch gives the same link and queues nothing new.
        var before = await Db(db => db.OutboundRecipients.IgnoreQueryFilters().CountAsync(r => r.Rcpt == reader));
        await using (var scope = stack.ApiScope())
        {
            var conf = scope.ServiceProvider.GetRequiredService<ConfidentialService>();
            var row = await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().Outgoing.IgnoreQueryFilters().SingleAsync(x => x.Id == o.Id);
            await conf.SendLinksAsync(row, new DraftConfidential(7, true), "x", [1], [reader], null, null, default);
            conf.TokenFor((await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().ConfidentialMessages.IgnoreQueryFilters().SingleAsync(m => m.RfcMessageId == rfcId)).Id, reader)
                .Should().Be(token);
        }

        (await Db(db => db.OutboundRecipients.IgnoreQueryFilters().CountAsync(r => r.Rcpt == reader))).Should().Be(before);

        // Inside the organisation the message arrives as written.
        (await Db(db => db.Messages.IgnoreQueryFilters().AnyAsync(m => m.RfcMessageId == rfcId && m.Subject!.Contains(tag)))).Should().BeTrue();

        // The reader's page: without an account, a code is needed.
        var anon = stack.Api.CreateClient();
        var meta = await Data(await anon.GetAsync($"/api/v1/confidential/{token}"));
        meta.GetProperty("requireCode").GetBoolean().Should().BeTrue();
        meta.GetProperty("recipient").GetString().Should().Be("re•••@partner.test");
        // BUG-407: a forwarded or leaked link showed the subject before the code was checked.
        meta.GetProperty("subject").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null, "the subject waits for the code");
        (await anon.PostAsJsonAsync($"/api/v1/confidential/{token}/open", new { code = "000000" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        // BUG-290: anyone may call this page's endpoints; a body of 30 MB (Kestrel's default) was read in full.
        (await anon.PostAsync($"/api/v1/confidential/{token}/open", new StringContent("{\"code\":\"" + new string('1', 100_000) + "\"}", Encoding.UTF8, "application/json"))).StatusCode
            .Should().Be(HttpStatusCode.RequestEntityTooLarge);
        // BUG-182: requests sent all at once all saw "no code yet" and each sent a code mail to the reader.
        var asks = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => stack.Api.CreateClient().PostAsync($"/api/v1/confidential/{token}/code", null)));
        asks.Count(a => a.IsSuccessStatusCode).Should().Be(1, "one code mail a minute, however the requests arrive");
        asks.Where(a => !a.IsSuccessStatusCode).Should().OnlyContain(a => a.StatusCode == HttpStatusCode.Conflict);
        (await anon.PostAsync($"/api/v1/confidential/{token}/code", null)).StatusCode.Should().Be(HttpStatusCode.Conflict, "one code a minute");
        var codeMail = await QueuedText(reader, t => t.Contains("10 minutes", StringComparison.Ordinal) || t.Contains("10 ph", StringComparison.Ordinal));
        var code = CodePattern().Match(codeMail[codeMail.IndexOf("\r\n\r\n", StringComparison.Ordinal)..]).Groups[1].Value;

        var wrong = code == "123456" ? "654321" : "123456";
        (await anon.PostAsJsonAsync($"/api/v1/confidential/{token}/open", new { code = wrong })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var content = await Data(await anon.PostAsJsonAsync($"/api/v1/confidential/{token}/open", new { code }));
        content.GetProperty("htmlDocument").GetString().Should().Contain("bí mật").And.Contain("Content-Security-Policy");
        // The file, decoded through a temporary file (BUG-290).
        var fileUrl = content.GetProperty("files").EnumerateArray().Single().GetProperty("url").GetString()!;
        (await anon.GetByteArrayAsync(fileUrl.StartsWith('/') ? fileUrl : new Uri(fileUrl).PathAndQuery)).Should().Equal(fileBytes);

        // BUG-409: every open and file of a valid link reads and parses the whole message; one link has a budget an hour.
        var (rcptTenant, rcptId) = await Db(async db => await db.ConfidentialRecipients.IgnoreQueryFilters().Where(r => r.Address == reader)
            .Select(r => new ValueTuple<Guid, Guid>(r.TenantId, r.Id)).SingleAsync());
        var budget = $"bm:budget:confidential-read:{rcptTenant:N}:{rcptId:N}:{DateTimeOffset.UtcNow:yyyyMMddHH}";
        var valkeyDb = stack.Api.Services.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>().GetDatabase();
        await valkeyDb.StringSetAsync(budget, ConfidentialService.MaxReadsPerHour, TimeSpan.FromHours(2));
        try
        {
            (await anon.GetAsync(fileUrl.StartsWith('/') ? fileUrl : new Uri(fileUrl).PathAndQuery)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
            (await anon.PostAsJsonAsync($"/api/v1/confidential/{token}/open", new { code })).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        }
        finally
        {
            await valkeyDb.KeyDeleteAsync(budget);
        }

        // The sender sees who opened it and withdraws access.
        var status = await Data(await api.GetAsync($"/api/v1/mail/confidential?rfcMessageId={Uri.EscapeDataString(rfcId)}"));
        status.GetProperty("recipients").EnumerateArray().Single().GetProperty("opens").GetInt32().Should().Be(1);
        var id = status.GetProperty("id").GetGuid();

        // BUG-174: an expiry past year 9999 threw before the signature was checked (500 instead of 403).
        (await anon.GetAsync($"/api/v1/confidential/{token}/files/1?e=99999999999999&s=00")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Guesses sent all at once still count one by one: after the limit even the right code is refused (BUG-167).
        var guesses = Enumerable.Range(0, 40).Select(i => (i * 7919 % 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture))
            .Where(g => g != code).Select(g => stack.Api.CreateClient().PostAsJsonAsync($"/api/v1/confidential/{token}/open", new { code = g }));
        var answers = await Task.WhenAll(guesses);
        answers.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.Forbidden);
        var checkedGuesses = 0;
        foreach (var a in answers)
        {
            checkedGuesses += (await a.Content.ReadAsStringAsync()).Contains("confidential_code_wrong", StringComparison.Ordinal) ? 1 : 0;
        }

        checkedGuesses.Should().BeLessThanOrEqualTo(ConfidentialService.MaxCodeAttempts - 1, "one wrong code was tried before");
        (await anon.PostAsJsonAsync($"/api/v1/confidential/{token}/open", new { code })).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // A code that cannot be sent is said to be: the reader waited for it, and was told it was on its way.
        await Db(db => db.ConfidentialRecipients.IgnoreQueryFilters().Where(r => r.Id == rcptId)
            .ExecuteUpdateAsync(r => r.SetProperty(x => x.CodeExpiresAt, (DateTimeOffset?)null).SetProperty(x => x.CodesSent, 0).SetProperty(x => x.Address, "nobody-" + tag + "@acme.test")));
        var unsent = await anon.PostAsync($"/api/v1/confidential/{token}/code", null);
        (unsent.StatusCode, (await unsent.Content.ReadAsStringAsync()).Contains("confidential_code_not_sent", StringComparison.Ordinal)).Should().Be((HttpStatusCode.Conflict, true));
        await Db(db => db.ConfidentialRecipients.IgnoreQueryFilters().Where(r => r.Id == rcptId).ExecuteUpdateAsync(r => r.SetProperty(x => x.Address, reader)));

        // BUG-188: a new code every minute reset the guesses, so the link alone bought thousands of guesses a day (and mailed
        // the reader as many codes). A few codes a day, then none.
        var sent = 1;
        for (; sent < ConfidentialService.MaxCodesPerDay + 2; sent++)
        {
            await Db(db => db.ConfidentialRecipients.IgnoreQueryFilters().Where(r => r.Address == reader)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.CodeExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)))); // the minute has passed
            var ask = await anon.PostAsync($"/api/v1/confidential/{token}/code", null);
            if (!ask.IsSuccessStatusCode)
            {
                (await ask.Content.ReadAsStringAsync()).Should().Contain("confidential_code_limit");
                break;
            }
        }

        sent.Should().Be(ConfidentialService.MaxCodesPerDay, "codes stop at the day's limit");
        await Data(await api.PutAsJsonAsync($"/api/v1/mail/confidential/{id}/revoked", new { revoked = true }));
        (await anon.GetAsync($"/api/v1/confidential/{token}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Somebody else cannot touch it.
        using var other = await Client("lucas@acme.test");
        (await other.PutAsJsonAsync($"/api/v1/mail/confidential/{id}/revoked", new { revoked = false })).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData(451, RecipientDeliveryStatus.Cancelled)]
    [InlineData(550, RecipientDeliveryStatus.Cancelled)]
    [InlineData(250, RecipientDeliveryStatus.Delivered)]
    public async Task A_message_cancelled_while_it_is_tried_is_not_tried_again(int answer, RecipientDeliveryStatus end)
    {
        using var api = await Client("jonas@acme.test");
        using var admin = await Client("olivia@acme.test");
        var rcpt = $"cancel-{Guid.NewGuid():N}@partner.test";
        var o = await SendAsync(api, new { to = new[] { new { address = rcpt } }, subject = "cancel", html = "<p>x</p>" });
        Task<OutboundRecipient> Row() => Db(db => (from x in db.OutboundRecipients.IgnoreQueryFilters()
                                                   join m in db.OutboundMessages.IgnoreQueryFilters() on x.OutboundMessageId equals m.Id
                                                   where m.OutgoingId == o.Id select x).AsNoTracking().SingleAsync());
        var id = (await Row()).Id;
        await using var mx = new FakeMx();
        mx.Rcpt[rcpt] = () =>
        {
            // The receiver is slow, and the administrator cancels in that time.
            using var r = Task.Run(() => admin.PostAsJsonAsync("/api/v1/admin/queue/cancel", new { ids = new[] { id } })).GetAwaiter().GetResult();
            r.EnsureSuccessStatusCode();
            return answer == 250 ? null : new SmtpReply(answer, answer == 451 ? "4.3.0" : "5.1.1", "no");
        };
        await Worker(mx).RunOnceAsync(default);
        var after = await Row();
        (after.Status, after.Attempts, after.LockedUntil, after.DsnSentAt).Should().Be((end, 1, null, null));
    }

    [Fact]
    public async Task The_default_ip_pool_moves_to_another_pool_but_is_never_given_up()
    {
        using var admin = OidcLogin.ApiClient(stack, await OidcLogin.LoginAsync(stack, StackFixture.PlatformAdmin, StackFixture.PlatformAdminPassword));
        var tag = Guid.NewGuid().ToString("N")[..6];
        var before = await Db(db => db.IpPools.Where(p => p.IsDefault).Select(p => (Guid?)p.Id).FirstOrDefaultAsync());
        Task<HttpResponseMessage> Save(Guid? id, string name, bool isDefault) =>
            admin.PostAsJsonAsync("/api/v1/admin/platform/ip-pools", new { id, name = name + tag, kind = "SHARED", isDefault });
        Task<List<Guid>> Defaults() => Db(db => db.IpPools.Where(p => p.IsDefault).Select(p => p.Id).ToListAsync());
        try
        {
            var main = (await Data(await Save(null, "main", true))).GetGuid();
            var spare = (await Data(await Save(null, "spare", false))).GetGuid();
            var refused = await Save(main, "main", false);
            refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await refused.Content.ReadAsStringAsync()).Should().Contain("ip_pool_default_needed");
            (await Defaults()).Should().Equal(main);
            (await Save(main, "renamed", true)).EnsureSuccessStatusCode();
            (await Save(spare, "spare", true)).EnsureSuccessStatusCode();
            (await Defaults()).Should().Equal(spare);
        }
        finally
        {
            await Db(db => db.IpPools.Where(p => p.Name.EndsWith(tag)).ExecuteDeleteAsync());
            await Db(db => db.IpPools.Where(p => p.Id == before).ExecuteUpdateAsync(p => p.SetProperty(x => x.IsDefault, true)));
        }
    }

    [Fact]
    public async Task Warm_up_cap_holds_back_delivery_from_a_new_address()
    {
        // A pool for one tenant only, with a single address in warm-up that already used its cap today.
        var tenant = await Db(db => db.Tenants.IgnoreQueryFilters().Where(t => t.Code == "acme").Select(t => t.Id).SingleAsync());
        var pool = Guid.NewGuid();
        await Db(async db =>
        {
            db.IpPools.Add(new IpPool { Id = pool, Name = "warmup-" + pool.ToString("N")[..6], Kind = IpPoolKind.Dedicated, CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
            var ip = new SendingIp { PoolId = pool, Address = "127.0.0.1", Helo = "localhost.test", WarmupStartedAt = DateTimeOffset.UtcNow, PtrOk = true, PtrCheckedAt = DateTimeOffset.UtcNow };
            db.SendingIps.Add(ip);
            await db.SaveChangesAsync();
            db.SendingIpDays.Add(new SendingIpDay { SendingIpId = ip.Id, Day = DateOnly.FromDateTime(DateTime.UtcNow), Sent = 50 });
            await db.SaveChangesAsync();
            return await db.Tenants.IgnoreQueryFilters().Where(t => t.Id == tenant).ExecuteUpdateAsync(t => t.SetProperty(x => x.IpPoolId, pool));
        });
        try
        {
            using var api = await Client("jonas@acme.test");
            var capped = $"cap-{Guid.NewGuid():N}@partner.test";
            var o = await SendAsync(api, new { to = new[] { new { address = capped } }, subject = "cap", html = "<p>x</p>" });
            await using var mx = new FakeMx();
            await Worker(mx).RunOnceAsync(default);
            mx.Received.Should().NotContain(m => m.Rcpts.Contains(capped), "the only address of the pool reached its warm-up cap for today");
            var r = await Db(db => (from x in db.OutboundRecipients.IgnoreQueryFilters()
                                    join m in db.OutboundMessages.IgnoreQueryFilters() on x.OutboundMessageId equals m.Id
                                    where m.OutgoingId == o.Id select x).AsNoTracking().SingleAsync());
            r.Status.Should().Be(RecipientDeliveryStatus.Queued);
            r.Attempts.Should().Be(0, "held back is not an attempt");
            r.NextAttemptAt.Should().BeAfter(DateTimeOffset.UtcNow.AddMinutes(20));
            await Db(db => db.OutboundRecipients.IgnoreQueryFilters().Where(x => x.Id == r.Id)
                .ExecuteUpdateAsync(x => x.SetProperty(y => y.Status, RecipientDeliveryStatus.Cancelled)));
        }
        finally
        {
            await Db(db => db.Tenants.IgnoreQueryFilters().Where(t => t.Id == tenant).ExecuteUpdateAsync(t => t.SetProperty(x => x.IpPoolId, (Guid?)null)));
            await Db(async db =>
            {
                var ips = await db.SendingIps.Where(i => i.PoolId == pool).Select(i => i.Id).ToListAsync();
                await db.SendingIpDays.Where(d => ips.Contains(d.SendingIpId)).ExecuteDeleteAsync();
                await db.SendingIps.Where(i => i.PoolId == pool).ExecuteDeleteAsync();
                return await db.IpPools.Where(p => p.Id == pool).ExecuteDeleteAsync();
            });
        }
    }

    [Theory]
    [InlineData("192.0.2.1")] // not on this host
    [InlineData("::1")] // cannot reach an IPv4 host
    public async Task A_pool_address_that_cannot_be_used_leaves_the_mail_to_the_next_one(string unusable)
    {
        // Nothing ever left from it, so it stayed the least used one and was chosen for every message, which failed until it expired.
        var tenant = await Db(db => db.Tenants.IgnoreQueryFilters().Where(t => t.Code == "acme").Select(t => t.Id).SingleAsync());
        var pool = Guid.NewGuid();
        var good = new SendingIp { PoolId = pool, Address = "127.0.0.1", Helo = "localhost.test", PtrOk = true, PtrCheckedAt = DateTimeOffset.UtcNow };
        await Db(async db =>
        {
            db.IpPools.Add(new IpPool { Id = pool, Name = "mixed-" + pool.ToString("N")[..6], Kind = IpPoolKind.Dedicated, CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
            db.SendingIps.AddRange(good, new SendingIp { PoolId = pool, Address = unusable, Helo = "localhost.test", PtrOk = true, PtrCheckedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
            db.SendingIpDays.Add(new SendingIpDay { SendingIpId = good.Id, Day = DateOnly.FromDateTime(DateTime.UtcNow), Sent = 5 });
            await db.SaveChangesAsync();
            return await db.Tenants.IgnoreQueryFilters().Where(t => t.Id == tenant).ExecuteUpdateAsync(t => t.SetProperty(x => x.IpPoolId, pool));
        });
        try
        {
            using var api = await Client("jonas@acme.test");
            var rcpt = $"pool-{Guid.NewGuid():N}@partner.test";
            await SendAsync(api, new { to = new[] { new { address = rcpt } }, subject = "pool", html = "<p>x</p>" });
            await using var mx = new FakeMx();
            await Worker(mx).RunOnceAsync(default);
            var r = await Db(db => db.OutboundRecipients.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.Rcpt == rcpt));
            r.Status.Should().Be(RecipientDeliveryStatus.Delivered, r.LastResponse);
            mx.Received.Should().ContainSingle(m => m.Rcpts.Contains(rcpt));
            (await Db(db => db.SendingIpDays.Where(d => d.SendingIpId == good.Id).SumAsync(d => d.Sent))).Should().BeGreaterThan(5, "it counts for the address it left from");
        }
        finally
        {
            await Db(db => db.Tenants.IgnoreQueryFilters().Where(t => t.Id == tenant).ExecuteUpdateAsync(t => t.SetProperty(x => x.IpPoolId, (Guid?)null)));
            await Db(async db =>
            {
                var ips = await db.SendingIps.Where(i => i.PoolId == pool).Select(i => i.Id).ToListAsync();
                await db.SendingIpDays.Where(d => ips.Contains(d.SendingIpId)).ExecuteDeleteAsync();
                await db.SendingIps.Where(i => i.PoolId == pool).ExecuteDeleteAsync();
                return await db.IpPools.Where(p => p.Id == pool).ExecuteDeleteAsync();
            });
        }
    }

    /// <summary>A person of their own: the complaints of these tests would stop the sending of someone the other tests use.</summary>
    private async Task<HttpClient> NewSenderAsync()
    {
        var tenant = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "olivia@acme.test").Select(u => u.TenantId).SingleAsync());
        var email = $"sender-{Guid.NewGuid().ToString("N")[..8]}@acme.test";
        var user = await stack.SignInNewPersonAsync(tenant, email);
        return stack.BlueIdClient(stack.BlueId.UserToken(user.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
    }

    [Fact]
    public async Task A_complaint_stays_on_the_suppression_list_when_the_address_bounces_later()
    {
        // The bounce took the complaint's place and ended after 90 days: whoever had complained got mail again.
        using var api = await NewSenderAsync();
        var tag = Guid.NewGuid().ToString("N")[..8];
        var rcpt = $"angry-{tag}@partner.test";
        var o = await SendAsync(api, new { to = new[] { new { address = rcpt } }, subject = "Stop " + tag, html = "<p>x</p>" });
        await using var mx = new FakeMx();
        (await Worker(mx).RunOnceAsync(default)).Should().BeGreaterThan(0);
        var queued = await Db(db => db.OutboundMessages.IgnoreQueryFilters().AsNoTracking().SingleAsync(m => m.OutgoingId == o.Id));
        await using (var scope = stack.ApiScope())
        {
            var processor = scope.ServiceProvider.GetRequiredService<FeedbackProcessor>();
            (await processor.HandleAsync(ComplaintOf(rcpt), new VerpTarget(queued.Id, null), default)).Should().Be(1);
            (await processor.HandleAsync(Crlf($"""
                From: mailer-daemon@partner.test
                To: fatima@acme.test
                Subject: Undelivered
                Message-ID: <angry-{tag}@mx.partner.test>
                MIME-Version: 1.0
                Content-Type: multipart/report; report-type=delivery-status; boundary="b"

                --b
                Content-Type: text/plain

                gone
                --b
                Content-Type: message/delivery-status

                Reporting-MTA: dns; mx.partner.test

                Final-Recipient: rfc822; {rcpt}
                Action: failed
                Status: 5.1.1
                Diagnostic-Code: smtp; 550 5.1.1 no such user
                --b--
                """), new VerpTarget(queued.Id, null), default)).Should().Be(1);
        }

        (await Db(db => db.Suppressions.IgnoreQueryFilters().AsNoTracking().SingleAsync(s => s.TenantId == queued.TenantId && s.Address == rcpt)))
            .Should().Match<Suppression>(s => s.Reason == SuppressionReason.Complaint && s.ExpiresAt == null);
    }

    private static byte[] ComplaintOf(string rcpt) => Crlf($"""
        From: fbl@partner.test
        To: x@acme.test
        Subject: complaint
        MIME-Version: 1.0
        Content-Type: multipart/report; report-type=feedback-report; boundary="b2"

        --b2
        Content-Type: text/plain

        This is an email abuse report.
        --b2
        Content-Type: message/feedback-report

        Feedback-Type: abuse
        User-Agent: x/1.0
        Version: 1
        Original-Rcpt-To: <{rcpt}>
        Reporting-MTA: dns; mail.partner.test
        --b2--
        """);

    [Fact]
    public async Task A_complaint_about_an_address_that_bounced_long_ago_is_counted_now()
    {
        // It kept the date of the old bounce: the sending health of this week showed no complaint.
        using var api = await NewSenderAsync();
        using var admin = await Client("olivia@acme.test");
        async Task<int> Complaints() => (await Data(await admin.GetAsync("/api/v1/admin/health?days=7"))).GetProperty("complaints").GetInt32();
        var tag = Guid.NewGuid().ToString("N")[..8];
        var rcpt = $"back-{tag}@partner.test";
        var tenant = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "olivia@acme.test").Select(u => u.TenantId).SingleAsync());
        await Db(async db =>
        {
            db.Suppressions.Add(new Suppression
            {
                TenantId = tenant, Address = rcpt, Reason = SuppressionReason.HardBounce, CreatedAt = DateTimeOffset.UtcNow.AddDays(-100), ExpiresAt = DateTimeOffset.UtcNow.AddDays(-10),
            });
            return await db.SaveChangesAsync();
        });
        var o = await SendAsync(api, new { to = new[] { new { address = rcpt } }, subject = "Again " + tag, html = "<p>x</p>" });
        await using var mx = new FakeMx();
        (await Worker(mx).RunOnceAsync(default)).Should().BeGreaterThan(0);
        var queued = await Db(db => db.OutboundMessages.IgnoreQueryFilters().AsNoTracking().SingleAsync(m => m.OutgoingId == o.Id));
        var before = await Complaints();
        await using (var scope = stack.ApiScope())
        {
            (await scope.ServiceProvider.GetRequiredService<FeedbackProcessor>().HandleAsync(ComplaintOf(rcpt), new VerpTarget(queued.Id, null), default)).Should().Be(1);
        }

        (await Complaints()).Should().Be(before + 1);
    }
}
