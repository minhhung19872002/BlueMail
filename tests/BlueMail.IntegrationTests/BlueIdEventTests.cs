using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BlueMail.Domain.Mail;
using BlueMail.Domain.Tenants;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Persistence;
using BlueMail.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BlueMail.IntegrationTests;

/// <summary>docs/13 B2: BlueID's security events (contract 1.18 section 7) keep BlueMail's mail side in step.</summary>
[Collection(StackCollection.Name)]
public sealed class BlueIdEventTests(StackFixture stack)
{
    private async Task<HttpStatusCode> Push(string set)
    {
        using var c = stack.BlueIdApi.CreateClient();
        using var body = new StringContent(set, Encoding.ASCII);
        body.Headers.ContentType = new MediaTypeHeaderValue("application/secevent+jwt");
        return (await c.PostAsync("/blueid/events", body)).StatusCode;
    }

    private async Task<T> Db<T>(Func<BlueMailDbContext, Task<T>> read)
    {
        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        return await read(scope.ServiceProvider.GetRequiredService<BlueMailDbContext>());
    }

    /// <summary>A person who signed in once without a mail licence: in the copy, no mailbox.</summary>
    private async Task<(string Sub, string Tid, string Email)> KnownPersonAsync(bool licensed)
    {
        var sub = Guid.NewGuid().ToString();
        var tid = Guid.NewGuid().ToString();
        var email = $"ev-{sub[..6]}@acme-bid.test";
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(sub, tid, email, licenses: licensed ? ["mail.standard"] : []));
        (await api.GetAsync("/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);
        return (sub, tid, email);
    }

    [Fact]
    public async Task A_mail_licence_creates_the_mailbox_and_taking_it_away_locks_it_idempotently()
    {
        var (sub, tid, email) = await KnownPersonAsync(licensed: false);
        var id = Guid.Parse(sub);
        (await Db(db => db.Mailboxes.IgnoreQueryFilters().CountAsync(m => m.OwnerId == id))).Should().Be(0);

        var grant = new { added = new[] { "mail.standard" }, removed = Array.Empty<string>() };
        (await Push(stack.BlueId.Set("user.license_changed", "user", sub, tid, grant))).Should().Be(HttpStatusCode.Accepted);
        (await Push(stack.BlueId.Set("user.license_changed", "user", sub, tid, grant))).Should().Be(HttpStatusCode.Accepted, "a second delivery is fine");
        (await Db(db => db.Mailboxes.IgnoreQueryFilters().CountAsync(m => m.OwnerId == id && m.LockedAt == null))).Should().Be(1);
        (await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == id).Select(m => m.QuotaBytes).SingleAsync()))
            .Should().Be(Mailbox.DefaultQuotaBytes, "a mailbox from BlueID has the default quota, not none (docs/00 D38)");

        // The licence goes: the mailbox is locked even for a token that still says mail.standard.
        var take = new { added = Array.Empty<string>(), removed = new[] { "mail.standard" } };
        (await Push(stack.BlueId.Set("user.license_changed", "user", sub, tid, take))).Should().Be(HttpStatusCode.Accepted);
        (await Push(stack.BlueId.Set("user.license_changed", "user", sub, tid, take))).Should().Be(HttpStatusCode.Accepted);
        var box = await Db(db => db.Mailboxes.IgnoreQueryFilters().SingleAsync(m => m.OwnerId == id));
        box.LockedAt.Should().NotBeNull();
        box.LockReason.Should().Be("license_removed");
        using (var api = stack.BlueIdClient(stack.BlueId.UserToken(sub, tid, email)))
        {
            var r = await api.GetAsync("/api/v1/mail/labels");
            r.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            var problem = await r.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
            problem.GetProperty("code").GetString().Should().Be("mailbox_locked");
            problem.GetProperty("title").GetString().Should().StartWith("Hộp thư", "in the person's language");
        }

