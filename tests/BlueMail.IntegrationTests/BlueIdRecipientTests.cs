using System.Net;
using System.Net.Http.Headers;
using System.Text;
using BlueMail.Domain.Tenants;
using BlueMail.Infrastructure.Persistence;
using BlueMail.IntegrationTests.Infrastructure;
using BlueMail.MailStore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BlueMail.IntegrationTests;

/// <summary>docs/13 B4: the MX finds recipients BlueMail's copy does not know at BlueID, and locked mailboxes receive nothing.</summary>
[Collection(StackCollection.Name)]
public sealed class BlueIdRecipientTests(StackFixture stack)
{
    private async Task Push(string set)
    {
        using var c = stack.BlueIdApi.CreateClient();
        using var body = new StringContent(set, Encoding.ASCII);
        body.Headers.ContentType = new MediaTypeHeaderValue("application/secevent+jwt");
        (await c.PostAsync("/blueid/events", body)).StatusCode.Should().Be(HttpStatusCode.Accepted);
    }

    private async Task<ResolvedRecipient> Resolve(string address)
    {
        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<RecipientResolver>().ResolveAsync(address, 1000, default);
    }

    /// <summary>BlueID down: the token client cannot read its discovery document (what the dev MX logged, BUG-115).</summary>
    private sealed class UnreachableBlueId(IAddressDirectory real, Exception failure) : IAddressDirectory
    {
        public Task<DirectoryAddress?> FindAsync(string address, CancellationToken ct) => Task.FromException<DirectoryAddress?>(failure);

        public Guid TenantKey(string tid) => real.TenantKey(tid);
    }

    [Fact]
    public async Task An_unknown_address_gets_a_temporary_failure_while_blueid_cannot_answer()
    {
        var tid = Guid.NewGuid().ToString();
        var domain = $"u{Guid.NewGuid():N}"[..12] + ".bid.test";
        await Push(stack.BlueId.Set("tenant.domain_verified", "tenant", tid, tid, new { domain }));
        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        var real = scope.ServiceProvider.GetRequiredService<IAddressDirectory>();
        foreach (var failure in new Exception[]
                 {
                     new InvalidOperationException("IDX20803: Unable to obtain configuration from: 'https://id.example/.well-known/openid-configuration'."),
                     new HttpRequestException("connection refused"), new TaskCanceledException("timeout"), new IOException("reset"),
                 })
        {
            var resolver = new RecipientResolver(scope.ServiceProvider.GetRequiredService<BlueMailDbContext>(), new UnreachableBlueId(real, failure));
            (await resolver.ResolveAsync("nobody-yet@" + domain, 1000, default)).Status.Should().Be(RecipientStatus.NotYetProvisioned, failure.GetType().Name);
        }

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var stopping = new RecipientResolver(scope.ServiceProvider.GetRequiredService<BlueMailDbContext>(),
            new UnreachableBlueId(real, new OperationCanceledException(cancelled.Token)));
        await FluentActions.Awaiting(() => stopping.ResolveAsync("nobody-yet@" + domain, 1000, cancelled.Token)).Should().ThrowAsync<OperationCanceledException>(
            "the caller's own cancellation still ends the lookup");
    }

