using System.Net;
using System.Net.Http.Headers;
using System.Text;
using BlueMail.Application.Features.BlueId;
using BlueMail.Domain.Identity;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Persistence;
using BlueMail.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BlueMail.IntegrationTests;

/// <summary>docs/13 B1: BlueMail's copy of each served tenant's directory follows BlueID (contract 1.19 sections 3.4, 8.5).</summary>
[Collection(StackCollection.Name)]
public sealed class BlueIdDirectorySyncTests(StackFixture stack)
{
    private async Task<DirectorySyncResult> SyncAsync(string tid)
    {
        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<BlueIdDirectorySync>().SyncTenantAsync(tid, "Công ty Đồng Bộ", default);
    }

    private async Task<T> Db<T>(Func<BlueMailDbContext, Task<T>> read)
    {
        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        return await read(scope.ServiceProvider.GetRequiredService<BlueMailDbContext>());
    }

    private static FakeBlueId.DirectoryUser Person(string tid, string local, string domain, string[] licences, string status = "ACTIVE", string[]? aliases = null) =>
        new(Guid.NewGuid().ToString(), tid, $"{local}@{domain}", local, licences, status, aliases?.Select(a => $"{a}@{domain}").ToArray());

    [Fact]
    public async Task People_licences_status_aliases_and_domains_follow_the_directory()
    {
        var tid = Guid.NewGuid().ToString();
        var domain = $"s{Guid.NewGuid():N}"[..12] + ".bid.test";
        stack.BlueId.ServeTenant(tid, "Công ty Đồng Bộ", domain);
        var lan = Person(tid, "lan", domain, ["mail.standard"], aliases: ["lan.nguyen"]);
        var hoa = Person(tid, "hoa", domain, []);
        var dung = Person(tid, "dung", domain, ["mail.standard"]);
        var ex = Person(tid, "ex", domain, ["mail.standard"]);
        foreach (var p in new[] { lan, hoa, dung, ex })
        {
            stack.BlueId.PutUser(p);
        }

        // The tenant is listed for BlueMail (internal/v1/tenants), and a first round brings everyone over.
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            (await scope.ServiceProvider.GetRequiredService<BlueIdDirectorySync>().ListTenantsAsync(default)).Should().Contain(t => t.Tid == tid);
        }

        var first = await SyncAsync(tid);
        first.Should().Match<DirectorySyncResult>(r => r.People == 4 && r.FullResync);
        var tenantId = BlueIdKeys.Of(tid);
        (await Db(db => db.Tenants.IgnoreQueryFilters().Where(t => t.Id == tenantId).Select(t => t.Name).SingleAsync())).Should().Be("Công ty Đồng Bộ");
        (await Db(db => db.Domains.IgnoreQueryFilters().AnyAsync(d => d.TenantId == tenantId && d.Domain == domain && d.VerifiedAt != null && d.DeletedAt == null)))
            .Should().BeTrue("BlueID verified the domain");
        Task<int> Boxes(FakeBlueId.DirectoryUser p, bool locked) => Db(db =>
            db.Mailboxes.IgnoreQueryFilters().CountAsync(m => m.OwnerId == BlueIdKeys.Of(p.Sub) && (m.LockedAt != null) == locked));
        (await Boxes(lan, locked: false)).Should().Be(1);
        (await Boxes(hoa, locked: false)).Should().Be(0, "no mail licence, no mailbox");
        (await Db(db => db.UserAliases.IgnoreQueryFilters().Where(a => a.UserId == BlueIdKeys.Of(lan.Sub) && a.DeletedAt == null).Select(a => a.Email).ToListAsync()))
            .Should().Equal($"lan.nguyen@{domain}");

        // Changes at BlueID: a licence given and one taken, a person disabled, one deleted, an alias dropped.
        var dungStamp = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == BlueIdKeys.Of(dung.Sub)).Select(u => u.SecurityStamp).SingleAsync());
        stack.BlueId.PutUser(hoa with { Licenses = ["mail.standard"] });
        stack.BlueId.PutUser(lan with { Licenses = [], Aliases = [] });
        stack.BlueId.PutUser(dung with { Status = "DISABLED" });
        stack.BlueId.RemoveUser(tid, ex.Sub);
        var second = await SyncAsync(tid);
        second.Should().Match<DirectorySyncResult>(r => r.People == 3 && r.Removed == 1 && !r.FullResync, "only what changed since the last round");
        (await Boxes(hoa, locked: false)).Should().Be(1);
        (await Boxes(lan, locked: true)).Should().Be(1, "the licence went; the mail stays, locked");
        (await Db(db => db.UserAliases.IgnoreQueryFilters().CountAsync(a => a.UserId == BlueIdKeys.Of(lan.Sub) && a.DeletedAt == null))).Should().Be(0);
        var dungRow = await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == BlueIdKeys.Of(dung.Sub)));
        dungRow.Status.Should().Be(UserStatus.Suspended);
        dungRow.SecurityStamp.Should().NotBe(dungStamp, "open IMAP/SMTP connections end");
        (await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == BlueIdKeys.Of(ex.Sub)).Select(u => u.Status).SingleAsync())).Should().Be(UserStatus.Suspended);

        // Nothing new: nothing changes.
        (await SyncAsync(tid)).Should().Match<DirectorySyncResult>(r => r.People == 0 && r.Removed == 0);

        // A delta token BlueID forgot (410): everything again, same result.
        stack.BlueId.ExpireDeltaTokens = true;
        try
        {
            var again = await SyncAsync(tid);
            again.FullResync.Should().BeTrue();
            (await Boxes(lan, locked: true)).Should().Be(1);
            (await Boxes(hoa, locked: false)).Should().Be(1);
        }
        finally
        {
            stack.BlueId.ExpireDeltaTokens = false;
        }
    }

    [Fact]
    public async Task A_live_mail_subscription_brings_the_tenant_over_and_unserved_tenants_get_no_token()
    {
        var tid = Guid.NewGuid().ToString();
        using (var c = stack.BlueIdApi.CreateClient())
        {
            using var body = new StringContent(stack.BlueId.Set("tenant.subscription_changed", "tenant", tid, tid,
                new { sku = "mail.standard", live = true, seats = 10, validFrom = "2026-11-30T00:00:00Z", validTo = (string?)null, trial = false }), Encoding.ASCII);
            body.Headers.ContentType = new MediaTypeHeaderValue("application/secevent+jwt");
            (await c.PostAsync("/blueid/events", body)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        }

        (await Db(db => db.Tenants.IgnoreQueryFilters().AnyAsync(t => t.Id == BlueIdKeys.Of(tid)))).Should().BeTrue("made at once; its directory follows in a job");

        // BlueID refuses a directory token for a tenant BlueMail does not serve (contract 3.4: unauthorized_client).
        var act = () => SyncAsync(Guid.NewGuid().ToString());
        (await act.Should().ThrowAsync<HttpRequestException>()).Which.Message.Should().Contain("unauthorized_client");
    }
}
