using System.Net;
using System.Net.Http.Headers;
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
            (await r.Content.ReadAsStringAsync()).Should().Contain("mailbox_locked");
        }

        // It comes back: the same mailbox, unlocked.
        (await Push(stack.BlueId.Set("user.license_changed", "user", sub, tid, grant))).Should().Be(HttpStatusCode.Accepted);
        (await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == id).Select(m => new { m.Id, m.LockedAt }).SingleAsync()))
            .Should().BeEquivalentTo(new { box.Id, LockedAt = (DateTimeOffset?)null });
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
        var (_, tid, _) = await KnownPersonAsync(licensed: true);
        var tenantId = BlueIdKeys.Of(tid);
        (await Push(stack.BlueId.Set("tenant.suspended", "tenant", tid, tid, new { reason = "admin_action" }))).Should().Be(HttpStatusCode.Accepted);
        (await Db(db => db.Tenants.IgnoreQueryFilters().Where(t => t.Id == tenantId).Select(t => t.Status).SingleAsync())).Should().Be(TenantStatus.Suspended);
        (await Push(stack.BlueId.Set("tenant.resumed", "tenant", tid, tid, new { }))).Should().Be(HttpStatusCode.Accepted);
        (await Db(db => db.Tenants.IgnoreQueryFilters().Where(t => t.Id == tenantId).Select(t => t.Status).SingleAsync())).Should().Be(TenantStatus.Active);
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