    [Fact]
    public async Task Aliases_and_unprovisioned_people_come_from_blueid_and_locked_mailboxes_refuse()
    {
        var tid = Guid.NewGuid().ToString();
        var domain = $"r{Guid.NewGuid():N}"[..12] + ".bid.test";
        await Push(stack.BlueId.Set("tenant.domain_verified", "tenant", tid, tid, new { domain }));

        var lan = new FakeBlueId.Person(Guid.NewGuid().ToString(), tid, "lan@" + domain, [], ["mail.standard"]);
        using (var api = stack.BlueIdClient(stack.BlueId.UserToken(lan.Sub, lan.Tid, lan.Email)))
        {
            (await api.GetAsync("/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        (await Resolve(lan.Email)).Status.Should().Be(RecipientStatus.Ok);

        // An alias added at BlueID goes to the primary mailbox; the answer is kept for a minute.
        stack.BlueId.AddAddress("lan.nguyen@" + domain, lan);
        var before = stack.BlueId.AddressLookups;
        var alias = await Resolve("lan.nguyen@" + domain);
        alias.Status.Should().Be(RecipientStatus.Ok);
        alias.Address.Should().Be("lan.nguyen@" + domain);
        (await Resolve("lan.nguyen@" + domain)).Status.Should().Be(RecipientStatus.Ok);
        (stack.BlueId.AddressLookups - before).Should().Be(1);

        // Turned off at BlueID with a mailbox here: mail still arrives, at the primary address and at an alias (docs/00 D41).
        var lanId = BlueMail.Infrastructure.Configuration.BlueIdKeys.Of(lan.Sub);
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().Users.IgnoreQueryFilters().Where(u => u.Id == lanId)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, Domain.Identity.UserStatus.Suspended));
        }

        stack.BlueId.AddAddress("lan.off@" + domain, lan, status: "disabled");
        (await Resolve(lan.Email)).Status.Should().Be(RecipientStatus.Ok);
        (await Resolve("lan.off@" + domain)).Status.Should().Be(RecipientStatus.Ok);
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().Users.IgnoreQueryFilters().Where(u => u.Id == lanId)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, Domain.Identity.UserStatus.Active));
        }

        // A person BlueID knows but who has no mailbox here yet: the sender retries.
        var minh = new FakeBlueId.Person(Guid.NewGuid().ToString(), tid, "minh@" + domain, [], ["mail.standard"]);
        stack.BlueId.AddAddress(minh.Email, minh);
        (await Resolve(minh.Email)).Status.Should().Be(RecipientStatus.NotYetProvisioned);
        var gone = new FakeBlueId.Person(Guid.NewGuid().ToString(), tid, "gone@" + domain, [], []);
        stack.BlueId.AddAddress(gone.Email, gone, status: "disabled");
        (await Resolve(gone.Email)).Status.Should().Be(RecipientStatus.MailboxDisabled);
        (await Resolve("nobody@" + domain)).Status.Should().Be(RecipientStatus.Unknown);

        // A group Lan is in.
        var group = Guid.NewGuid();
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            var tenantId = BlueMail.Infrastructure.Configuration.BlueIdKeys.Of(tid);
            db.Groups.Add(new Domain.Identity.Group { Id = group, TenantId = tenantId, Email = "nhom@" + domain, Name = "Nhóm" });
            db.GroupMembers.Add(new Domain.Identity.GroupMember { TenantId = tenantId, GroupId = group, UserId = BlueMail.Infrastructure.Configuration.BlueIdKeys.Of(lan.Sub) });
            await db.SaveChangesAsync();
        }

        (await Resolve("nhom@" + domain)).MailboxIds.Should().HaveCount(1);

        // The mail licence goes: the mailbox keeps its mail and receives nothing new, not through a group either.
        await Push(stack.BlueId.Set("user.license_changed", "user", lan.Sub, tid, new { added = Array.Empty<string>(), removed = new[] { "mail.standard" } }));
        (await Resolve(lan.Email)).Status.Should().Be(RecipientStatus.MailboxDisabled);
        var locked = await Resolve("nhom@" + domain);
        locked.MailboxIds.Should().BeEmpty("a locked mailbox receives nothing (docs/13 3.4)");
        locked.ExternalMembers.Should().BeEmpty("every mailbox of the domain is here");
    }

    [Fact]
    public async Task On_an_internal_relay_domain_only_mailboxes_here_receive_and_everyone_else_goes_out()
    {
        var tid = Guid.NewGuid().ToString();
        var domain = $"x{Guid.NewGuid():N}"[..12] + ".bid.test";
        await Push(stack.BlueId.Set("tenant.domain_verified", "tenant", tid, tid, new { domain }));
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().Domains.IgnoreQueryFilters().Where(d => d.Domain == domain)
                .ExecuteUpdateAsync(d => d.SetProperty(x => x.MailRouting, DomainMailRouting.InternalRelay));
        }

        var lan = new FakeBlueId.Person(Guid.NewGuid().ToString(), tid, "lan@" + domain, [], ["mail.standard"]);
        using (var api = stack.BlueIdClient(stack.BlueId.UserToken(lan.Sub, lan.Tid, lan.Email)))
        {
            (await api.GetAsync("/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        (await Resolve(lan.Email)).Status.Should().Be(RecipientStatus.Ok);
        stack.BlueId.AddAddress("lan.nguyen@" + domain, lan);
        (await Resolve("lan.nguyen@" + domain)).Status.Should().Be(RecipientStatus.Ok, "an alias of a mailbox here");

        // A person whose mailbox is at the other mail system (no mailbox here, enabled or not) and an unknown address go out.
        var minh = new FakeBlueId.Person(Guid.NewGuid().ToString(), tid, "minh@" + domain, [], []);
        stack.BlueId.AddAddress(minh.Email, minh);
        (await Resolve(minh.Email)).Status.Should().Be(RecipientStatus.NotOurDomain);
        var gone = new FakeBlueId.Person(Guid.NewGuid().ToString(), tid, "gone@" + domain, [], []);
        stack.BlueId.AddAddress(gone.Email, gone, status: "disabled");
        (await Resolve(gone.Email)).Status.Should().Be(RecipientStatus.NotOurDomain);
        (await Resolve("nobody@" + domain)).Status.Should().Be(RecipientStatus.NotOurDomain);

        // BUG-740: a group reaches its members at the other system too, and someone who lost the mail licence here is one of them.
        var hoa = new FakeBlueId.Person(Guid.NewGuid().ToString(), tid, "hoa@" + domain, [], []);
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            var tenantId = BlueMail.Infrastructure.Configuration.BlueIdKeys.Of(tid);
            var group = Guid.NewGuid();
            var hoaId = BlueMail.Infrastructure.Configuration.BlueIdKeys.Of(hoa.Sub);
            db.Users.Add(new Domain.Identity.User { Id = hoaId, TenantId = tenantId, PrimaryEmail = hoa.Email, DisplayName = "Hoa" });
            db.Groups.Add(new Domain.Identity.Group { Id = group, TenantId = tenantId, Email = "nhom@" + domain, Name = "Nhóm" });
            db.GroupMembers.Add(new Domain.Identity.GroupMember { TenantId = tenantId, GroupId = group, UserId = BlueMail.Infrastructure.Configuration.BlueIdKeys.Of(lan.Sub) });
            db.GroupMembers.Add(new Domain.Identity.GroupMember { TenantId = tenantId, GroupId = group, UserId = hoaId });
            await db.SaveChangesAsync();
        }

        var both = await Resolve("nhom@" + domain);
        both.MailboxIds.Should().HaveCount(1);
        both.ExternalMembers.Should().Equal(hoa.Email);
        await Push(stack.BlueId.Set("user.license_changed", "user", lan.Sub, tid, new { added = Array.Empty<string>(), removed = new[] { "mail.standard" } }));
        (await Resolve(lan.Email)).Status.Should().Be(RecipientStatus.NotOurDomain);
        (await Resolve("lan.nguyen@" + domain)).Status.Should().Be(RecipientStatus.NotOurDomain);
        var moved = await Resolve("nhom@" + domain);
        moved.MailboxIds.Should().BeEmpty();
        moved.ExternalMembers.Should().BeEquivalentTo(hoa.Email, lan.Email);
    }

    [Fact]
    public async Task Somebody_only_blueid_knows_yet_comes_before_the_domains_catch_all()
    {
        // The first mail to a new colleague was put in the catch-all's mailbox: another person read it, and it never reached them.
        var tid = Guid.NewGuid().ToString();
        var domain = $"c{Guid.NewGuid():N}"[..12] + ".bid.test";
        await Push(stack.BlueId.Set("tenant.domain_verified", "tenant", tid, tid, new { domain }));
        var lan = new FakeBlueId.Person(Guid.NewGuid().ToString(), tid, "lan@" + domain, [], ["mail.standard"]);
        using (var api = stack.BlueIdClient(stack.BlueId.UserToken(lan.Sub, lan.Tid, lan.Email)))
        {
            (await api.GetAsync("/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        await db.Domains.IgnoreQueryFilters().Where(d => d.Domain == domain).ExecuteUpdateAsync(d => d.SetProperty(x => x.CatchAllTarget, lan.Email));

        var minh = new FakeBlueId.Person(Guid.NewGuid().ToString(), tid, "minh@" + domain, [], ["mail.standard"]);
        stack.BlueId.AddAddress(minh.Email, minh);
        (await Resolve(minh.Email)).Status.Should().Be(RecipientStatus.NotYetProvisioned, "the sender retries until the mailbox is there");
        (await Resolve("minh+news@" + domain)).Status.Should().Be(RecipientStatus.NotYetProvisioned);
        (await Resolve("nobody@" + domain)).Should().Match<ResolvedRecipient>(r => r.Status == RecipientStatus.Ok && r.Kind == "catch-all" && r.Address == "nobody@" + domain);

        // Nobody can say whose it is: later, not to the catch-all.
        var down = new RecipientResolver(db, new UnreachableBlueId(scope.ServiceProvider.GetRequiredService<IAddressDirectory>(), new HttpRequestException("connection refused")));
        (await down.ResolveAsync("somebody@" + domain, 1000, default)).Status.Should().Be(RecipientStatus.NotYetProvisioned);
    }
}
