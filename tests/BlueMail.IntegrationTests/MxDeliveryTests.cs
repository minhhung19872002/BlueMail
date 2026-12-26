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

    private static string Letter(string to, string subject) =>
        $"From: an@partner.test\nTo: {to}\nSubject: {subject}\nMessage-ID: <{Guid.NewGuid():N}@partner.test>\nDate: {DateTimeOffset.UtcNow:r}\n\nhello\n";

    private Task<List<string>> HoldersAsync(string subject) => Db(db => (from m in db.Messages.IgnoreQueryFilters()
        join b in db.Mailboxes.IgnoreQueryFilters() on m.MailboxId equals b.Id
        join u in db.Users.IgnoreQueryFilters() on b.OwnerId equals u.Id
        where m.Subject == subject
        orderby u.PrimaryEmail
        select u.PrimaryEmail).ToListAsync());

    private Task<Guid> MailboxAsync(string person) => Db(db => db.Mailboxes.IgnoreQueryFilters()
        .Where(m => db.Users.IgnoreQueryFilters().Any(u => u.Id == m.OwnerId && u.PrimaryEmail == person)).Select(m => m.Id).SingleAsync());

    private static async Task<Guid> CreatedAsync(HttpClient admin, string url, object body)
    {
        var r = await admin.PostAsJsonAsync(url, body);
        r.EnsureSuccessStatusCode();
        return (await r.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("data").GetGuid();
    }

    [Fact]
    public async Task A_person_named_beside_a_moderated_group_gets_their_own_copy_at_once()
    {
        // "To: group, mei": mei is a member too, and her own copy waited for the group's moderator.
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var admin = OidcLogin.ApiClient(stack, await OidcLogin.LoginAsync(stack, "lan@bluemail.test", StackFixture.UserPassword));
        var group = $"duyet-{tag}@bluemail.test";
        var gid = await CreatedAsync(admin, "/api/v1/admin/groups",
            new { email = group, name = "Duyệt", description = (string?)null, whoCanPost = "ANYONE", allowExternal = true, moderated = true });
        try
        {
            foreach (var member in new[] { "mei@bluemail.test", "quang@bluemail.test" })
            {
                await CreatedAsync(admin, $"/api/v1/admin/groups/{gid}/members", new { email = member, role = "MEMBER" });
            }

            await using var udp = new FakeUdpDns();
            var dns = new DnsClient(new DnsClientOptions { Servers = [udp.EndPoint], Timeout = TimeSpan.FromSeconds(2), Attempts = 2 });
            (await SendAsync(dns, Letter(group, "both-" + tag), [group, "mei@bluemail.test"])).Code.Should().Be(250);
            (await HoldersAsync("both-" + tag)).Should().Equal("mei@bluemail.test");
            var held = await Db(db => db.Quarantine.IgnoreQueryFilters().Where(q => q.Subject == "both-" + tag).SingleAsync());
            held.Reason.Should().Be("group_moderation");
            held.Recipients.Should().Contain((await MailboxAsync("quang@bluemail.test")).ToString()).And.NotContain((await MailboxAsync("mei@bluemail.test")).ToString());
        }
        finally
        {
            await admin.DeleteAsync($"/api/v1/admin/groups/{gid}");
        }
    }

    [Theory]
    [InlineData("REJECT", "BCC")]
    [InlineData("BCC", "REJECT")]
    [InlineData("REJECT", "REDIRECT")]
    public async Task Mail_a_rule_refuses_goes_nowhere_whatever_the_order_of_the_rules(string first, string second)
    {
        // The rule after REJECT put the refused message into its target's inbox, and the sender was told it had been accepted.
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var admin = OidcLogin.ApiClient(stack, await OidcLogin.LoginAsync(stack, "lan@bluemail.test", StackFixture.UserPassword));
        var rules = new List<Guid>();
        try
        {
            foreach (var type in new[] { first, second })
            {
                rules.Add(await CreatedAsync(admin, "/api/v1/admin/routing-rules", new
                {
                    name = type + tag, direction = "INBOUND", condition = new { subjectContains = "refused-" + tag },
                    action = new { type, address = type == "REJECT" ? null : "quang@bluemail.test" }, isEnabled = true,
                }));
            }

            await using var udp = new FakeUdpDns();
            var dns = new DnsClient(new DnsClientOptions { Servers = [udp.EndPoint], Timeout = TimeSpan.FromSeconds(2), Attempts = 2 });
            var reply = await SendAsync(dns, Letter("mei@bluemail.test", "refused-" + tag), ["mei@bluemail.test"]);
            (await HoldersAsync("refused-" + tag)).Should().BeEmpty();
            reply.Code.Should().Be(550);
            (await Db(db => db.Quarantine.IgnoreQueryFilters().CountAsync(q => q.Subject == "refused-" + tag))).Should().Be(0);
        }
        finally
        {
            foreach (var rule in rules)
            {
                await admin.DeleteAsync($"/api/v1/admin/routing-rules/{rule}");
            }
        }
    }

    [Fact]
    public async Task Spam_above_the_reject_threshold_is_refused_although_a_rule_copies_the_mail()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var admin = OidcLogin.ApiClient(stack, await OidcLogin.LoginAsync(stack, "lan@bluemail.test", StackFixture.UserPassword));
        var tenant = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "mei@bluemail.test").Select(u => u.TenantId).SingleAsync());
        var before = await Db(db => db.SpamSettings.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(s => s.TenantId == tenant));
        var rule = await CreatedAsync(admin, "/api/v1/admin/routing-rules", new
        {
            name = "archive" + tag, direction = "INBOUND", condition = new { subjectContains = "junk-" + tag }, action = new { type = "BCC", address = "quang@bluemail.test" }, isEnabled = true,
        });
        try
        {
            await Db(async db =>
            {
                await db.SpamSettings.IgnoreQueryFilters().Where(s => s.TenantId == tenant).ExecuteDeleteAsync();
                db.SpamSettings.Add(new BlueMail.Domain.Mail.SpamSettings { TenantId = tenant, SpamThreshold = -2000, RejectThreshold = -1000, UpdatedAt = DateTimeOffset.UtcNow });
                return await db.SaveChangesAsync();
            });
            await using var udp = new FakeUdpDns();
            var dns = new DnsClient(new DnsClientOptions { Servers = [udp.EndPoint], Timeout = TimeSpan.FromSeconds(2), Attempts = 2 });
            var reply = await SendAsync(dns, Letter("mei@bluemail.test", "junk-" + tag), ["mei@bluemail.test"]);
            (await HoldersAsync("junk-" + tag)).Should().BeEmpty();
            reply.Code.Should().Be(550);
        }
        finally
        {
            await admin.DeleteAsync($"/api/v1/admin/routing-rules/{rule}");
            await Db(async db =>
            {
                await db.SpamSettings.IgnoreQueryFilters().Where(s => s.TenantId == tenant).ExecuteDeleteAsync();
                if (before is not null)
                {
                    db.SpamSettings.Add(before);
                    await db.SaveChangesAsync();
                }

                return 0;
            });
        }
    }

    [Theory]
    [InlineData("blocked_extensions", ".csv")]
    [InlineData("org_block_list", "an@partner.test")]
    [InlineData("max_message_size_mb", null)]
    public async Task What_one_organisation_refuses_still_reaches_the_other(string policy, string? entry)
    {
        // One message for people of two organisations here: the policy of one refused it for both.
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var admin = OidcLogin.ApiClient(stack, await OidcLogin.LoginAsync(stack, "olivia@acme.test", StackFixture.UserPassword));
        object value = entry is null ? 1 : new[] { entry };
        (await admin.PutAsJsonAsync("/api/v1/admin/policies/" + policy, new { value })).EnsureSuccessStatusCode();
        try
        {
            await using var udp = new FakeUdpDns();
            var dns = new DnsClient(new DnsClientOptions { Servers = [udp.EndPoint], Timeout = TimeSpan.FromSeconds(2), Attempts = 2 });
            string Mail(string subject) => $"From: an@partner.test\nTo: mei@bluemail.test, sofia@acme.test\nSubject: {subject}\nMessage-ID: <{Guid.NewGuid():N}@partner.test>\n" +
                $"Date: {DateTimeOffset.UtcNow:r}\nMIME-Version: 1.0\nContent-Type: multipart/mixed; boundary=\"b\"\n\n--b\nContent-Type: text/plain\n\nhello\n" +
                (entry is null ? string.Concat(Enumerable.Repeat(new string('x', 70) + "\n", 16_000)) : "") +
                "--b\nContent-Type: text/csv\nContent-Disposition: attachment; filename=\"list.csv\"\n\na,b\n--b--\n";
            // The envelope sender is another address: the block list refuses that one at RCPT, for its own recipient only.
            (await SendAsync(dns, Mail("two-" + tag), ["sofia@acme.test", "mei@bluemail.test"], "bounce@partner.test")).Code.Should().Be(250);
            (await HoldersAsync("two-" + tag)).Should().Equal("mei@bluemail.test");
            (await Db(db => db.Quarantine.IgnoreQueryFilters().Where(q => q.Subject == "two-" + tag).Select(q => q.Recipients).SingleAsync()))
                .Should().Contain((await MailboxAsync("sofia@acme.test")).ToString(), "its administrator still sees it");

            (await SendAsync(dns, Mail("one-" + tag), ["sofia@acme.test"], "bounce@partner.test")).Code.Should().BeOneOf(550, 552, 554);
        }
        finally
        {
            await admin.PutAsJsonAsync("/api/v1/admin/policies/" + policy, new { value = (string?)null });
        }
    }

    [Theory]
    [InlineData("reject", "failed", "5.1.1")]
    [InlineData("quarantine", "failed", "5.1.1")]
    [InlineData("reject", "delivered", "2.0.0")]
    public async Task An_unsigned_report_to_our_return_path_counts_and_the_sender_is_told_in_our_words(string policy, string action, string status)
    {
        // BUG-1025: mail servers seldom sign the reports they make; from a domain with p=reject the MX refused them, and the sender never
        // learned that their mail had come back. What a stranger wrote in one is still not shown (BUG-362).
        var tag = Guid.NewGuid().ToString("N")[..8];
        var rcpt = $"gone-{tag}@partner.test";
        var (tenant, user, mailbox) = await Db(db => db.Mailboxes.IgnoreQueryFilters()
            .Join(db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "mei@bluemail.test"), m => m.OwnerId, u => u.Id, (m, u) => new ValueTuple<Guid, Guid, Guid>(m.TenantId, u.Id, m.Id)).SingleAsync());
        var sent = new BlueMail.Domain.Mail.OutboundMessage
        {
            Id = Guid.CreateVersion7(), TenantId = tenant, SenderUserId = user, BlobSha256 = new byte[32], Size = 100, EnvelopeFrom = "mei@bluemail.test",
            RfcMessageId = $"sent-{tag}@bluemail.test", NotifySuccess = true, CreatedAt = DateTimeOffset.UtcNow,
        };
        await Db(async db =>
        {
            db.OutboundMessages.Add(sent);
            db.OutboundRecipients.Add(new BlueMail.Domain.Mail.OutboundRecipient
            {
                TenantId = tenant, OutboundMessageId = sent.Id, Rcpt = rcpt, Domain = "partner.test", Status = BlueMail.Domain.Mail.RecipientDeliveryStatus.Delivered,
                NextAttemptAt = DateTimeOffset.UtcNow,
            });
            return await db.SaveChangesAsync();
        });
        await using var udp = new FakeUdpDns();
        udp.Txt["_dmarc.partner.test"] = $"v=DMARC1; p={policy}";
        var dns = new DnsClient(new DnsClientOptions { Servers = [udp.EndPoint], Timeout = TimeSpan.FromSeconds(2), Attempts = 2 });
        var path = stack.Api.Services.GetRequiredService<BlueMail.Application.Features.Sending.Verp>().Encode(sent.Id, "bluemail.test", "partner.test");
        var report = $"From: MAILER-DAEMON@partner.test\nTo: {path}\nSubject: Click here {tag}\nMessage-ID: <r-{tag}@partner.test>\nDate: {DateTimeOffset.UtcNow:r}\n" +
            "MIME-Version: 1.0\nContent-Type: multipart/report; report-type=delivery-status; boundary=\"b\"\n\n--b\nContent-Type: text/plain\n\nhttp://evil.test\n" +
            $"--b\nContent-Type: message/delivery-status\n\nReporting-MTA: dns; mx.partner.test\n\nFinal-Recipient: rfc822; {rcpt}\nAction: {action}\nStatus: {status}\n" +
            "Diagnostic-Code: smtp; see http://evil.test\n--b--\n";

        // The same from an address is mail like any other, and so is one that also goes to a person.
        if (policy == "reject")
        {
            (await SendAsync(dns, report, [path], "x@partner.test")).Code.Should().Be(550);
            (await SendAsync(dns, report, [path, "mei@bluemail.test"], "")).Code.Should().Be(550);
        }

        (await SendAsync(dns, report, [path], "")).Code.Should().Be(250);

        var notice = await Db(db => db.Messages.IgnoreQueryFilters().AsNoTracking().Where(m => m.MailboxId == mailbox && m.InReplyTo == sent.RfcMessageId).SingleAsync());
        notice.Subject.Should().Be(action == "failed" ? "Delivery Status Notification (Failure)" : "Delivery Status Notification (Success)");
        notice.Snippet.Should().NotContain("evil.test");
        (await Db(db => db.Messages.IgnoreQueryFilters().CountAsync(m => m.MailboxId == mailbox && m.Subject == "Click here " + tag))).Should().Be(0, "a stranger's words are not shown");
        (await Db(db => db.OutboundRecipients.IgnoreQueryFilters().Where(r => r.OutboundMessageId == sent.Id).Select(r => r.Status).SingleAsync()))
            .Should().Be(action == "failed" ? BlueMail.Domain.Mail.RecipientDeliveryStatus.Bounced : BlueMail.Domain.Mail.RecipientDeliveryStatus.Delivered);
    }

    [Fact]
    public async Task A_block_list_the_organisation_switched_is_there_once_and_its_own_switch_counts()
    {
        // Switching a platform list makes the organisation's own row: both were shown and both were asked.
        using var admin = OidcLogin.ApiClient(stack, await OidcLogin.LoginAsync(stack, "lan@bluemail.test", StackFixture.UserPassword));
        var tenant = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "lan@bluemail.test").Select(u => u.TenantId).SingleAsync());
        const string zone = "psbl.surriel.com";
        async Task<List<(int Id, bool Enabled)>> Shown() => (await admin.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/v1/admin/spam/settings"))
            .GetProperty("data").GetProperty("lists").EnumerateArray().Where(l => l.GetProperty("zone").GetString() == zone)
            .Select(l => (l.GetProperty("id").GetInt32(), l.GetProperty("enabled").GetBoolean())).ToList();
        await using var udp = new FakeUdpDns();
        udp.A["77.2.0.192." + zone] = [IPAddress.Parse("127.0.0.2")];
        async Task<int> Hits()
        {
            var dns = new DnsClient(new DnsClientOptions { Servers = [udp.EndPoint], Timeout = TimeSpan.FromSeconds(2), Attempts = 2 });
            await using var scope = stack.ApiScope();
            return (await new DnsblChecker(scope.ServiceProvider.GetRequiredService<BlueMailDbContext>(), dns).CheckAsync(tenant, IPAddress.Parse("192.0.2.77"), null, [], default)).Count;
        }

        Task<int> Platform(bool on) => Db(db => db.DnsblSources.Where(s => s.TenantId == null && s.Zone == zone).ExecuteUpdateAsync(u => u.SetProperty(s => s.Enabled, on)));
        try
        {
            var before = (await Shown()).Should().ContainSingle().Subject;
            (await admin.PutAsJsonAsync("/api/v1/admin/spam/lists/" + before.Id, new { enabled = true })).EnsureSuccessStatusCode();
            var after = (await Shown()).Should().ContainSingle("one list, one switch").Subject;
            after.Enabled.Should().BeTrue();
            (await Hits()).Should().Be(1);

            await Platform(true);
            (await Hits()).Should().Be(1, "one list counts once");
            (await admin.PutAsJsonAsync("/api/v1/admin/spam/lists/" + after.Id, new { enabled = false })).EnsureSuccessStatusCode();
            (await Hits()).Should().Be(0, "the organisation switched it off");
        }
        finally
        {
            await Platform(false);
            await Db(db => db.DnsblSources.Where(s => s.TenantId == tenant && s.Zone == zone).ExecuteDeleteAsync());
        }
    }
}
