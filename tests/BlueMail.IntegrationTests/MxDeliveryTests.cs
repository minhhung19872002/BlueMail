using System.Net;
using System.Net.Http.Json;
using System.Text;
using BlueMail.Application.Features.Antispam;
using BlueMail.Dns;
using BlueMail.Infrastructure.Persistence;
using BlueMail.IntegrationTests.Infrastructure;
using BlueMail.Mx;
using BlueMail.Protocols.Smtp;
using BlueMail.Scanner;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BlueMail.IntegrationTests;

/// <summary>The inbound rules of BlueMail.Mx (<see cref="MxHandler"/>) on the services of the test API, without the network.</summary>
[Collection(StackCollection.Name)]
public sealed class MxDeliveryTests(StackFixture stack)
{
    /// <summary>The API's services plus those only the MX process registers.</summary>
    private sealed class MxScopes(IServiceScopeFactory api, DnsClient dns) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new Scope(api.CreateScope(), dns);

        private sealed class Scope(IServiceScope inner, DnsClient dns) : IServiceScope, IServiceProvider
        {
            private MxSpamFilter? _filter;

            public IServiceProvider ServiceProvider => this;

            public object? GetService(Type serviceType) => serviceType == typeof(MxSpamFilter)
                ? _filter ??= new MxSpamFilter(inner.ServiceProvider.GetRequiredService<BlueMailDbContext>(), inner.ServiceProvider.GetRequiredService<BayesStore>(),
                    new DnsblChecker(inner.ServiceProvider.GetRequiredService<BlueMailDbContext>(), dns))
                : inner.ServiceProvider.GetService(serviceType);

