using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using BlueMail.Application.Features.BlueId;
using BlueMail.Application.Features.Sending;
using BlueMail.Domain.Tenants;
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

        // docs/13 R9: a domain that arrives with its mail elsewhere (supportedServices without "email") sends unknown addresses on (D39);
        // one already here keeps the routing its administrator chose (tenant.domain_updated carries BlueID's later changes).
        var other = $"o{Guid.NewGuid():N}"[..12] + ".bid.test";
        stack.BlueId.ServeTenant(tid, "Công ty Đồng Bộ", domain, other);
        stack.BlueId.SetDomainServices(tid, other, "chat");
        stack.BlueId.SetDomainServices(tid, domain);
        await SyncAsync(tid);
        Task<DomainMailRouting> Routing(string name) => Db(db => db.Domains.IgnoreQueryFilters()
            .Where(d => d.TenantId == tenantId && d.Domain == name && d.DeletedAt == null).Select(d => d.MailRouting).SingleAsync());
        (await Routing(other)).Should().Be(DomainMailRouting.InternalRelay);
        (await Routing(domain)).Should().Be(DomainMailRouting.Authoritative);
        stack.BlueId.ServeTenant(tid, "Công ty Đồng Bộ", domain);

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
    public async Task A_person_who_cannot_be_taken_over_holds_up_nobody_else()
    {
        // BUG-511: the address of a colleague who was renamed goes to a new person. BlueID may list the new one first: the round failed on
        // the address and so did every later one, at the same place, for the whole organisation.
        var tid = Guid.NewGuid().ToString();
        var domain = $"k{Guid.NewGuid():N}"[..12] + ".bid.test";
        stack.BlueId.ServeTenant(tid, "Công ty Đồng Bộ", domain);
        var an = Person(tid, "an", domain, ["mail.standard"]);
        var binh = Person(tid, "binh", domain, ["mail.standard"]);
        stack.BlueId.PutUser(an);
        stack.BlueId.PutUser(binh);
        await SyncAsync(tid);
        Task<string> Address(FakeBlueId.DirectoryUser p) => Db(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == BlueIdKeys.Of(p.Sub)).Select(u => u.PrimaryEmail).SingleAsync());
        Task<string?> Problem() => Db(db => db.BlueIdSyncStates.IgnoreQueryFilters().Where(s => s.Tid == tid).Select(s => s.LastError).SingleAsync());

        // Freed later in the same round: settled in that round.
        stack.BlueId.PutUser(binh with { Email = $"an@{domain}" });
        stack.BlueId.PutUser(an with { Email = $"an.cu@{domain}" });
        await SyncAsync(tid);
        (await Address(binh), await Address(an), await Problem()).Should().Be(($"an@{domain}", $"an.cu@{domain}", null));

        // Never freed: the others go on, the problem is recorded, and the person comes as soon as the address is free.
        var chi = Person(tid, "an", domain, ["mail.standard"]);
        var dung = Person(tid, "dung", domain, ["mail.standard"]);
        stack.BlueId.PutUser(chi);
        stack.BlueId.PutUser(dung);
        await SyncAsync(tid);
        (await Address(dung)).Should().Be($"dung@{domain}");
        (await Problem()).Should().Contain("1 people");
        stack.BlueId.PutUser(binh with { Email = $"binh@{domain}" });
        await SyncAsync(tid);
        (await Address(chi), await Address(binh), await Problem()).Should().Be(($"an@{domain}", $"binh@{domain}", null));
    }

    [Fact]
    public async Task Org_units_come_from_blueid_and_department_holds_follow_a_person_who_moves()
    {
        var tid = Guid.NewGuid().ToString();
        var domain = $"o{Guid.NewGuid():N}"[..12] + ".bid.test";
        stack.BlueId.ServeTenant(tid, "Công ty Phòng Ban", domain);
        var (finance, hanoi, sales) = (Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), Guid.NewGuid().ToString());
        stack.BlueId.PutOrgUnit(tid, finance, null, "Kế toán");
        stack.BlueId.PutOrgUnit(tid, hanoi, finance, "Kế toán Hà Nội");
        stack.BlueId.PutOrgUnit(tid, sales, null, "Kinh doanh");
        var boss = Person(tid, "boss", domain, ["mail.standard"]);
        stack.BlueId.PutUser(boss);
        var lan = Person(tid, "lan", domain, ["mail.standard"]) with { OrgUnitId = hanoi, ManagerId = boss.Sub };
        stack.BlueId.PutUser(lan);
        (await SyncAsync(tid)).OrgUnits.Should().Be(3);

        var tenantId = BlueIdKeys.Of(tid);
        var userId = BlueIdKeys.Of(lan.Sub);
        (await Db(db => db.OrgUnits.IgnoreQueryFilters().Where(o => o.Id == BlueIdKeys.Of(hanoi)).Select(o => new { o.Name, o.ParentId }).SingleAsync()))
            .Should().BeEquivalentTo(new { Name = "Kế toán Hà Nội", ParentId = (Guid?)BlueIdKeys.Of(finance) });
        (await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == userId).Select(u => u.OrgUnitId).SingleAsync())).Should().Be(BlueIdKeys.Of(hanoi));
        (await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == userId).Select(u => u.ManagerSub).SingleAsync())).Should().Be(boss.Sub, "BlueAdmin's leaver steps suggest the manager");

        // A legal hold on the Hanoi office holds Lan's mail; she moves to sales at BlueID and the hold lets go of it.
        var mailbox = await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == userId).Select(m => m.Id).SingleAsync());
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var raw = new BlueMail.Mime.MessageBuilder
            {
                From = new BlueMail.Mime.MailboxAddress(null, "an@doitac.test"), To = [new BlueMail.Mime.MailboxAddress(null, lan.Email)], Subject = "Sổ sách",
                MessageId = Guid.NewGuid().ToString("N") + "@doitac.test", TextBody = "hold " + Guid.NewGuid(),
            }.ToBytes();
            var s = new MemoryStream(raw, writable: false);
            var facts = BlueMail.MailStore.MessageFacts.Extract(BlueMail.Mime.MimeMessage.Parse(s), s);
            s.Position = 0;
            var store = scope.ServiceProvider.GetRequiredService<BlueMail.MailStore.PgMailStore>();
            await store.DeliverAsync(new BlueMail.MailStore.DeliveryRequest(tenantId, s, facts,
                [new BlueMail.MailStore.MailboxDelivery(mailbox, [BlueMail.Domain.Mail.SystemLabels.Inbox])], DateTimeOffset.UtcNow));
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            db.LegalHolds.Add(new BlueMail.Domain.Compliance.LegalHold
            {
                TenantId = tenantId, Name = "Thanh tra", Scope = BlueMail.Domain.Compliance.HoldScope.OrgUnit, OrgUnitId = BlueIdKeys.Of(hanoi),
            });
            await db.SaveChangesAsync();
            await store.RecomputeHoldCountsAsync(tenantId, [mailbox]);
        }

        Task<int> Held() => Db(db => db.Messages.IgnoreQueryFilters().CountAsync(m => m.TenantId == tenantId && m.MailboxId == mailbox && m.LegalHoldCount > 0));
        (await Held()).Should().Be(1);

        // BUG-521: a move whose holds could not be brought in line is not stored, so the next round does both.
        var refusal = "move_" + Guid.NewGuid().ToString("N")[..8];
        await stack.SqlAsync($"""
            CREATE FUNCTION mail.{refusal}() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN RAISE EXCEPTION 'refused'; END $f$;
            CREATE TRIGGER {refusal} BEFORE UPDATE ON mail.messages FOR EACH ROW WHEN (NEW.mailbox_id = '{mailbox}') EXECUTE FUNCTION mail.{refusal}();
            """);
        stack.BlueId.PutUser(lan with { OrgUnitId = sales, ManagerId = null });
        stack.BlueId.RemoveOrgUnit(tid, hanoi);
        try
        {
            await SyncAsync(tid);
            (await Held()).Should().Be(1);
        }
        finally
        {
            await stack.SqlAsync($"DROP TRIGGER {refusal} ON mail.messages; DROP FUNCTION mail.{refusal}();");
        }

        (await SyncAsync(tid)).OrgUnits.Should().Be(2);
        (await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == userId).Select(u => u.OrgUnitId).SingleAsync())).Should().Be(BlueIdKeys.Of(sales));
        (await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == userId).Select(u => u.ManagerSub).SingleAsync())).Should().BeNull();
        (await Held()).Should().Be(0, "the hold is on the Hanoi office, which she left");
        (await Db(db => db.OrgUnits.IgnoreQueryFilters().AnyAsync(o => o.Id == BlueIdKeys.Of(hanoi) && o.DeletedAt != null))).Should().BeTrue();
    }

    [Fact]
    public async Task A_user_updated_event_brings_the_change_without_waiting_for_the_periodic_round()
    {
        var tid = Guid.NewGuid().ToString();
        var domain = $"u{Guid.NewGuid():N}"[..12] + ".bid.test";
        stack.BlueId.ServeTenant(tid, "Công ty Sự Kiện", domain);
        var mai = Person(tid, "mai", domain, ["mail.standard"]);
        stack.BlueId.PutUser(mai);
        await SyncAsync(tid);

        // The event carries only the names of the changed fields (contract 7.2); the directory has the new value.
        stack.BlueId.PutUser(mai with { DisplayName = "Trần Thị Mai", Aliases = [$"mai.tran@{domain}"] });
        using (var c = stack.BlueIdApi.CreateClient())
        {
            using var body = new StringContent(stack.BlueId.Set("user.updated", "user", mai.Sub, tid, new { changed = new[] { "displayName", "addresses" } }),
                Encoding.ASCII);
            body.Headers.ContentType = new MediaTypeHeaderValue("application/secevent+jwt");
            (await c.PostAsync("/blueid/events", body)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        }

        var userId = BlueIdKeys.Of(mai.Sub);
        var deadline = DateTime.UtcNow.AddSeconds(60);
        // The round saves the name first and the aliases after it: wait for both, not only the first (it raced once under load).
        async Task<bool> Done() =>
            await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == userId).Select(u => u.DisplayName).SingleAsync()) == "Trần Thị Mai"
            && (await Db(db => db.UserAliases.IgnoreQueryFilters().Where(a => a.UserId == userId && a.DeletedAt == null).Select(a => a.Email).ToListAsync()))
                .SequenceEqual([$"mai.tran@{domain}"]);
        while (!await Done())
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the event starts a directory round for the tenant (a background job)");
            await Task.Delay(250);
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

    [Fact]
    public async Task Groups_refused_with_401_are_asked_once_more_and_not_for_ever()
    {
        // BUG-432: the round asked again without end, with a new token each time, and no other organisation was synchronised.
        var tid = Guid.NewGuid().ToString();
        stack.BlueId.ServeTenant(tid, "Công ty Từ Chối", $"r{Guid.NewGuid():N}"[..12] + ".bid.test");
        try
        {
            stack.BlueId.RefuseGroups = (tid, 1);
            await SyncAsync(tid); // a token ended early: a new one helps

            stack.BlueId.RefuseGroups = (tid, 200);
            var act = () => SyncAsync(tid);
            (await act.Should().ThrowAsync<HttpRequestException>()).Which.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            stack.BlueId.RefuseGroups.Times.Should().Be(198);
        }
        finally
        {
            stack.BlueId.RefuseGroups = default;
        }
    }

    [Fact]
    public async Task People_a_full_round_no_longer_lists_free_their_address_keep_their_mail_and_come_back()
    {
        // docs/13 R11 (contract 8.5): deleted at BlueID while the delta token had expired, so no @removed ever comes.
        var tid = Guid.NewGuid().ToString();
        var domain = $"a{Guid.NewGuid():N}"[..12] + ".bid.test";
        stack.BlueId.ServeTenant(tid, "Vắng Mặt", domain);
        var old = new FakeBlueId.DirectoryUser(Guid.NewGuid().ToString(), tid, $"thu@{domain}", "Thu", ["mail.standard"]);
        var stays = new FakeBlueId.DirectoryUser(Guid.NewGuid().ToString(), tid, $"son@{domain}", "Sơn", ["mail.standard"]);
        stack.BlueId.PutUser(old);
        stack.BlueId.PutUser(stays);
        await SyncAsync(tid);
        var mailbox = await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == BlueIdKeys.Of(old.Sub)).Select(m => m.Id).SingleAsync());

        stack.BlueId.ForgetUser(tid, old.Sub);
        (await SyncAsync(tid)).Removed.Should().Be(0, "an incremental round only knows what @removed says");
        stack.BlueId.ExpireDeltaTokens = true;
        try
        {
            var full = await SyncAsync(tid);
            full.FullResync.Should().BeTrue();
            full.Removed.Should().Be(1);
        }
        finally
        {
            stack.BlueId.ExpireDeltaTokens = false;
        }

        var gone = await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == BlueIdKeys.Of(old.Sub)));
        gone.Should().Match<User>(u => u.DeletedAt != null && u.BlueIdAbsentSince != null && u.Status == UserStatus.Suspended);
        (await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == BlueIdKeys.Of(stays.Sub)))).DeletedAt.Should().BeNull();
        (await Db(db => db.Mailboxes.IgnoreQueryFilters().AnyAsync(m => m.Id == mailbox && m.DeletedAt == null))).Should().BeTrue("the mail stays");

        // Restored at BlueID (same sub): the same copy and mailbox again.
        stack.BlueId.PutUser(old);
        await SyncAsync(tid);
        (await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == BlueIdKeys.Of(old.Sub))))
            .Should().Match<User>(u => u.DeletedAt == null && u.BlueIdAbsentSince == null && u.Status == UserStatus.Active);
        (await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == BlueIdKeys.Of(old.Sub) && m.DeletedAt == null).Select(m => m.Id).SingleAsync()))
            .Should().Be(mailbox);

        // Gone for good and the address given to someone new: no clash, the newcomer is copied.
        stack.BlueId.ForgetUser(tid, old.Sub);
        stack.BlueId.ExpireDeltaTokens = true;
        try
        {
            await SyncAsync(tid);
        }
        finally
        {
            stack.BlueId.ExpireDeltaTokens = false;
        }

        var heir = new FakeBlueId.DirectoryUser(Guid.NewGuid().ToString(), tid, $"thu@{domain}", "Thu (mới)", ["mail.standard"]);
        stack.BlueId.PutUser(heir);
        await SyncAsync(tid);
        (await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == BlueIdKeys.Of(heir.Sub))))
            .Should().Match<User>(u => u.PrimaryEmail == $"thu@{domain}" && u.DeletedAt == null);
    }

    [Fact]
    public async Task A_guest_with_the_home_address_of_a_member_of_another_tenant_is_not_copied()
    {
        // D52: a B2B guest's mail is their home address (contract 4.1); it belongs to the home tenant's member, never to the guest.
        var (homeTid, hostTid) = (Guid.NewGuid().ToString(), Guid.NewGuid().ToString());
        var (homeDomain, hostDomain) = ($"h{Guid.NewGuid():N}"[..12] + ".bid.test", $"g{Guid.NewGuid():N}"[..12] + ".bid.test");
        stack.BlueId.ServeTenant(homeTid, "Nhà", homeDomain);
        stack.BlueId.ServeTenant(hostTid, "Chủ nhà", hostDomain);
        var member = new FakeBlueId.DirectoryUser(Guid.NewGuid().ToString(), homeTid, $"an@{homeDomain}", "An", ["mail.standard"]);
        var guest = new FakeBlueId.DirectoryUser(Guid.NewGuid().ToString(), hostTid, $"an@{homeDomain}", "An (khách)", ["mail.standard"], AccountType: "GUEST");
        stack.BlueId.PutUser(member);
        stack.BlueId.PutUser(guest);
        await SyncAsync(homeTid);
        var hostRound = await SyncAsync(hostTid);

        hostRound.Skipped.Should().BeGreaterThanOrEqualTo(1, "the guest is skipped, not an error that makes BlueID deliver again");
        (await Db(db => db.Users.IgnoreQueryFilters().AnyAsync(u => u.Id == BlueIdKeys.Of(guest.Sub)))).Should().BeFalse();
        (await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == BlueIdKeys.Of(member.Sub))))
            .Should().Match<User>(u => u.PrimaryEmail == $"an@{homeDomain}" && u.DeletedAt == null && u.Status == UserStatus.Active);
        (await Db(db => db.Mailboxes.IgnoreQueryFilters().AnyAsync(m => m.OwnerId == BlueIdKeys.Of(guest.Sub)))).Should().BeFalse("no mailbox for a guest");

        // A guest copied before D52 (here: listed as a member first) is set aside when BlueID lists them as a guest: data kept.
        var early = new FakeBlueId.DirectoryUser(Guid.NewGuid().ToString(), hostTid, $"binh@{homeDomain}", "Bình", ["mail.standard"]);
        stack.BlueId.PutUser(early);
        await SyncAsync(hostTid);
        stack.BlueId.PutUser(early with { AccountType = "GUEST" });
        await SyncAsync(hostTid);
        (await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == BlueIdKeys.Of(early.Sub))))
            .Should().Match<User>(u => u.DeletedAt != null && u.BlueIdAbsentSince != null && u.Status == UserStatus.Suspended);
        (await Db(db => db.Mailboxes.IgnoreQueryFilters().AnyAsync(m => m.OwnerId == BlueIdKeys.Of(early.Sub) && m.DeletedAt == null))).Should().BeTrue();
    }

    [Fact]
    public async Task Shared_mailboxes_and_rooms_come_from_blueid_resource_accounts()
    {
        var tid = Guid.NewGuid().ToString();
        var domain = $"r{Guid.NewGuid():N}"[..12] + ".bid.test";
        stack.BlueId.ServeTenant(tid, "Công ty Tài Nguyên", domain);
        var tenantId = BlueIdKeys.Of(tid);
        await SyncAsync(tid); // the tenant exists

        // A room BlueMail had before the move, not yet linked to BlueID (contract 13 step 2 links it by address).
        var oldRoom = Guid.NewGuid();
        await Db(async db =>
        {
            db.Rooms.Add(new BlueMail.Domain.Calendar.Room { Id = oldRoom, TenantId = tenantId, Name = "Phòng cũ", Email = $"phong-a@{domain}", Capacity = 6 });
            return await db.SaveChangesAsync();
        });

        var shared = new FakeBlueId.DirectoryUser(Guid.NewGuid().ToString(), tid, $"hotro@{domain}", "Hỗ trợ khách hàng", [], AccountType: "RESOURCE",
            Resource: new FakeBlueId.DirectoryResource("SHARED_MAILBOX"));
        var room = new FakeBlueId.DirectoryUser(Guid.NewGuid().ToString(), tid, $"phong-a@{domain}", "Phòng A", [], AccountType: "RESOURCE",
            Resource: new FakeBlueId.DirectoryResource("ROOM", 12, "Tầng 5"));
        stack.BlueId.PutUser(shared);
        stack.BlueId.PutUser(room);
        await SyncAsync(tid);

        var box = await Db(db => db.SharedMailboxes.IgnoreQueryFilters().SingleAsync(x => x.BlueIdSub == shared.Sub));
        box.Should().Match<SharedMailbox>(b => b.TenantId == tenantId && b.Email == $"hotro@{domain}" && b.Name == "Hỗ trợ khách hàng");
        (await Db(db => db.Mailboxes.IgnoreQueryFilters().CountAsync(m => m.OwnerId == box.Id && m.LockedAt == null))).Should().Be(1);
        var linked = await Db(db => db.Rooms.IgnoreQueryFilters().SingleAsync(x => x.Id == oldRoom));
        linked.Should().Match<BlueMail.Domain.Calendar.Room>(r => r.BlueIdSub == room.Sub && r.Name == "Phòng A" && r.Capacity == 12 && r.Location == "Tầng 5" && !r.Disabled,
            "the room BlueMail had is the one BlueID now owns: bookings stay");
        (await Db(db => db.Users.IgnoreQueryFilters().AnyAsync(u => u.Id == BlueIdKeys.Of(shared.Sub)))).Should().BeFalse("a resource account is not a person");

        // Disabled at BlueID: the mailbox is locked, the room out of use; enabled again: open again.
        stack.BlueId.PutUser(shared with { Status = "DISABLED" });
        stack.BlueId.PutUser(room with { Status = "DISABLED" });
        await SyncAsync(tid);
        (await Db(db => db.Mailboxes.IgnoreQueryFilters().CountAsync(m => m.OwnerId == box.Id && m.LockedAt != null))).Should().Be(1);
        (await Db(db => db.Rooms.IgnoreQueryFilters().Where(x => x.Id == oldRoom).Select(x => x.Disabled).SingleAsync())).Should().BeTrue();
        stack.BlueId.PutUser(shared);
        await SyncAsync(tid);
        (await Db(db => db.Mailboxes.IgnoreQueryFilters().CountAsync(m => m.OwnerId == box.Id && m.LockedAt == null))).Should().Be(1);
    }

    [Fact] // BUG-1046: nothing in the delta says that they went, so they stayed active and kept their address
    public async Task A_person_made_and_deleted_between_two_rounds_does_not_stay_in_the_copy()
    {
        var tid = Guid.NewGuid().ToString();
        var domain = $"m{Guid.NewGuid():N}"[..12] + ".bid.test";
        stack.BlueId.ServeTenant(tid, "Công ty Nhầm", domain);
        await SyncAsync(tid);
        var mistake = Person(tid, "nhan.vien", domain, []);
        var signedIn = Person(tid, "dang.nhap", domain, []); // BlueID gives no answer about them: they stay
        foreach (var p in new[] { mistake, signedIn })
        {
            await stack.PushBlueIdEventAsync(stack.BlueId.Set("user.created", "user", p.Sub, tid, new { upn = p.Email, mail = p.Email, displayName = p.DisplayName }));
        }

        stack.BlueId.ForgetUser(tid, mistake.Sub);
        await stack.PushBlueIdEventAsync(stack.BlueId.Set("user.deleted", "user", mistake.Sub, tid, new { }));
        var again = Person(tid, "nhan.vien", domain, ["mail.standard"]); // made once more, with the same address
        stack.BlueId.PutUser(again);

        await SyncAsync(tid);

        (await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == BlueIdKeys.Of(mistake.Sub))))
            .Should().Match<User>(u => u.DeletedAt != null && u.BlueIdAbsentSince != null && u.Status == UserStatus.Suspended);
        (await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == BlueIdKeys.Of(again.Sub))))
            .Should().Match<User>(u => u.DeletedAt == null && u.PrimaryEmail == again.Email && u.Status == UserStatus.Active);
        (await Db(db => db.Mailboxes.IgnoreQueryFilters().AnyAsync(m => m.OwnerId == BlueIdKeys.Of(again.Sub)))).Should().BeTrue();
        (await Db(db => db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == BlueIdKeys.Of(signedIn.Sub))))
            .Should().Match<User>(u => u.DeletedAt == null && u.Status == UserStatus.Active);
    }

    [Theory] // BUG-1045: the event made a person without a licence of it, and the mailbox waited for the periodic sync
    [InlineData("SHARED_MAILBOX")]
    [InlineData("ROOM")]
    [InlineData("EQUIPMENT")]
    public async Task A_resource_account_made_at_BlueID_is_never_a_person_and_is_there_soon_after_its_event(string kind)
    {
        var tid = Guid.NewGuid().ToString();
        var domain = $"e{Guid.NewGuid():N}"[..12] + ".bid.test";
        stack.BlueId.ServeTenant(tid, "Công ty Sự Kiện", domain);
        await SyncAsync(tid);
        var account = new FakeBlueId.DirectoryUser(Guid.NewGuid().ToString(), tid, $"hotro@{domain}", "Hỗ trợ", [], AccountType: "RESOURCE",
            Resource: new FakeBlueId.DirectoryResource(kind, 8, "Tầng 2"));
        stack.BlueId.PutUser(account);

        await stack.PushBlueIdEventAsync(stack.BlueId.Set("user.created", "user", account.Sub, tid,
            new { upn = account.Email, mail = account.Email, displayName = account.DisplayName, accountType = "resource", source = "local", resourceKind = kind.ToLowerInvariant() }));

        var id = BlueIdKeys.Of(account.Sub);
        (await Db(db => db.Users.IgnoreQueryFilters().AnyAsync(u => u.Id == id))).Should().BeFalse("a resource account is not a person");
        if (kind == "EQUIPMENT")
        {
            return; // BlueMail has no use for it
        }

        // The sync queued by the event brings it, with what the event does not say (a room's capacity and place).
        Task<bool> There() => kind == "ROOM"
            ? Db(db => db.Rooms.IgnoreQueryFilters().AnyAsync(r => r.BlueIdSub == account.Sub && r.Capacity == 8 && r.Location == "Tầng 2"))
            : Db(db => db.Mailboxes.IgnoreQueryFilters().AnyAsync(m => m.OwnerId == id && m.OwnerKind == BlueMail.Domain.Mail.MailboxOwnerKind.Shared && m.LockedAt == null));
        for (var i = 0; i < 60 && !await There(); i++)
        {
            await Task.Delay(500);
        }

        (await There()).Should().BeTrue("nobody waits for the periodic sync");
    }

    [Theory]
    [InlineData("ROOM")]
    [InlineData("EQUIPMENT")]
    public async Task A_room_or_equipment_copied_as_a_person_before_is_set_aside(string kind)
    {
        var tid = Guid.NewGuid().ToString();
        var domain = $"q{Guid.NewGuid():N}"[..12] + ".bid.test";
        stack.BlueId.ServeTenant(tid, "Công ty Thiết Bị", domain);
        var projector = Person(tid, "maychieu", domain, []);
        stack.BlueId.PutUser(projector);
        await SyncAsync(tid);

        stack.BlueId.PutUser(projector with { AccountType = "RESOURCE", Resource = new FakeBlueId.DirectoryResource(kind) });
        await SyncAsync(tid);

        (await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == BlueIdKeys.Of(projector.Sub)).Select(u => u.DeletedAt).SingleAsync()))
            .Should().NotBeNull("a room or a projector is not a person (BUG-1045)");
    }

    [Fact]
    public async Task A_person_BlueID_turns_into_a_shared_mailbox_keeps_the_mail_for_the_owner()
    {
        var tid = Guid.NewGuid().ToString();
        var domain = $"c{Guid.NewGuid():N}"[..12] + ".bid.test";
        stack.BlueId.ServeTenant(tid, "Công ty Chuyển Đổi", domain);
        var boss = Person(tid, "sep", domain, ["mail.standard"]);
        var leaver = Person(tid, "nghi", domain, ["mail.standard"], aliases: ["ketoan"]);
        stack.BlueId.PutUser(boss);
        stack.BlueId.PutUser(leaver);
        await SyncAsync(tid);
        var tenantId = BlueIdKeys.Of(tid);
        var id = BlueIdKeys.Of(leaver.Sub);
        var mailbox = await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == id).Select(m => m.Id).SingleAsync());
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var raw = new BlueMail.Mime.MessageBuilder
            {
                From = new BlueMail.Mime.MailboxAddress(null, "an@doitac.test"), To = [new BlueMail.Mime.MailboxAddress(null, leaver.Email)], Subject = "Hoá đơn",
                MessageId = Guid.NewGuid().ToString("N") + "@doitac.test", TextBody = "giu lai",
            }.ToBytes();
            var s = new MemoryStream(raw, writable: false);
            var facts = BlueMail.MailStore.MessageFacts.Extract(BlueMail.Mime.MimeMessage.Parse(s), s);
            s.Position = 0;
            await scope.ServiceProvider.GetRequiredService<BlueMail.MailStore.PgMailStore>().DeliverAsync(new BlueMail.MailStore.DeliveryRequest(tenantId, s, facts,
                [new BlueMail.MailStore.MailboxDelivery(mailbox, [BlueMail.Domain.Mail.SystemLabels.Inbox])], DateTimeOffset.UtcNow));
        }

        // The person's own rule: in a shared mailbox nobody could see or remove it (BUG-413).
        var filterId = await Db(async db =>
        {
            var f = new BlueMail.Domain.Mail.MailFilter { TenantId = tenantId, UserId = id, MailboxId = mailbox, Criteria = "from:an@doitac.test", Actions = "{\"trash\":true}" };
            db.Filters.Add(f);
            await db.SaveChangesAsync();
            return f.Id;
        });

        // An assistant let into the person's mailbox keeps that access; the owner at BlueID, who could only send for them, gets it all (P-MAIL-19).
        var helper = Person(tid, "troly", domain, ["mail.standard"]);
        stack.BlueId.PutUser(helper);
        await SyncAsync(tid);
        await Db(async db =>
        {
            db.MailboxDelegates.Add(new MailboxDelegate { TenantId = tenantId, OwnerUserId = id, UserId = BlueIdKeys.Of(helper.Sub), CanRead = true });
            db.MailboxDelegates.Add(new MailboxDelegate { TenantId = tenantId, OwnerUserId = id, UserId = BlueIdKeys.Of(boss.Sub), CanSendOnBehalf = true });
            return await db.SaveChangesAsync();
        });

        // BlueID 1.24: user.converted, then (same transaction) the licence goes. The licence event may be handled first: it locks the mailbox.
        stack.BlueId.PutUser(leaver with { AccountType = "RESOURCE", Licenses = [], Resource = new FakeBlueId.DirectoryResource("SHARED_MAILBOX"), ManagerId = boss.Sub });
        await stack.PushBlueIdEventAsync(stack.BlueId.Set("user.license_changed", "user", leaver.Sub, tid,
            new { added = Array.Empty<string>(), removed = new[] { "mail.standard" } }));
        (await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.Id == mailbox).Select(m => m.LockedAt).SingleAsync())).Should().NotBeNull();
        await SyncAsync(tid);
        await SyncAsync(tid); // a second round changes nothing

        var box = await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == id && m.DeletedAt == null).ToListAsync());
        box.Should().ContainSingle().Which.Should().Match<BlueMail.Domain.Mail.Mailbox>(m => m.Id == mailbox && m.OwnerKind == BlueMail.Domain.Mail.MailboxOwnerKind.Shared && m.LockedAt == null,
            "the same mailbox, now shared and open: no licence needed");
        (await Db(db => db.Messages.IgnoreQueryFilters().CountAsync(m => m.MailboxId == mailbox))).Should().Be(1, "converting is not erasing (D40)");
        (await Db(db => db.Filters.IgnoreQueryFilters().Where(f => f.Id == filterId).Select(f => f.IsEnabled).SingleAsync()))
            .Should().BeFalse("the leaver's rules stop: no member or admin of the shared mailbox can see them (BUG-413)");
        (await Db(db => db.SharedMailboxes.IgnoreQueryFilters().SingleAsync(x => x.BlueIdSub == leaver.Sub)))
            .Should().Match<SharedMailbox>(x => x.Id == id && x.Email == leaver.Email);
        (await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == id).Select(u => u.DeletedAt).SingleAsync())).Should().NotBeNull("nobody signs in as it");
        (await Db(db => db.SharedMailboxMembers.IgnoreQueryFilters().Where(x => x.SharedMailboxId == id).Select(x => new ValueTuple<Guid, bool, bool>(x.UserId, x.CanRead, x.CanSendAs)).ToListAsync()))
            .Should().BeEquivalentTo([(BlueIdKeys.Of(boss.Sub), true, true), (BlueIdKeys.Of(helper.Sub), true, false)], "the owner at BlueID can read it, and the assistant still can");
        (await Db(db => db.MailboxDelegates.IgnoreQueryFilters().CountAsync(x => x.OwnerUserId == id))).Should().Be(0);

        // Mail to the address and to the alias still reaches it.
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var resolver = scope.ServiceProvider.GetRequiredService<BlueMail.MailStore.RecipientResolver>();
            foreach (var address in new[] { leaver.Email, $"ketoan@{domain}" })
            {
                var r = await resolver.ResolveAsync(address, 100, default);
                (r.Status, r.MailboxIds.Single()).Should().Be((BlueMail.MailStore.RecipientStatus.Ok, mailbox), address);
            }
        }
    }

    [Fact]
    public async Task Mail_groups_and_their_people_follow_blueid_while_posting_rules_stay_bluemail_s()
    {
        var tid = Guid.NewGuid().ToString();
        var domain = $"g{Guid.NewGuid():N}"[..12] + ".bid.test";
        stack.BlueId.ServeTenant(tid, "Công ty Nhóm", domain);
        var an = Person(tid, "an", domain, ["mail.standard"]);
        var binh = Person(tid, "binh", domain, ["mail.standard"]);
        var chi = Person(tid, "chi", domain, ["mail.standard"]);
        foreach (var p in new[] { an, binh, chi })
        {
            stack.BlueId.PutUser(p);
        }

        var sales = new FakeBlueId.DirectoryGroup(Guid.NewGuid().ToString(), tid, "Kinh doanh", $"kinhdoanh@{domain}", [an.Sub, binh.Sub]);
        var security = new FakeBlueId.DirectoryGroup(Guid.NewGuid().ToString(), tid, "Chỉ để phân quyền", null, [an.Sub], "SECURITY");
        stack.BlueId.PutGroup(sales);
        stack.BlueId.PutGroup(security);
        (await SyncAsync(tid)).Groups.Should().Be(1, "only groups with a mail address are mail groups");

        var group = await Db(db => db.Groups.IgnoreQueryFilters().SingleAsync(g => g.BlueIdGroupId == sales.Id));
        group.Should().Match<Group>(g => g.Email == $"kinhdoanh@{domain}" && g.Name == "Kinh doanh" && g.TenantId == BlueIdKeys.Of(tid));
        Task<List<Guid>> People() => Db(db => db.GroupMembers.IgnoreQueryFilters().Where(m => m.GroupId == group.Id && m.UserId != null && m.DeletedAt == null)
            .Select(m => m.UserId!.Value).ToListAsync());
        (await People()).Should().BeEquivalentTo([BlueIdKeys.Of(an.Sub), BlueIdKeys.Of(binh.Sub)]);

        // BlueMail's own settings of the group, and an outside member.
        await Db(async db =>
        {
            var g = await db.Groups.IgnoreQueryFilters().SingleAsync(x => x.Id == group.Id);
            g.WhoCanPost = GroupPostPermission.Members;
            g.Moderated = true;
            db.GroupMembers.Add(new GroupMember { TenantId = g.TenantId, GroupId = g.Id, ExternalEmail = "doitac@ngoai.test" });
            return await db.SaveChangesAsync();
        });

        // Membership changes at BlueID; the name too.
        stack.BlueId.PutGroup(sales with { DisplayName = "Kinh doanh miền Bắc", Members = [binh.Sub, chi.Sub] });
        await SyncAsync(tid);
        (await People()).Should().BeEquivalentTo([BlueIdKeys.Of(binh.Sub), BlueIdKeys.Of(chi.Sub)]);
        var after = await Db(db => db.Groups.IgnoreQueryFilters().SingleAsync(g => g.Id == group.Id));
        after.Should().Match<Group>(g => g.Name == "Kinh doanh miền Bắc" && g.WhoCanPost == GroupPostPermission.Members && g.Moderated, "posting rules are BlueMail's");
        (await Db(db => db.GroupMembers.IgnoreQueryFilters().CountAsync(m => m.GroupId == group.Id && m.ExternalEmail == "doitac@ngoai.test" && m.DeletedAt == null)))
            .Should().Be(1, "outside members are BlueMail's");

        // A nested group: its people are members too, and follow its own changes (they show only in its delta).
        var dung = Person(tid, "dung", domain, ["mail.standard"]);
        stack.BlueId.PutUser(dung);
        var north = new FakeBlueId.DirectoryGroup(Guid.NewGuid().ToString(), tid, "Nhóm miền Bắc", null, [chi.Sub, dung.Sub], "SECURITY");
        stack.BlueId.PutGroup(north);
        stack.BlueId.PutGroup(sales with { DisplayName = "Kinh doanh miền Bắc", Members = [binh.Sub, chi.Sub], Groups = [north.Id] });
        await SyncAsync(tid);
        (await People()).Should().BeEquivalentTo([BlueIdKeys.Of(binh.Sub), BlueIdKeys.Of(chi.Sub), BlueIdKeys.Of(dung.Sub)]);
        (await Db(db => db.GroupMembers.IgnoreQueryFilters().Where(m => m.GroupId == group.Id && m.DeletedAt == null && m.ViaNestedGroup).Select(m => m.UserId).ToListAsync()))
            .Should().Equal(BlueIdKeys.Of(dung.Sub));
        stack.BlueId.PutGroup(north with { Members = [chi.Sub, an.Sub] });
        await SyncAsync(tid);
        (await People()).Should().BeEquivalentTo([BlueIdKeys.Of(binh.Sub), BlueIdKeys.Of(chi.Sub), BlueIdKeys.Of(an.Sub)]);

        // A direct member who leaves stays through the nested group; the nested group taken out takes its people with it.
        stack.BlueId.PutGroup(sales with { DisplayName = "Kinh doanh miền Bắc", Members = [binh.Sub], Groups = [north.Id] });
        await SyncAsync(tid);
        (await People()).Should().BeEquivalentTo([BlueIdKeys.Of(binh.Sub), BlueIdKeys.Of(chi.Sub), BlueIdKeys.Of(an.Sub)]);
        stack.BlueId.PutGroup(sales with { DisplayName = "Kinh doanh miền Bắc", Members = [binh.Sub], Groups = [] });
        await SyncAsync(tid);
        (await People()).Should().BeEquivalentTo([BlueIdKeys.Of(binh.Sub)]);

        // In BlueMail's administration the group's name and people are BlueID's; posting rules and outside members stay here.
        using (var admin = stack.BlueIdClient(stack.BlueId.UserToken(Guid.NewGuid().ToString(), tid, $"boss@{domain}", roles: ["Mail.Admin"])))
        {
            var listed = (await admin.GetFromJsonAsync<JsonElement>("/api/v1/admin/groups")).GetProperty("data").EnumerateArray().Single(g => g.GetProperty("id").GetGuid() == group.Id);
            listed.GetProperty("fromBlueId").GetBoolean().Should().BeTrue();
            object Body(string name) => new { email = $"kinhdoanh@{domain}", name, description = (string?)null, whoCanPost = "ANYONE", allowExternal = true, moderated = false };
            (await admin.PutAsJsonAsync($"/api/v1/admin/groups/{group.Id}", Body("Kinh doanh miền Bắc"))).StatusCode.Should().Be(HttpStatusCode.OK);
            var renamed = await admin.PutAsJsonAsync($"/api/v1/admin/groups/{group.Id}", Body("Tên khác"));
            renamed.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await renamed.Content.ReadAsStringAsync()).Should().Contain("group_managed_by_blueid");
            (await admin.PostAsJsonAsync($"/api/v1/admin/groups/{group.Id}/members", new { email = $"an@{domain}", role = "MEMBER" })).StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await admin.PostAsJsonAsync($"/api/v1/admin/groups/{group.Id}/members", new { email = "khach@ngoai.test", role = "MEMBER" })).StatusCode.Should().Be(HttpStatusCode.OK);
            var binhRow = await Db(db => db.GroupMembers.IgnoreQueryFilters().Where(m => m.GroupId == group.Id && m.UserId == BlueIdKeys.Of(binh.Sub) && m.DeletedAt == null).Select(m => m.Id).SingleAsync());
            (await admin.DeleteAsync($"/api/v1/admin/groups/{group.Id}/members/{binhRow}")).StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await admin.DeleteAsync($"/api/v1/admin/groups/{group.Id}")).StatusCode.Should().Be(HttpStatusCode.Conflict);
        }

        // Deleted at BlueID: the mail group goes.
        stack.BlueId.RemoveGroup(tid, sales.Id);
        await SyncAsync(tid);
        (await Db(db => db.Groups.IgnoreQueryFilters().Where(g => g.Id == group.Id).Select(g => g.DeletedAt).SingleAsync())).Should().NotBeNull();

        // BlueID 1.25: restored within 30 days (group.restored), the same group comes back with its address, people and posting rules.
        stack.BlueId.PutGroup(sales with { DisplayName = "Kinh doanh miền Bắc", Members = [binh.Sub, an.Sub] });
        await SyncAsync(tid);
        var back = await Db(db => db.Groups.IgnoreQueryFilters().SingleAsync(g => g.Id == group.Id));
        back.Should().Match<Group>(g => g.DeletedAt == null && g.Email == $"kinhdoanh@{domain}" && g.WhoCanPost == GroupPostPermission.Anyone && !g.Moderated, "the rules the administrator set last");
        (await People()).Should().BeEquivalentTo([BlueIdKeys.Of(binh.Sub), BlueIdKeys.Of(an.Sub)]);
    }

    [Fact]
    public async Task A_collaboration_group_has_a_shared_mailbox_its_members_open_and_send_from()
    {
        // BlueID contract 1.84 section 8.7, P-MAIL-27.
        var tid = Guid.NewGuid().ToString();
        var domain = $"g{Guid.NewGuid():N}"[..12] + ".bid.test";
        stack.BlueId.ServeTenant(tid, "Công ty Cộng Tác", domain);
        var an = Person(tid, "an", domain, ["mail.standard"]);
        var binh = Person(tid, "binh", domain, ["mail.standard"]);
        stack.BlueId.PutUser(an);
        stack.BlueId.PutUser(binh);
        var team = new FakeBlueId.DirectoryGroup(Guid.NewGuid().ToString(), tid, "Dự án A", $"duan@{domain}", [an.Sub], "COLLABORATION", Aliases: [$"project@{domain}"]);
        stack.BlueId.PutGroup(team);
        await SyncAsync(tid);
        await SyncAsync(tid);
        var tenant = BlueIdKeys.Of(tid);
        async Task<Guid> OwnAsync(string sub) => await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == BlueIdKeys.Of(sub)).Select(m => m.Id).SingleAsync());
        var (anBox, binhBox) = (await OwnAsync(an.Sub), await OwnAsync(binh.Sub));
        var box = await Db(db => (from m in db.Mailboxes.IgnoreQueryFilters()
            join s in db.SharedMailboxes.IgnoreQueryFilters() on m.OwnerId equals s.Id
            join g in db.Groups.IgnoreQueryFilters() on s.GroupId equals g.Id
            where g.BlueIdGroupId == team.Id && s.Email == $"duan@{domain}" && s.Name == "Dự án A" && g.Type == GroupType.Collaboration
            select m.Id).SingleAsync());

        async Task<BlueMail.MailStore.ResolvedRecipient> Resolve(string local)
        {
            await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<BlueMail.MailStore.RecipientResolver>().ResolveAsync($"{local}@{domain}", 0, default);
        }

        async Task<string> Rights(string sub)
        {
            await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
            try
            {
                return (await scope.ServiceProvider.GetRequiredService<BlueMail.MailStore.PgMailStore>().OpenAsync(tenant, BlueIdKeys.Of(sub), box)).Rights.ToString();
            }
            catch (BlueMail.MailStore.MailboxAccessDeniedException)
            {
                return "denied";
            }
        }

        using var center = stack.BlueIdClient(stack.BlueId.AdminCenterUserToken(an.Sub, tid, $"an@{domain}", ["Mail.Admin"]));
        async Task<(string? State, string? Url)> Center()
        {
            var d = (await center.GetFromJsonAsync<JsonElement>($"/blueadmin/v1/groups/{team.Id}")).GetProperty("data");
            return (d.GetProperty("state").GetString(), d.GetProperty("url").GetString()?.Split("/mail/")[1]);
        }

        const string Member = nameof(BlueMail.MailStore.MailboxRights.Owner); // read, write and send as
        foreach (var local in new[] { "duan", "project" })
        {
            var r = await Resolve(local);
            (r.Status, r.Kind, r.GroupId is not null).Should().Be((BlueMail.MailStore.RecipientStatus.Ok, "group", true), "the group's posting rules hold");
            r.MailboxIds.Should().Equal(box);
        }

        (await Rights(an.Sub), await Rights(binh.Sub)).Should().Be((Member, "denied"));
        (await Center()).Should().Be(("PROVISIONED", $"inbox?mailbox=duan%40{domain}"));

        // Copies to the members (docs/11 M-119).
        await Db(db => db.Groups.IgnoreQueryFilters().Where(g => g.BlueIdGroupId == team.Id).ExecuteUpdateAsync(g => g.SetProperty(x => x.CopyToMembers, true)));
        (await Resolve("duan")).MailboxIds.Should().BeEquivalentTo([box, anBox]);

        // Members, name and address follow BlueID.
        stack.BlueId.PutGroup(team with { DisplayName = "Dự án B", Mail = $"duanb@{domain}", Members = [binh.Sub] });
        await SyncAsync(tid);
        (await Rights(an.Sub), await Rights(binh.Sub)).Should().Be(("denied", Member));
        (await Resolve("duanb")).MailboxIds.Should().BeEquivalentTo([box, binhBox]);
        (await Resolve("duan")).Status.Should().Be(BlueMail.MailStore.RecipientStatus.Unknown);

        // Deleted at BlueID: closed, the mail kept; restored: the same mailbox again; deleted for good: its mail goes.
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var raw = System.Text.Encoding.ASCII.GetBytes($"From: x@far.test\r\nTo: duanb@{domain}\r\nSubject: kept\r\nMessage-ID: <{Guid.NewGuid():N}@far.test>\r\n\r\nhello\r\n");
            var facts = BlueMail.MailStore.MessageFacts.Extract(BlueMail.Mime.MimeMessage.Parse(new MemoryStream(raw)), new MemoryStream(raw));
            await scope.ServiceProvider.GetRequiredService<BlueMail.MailStore.PgMailStore>().DeliverAsync(new BlueMail.MailStore.DeliveryRequest(tenant, new MemoryStream(raw), facts,
                [new BlueMail.MailStore.MailboxDelivery(box, [BlueMail.Domain.Mail.SystemLabels.Inbox])], DateTimeOffset.UtcNow), default);
        }

        Task<int> Mail() => Db(db => db.Messages.IgnoreQueryFilters().CountAsync(m => m.MailboxId == box && m.ExpungedAt == null));
        stack.BlueId.RemoveGroup(tid, team.Id);
        await SyncAsync(tid);
        ((await Resolve("duanb")).Status, await Rights(binh.Sub), await Mail()).Should().Be((BlueMail.MailStore.RecipientStatus.Unknown, "denied", 1));
        (await Center()).Should().Be(("CLOSED", null));
        stack.BlueId.PutGroup(team with { Members = [an.Sub, binh.Sub] });
        await SyncAsync(tid);
        (await Resolve("duan")).MailboxIds.Should().BeEquivalentTo([box, anBox, binhBox], "the choice of copies came back with it");
        (await Rights(an.Sub), await Rights(binh.Sub), await Mail()).Should().Be((Member, Member, 1));
        stack.BlueId.RemoveGroup(tid, team.Id);
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var eraser = scope.ServiceProvider.GetRequiredService<BlueMail.Application.Features.Compliance.PersonalDataEraser>();
            (await eraser.EraseGroupAsync(tenant, team.Id, default)).Messages.Should().Be(1);
            (await eraser.EraseGroupAsync(tenant, team.Id, default)).Messages.Should().Be(0, "running it again changes nothing");
        }

        await SyncAsync(tid);
        ((await Resolve("duan")).Status, await Rights(an.Sub), await Mail()).Should().Be((BlueMail.MailStore.RecipientStatus.Unknown, "denied", 0));
    }

    [Fact]
    public async Task A_group_deleted_before_a_full_round_closes_too()
    {
        // BUG-1042: a full round lists what there is. The group deleted since the last one was in no answer, and stayed as it was.
        var tid = Guid.NewGuid().ToString();
        var domain = $"g{Guid.NewGuid():N}"[..12] + ".bid.test";
        stack.BlueId.ServeTenant(tid, "Công ty Vắng Mặt", domain);
        var an = Person(tid, "an", domain, ["mail.standard"]);
        stack.BlueId.PutUser(an);
        var team = new FakeBlueId.DirectoryGroup(Guid.NewGuid().ToString(), tid, "Dự án", $"duan@{domain}", [an.Sub], "COLLABORATION");
        var list = new FakeBlueId.DirectoryGroup(Guid.NewGuid().ToString(), tid, "Danh sách", $"danhsach@{domain}", [an.Sub]);
        var stays = new FakeBlueId.DirectoryGroup(Guid.NewGuid().ToString(), tid, "Còn lại", $"conlai@{domain}", [an.Sub], "COLLABORATION");
        stack.BlueId.PutGroup(team);
        stack.BlueId.PutGroup(list);
        stack.BlueId.PutGroup(stays);
        await SyncAsync(tid);
        await SyncAsync(tid);

        // Another group takes the address at once, and somebody new makes the next round a full one.
        stack.BlueId.RemoveGroup(tid, team.Id);
        stack.BlueId.RemoveGroup(tid, list.Id);
        stack.BlueId.PutGroup(new FakeBlueId.DirectoryGroup(Guid.NewGuid().ToString(), tid, "Dự án mới", $"duan@{domain}", [], "COLLABORATION"));
        var binh = Person(tid, "binh", domain, ["mail.standard"]);
        stack.BlueId.PutUser(binh);
        await SyncAsync(tid);

        (await Db(db => db.Groups.IgnoreQueryFilters().Where(g => g.TenantId == BlueIdKeys.Of(tid) && g.DeletedAt == null).Select(g => g.Name).ToListAsync()))
            .Should().BeEquivalentTo(["Còn lại", "Dự án mới"]);
        (await Db(db => db.SharedMailboxMembers.IgnoreQueryFilters().Where(m => m.UserId == BlueIdKeys.Of(an.Sub) && m.DeletedAt == null)
            .Join(db.SharedMailboxes.IgnoreQueryFilters(), m => m.SharedMailboxId, s => s.Id, (m, s) => s.Email).ToListAsync())).Should().Equal($"conlai@{domain}");
    }

    [Fact]
    public async Task Mail_to_a_groups_other_addresses_is_the_groups_even_where_a_catch_all_takes_the_rest()
    {
        // Contract 1.44: a group with mail may have more than one address.
        var tid = Guid.NewGuid().ToString();
        var domain = $"g{Guid.NewGuid():N}"[..12] + ".bid.test";
        stack.BlueId.ServeTenant(tid, "Công ty Đồng Bộ", domain);
        var lan = Person(tid, "lan", domain, ["mail.standard"]);
        stack.BlueId.PutUser(lan);
        var team = new FakeBlueId.DirectoryGroup(Guid.NewGuid().ToString(), tid, "Bán hàng", $"sales@{domain}", [lan.Sub], Aliases: [$"Ban.Hang@{domain}"]);
        stack.BlueId.PutGroup(team);
        await SyncAsync(tid);
        await Db(db => db.Domains.IgnoreQueryFilters().Where(d => d.Domain == domain).ExecuteUpdateAsync(d => d.SetProperty(x => x.CatchAllTarget, $"lan@{domain}")));
        async Task<(string? Kind, bool Group)> Resolve(string local)
        {
            await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
            var r = await scope.ServiceProvider.GetRequiredService<BlueMail.MailStore.RecipientResolver>().ResolveAsync($"{local}@{domain}", 0, default);
            return (r.Kind, r.GroupId is not null);
        }

        (await Resolve("sales")).Should().Be(("group", true));
        (await Resolve("ban.hang")).Should().Be(("group", true));
        (await Resolve("other")).Should().Be(("catch-all", false));
        stack.BlueId.PutGroup(team with { Aliases = [] });
        await SyncAsync(tid);
        (await Resolve("ban.hang")).Should().Be(("catch-all", false), "the address was taken away");
    }

    [Fact]
    public async Task Syncs_of_one_tenant_side_by_side_take_turns()
    {
        // BUG-132: the periodic round and a job a BlueID event queued synced the same tenant at once; both inserted the new domain
        // (or person, or group) and one failed on the unique index.
        var tid = Guid.NewGuid().ToString();
        var domain = $"p{Guid.NewGuid():N}"[..12] + ".bid.test";
        stack.BlueId.ServeTenant(tid, "Công ty Song Song", domain);
        foreach (var who in new[] { "an", "binh", "chi" })
        {
            stack.BlueId.PutUser(Person(tid, who, domain, ["mail.standard"]));
        }

        stack.BlueId.PutGroup(new FakeBlueId.DirectoryGroup(Guid.NewGuid().ToString(), tid, "Cả nhà", $"canha@{domain}", []));
        using var gate = new SemaphoreSlim(0);
        var tasks = Enumerable.Range(0, 6).Select(_ => Task.Run(async () =>
        {
            await gate.WaitAsync();
            return await SyncAsync(tid);
        })).ToList();
        gate.Release(tasks.Count);
        await Task.WhenAll(tasks); // none fails

        var tenantId = BlueIdKeys.Of(tid);
        (await Db(db => db.Domains.IgnoreQueryFilters().CountAsync(d => d.TenantId == tenantId && d.DeletedAt == null))).Should().Be(1);
        (await Db(db => db.Users.IgnoreQueryFilters().CountAsync(u => u.TenantId == tenantId))).Should().Be(3);
        (await Db(db => db.Groups.IgnoreQueryFilters().CountAsync(g => g.TenantId == tenantId && g.DeletedAt == null))).Should().Be(1);
    }

    [Fact]
    public async Task Parallel_first_sends_of_a_new_blueid_domain_share_one_dkim_key()
    {
        // BUG-103: a forward and a vacation reply of the same delivery both created the domain's first key; one lost the race and
        // its message was dropped.
        var tid = Guid.NewGuid().ToString();
        var domain = $"k{Guid.NewGuid():N}"[..12] + ".bid.test";
        stack.BlueId.ServeTenant(tid, "Công ty Khoá", domain);
        stack.BlueId.PutUser(Person(tid, "an", domain, ["mail.standard"]));
        await SyncAsync(tid);
        var tenantId = BlueIdKeys.Of(tid);
        // The sync gives the domain its key; take it away to have the race of a domain without one (domains mirrored before that).
        await Db(db => db.DkimKeys.IgnoreQueryFilters().Where(k => k.TenantId == tenantId).ExecuteDeleteAsync());

        using var gate = new SemaphoreSlim(0);
        var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
            var keys = scope.ServiceProvider.GetRequiredService<DkimKeyService>();
            await gate.WaitAsync();
            var key = await keys.GetOrCreateAsync(tenantId, domain, default);
            using (key!.Rsa)
            {
                return key.Selector;
            }
        })).ToList();
        gate.Release(tasks.Count);
        var selectors = await Task.WhenAll(tasks);

        selectors.Distinct().Should().ContainSingle("every sender signs with the one key that won");
        (await Db(db => db.DkimKeys.IgnoreQueryFilters().CountAsync(k => k.TenantId == tenantId && k.Status == DkimKeyStatus.Active && k.DeletedAt == null)))
            .Should().Be(1);
    }

    [Fact]
    public async Task A_domain_from_blueid_gets_its_dkim_key_when_it_arrives()
    {
        // BUG-123: a mirrored domain had no key until its first message went out, so the Domains page had no DKIM record to publish
        // and the admin center refused notification mail from it (sender_domain_not_allowed) however long the domain had been there.
        var tid = Guid.NewGuid().ToString();
        var domain = $"d{Guid.NewGuid():N}"[..12] + ".bid.test";
        stack.BlueId.ServeTenant(tid, "Công ty Khoá Sớm", domain);
        stack.BlueId.PutUser(Person(tid, "an", domain, ["mail.standard"]));
        await SyncAsync(tid);
        var tenantId = BlueIdKeys.Of(tid);

        (await Db(db => db.DkimKeys.IgnoreQueryFilters()
                .CountAsync(k => k.TenantId == tenantId && k.Status == DkimKeyStatus.Active && k.DeletedAt == null
                    && db.Domains.IgnoreQueryFilters().Any(d => d.Id == k.DomainId && d.Domain == domain))))
            .Should().Be(1);

        // A domain mirrored before the fix (no key) gets one at the next sync; a second sync adds nothing.
        await Db(db => db.DkimKeys.IgnoreQueryFilters().Where(k => k.TenantId == tenantId).ExecuteDeleteAsync());
        await SyncAsync(tid);
        await SyncAsync(tid);
        (await Db(db => db.DkimKeys.IgnoreQueryFilters().CountAsync(k => k.TenantId == tenantId && k.Status == DkimKeyStatus.Active && k.DeletedAt == null)))
            .Should().Be(1);
    }

    [Fact]
    public async Task A_guest_of_a_collaboration_group_gets_nothing_of_its_mail()
    {
        // P-MAIL-30 (contract 1.89 guestAccess): BlueMail serves no guests (D52), whatever the organisation's switch says.
        var tid = Guid.NewGuid().ToString();
        var domain = $"k{Guid.NewGuid():N}"[..12] + ".bid.test";
        stack.BlueId.ServeTenant(tid, "Công ty Mời Khách", domain);
        var an = Person(tid, "an", domain, ["mail.standard"]);
        var guest = new FakeBlueId.DirectoryUser(Guid.NewGuid().ToString(), tid, $"khach-{Guid.NewGuid():N}@nha.test", "Khách", ["mail.standard"], AccountType: "GUEST");
        stack.BlueId.PutUser(an);
        stack.BlueId.PutUser(guest);
        var team = new FakeBlueId.DirectoryGroup(Guid.NewGuid().ToString(), tid, "Dự án", $"duan@{domain}", [an.Sub, guest.Sub], "COLLABORATION");
        stack.BlueId.PutGroup(team);
        await SyncAsync(tid);
        await SyncAsync(tid);
        await Db(db => db.Groups.IgnoreQueryFilters().Where(g => g.BlueIdGroupId == team.Id).ExecuteUpdateAsync(x => x.SetProperty(g => g.CopyToMembers, true)));

        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var r = await scope.ServiceProvider.GetRequiredService<BlueMail.MailStore.RecipientResolver>().ResolveAsync($"duan@{domain}", 0, default);
            var owners = await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => r.MailboxIds.Contains(m.Id)).Select(m => m.OwnerId).ToListAsync());
            var shared = await Db(db => db.SharedMailboxes.IgnoreQueryFilters().Where(x => x.Email == $"duan@{domain}").Select(x => x.Id).SingleAsync());
            owners.Should().BeEquivalentTo([shared, BlueIdKeys.Of(an.Sub)], "the group's mailbox and the member's copy");
            r.ExternalMembers.Should().BeEmpty("no copy goes to the guest's address either");
        }

        using var blueId = stack.BlueIdApi.CreateClient();
        using var body = new StringContent(stack.BlueId.Set("tenant.collaboration_groups_changed", "tenant", tid, tid, new { guestsMayAccess = false }), System.Text.Encoding.ASCII);
        body.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/secevent+jwt");
        (await blueId.PostAsync("/blueid/events", body)).StatusCode.Should().Be(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task A_guest_in_a_group_does_not_keep_its_members_out()
    {
        // The guest has no copy here (D52): the group failed at every round, and in a nested group the whole organisation's round did.
        var tid = Guid.NewGuid().ToString();
        var domain = $"q{Guid.NewGuid():N}"[..12] + ".bid.test";
        stack.BlueId.ServeTenant(tid, "Công ty Có Khách", domain);
        var (an, binh) = (Person(tid, "an", domain, ["mail.standard"]), Person(tid, "binh", domain, ["mail.standard"]));
        var guest = new FakeBlueId.DirectoryUser(Guid.NewGuid().ToString(), tid, $"khach-{Guid.NewGuid():N}@nha.test", "Khách", [], AccountType: "GUEST");
        foreach (var p in new[] { an, binh, guest })
        {
            stack.BlueId.PutUser(p);
        }

        var inner = new FakeBlueId.DirectoryGroup(Guid.NewGuid().ToString(), tid, "Dự án", null, [binh.Sub, guest.Sub], "SECURITY");
        var team = new FakeBlueId.DirectoryGroup(Guid.NewGuid().ToString(), tid, "Nhóm", $"nhom@{domain}", [an.Sub, guest.Sub], Groups: [inner.Id]);
        stack.BlueId.PutGroup(inner);
        stack.BlueId.PutGroup(team);
        await SyncAsync(tid);
        Task<List<Guid>> People() => Db(db => (from m in db.GroupMembers.IgnoreQueryFilters()
            join g in db.Groups.IgnoreQueryFilters() on m.GroupId equals g.Id
            where g.BlueIdGroupId == team.Id && m.UserId != null && m.DeletedAt == null
            select m.UserId!.Value).ToListAsync());
        (await People()).Should().BeEquivalentTo([BlueIdKeys.Of(an.Sub), BlueIdKeys.Of(binh.Sub)]);
        (await Db(db => db.BlueIdSyncStates.IgnoreQueryFilters().Where(s => s.Tid == tid).Select(s => s.LastError).SingleAsync())).Should().BeNull();

        // The guest joins the organisation: BlueID says nothing new about the group.
        stack.BlueId.PutUser(guest with { AccountType = "MEMBER", Email = $"khach@{domain}", Licenses = ["mail.standard"] });
        await SyncAsync(tid);
        (await People()).Should().BeEquivalentTo([BlueIdKeys.Of(an.Sub), BlueIdKeys.Of(binh.Sub), BlueIdKeys.Of(guest.Sub)]);
    }
}