        // It comes back: the same mailbox, unlocked.
        (await Push(stack.BlueId.Set("user.license_changed", "user", sub, tid, grant))).Should().Be(HttpStatusCode.Accepted);
        (await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == id).Select(m => new { m.Id, m.LockedAt }).SingleAsync()))
            .Should().BeEquivalentTo(new { box.Id, LockedAt = (DateTimeOffset?)null });

        // BUG-512: only the lock of a missing licence. A late event opened the mailbox of a person erased for good.
        await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == id)
            .ExecuteUpdateAsync(m => m.SetProperty(x => x.LockedAt, DateTimeOffset.UtcNow).SetProperty(x => x.LockReason, "erased")));
        (await Push(stack.BlueId.Set("user.license_changed", "user", sub, tid, grant))).Should().Be(HttpStatusCode.Accepted);
        (await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == id).Select(m => m.LockReason).SingleAsync())).Should().Be("erased");
    }

    [Fact]
    public async Task A_licence_event_is_settled_by_the_directory_a_second_mail_licence_and_an_unknown_person_included()
    {
        // The event says only what changed (contract 7.2): the directory sync it queues decides what the person holds now.
        var tid = Guid.NewGuid().ToString();
        var tenantId = Guid.Parse(tid);
        stack.BlueId.ServeTenant(tid, "Lic", "lic-bid.test");
        await stack.SyncBlueIdTenantAsync(tenantId);

        var kept = Guid.NewGuid().ToString();
        stack.BlueId.PutUser(new FakeBlueId.DirectoryUser(kept, tid, $"k-{kept[..6]}@lic-bid.test", "Kept", ["mail.standard", "mail.premium"]));
        await stack.SyncBlueIdTenantAsync(tenantId);
        var keptId = Guid.Parse(kept);
        stack.BlueId.PutUser(new FakeBlueId.DirectoryUser(kept, tid, $"k-{kept[..6]}@lic-bid.test", "Kept", ["mail.premium"]));
        (await Push(stack.BlueId.Set("user.license_changed", "user", kept, tid, new { added = Array.Empty<string>(), removed = new[] { "mail.standard" } })))
            .Should().Be(HttpStatusCode.Accepted);

        // Someone BlueMail has not seen yet gets a licence: no sign-in needed for the mailbox to exist.
        var fresh = Guid.NewGuid().ToString();
        stack.BlueId.PutUser(new FakeBlueId.DirectoryUser(fresh, tid, $"f-{fresh[..6]}@lic-bid.test", "Fresh", ["mail.standard"]));
        (await Push(stack.BlueId.Set("user.license_changed", "user", fresh, tid, new { added = new[] { "mail.standard" }, removed = Array.Empty<string>() })))
            .Should().Be(HttpStatusCode.Accepted);
        var freshId = Guid.Parse(fresh);

        var until = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < until && await Db(db => db.Mailboxes.IgnoreQueryFilters()
                   .CountAsync(m => (m.OwnerId == freshId || m.OwnerId == keptId) && m.LockedAt == null)) < 2)
        {
            await Task.Delay(200);
        }

        (await Db(db => db.Mailboxes.IgnoreQueryFilters().CountAsync(m => m.OwnerId == keptId && m.LockedAt == null))).Should().Be(1, "mail.premium is still held");
        (await Db(db => db.Mailboxes.IgnoreQueryFilters().CountAsync(m => m.OwnerId == freshId && m.LockedAt == null))).Should().Be(1, "the directory brought the person");
    }

    [Fact]
    public async Task Disabling_a_person_refuses_their_tokens_at_once()
    {
        var (sub, tid, email) = await KnownPersonAsync(licensed: true);
        var token = stack.BlueId.UserToken(sub, tid, email);
        using var api = stack.BlueIdClient(token);
        (await api.GetAsync("/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);

        (await Push(stack.BlueId.Set("user.disabled", "user", sub, tid, new { reason = "admin_action" }, toe: DateTimeOffset.UtcNow.AddSeconds(5))))
            .Should().Be(HttpStatusCode.Accepted);
        var refused = await api.GetAsync("/api/v1/me");
        refused.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        refused.Headers.WwwAuthenticate.ToString().Should().Contain("insufficient_claims");
    }

    [Fact]
    public async Task Verified_domains_receive_mail_and_removed_ones_stop()
    {
        var tid = Guid.NewGuid().ToString();
        var domain = $"d{Guid.NewGuid():N}"[..12] + ".bid.test";
        (await Push(stack.BlueId.Set("tenant.domain_verified", "tenant", tid, tid, new { domain }))).Should().Be(HttpStatusCode.Accepted);
        (await Push(stack.BlueId.Set("tenant.domain_verified", "tenant", tid, tid, new { domain }))).Should().Be(HttpStatusCode.Accepted);
        var tenantId = BlueIdKeys.Of(tid);
        var rows = await Db(db => db.Domains.IgnoreQueryFilters().Where(d => d.Domain == domain && d.DeletedAt == null).ToListAsync());
        rows.Should().ContainSingle().Which.Should().Match<TenantDomain>(d => d.TenantId == tenantId && d.VerifiedAt != null && d.IsPrimary);

        (await Push(stack.BlueId.Set("tenant.domain_removed", "tenant", tid, tid, new { domain }))).Should().Be(HttpStatusCode.Accepted);
        (await Db(db => db.Domains.IgnoreQueryFilters().CountAsync(d => d.Domain == domain && d.DeletedAt == null))).Should().Be(0);
        (await Db(db => db.AuditLogs.CountAsync(a => a.TenantId == tenantId && a.Action == "domain.delete" && a.EntityId == domain)))
            .Should().Be(1, "mail for the whole domain is refused from here on: the trail says since when (BUG-575)");
    }

    [Fact]
    public async Task A_domain_verified_at_blueid_takes_over_an_unproven_claim_of_another_tenant()
    {
        // BUG-402: a tenant administrator could add any free domain without proof, and the claim never ended: the real owner,
        // verified at BlueID, could not get it (the mirror's insert hit the unique index and its whole directory sync failed);
        // a domain added here before BlueID verified it stayed unverified (its mail refused).
        var squatter = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "lan@bluemail.test").Select(u => u.TenantId).SingleAsync());
        var domain = $"q{Guid.NewGuid():N}"[..12] + ".bid.test";
        await Db(async db =>
        {
            db.Domains.Add(new TenantDomain { TenantId = squatter, Domain = domain, VerificationToken = "bm-verify=x" });
            return await db.SaveChangesAsync();
        });
        var tid = Guid.NewGuid().ToString();
        (await Push(stack.BlueId.Set("tenant.domain_verified", "tenant", tid, tid, new { domain }))).Should().Be(HttpStatusCode.Accepted);
        var rows = await Db(db => db.Domains.IgnoreQueryFilters().Where(d => d.Domain == domain && d.DeletedAt == null).ToListAsync());
        rows.Should().ContainSingle().Which.Should().Match<TenantDomain>(d => d.TenantId == BlueIdKeys.Of(tid) && d.VerifiedAt != null);
        (await Db(async db => { var released = (await db.Domains.IgnoreQueryFilters().SingleAsync(d => d.Domain == domain && d.TenantId == squatter)).Id.ToString(); return await db.AuditLogs.AnyAsync(a => a.TenantId == squatter && a.Action == "domain.released" && a.EntityId == released); }))
            .Should().BeTrue("the tenant that lost the claim sees it in its trail (BUG-405)");

        // Added here first, verified at BlueID afterwards: the same row becomes verified.
        var own = $"o{Guid.NewGuid():N}"[..12] + ".bid.test";
        var ownTid = Guid.NewGuid().ToString();
        (await Push(stack.BlueId.Set("tenant.domain_verified", "tenant", ownTid, ownTid, new { domain = $"p{Guid.NewGuid():N}"[..12] + ".bid.test" })))
            .Should().Be(HttpStatusCode.Accepted);
        await Db(async db =>
        {
            db.Domains.Add(new TenantDomain { TenantId = BlueIdKeys.Of(ownTid), Domain = own, VerificationToken = "bm-verify=y" });
            return await db.SaveChangesAsync();
        });
        (await Push(stack.BlueId.Set("tenant.domain_verified", "tenant", ownTid, ownTid, new { domain = own }))).Should().Be(HttpStatusCode.Accepted);
        (await Db(db => db.Domains.IgnoreQueryFilters().Where(d => d.Domain == own && d.DeletedAt == null).Select(d => d.VerifiedAt).SingleAsync()))
            .Should().NotBeNull();
    }

    [Fact]
    public async Task Mail_is_signed_only_for_verified_domains()
    {
        // BUG-403: a domain added without proof got a DKIM key at once (to show its record), and mail was signed with it.
        var tenant = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "lan@bluemail.test").Select(u => u.TenantId).SingleAsync());
        var unproven = $"u{Guid.NewGuid():N}"[..12] + ".bid.test";
        await Db(async db =>
        {
            db.Domains.Add(new TenantDomain { TenantId = tenant, Domain = unproven, VerificationToken = "bm-verify=z" });
            return await db.SaveChangesAsync();
        });
        try
        {
            await using var scope = stack.ApiScope();
            var keys = scope.ServiceProvider.GetRequiredService<BlueMail.Application.Features.Sending.DkimKeyService>();
            (await keys.GetOrCreateAsync(tenant, unproven, default)).Should().NotBeNull("the record to publish exists before the proof");
            (await keys.SigningKeyAsync(tenant, unproven, default)).Should().BeNull();
            var mail = System.Text.Encoding.ASCII.GetBytes($"From: ceo@{unproven}\r\nTo: x@partner.test\r\nSubject: s\r\n\r\nx\r\n");
            var system = scope.ServiceProvider.GetRequiredService<BlueMail.Application.Features.Rules.SystemMail>();
            (await system.SignAsync(tenant, unproven, mail, default)).Should().Equal(mail, "no signature for a domain nobody proved");
            using var signed = await keys.SigningKeyAsync(tenant, "bluemail.test", default) is { } k ? k.Rsa : null;
            signed.Should().NotBeNull("a verified domain signs");
        }
        finally
        {
            await Db(async db =>
            {
                await db.DkimKeys.IgnoreQueryFilters().Where(k => db.Domains.IgnoreQueryFilters().Any(d => d.Id == k.DomainId && d.Domain == unproven)).ExecuteDeleteAsync();
                return await db.Domains.IgnoreQueryFilters().Where(d => d.Domain == unproven).ExecuteDeleteAsync();
            });
        }
    }

    [Fact]
    public async Task A_domain_without_mail_at_bluemail_sends_unknown_addresses_on()
    {
        // docs/13 R9, contract 1.21: supportedServices says whether BlueMail holds the domain's mail (docs/00 D39 routing).
        var tid = Guid.NewGuid().ToString();
        var domain = $"r{Guid.NewGuid():N}"[..12] + ".bid.test";
        Task<DomainMailRouting> Routing() => Db(db => db.Domains.IgnoreQueryFilters().Where(d => d.Domain == domain && d.DeletedAt == null).Select(d => d.MailRouting).SingleAsync());

        (await Push(stack.BlueId.Set("tenant.domain_verified", "tenant", tid, tid, new { domain, supportedServices = Array.Empty<string>() }))).Should().Be(HttpStatusCode.Accepted);
        (await Routing()).Should().Be(DomainMailRouting.InternalRelay, "the domain's mail is elsewhere");

        (await Push(stack.BlueId.Set("tenant.domain_updated", "tenant", tid, tid, new { domain, supportedServices = new[] { "email", "chat" } }))).Should().Be(HttpStatusCode.Accepted);
        (await Routing()).Should().Be(DomainMailRouting.Authoritative, "mail was turned on at BlueID; unknown services are ignored");

        // A repeated verification without the field changes nothing; mail turned off sends unknown addresses on again.
        (await Push(stack.BlueId.Set("tenant.domain_verified", "tenant", tid, tid, new { domain }))).Should().Be(HttpStatusCode.Accepted);
        (await Routing()).Should().Be(DomainMailRouting.Authoritative);
        (await Push(stack.BlueId.Set("tenant.domain_updated", "tenant", tid, tid, new { domain, supportedServices = new[] { "chat" } }))).Should().Be(HttpStatusCode.Accepted);
        (await Routing()).Should().Be(DomainMailRouting.InternalRelay);
    }

    [Fact]
    public async Task A_suspended_tenant_is_marked_and_resumed()
    {
        var (sub, tid, email) = await KnownPersonAsync(licensed: true);
        var tenantId = BlueIdKeys.Of(tid);
        var userId = BlueIdKeys.Of(sub);

        // Links that carry their own credential: a published calendar, a large file, a confidential message.
        string feed;
        using (var api = stack.BlueIdClient(stack.BlueId.UserToken(sub, tid, email, licenses: ["mail.standard"])))
        {
            var res = await api.PutAsJsonAsync("/api/v1/calendar/feed", new { detail = "BUSY" });
            res.StatusCode.Should().Be(HttpStatusCode.OK);
            feed = new Uri(JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("data").GetProperty("url").GetString()!).PathAndQuery;
        }

        var fileToken = Guid.NewGuid().ToString("N");
        var readerToken = Guid.NewGuid().ToString("N");
        static string Sha(string s) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(s)));
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            var upload = Guid.NewGuid();
            db.Uploads.Add(new Upload { Id = upload, TenantId = tenantId, UserId = userId, FileName = "plan.pdf", Length = 1, ExpiresAt = DateTimeOffset.UtcNow.AddDays(1) });
            db.LargeAttachments.Add(new LargeAttachment
            {
                TenantId = tenantId, UserId = userId, ObjectKey = $"{tenantId:N}/uploads/{upload:N}", FileName = "plan.pdf", Size = 1, Sha256 = new byte[32],
                TokenHash = Sha(fileToken), ExpiresAt = DateTimeOffset.UtcNow.AddDays(1),
            });
            var c = new ConfidentialMessage
            {
                Id = Guid.NewGuid(), TenantId = tenantId, SenderUserId = userId, RfcMessageId = $"{readerToken}@t", Subject = "Mật", FromAddress = email,
                BlobSha256 = new byte[32], ExpiresAt = DateTimeOffset.UtcNow.AddDays(1),
            };
            db.ConfidentialMessages.Add(c);
            db.ConfidentialRecipients.Add(new ConfidentialRecipient { TenantId = tenantId, ConfidentialMessageId = c.Id, Address = "reader@doitac.test", TokenHash = Sha(readerToken) });
            await db.SaveChangesAsync();
        }

        // Content links and BlueOffice tokens made in a session (2 h / 1 h) are checked against the person, the session and now the tenant.
        await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == userId).ExecuteUpdateAsync(u => u.SetProperty(x => x.SecurityStamp, "stamp-1")));
        var session = Guid.NewGuid();

        async Task<(HttpStatusCode Feed, bool File, HttpStatusCode Confidential, bool Content)> Links()
        {
            using var anon = stack.BlueIdApi.CreateClient();
            await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
            var file = await scope.ServiceProvider.GetRequiredService<BlueMail.Application.Features.Sending.LargeFiles>().OpenAsync(fileToken, default);
            var content = await BlueMail.Application.Features.Mail.SignedContent.StillSignedInAsync(scope.ServiceProvider.GetRequiredService<BlueMailDbContext>(),
                scope.ServiceProvider.GetRequiredService<BlueMail.Application.Features.BlueId.BlueIdMailRevocations>(), tenantId, userId, session, BlueMail.Infrastructure.Security.SignedUrls.StampTag("stamp-1"), default);
            return ((await anon.GetAsync(feed)).StatusCode, file is not null, (await anon.GetAsync($"/api/v1/confidential/{readerToken}")).StatusCode, content);
        }

        (await Links()).Should().Be((HttpStatusCode.OK, true, HttpStatusCode.OK, true));

        (await Push(stack.BlueId.Set("tenant.suspended", "tenant", tid, tid, new { reason = "admin_action" }))).Should().Be(HttpStatusCode.Accepted);
        (await Db(db => db.Tenants.IgnoreQueryFilters().Where(t => t.Id == tenantId).Select(t => t.Status).SingleAsync())).Should().Be(TenantStatus.Suspended);
        (await Links()).Should().Be((HttpStatusCode.NotFound, false, HttpStatusCode.NotFound, false), "a suspended tenant serves nothing, by link either (BUG-245)");
        // Nor to an access token BlueID gave before the suspension (it lives up to 15 minutes): every API, not only the mailbox.
        using (var api = stack.BlueIdClient(stack.BlueId.UserToken(sub, tid, email, licenses: ["mail.standard"])))
        {
            foreach (var path in new[] { "/api/v1/mail/labels", "/api/v1/contacts", "/api/v1/calendar/feed", "/api/v1/me/settings", "/api/v1/tasks" })
            {
                (await api.GetAsync(path)).StatusCode.Should().BeOneOf([HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden], path);
            }
        }

        (await Push(stack.BlueId.Set("tenant.resumed", "tenant", tid, tid, new { }))).Should().Be(HttpStatusCode.Accepted);
        (await Db(db => db.Tenants.IgnoreQueryFilters().Where(t => t.Id == tenantId).Select(t => t.Status).SingleAsync())).Should().Be(TenantStatus.Active);
        (await Links()).Should().Be((HttpStatusCode.OK, true, HttpStatusCode.OK, true), "the links work again");

        // BUG-750: the person's own links to mail end with what refuses them the web; what they gave to others stays.
        async Task Box(DateTimeOffset? locked, bool web) => await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == userId)
            .ExecuteUpdateAsync(m => m.SetProperty(x => x.LockedAt, locked).SetProperty(x => x.WebEnabled, web)));
        await Box(null, web: false);
        (await Links()).Should().Be((HttpStatusCode.OK, true, HttpStatusCode.OK, false), "the web turned off for them");
        await Box(DateTimeOffset.UtcNow, web: true);
        (await Links()).Content.Should().BeFalse("the mail licence taken away");
        await Box(null, web: true);
        (await Links()).Content.Should().BeTrue();
    }

    [Fact]
    public async Task Unsigned_or_foreign_events_are_refused_and_unknown_types_ignored()
    {
        var tid = Guid.NewGuid().ToString();
        var set = stack.BlueId.Set("tenant.domain_verified", "tenant", tid, tid, new { domain = "x.bid.test" });
        (await Push(set[..^4] + "AAAA")).Should().Be(HttpStatusCode.BadRequest, "a broken signature");
        (await Push(stack.BlueId.Set("tenant.domain_verified", "tenant", tid, tid, new { domain = "y.bid.test" }, issuer: "https://evil.test/")))
            .Should().Be(HttpStatusCode.BadRequest, "another issuer");
        (await Push(stack.BlueId.Set("thing.invented", "user", Guid.NewGuid().ToString(), tid, new { }))).Should().Be(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task Handled_events_are_still_known_after_a_restart()
    {
        // BUG-431: kept in memory only, an old signed event was handled once more after every deployment.
        var services = stack.BlueIdApi.Services;
        var store = services.GetRequiredService<BlueID.AspNetCore.IBlueIdEventStore>();
        BlueID.AspNetCore.IBlueIdEventStore Restarted() => (BlueID.AspNetCore.IBlueIdEventStore)ActivatorUtilities.CreateInstance(services, store.GetType());
        var (jti, tenant) = (Guid.NewGuid().ToString(), Guid.NewGuid().ToString());

        await store.MarkAsync(jti, "tenant", tenant, 9007199254740993, default);
        (await Restarted().SeenAsync(jti, default)).Should().BeTrue();
        (await Restarted().SeenAsync(Guid.NewGuid().ToString(), default)).Should().BeFalse();
        (await Restarted().LastSeqAsync("tenant", tenant, default)).Should().Be(9007199254740993);
        (await Restarted().LastSeqAsync("user", tenant, default)).Should().Be(0);

        await Restarted().MarkAsync(Guid.NewGuid().ToString(), "tenant", tenant, 7, default);
        (await Restarted().LastSeqAsync("tenant", tenant, default)).Should().Be(9007199254740993, "the last seq is never lowered");
    }

    [Fact]
    public async Task Tenant_status_answers_blueid_only()
    {
        var (_, tid, email) = await KnownPersonAsync(licensed: true);
        long stored;
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var person = await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == email);
            stored = await AdminCenterTests.PutMailAsync(scope.ServiceProvider, person.TenantId, person.Id);
        }

        using var c = stack.BlueIdApi.CreateClient();
        (await c.GetAsync($"/blueid/tenants/{tid}/status")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", stack.BlueId.StatusToken(tid));
        var r = await c.GetAsync($"/blueid/tenants/{tid}/status");
        var body = await r.Content.ReadAsStringAsync();
        r.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var json = JsonDocument.Parse(body).RootElement;
        json.GetProperty("provisioned").GetBoolean().Should().BeTrue();
        json.GetProperty("activeUsers").GetInt64().Should().Be(1);
        json.GetProperty("storageBytes").GetInt64().Should().Be(stored, "usage is the mail's size (BUG-221)");

        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", stack.BlueId.StatusToken(Guid.NewGuid().ToString()));
        (await c.GetAsync($"/blueid/tenants/{tid}/status")).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "the token is for another tenant");
    }
}