            public void Dispose() => inner.Dispose();
        }
    }

    private async Task<SmtpReply> SendAsync(DnsClient dns, string message, string[] recipients, string envelopeFrom = "an@partner.test", CancellationToken hangUp = default)
    {
        var handler = new MxHandler(new MxScopes(stack.Api.Services.GetRequiredService<IServiceScopeFactory>(), dns), dns,
            stack.Api.Services.GetRequiredService<IFileScanner>(), new MxOptions { Hostname = "mx.bluemail.test" }, NullLogger<MxHandler>.Instance);
        var session = new SmtpEnvelope { RemoteAddress = IPAddress.Parse("192.0.2.77"), Helo = "out.partner.test", Esmtp = true };
        (await handler.OnConnectAsync(session, default)).Should().BeNull();
        var from = Path(envelopeFrom);
        (await handler.OnMailFromAsync(session, from, default)).Should().BeNull();
        session.From = from;
        foreach (var r in recipients)
        {
            (await handler.OnRecipientAsync(session, Path(r), default)).Should().BeNull();
            session.Recipients.Add(Path(r));
        }

        return await handler.OnMessageAsync(session, new MemoryStream(Encoding.UTF8.GetBytes(message.ReplaceLineEndings("\r\n"))), hangUp);
    }

    private static SmtpPath Path(string address) => new(address, new Dictionary<string, string?>());

    private async Task<T> Db<T>(Func<BlueMailDbContext, Task<T>> work)
    {
        await using var scope = stack.ApiScope();
        return await work(scope.ServiceProvider.GetRequiredService<BlueMailDbContext>());
    }

    [Fact]
    public async Task A_sender_is_known_however_their_address_is_written()
    {
        // BUG-735: addresses are kept as written, and were compared so: "An@Partner.TEST" came from a new domain every time, and someone
        // I wrote to as "Nguyen.An@…" was not someone I had written to.
        var tag = Guid.NewGuid().ToString("N")[..8];
        var (tenant, mailbox) = await Db(db => db.Mailboxes.IgnoreQueryFilters()
            .Where(m => db.Users.IgnoreQueryFilters().Any(u => u.Id == m.OwnerId && u.PrimaryEmail == "mei@bluemail.test")).Select(m => new ValueTuple<Guid, Guid>(m.TenantId, m.Id)).SingleAsync());
        await using var udp = new FakeUdpDns();
        var dns = new DnsClient(new DnsClientOptions { Servers = [udp.EndPoint], Timeout = TimeSpan.FromSeconds(2), Attempts = 2 });
        async Task<string> Report()
        {
            using var scope = new MxScopes(stack.Api.Services.GetRequiredService<IServiceScopeFactory>(), dns).CreateScope();
            var input = new Antispam.SpamInput { RemoteIp = IPAddress.Parse("192.0.2.77"), FromAddress = $"nguyen.an@p{tag}.test", Dmarc = "pass" };
            return (await scope.ServiceProvider.GetRequiredService<MxSpamFilter>().ScoreAsync(tenant, [mailbox], input, [], default)).Single().ReportJson;
        }

        (await Report()).Should().Contain("SENDER_DOMAIN_NEW");
        (await SendAsync(dns, $"From: Nguyen.An@P{tag}.TEST\nTo: mei@bluemail.test\nSubject: known {tag}\nMessage-ID: <{tag}@partner.test>\nDate: Wed, 23 Dec 2026 08:00:00 +0700\n\nhello\n",
            ["mei@bluemail.test"])).Code.Should().Be(250);
        (await Report()).Should().NotContain("SENDER_DOMAIN_NEW").And.NotContain("SENDER_KNOWN");

        // The same message as one Mei sent to them.
        await stack.SqlAsync($$"""
            UPDATE mail.messages SET to_addrs = '[{"name":null,"address":"Nguyen.An@P{{tag}}.test"}]' WHERE mailbox_id = '{{mailbox}}' AND subject = 'known {{tag}}';
            UPDATE mail.message_labels ml SET label_id = (SELECT id FROM mail.labels WHERE mailbox_id = '{{mailbox}}' AND system_key = 'SENT')
            FROM mail.messages m WHERE m.id = ml.message_id AND m.mailbox_id = '{{mailbox}}' AND m.subject = 'known {{tag}}'
              AND ml.label_id IN (SELECT id FROM mail.labels WHERE mailbox_id = '{{mailbox}}' AND system_key IN ('INBOX', 'SPAM'));
            """);
        (await Report()).Should().Contain("SENDER_KNOWN");
    }

    [Theory]
    [InlineData("v=spf1 ip4:192.0.2.77 -all", false)] // the other system's server
    [InlineData("v=spf1 ip4:192.0.2.1 -all", true)]
    [InlineData(null, true)]
    public async Task A_colleague_at_another_mail_system_is_no_forger_when_spf_proves_the_domain(string? spf, bool forged)
    {
        // BUG-743: with the domain shared with another mail system and no DMARC record, colleagues writing from there got the points of
        // "someone writes in the name of your domain".
        var tag = Guid.NewGuid().ToString("N")[..8];
        await using var udp = new FakeUdpDns();
        if (spf is not null)
        {
            udp.Txt["bluemail.test"] = spf;
        }

        var dns = new DnsClient(new DnsClientOptions { Servers = [udp.EndPoint], Timeout = TimeSpan.FromSeconds(2), Attempts = 2 });
        (await SendAsync(dns, $"From: dong.nghiep@bluemail.test\nTo: mei@bluemail.test\nSubject: colleague {tag}\nMessage-ID: <{tag}@bluemail.test>\nDate: {DateTimeOffset.UtcNow:r}\n\nhello\n",
            ["mei@bluemail.test"], envelopeFrom: "dong.nghiep@bluemail.test")).Code.Should().Be(250);
        var report = await Db(db => db.Messages.IgnoreQueryFilters().Where(m => m.Subject == "colleague " + tag).Select(m => m.SpamReport).SingleAsync());
        report!.Contains("FROM_OWN_DOMAIN_UNVERIFIED", StringComparison.Ordinal).Should().Be(forged, report);
    }

    [Theory]
    [InlineData("v=spf1 ip4:192.0.2.77 -all", false, true)]
    [InlineData("v=spf1 ip4:192.0.2.1 -all", false, false)]
    [InlineData(null, false, false)]
    [InlineData(null, true, true)]
    public async Task A_colleague_at_another_mail_system_writes_to_a_group_and_is_believed_when_the_domain_is_proven(string? spf, bool dkim, bool believed)
    {
        // BUG-748: only DMARC counted; from a domain without a DMARC record a colleague's invitations, flags and "safe sender" entries were
        // not believed, and a post to a group with DKIM alone waited for a moderator.
        var tag = Guid.NewGuid().ToString("N")[..8];
        await using var udp = new FakeUdpDns();
        if (spf is not null)
        {
            udp.Txt["bluemail.test"] = spf;
        }

        var dns = new DnsClient(new DnsClientOptions { Servers = [udp.EndPoint], Timeout = TimeSpan.FromSeconds(2), Attempts = 2 });
        using var key = System.Security.Cryptography.RSA.Create(2048);
        udp.Txt["other._domainkey.bluemail.test"] = "v=DKIM1; k=rsa; p=" + Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        var groupId = Guid.NewGuid();
        var mei = await Db(async db =>
        {
            var u = await db.Users.IgnoreQueryFilters().SingleAsync(x => x.PrimaryEmail == "mei@bluemail.test");
            db.Groups.Add(new BlueMail.Domain.Identity.Group { Id = groupId, TenantId = u.TenantId, Email = $"team-{tag}@bluemail.test", Name = "Team " + tag });
            db.GroupMembers.Add(new BlueMail.Domain.Identity.GroupMember { TenantId = u.TenantId, GroupId = groupId, UserId = u.Id });
            await db.SaveChangesAsync();
            return (u.TenantId, u.Id);
        });
        try
        {
            var from = $"colleague-{tag}@bluemail.test";
            string Mail(string to, string subject) =>
                Signed($"From: {from}\nTo: {to}\nSubject: {subject} {tag}\nMessage-ID: <{subject}-{tag}@bluemail.test>\nDate: {DateTimeOffset.UtcNow:r}\n\nhello\n");
            string Signed(string message) => dkim
                ? Encoding.ASCII.GetString(new BlueMail.Dkim.DkimSigner("bluemail.test", "other", key).Sign(new MemoryStream(Encoding.ASCII.GetBytes(message.ReplaceLineEndings("\r\n"))))) + message
                : message;
            (await SendAsync(dns, Mail($"team-{tag}@bluemail.test", "group"), [$"team-{tag}@bluemail.test"], envelopeFrom: from)).Code.Should().Be(250);
            var (arrived, held) = await Db(async db => (await db.Messages.IgnoreQueryFilters().CountAsync(m => m.Subject == "group " + tag),
                await db.Quarantine.IgnoreQueryFilters().CountAsync(q => q.Subject == "group " + tag)));
            (arrived, held).Should().Be(believed ? (1, 0) : (0, 1));

            (await SendAsync(dns, Mail("mei@bluemail.test", "direct"), ["mei@bluemail.test"], envelopeFrom: from)).Code.Should().Be(250);
            var auth = await Db(db => db.Messages.IgnoreQueryFilters().Where(m => m.Subject == "direct " + tag).Select(m => m.AuthResults).SingleAsync());
            (await Db(db => BlueMail.Application.Features.Mail.SenderProof.FromProvenAsync(db, mei.TenantId, from, auth, default))).Should().Be(believed, auth);
        }
        finally
        {
            await Db(async db =>
            {
                await db.GroupMembers.IgnoreQueryFilters().Where(m => m.GroupId == groupId).ExecuteDeleteAsync();
                return await db.Groups.IgnoreQueryFilters().Where(g => g.Id == groupId).ExecuteDeleteAsync();
            });
        }
    }

    [Fact]
    public async Task A_mailbox_that_fails_keeps_nobody_from_their_copy_and_nobody_gets_two()
    {
        // BUG-501: the mailboxes were served in turn; one that failed ended the round with "try later", and at every new try those before
        // it got one more copy and those after it none.
        string[] people = ["hoa@bluemail.test", "mei@bluemail.test", "tuan@bluemail.test"];
        var tag = Guid.NewGuid().ToString("N")[..8];
        string Mail() => $"From: an@partner.test\nTo: {string.Join(", ", people)}\nSubject: once {tag}\nMessage-ID: <{tag}@partner.test>\nDate: Wed, 23 Dec 2026 08:00:00 +0700\n\nhello\n";
        var mail = Mail();
        var boxes = await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => db.Users.IgnoreQueryFilters().Any(u => u.Id == m.OwnerId && people.Contains(u.PrimaryEmail)))
            .Join(db.Users.IgnoreQueryFilters(), m => m.OwnerId, u => u.Id, (m, u) => new { u.PrimaryEmail, m.Id }).ToDictionaryAsync(x => x.PrimaryEmail, x => x.Id));
        async Task<int[]> Copies()
        {
            var rows = await Db(db => db.Messages.IgnoreQueryFilters().Where(m => m.Subject == "once " + tag).Select(m => m.MailboxId).ToListAsync());
            return [.. people.Select(p => rows.Count(r => r == boxes[p]))];
        }

        await using var udp = new FakeUdpDns();
        var dns = new DnsClient(new DnsClientOptions { Servers = [udp.EndPoint], Timeout = TimeSpan.FromSeconds(2), Attempts = 2 });
        await using (await stack.RefuseWritesAsync(boxes[people[1]]))
        {
            (await SendAsync(dns, mail, people)).Code.Should().Be(451);
            (await SendAsync(dns, mail, people)).Code.Should().Be(451);
        }

        (await Copies()).Should().Equal(1, 0, 1);
        (await SendAsync(dns, mail, people)).Code.Should().Be(250);
        (await Copies()).Should().Equal(1, 1, 1);

        // A client that hangs up while it waits sends the message again too.
        tag = Guid.NewGuid().ToString("N")[..8];
        mail = Mail();
        await using (await stack.OnWriteAsync(boxes[people[1]], "PERFORM pg_sleep(30);"))
        {
            using var hangUp = new CancellationTokenSource();
            var sending = SendAsync(dns, mail, people, hangUp: hangUp.Token);
            for (var i = 0; i < 300 && (await Copies())[0] == 0; i++)
            {
                await Task.Delay(100);
            }

            await hangUp.CancelAsync();
            await FluentActions.Awaiting(() => sending).Should().ThrowAsync<OperationCanceledException>();
        }

        (await Copies()).Should().Equal(1, 0, 0);
        (await SendAsync(dns, mail, people)).Code.Should().Be(250);
        (await Copies()).Should().Equal(1, 1, 1);

        // All delivered: the same message sent again is a new one.
        (await SendAsync(dns, mail, people)).Code.Should().Be(250);
        (await Copies()).Should().Equal(2, 2, 2);
    }

    [Fact]
    public async Task The_organisations_rules_and_a_moderator_hold_for_a_groups_outside_members()
    {
        // BUG-555: a group's outside members got what the organisation's inbound rules refuse or hold, and a moderated group with only
        // outside members took a post with 250 and lost it.
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var admin = OidcLogin.ApiClient(stack, await OidcLogin.LoginAsync(stack, "lan@bluemail.test", StackFixture.UserPassword));
        async Task<Guid> Created(string url, object body)
        {
            var r = await admin.PostAsJsonAsync(url, body);
            r.EnsureSuccessStatusCode();
            return (await r.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("data").GetGuid();
        }

        var (address, outside) = ($"ngoai-{tag}@bluemail.test", $"khach-{tag}@partner.test");
        object Group(bool moderated) => new { email = address, name = "Ngoài", description = (string?)null, whoCanPost = "ANYONE", allowExternal = true, moderated };
        var gid = await Created("/api/v1/admin/groups", Group(false));
        await Created($"/api/v1/admin/groups/{gid}/members", new { email = outside, role = "MEMBER" });
        var rules = new List<Guid>();
        foreach (var type in new[] { "REJECT", "QUARANTINE" })
        {
            rules.Add(await Created("/api/v1/admin/routing-rules", new
            {
                name = type + tag, direction = "INBOUND", condition = new { subjectContains = $"{type}-{tag}" }, action = new { type }, isEnabled = true,
            }));
        }

        await using var udp = new FakeUdpDns();
        var dns = new DnsClient(new DnsClientOptions { Servers = [udp.EndPoint], Timeout = TimeSpan.FromSeconds(2), Attempts = 2 });
        Task<SmtpReply> Post(string subject) => SendAsync(dns,
            $"From: an@partner.test\nTo: {address}\nSubject: {subject}\nMessage-ID: <{Guid.NewGuid():N}@partner.test>\nDate: {DateTimeOffset.UtcNow:r}\n\nhello\n", [address]);
        Task<int> Out() => Db(db => db.OutboundRecipients.IgnoreQueryFilters().CountAsync(r => r.Rcpt == outside));
        Task<List<string>> Held(string subject) => Db(db => db.Quarantine.IgnoreQueryFilters().Where(q => q.Subject == subject).Select(q => q.Reason).ToListAsync());
        try
        {
            (await Post("plain-" + tag)).Code.Should().Be(250);
            (await Out()).Should().Be(1, "the outside member gets an ordinary post");

            (await Post("REJECT-" + tag)).Code.Should().Be(550, "the organisation refuses it");
            (await Out()).Should().Be(1);
            (await Post("QUARANTINE-" + tag)).Code.Should().Be(250);
            (await Out()).Should().Be(1, "the organisation holds it");
            (await Held("QUARANTINE-" + tag)).Should().Equal("routing_rule");

            (await admin.PutAsJsonAsync($"/api/v1/admin/groups/{gid}", Group(true))).EnsureSuccessStatusCode();
            (await Post("moderated-" + tag)).Code.Should().Be(250);
            (await Out()).Should().Be(1);
            (await Held("moderated-" + tag)).Should().Equal("group_moderation");
            var item = await Db(db => db.Quarantine.IgnoreQueryFilters().Where(q => q.Subject == "moderated-" + tag).Select(q => q.Id).SingleAsync());
            (await admin.PostAsync($"/api/v1/admin/quarantine/{item}/release", null)).EnsureSuccessStatusCode();
            (await Out()).Should().Be(2, "released: it goes out");

            // BUG-741: a rule that sends mail to a group left its outside members out.
            foreach (var type in new[] { "REDIRECT", "BCC" })
            {
                rules.Add(await Created("/api/v1/admin/routing-rules", new
                {
                    name = type + tag, direction = "INBOUND", condition = new { subjectContains = $"{type}-{tag}" }, action = new { type, address }, isEnabled = true,
                }));
            }

            async Task<int> Routed(string type)
            {
                var before = await Out();
                (await SendAsync(dns, $"From: an@partner.test\nTo: mei@bluemail.test\nSubject: {type}-{tag}\nMessage-ID: <{Guid.NewGuid():N}@partner.test>\n" +
                    $"Date: {DateTimeOffset.UtcNow:r}\n\nhello\n", ["mei@bluemail.test"])).Code.Should().Be(250);
                return await Out() - before;
            }

            (await Routed("REDIRECT")).Should().Be(1);
            (await Routed("BCC")).Should().Be(1);
        }
        finally
        {
            await Db(db => db.OutboundRecipients.IgnoreQueryFilters().Where(r => r.Rcpt == outside)
                .ExecuteUpdateAsync(r => r.SetProperty(x => x.Status, BlueMail.Domain.Mail.RecipientDeliveryStatus.Suppressed))); // not other tests' to deliver
            foreach (var rule in rules)
            {
                await admin.DeleteAsync($"/api/v1/admin/routing-rules/{rule}");
            }

            await admin.DeleteAsync($"/api/v1/admin/groups/{gid}");
        }
    }
}
