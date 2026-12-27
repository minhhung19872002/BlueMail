using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BlueMail.Infrastructure.Health;
using BlueMail.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BlueMail.IntegrationTests;

/// <summary>
/// BlueAdmin's product admin contract 1.0 (BlueAdmin docs/05, docs/00 D42): who reaches /blueadmin/v1, the version header, the error
/// shape, service status and links.
/// </summary>
[Collection(StackCollection.Name)]
public sealed class AdminCenterTests(StackFixture stack)
{
    private static async Task<JsonElement> Body(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;

    private static (string Sub, string Tid, string Email) NewPerson()
    {
        var sub = Guid.NewGuid().ToString();
        return (sub, Guid.NewGuid().ToString(), $"adm-{sub[..6]}@acme-center.test");
    }

    private static async Task ExpectError(HttpResponseMessage r, HttpStatusCode status, string code)
    {
        r.StatusCode.Should().Be(status, await r.Content.ReadAsStringAsync());
        r.Headers.GetValues("BlueAdmin-Contract").Should().Equal("1.0");
        var body = await Body(r);
        body.GetProperty("success").GetBoolean().Should().BeFalse();
        body.GetProperty("errors")[0].GetProperty("code").GetString().Should().Be(code);
        body.GetProperty("errors")[0].GetProperty("field").ValueKind.Should().Be(JsonValueKind.Null);
        body.GetProperty("message").GetString().Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task Only_the_admin_centers_tokens_reach_blueadmin_and_they_reach_nothing_else()
    {
        var (sub, tid, email) = NewPerson();

        // BlueMail's own token (web, mail apps) of a mail administrator: not the admin center.
        using (var own = stack.BlueIdClient(stack.BlueId.UserToken(sub, tid, email, roles: ["Mail.Admin"])))
        {
            await ExpectError(await own.GetAsync("/blueadmin/v1/health"), HttpStatusCode.Forbidden, "insufficient_scope");
            (await own.GetAsync("/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        // BlueAdmin's token for the same person: /blueadmin only — not the person's mail, settings or BlueMail's own console.
        using (var center = stack.BlueIdClient(stack.BlueId.AdminCenterUserToken(sub, tid, email, roles: ["Mail.Admin"])))
        {
            var health = await center.GetAsync("/blueadmin/v1/health");
            health.StatusCode.Should().Be(HttpStatusCode.OK);
            (await Body(health)).GetProperty("data").GetProperty("checkedAt").GetString().Should().EndWith("Z", "contract 3.1: UTC with Z");
            foreach (var path in new[] { "/api/v1/me", "/api/v1/mail/labels", "/api/v1/admin/users" })
            {
                var r = await center.GetAsync(path);
                r.StatusCode.Should().Be(HttpStatusCode.Forbidden, path);
                (await Body(r)).GetProperty("code").GetString().Should().Be("insufficient_scope");
            }
        }

        // No token at all: 401 in the contract's shape, with the version header.
        using (var anonymous = stack.BlueIdApi.CreateClient())
        {
            await ExpectError(await anonymous.GetAsync("/blueadmin/v1/health"), HttpStatusCode.Unauthorized, "unauthorized");
        }
    }

    [Fact]
    public async Task Mail_administrators_and_BlueID_global_administrators_may_and_others_may_not()
    {
        async Task<HttpStatusCode> Health(string[]? roles, string[]? blueIdRoles)
        {
            var (sub, tid, email) = NewPerson();
            using var c = stack.BlueIdClient(stack.BlueId.AdminCenterUserToken(sub, tid, email, roles, blueIdRoles));
            var r = await c.GetAsync("/blueadmin/v1/health");
            if (r.StatusCode == HttpStatusCode.Forbidden)
            {
                await ExpectError(r, HttpStatusCode.Forbidden, "forbidden");
            }

            return r.StatusCode;
        }

        (await Health(["Mail.Admin"], null)).Should().Be(HttpStatusCode.OK);
        (await Health(null, ["GLOBAL_ADMIN"])).Should().Be(HttpStatusCode.OK, "BlueAdmin contract 2.3: a global administrator of the tenant counts");
        (await Health(null, ["MAIL_ADMIN"])).Should().Be(HttpStatusCode.OK, "BlueID 1.27: the BlueID admin role MAIL_ADMIN is a mail administrator");
        (await Health(null, ["CHAT_ADMIN"])).Should().Be(HttpStatusCode.Forbidden, "another product's admin role");
        (await Health(null, null)).Should().Be(HttpStatusCode.Forbidden);
        (await Health(null, ["USER_ADMIN"])).Should().Be(HttpStatusCode.Forbidden, "only the whole tenant's administrator counts");
        (await Health(["Mail.ComplianceReader"], null)).Should().Be(HttpStatusCode.Forbidden, "compliance readers read the audit only");
    }

    [Fact]
    public async Task The_BlueID_admin_role_MAIL_ADMIN_opens_BlueMails_own_administration()
    {
        // BlueID 1.27 (contract 3.1): bid_admin_roles MAIL_ADMIN on BlueMail's own token, no application role Mail.Admin.
        var (sub, tid, email) = NewPerson();
        using var plain = stack.BlueIdClient(stack.BlueId.UserToken(sub, tid, email));
        (await plain.GetAsync("/api/v1/admin/policies")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using var admin = stack.BlueIdClient(stack.BlueId.UserToken(sub, tid, email, tweak: c => c["bid_admin_roles"] = new[] { "MAIL_ADMIN" }));
        var r = await admin.GetAsync("/api/v1/admin/policies");
        r.StatusCode.Should().Be(HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task The_admin_centers_own_token_reads_status_only()
    {
        var tid = Guid.NewGuid().ToString();
        using (var app = stack.BlueIdClient(stack.BlueId.AdminCenterAppToken(tid)))
        {
            (await app.GetAsync("/blueadmin/v1/health")).StatusCode.Should().Be(HttpStatusCode.OK);
            await ExpectError(await app.GetAsync("/blueadmin/v1/links"), HttpStatusCode.Forbidden, "insufficient_scope");
            (await app.GetAsync("/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "an application token has no person");
        }

        // Another application's token has no AdminCenter.Read: refused as before.
        using var other = stack.BlueIdClient(stack.BlueId.AppToken(tid));
        await ExpectError(await other.GetAsync("/blueadmin/v1/health"), HttpStatusCode.Unauthorized, "unauthorized");
    }

    [Fact]
    public async Task Health_counts_the_services_that_answered_lately_and_speaks_the_callers_language()
    {
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            await ActivatorUtilities.CreateInstance<ServiceHeartbeat>(scope.ServiceProvider, MailComponents.Imap).BeatAsync();
        }

        var (sub, tid, email) = NewPerson();
        using var c = stack.BlueIdClient(stack.BlueId.AdminCenterUserToken(sub, tid, email, ["Mail.Admin"]));
        c.DefaultRequestHeaders.AcceptLanguage.ParseAdd("vi-VN");
        var r = await c.GetAsync("/blueadmin/v1/health");
        r.Headers.GetValues("BlueAdmin-Contract").Should().Equal("1.0");
        var data = (await Body(r)).GetProperty("data");
        var components = data.GetProperty("components").EnumerateArray().ToDictionary(x => x.GetProperty("key").GetString()!);
        components.Keys.Should().BeEquivalentTo(["web", "smtpInbound", "smtpSubmission", "delivery", "imap"]);
        components["web"].GetProperty("status").GetString().Should().Be("OPERATIONAL");
        components["imap"].GetProperty("status").GetString().Should().Be("OPERATIONAL");
        components["imap"].GetProperty("label").GetString().Should().Be("Phần mềm thư (IMAP)");
        components["imap"].GetProperty("labelKey").GetString().Should().Be("mail.center.health.imap");
        components["smtpSubmission"].GetProperty("status").GetString().Should().Be("INTERRUPTED", "no submission process runs in the tests");
        components["smtpSubmission"].GetProperty("message").GetString().Should().Be("Không phản hồi.");
        data.GetProperty("status").GetString().Should().Be("INTERRUPTED", "the overall status is the worst component's");
        (await r.Content.ReadAsStringAsync()).Should().NotContain(Environment.MachineName, "no host names (contract 13)");
    }

    [Fact]
    public async Task Links_are_the_pages_of_BlueMails_console_the_caller_may_open()
    {
        var (sub, tid, email) = NewPerson();
        using (var admin = stack.BlueIdClient(stack.BlueId.AdminCenterUserToken(sub, tid, email, ["Mail.Admin"])))
        {
            var items = (await Body(await admin.GetAsync("/blueadmin/v1/links"))).GetProperty("data").GetProperty("items").EnumerateArray()
                .ToDictionary(x => x.GetProperty("key").GetString()!);
            items.Keys.Should().Contain(["admin_center", "user_settings", "import"]);
            items["admin_center"].GetProperty("url").GetString().Should().EndWith("/admin");
            items["user_settings"].GetProperty("urlTemplate").GetString().Should().EndWith("/admin/users?sub={sub}");
        }

        // A global administrator of BlueID without a BlueMail role reaches the contract but cannot open BlueMail's own console.
        var (sub2, tid2, email2) = NewPerson();
        using var global = stack.BlueIdClient(stack.BlueId.AdminCenterUserToken(sub2, tid2, email2, blueIdAdminRoles: ["GLOBAL_ADMIN"]));
        (await Body(await global.GetAsync("/blueadmin/v1/links"))).GetProperty("data").GetProperty("items").GetArrayLength().Should().Be(0);
    }

    /// <summary>A person signs in (their tenant and mailbox appear) and the tenant gets a domain from BlueID.</summary>
    private async Task<(HttpClient Center, Guid Tenant, Guid User, string Domain, string Tid)> TenantWithDomainAsync(bool email = true)
    {
        var (sub, tid, email0) = NewPerson();
        using (var own = stack.BlueIdClient(stack.BlueId.UserToken(sub, tid, email0)))
        {
            (await own.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        }

        var tenant = BlueMail.Infrastructure.Configuration.BlueIdKeys.Of(tid);
        var domain = $"center-{sub[..8]}.test";
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<BlueMail.Application.Features.BlueId.BlueIdDirectoryMirror>()
                .EnsureDomainAsync(tenant, domain, DateTimeOffset.UtcNow, email, changed: false, CancellationToken.None);
        }

        return (stack.BlueIdClient(stack.BlueId.AdminCenterUserToken(sub, tid, email0, ["Mail.Admin"])), tenant, Guid.Parse(sub), domain, tid);
    }

    private static async Task<Dictionary<string, JsonElement>> Records(HttpClient c, string domain, bool check)
    {
        var r = await c.GetAsync($"/blueadmin/v1/domains/{domain}/records?check={(check ? "true" : "false")}");
        r.StatusCode.Should().Be(HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
        return (await Body(r)).GetProperty("data").GetProperty("items").EnumerateArray().ToDictionary(x => x.GetProperty("id").GetString()!);
    }

    [Fact]
    public async Task Domain_records_are_BlueMails_plan_checked_in_DNS_at_most_a_minute_old()
    {
        var (center, _, _, domain, _) = await TenantWithDomainAsync();
        using var _c = center;
        var mailHost = stack.BlueIdApi.Services.GetRequiredService<BlueMail.Infrastructure.Configuration.BmSettings>().MailHostname;

        var plan = await Records(center, domain, check: false);
        plan["mx"].GetProperty("type").GetString().Should().Be("MX");
        plan["mx"].GetProperty("name").GetString().Should().Be(domain);
        plan["mx"].GetProperty("value").GetString().Should().Be(mailHost);
        plan["mx"].GetProperty("priority").GetInt32().Should().Be(10);
        plan["mx"].GetProperty("required").GetBoolean().Should().BeTrue();
        plan["mx"].GetProperty("check").ValueKind.Should().Be(JsonValueKind.Null, "no check was asked for");
        plan["spf"].GetProperty("match").GetString().Should().Be("SPF_INCLUDE");
        plan["srvImaps"].GetProperty("port").GetInt32().Should().Be(993);
        plan.Keys.Should().NotContain("verification", "BlueID verified the domain; BlueMail asks for no ownership record");

        stack.Dns.Records[("MX", domain)] = [mailHost];
        var checkedNow = await Records(center, domain, check: true);
        checkedNow["mx"].GetProperty("check").GetProperty("status").GetString().Should().Be("OK");
        checkedNow["mx"].GetProperty("check").GetProperty("found")[0].GetString().Should().Be(mailHost);
        checkedNow["spf"].GetProperty("check").GetProperty("status").GetString().Should().Be("MISSING");

        // Within a minute the same check answers (contract 7: no cache over 60 seconds).
        stack.Dns.Records[("TXT", domain)] = ["v=spf1 include:_spf.nowhere.test -all"];
        (await Records(center, domain, check: true))["spf"].GetProperty("check").GetProperty("status").GetString().Should().Be("MISSING");

        var unknown = await center.GetAsync("/blueadmin/v1/domains/not-ours.test/records");
        await ExpectError(unknown, HttpStatusCode.NotFound, "domain_not_found");
    }

    [Fact]
    public async Task A_domain_whose_mail_is_elsewhere_needs_only_the_sending_records_and_none_of_them_is_required()
    {
        var (center, _, _, domain, _) = await TenantWithDomainAsync(email: false);
        using var _c = center;
        var items = await Records(center, domain, check: false);
        items.Keys.Select(k => k.Split('.')[0]).Should().BeEquivalentTo(["spf", "dkim", "dmarc"], "the domain gets its DKIM key when it arrives (BUG-123)");
        items.Values.Should().OnlyContain(i => !i.GetProperty("required").GetBoolean());
    }

    [Fact]
    public async Task Another_organisations_domain_is_not_found()
    {
        var (center, _, _, _, _) = await TenantWithDomainAsync();
        var (other, _, _, otherDomain, _) = await TenantWithDomainAsync();
        using var _c = center;
        other.Dispose();
        await ExpectError(await center.GetAsync($"/blueadmin/v1/domains/{otherDomain}/records"), HttpStatusCode.NotFound, "domain_not_found");
    }

    [Fact]
    public async Task Keeping_a_copy_of_forwarded_mail_needs_an_address_to_forward_to()
    {
        var (center, tenant, user, domain, _) = await TenantWithDomainAsync();
        using var _c = center;
        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
        var sub = Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.Users).Single(u => u.Id == user).BlueIdSub!;
        async Task<string> Etag() => (await Body(await center.GetAsync($"/blueadmin/v1/users/{sub}/card"))).GetProperty("data").GetProperty("etag").GetString()!;
        async Task<HttpResponseMessage> Patch(string values) => await center.SendAsync(PatchCard(sub, $$"""{"values":{{values}}}""", await Etag()));
        int Audited() => Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.AuditLogs)
            .Count(a => a.TenantId == tenant && a.Action == "card.update" && a.EntityId == user.ToString());

        var alone = await Patch("""{"forwardingKeepCopy":false}""");
        alone.StatusCode.Should().Be(HttpStatusCode.BadRequest, "without an address there is nothing to keep it with");
        (await Body(alone)).GetProperty("errors")[0].GetProperty("field").GetString().Should().Be("forwardingAddress");
        Audited().Should().Be(0);

        (await Patch($$"""{"forwardingAddress":"boss@{{domain}}"}""")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Patch("""{"forwardingKeepCopy":false}""")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Patch("""{"forwardingAddress":null,"forwardingKeepCopy":true}""")).StatusCode.Should().Be(HttpStatusCode.OK, "ending the forward is not refused");
        Audited().Should().Be(3);
    }

    [Fact]
    public async Task The_summary_counts_mailboxes_and_lists_what_an_administrator_should_look_at()
    {
        var (center, tenant, user, domain, tid) = await TenantWithDomainAsync();
        using var _c = center;
        var mailHost = stack.BlueIdApi.Services.GetRequiredService<BlueMail.Infrastructure.Configuration.BmSettings>().MailHostname;
        stack.Dns.Records[("MX", domain)] = [mailHost];
        await Records(center, domain, check: true); // MX found; SPF, DKIM, DMARC not

        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            // BUG-221: real mail fills 95 % of the quota (used_bytes was never written, so the test set it by hand).
            var size = await PutMailAsync(scope.ServiceProvider, tenant, user);
            await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ExecuteUpdateAsync(
                Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.Mailboxes).Where(m => m.TenantId == tenant && m.OwnerId == user),
                s => s.SetProperty(m => m.QuotaBytes, size * 100 / 95));
            db.ForwardingAddresses.Add(new BlueMail.Domain.Mail.ForwardingAddress
            {
                TenantId = tenant, UserId = user, TargetEmail = "me@claimed-" + domain, VerifiedAt = DateTimeOffset.UtcNow, IsActive = true,
            });
            // BUG-576: a domain that is only claimed is somebody else's: mail forwarded there leaves the organisation.
            db.Domains.Add(new BlueMail.Domain.Tenants.TenantDomain { TenantId = tenant, Domain = "claimed-" + domain, VerificationToken = "x" });
            await db.SaveChangesAsync();
        }

        center.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en");
        var data = (await Body(await center.GetAsync("/blueadmin/v1/summary"))).GetProperty("data");
        data.GetProperty("product").GetString().Should().Be("MAIL");
        var metrics = data.GetProperty("metrics").EnumerateArray().ToDictionary(m => m.GetProperty("key").GetString()!);
        metrics["mailboxes"].GetProperty("value").GetInt64().Should().Be(1);
        metrics["storageUsed"].GetProperty("unit").GetString().Should().Be("bytes");
        metrics["storageUsed"].GetProperty("value").GetInt64().Should().BeGreaterThan(0);

        var actions = data.GetProperty("actions").EnumerateArray().ToDictionary(a => a.GetProperty("code").GetString()!);
        actions.Keys.Should().BeEquivalentTo(["MAIL_DOMAIN_SPF_MISSING", "MAIL_DOMAIN_DKIM_MISSING", "MAIL_DOMAIN_DMARC_MISSING", "MAIL_MAILBOX_NEARLY_FULL",
            "MAIL_EXTERNAL_FORWARDING_ON"]);
        actions["MAIL_DOMAIN_SPF_MISSING"].GetProperty("target").GetProperty("id").GetString().Should().Be(domain);
        actions["MAIL_DOMAIN_SPF_MISSING"].GetProperty("title").GetString().Should().Contain(domain);
        actions["MAIL_DOMAIN_DMARC_MISSING"].GetProperty("severity").GetString().Should().Be("INFO");
        actions["MAIL_MAILBOX_NEARLY_FULL"].GetProperty("count").GetInt32().Should().Be(1);
        actions["MAIL_MAILBOX_NEARLY_FULL"].GetProperty("title").GetString().Should().Be("Mailboxes almost full: 1");

        // The admin center's own token reads the same card for the tenant (background "to do" reports).
        using var app = stack.BlueIdClient(stack.BlueId.AdminCenterAppToken(tid));
        (await app.GetAsync("/blueadmin/v1/summary")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_audit_shows_the_tenants_rows_newest_first_page_by_page_without_secrets()
    {
        var (center, tenant, user, _, tid) = await TenantWithDomainAsync();
        using var _c = center;
        var (_, otherTenant, otherUser, _, _) = await TenantWithDomainAsync();
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var audit = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Audit.AuditWriter>();
            await audit.WriteAsync(new(Action: "domain.add", Result: BlueMail.Domain.Audit.AuditResult.Success, TenantId: tenant, UserId: user, Ip: "203.0.113.5",
                Entity: "domain", EntityId: "first.test", NewValueJson: """{"domain":"first.test","dkimPrivateKey":"-----BEGIN","nested":{"a":1}}"""));
            await audit.WriteAsync(new(Action: "forwarding.enable", Result: BlueMail.Domain.Audit.AuditResult.Denied, TenantId: tenant, UserId: user,
                Entity: "user", EntityId: user.ToString()));
            await audit.WriteAsync(new(Action: "domain.add", Result: BlueMail.Domain.Audit.AuditResult.Success, TenantId: otherTenant, UserId: otherUser,
                Entity: "domain", EntityId: "other.test"));
        }

        var from = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddHours(-1).ToString("O"));
        var to = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddHours(1).ToString("O"));
        center.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en");
        var first = (await Body(await center.GetAsync($"/blueadmin/v1/audit?from={from}&to={to}&top=1"))).GetProperty("data");
        var newest = first.GetProperty("items")[0];
        newest.GetProperty("action").GetString().Should().Be("forwarding.enable");
        newest.GetProperty("actionLabel").GetString().Should().Be("Turned on forwarding");
        newest.GetProperty("result").GetString().Should().Be("FAILURE");
        newest.GetProperty("actor").GetProperty("id").GetString().Should().Be(user.ToString());
        newest.GetProperty("target").GetProperty("type").GetString().Should().Be("user");

        var cursor = first.GetProperty("nextCursor").GetString()!;
        var second = (await Body(await center.GetAsync($"/blueadmin/v1/audit?from={from}&to={to}&top=1&cursor={Uri.EscapeDataString(cursor)}"))).GetProperty("data");
        var older = second.GetProperty("items")[0];
        older.GetProperty("action").GetString().Should().Be("domain.add");
        older.GetProperty("ip").GetString().Should().Be("203.0.113.5");
        older.GetProperty("details").GetProperty("domain").GetString().Should().Be("first.test");
        older.GetProperty("details").TryGetProperty("dkimPrivateKey", out _).Should().BeFalse("no secrets in details");
        older.GetProperty("details").TryGetProperty("nested", out _).Should().BeFalse("details are flat");
        second.GetProperty("nextCursor").ValueKind.Should().Be(JsonValueKind.Null, "the other organisation's row is not there");

        var filtered = (await Body(await center.GetAsync($"/blueadmin/v1/audit?from={from}&to={to}&q=FIRST.test"))).GetProperty("data").GetProperty("items");
        filtered.GetArrayLength().Should().Be(1);

        // A compliance reader of the tenant reads it too; the dates are required and span at most 90 days.
        var (sub, _, email) = NewPerson();
        using var reader = stack.BlueIdClient(stack.BlueId.AdminCenterUserToken(sub, tid, email, ["Mail.ComplianceReader"]));
        (await reader.GetAsync($"/blueadmin/v1/audit?from={from}&to={to}")).StatusCode.Should().Be(HttpStatusCode.OK);
        var noDates = await center.GetAsync("/blueadmin/v1/audit");
        noDates.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var fields = (await Body(noDates)).GetProperty("errors").EnumerateArray().Select(e => (e.GetProperty("field").GetString(), e.GetProperty("code").GetString()));
        fields.Should().BeEquivalentTo([("from", "field_required"), ("to", "field_required")]);
        var long_ = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddDays(-91).ToString("O"));
        await ExpectError(await center.GetAsync($"/blueadmin/v1/audit?from={long_}&to={to}"), HttpStatusCode.BadRequest, "range_too_large");
        await ExpectError(await center.GetAsync($"/blueadmin/v1/audit?from={from}&to={to}&cursor=nonsense"), HttpStatusCode.BadRequest, "cursor_invalid");
        var badDate = await center.GetAsync($"/blueadmin/v1/audit?from=yesterday&to={to}");
        badDate.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Body(badDate)).GetProperty("errors")[0].GetProperty("field").GetString().Should().Be("from");
    }

    [Fact]
    public async Task The_mail_apps_report_counts_people_per_way_in_and_leaves_days_it_does_not_know_empty()
    {
        // P-MAIL-24.
        var (center, tenant, user, _, tid) = await TenantWithDomainAsync();
        using var _c = center;
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
        var recorder = scope.ServiceProvider.GetRequiredService<BlueMail.Application.Features.AdminCenter.ActivityRecorder>();
        await recorder.RecordAsync(tenant, user, BlueMail.Domain.Identity.LoginProtocol.Imap); // the web was marked by the sign-in
        await recorder.RecordAsync(tenant, user, BlueMail.Domain.Identity.LoginProtocol.Imap);
        var row = Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.AsNoTracking(Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.UserActivityDays))
            .Single(a => a.UserId == user && a.Day == today);
        (row.Web, row.Imap, row.Smtp).Should().Be((true, true, false), "one row a day, with every way in");

        // BUG-756: a write that fails stops nobody's request and is tried again; it was remembered as done for the rest of the day.
        var other = Guid.NewGuid();
        await stack.SqlAsync("ALTER TABLE mail.user_activity_days RENAME TO user_activity_days_away");
        try
        {
            await recorder.RecordAsync(tenant, other, BlueMail.Domain.Identity.LoginProtocol.Web);
        }
        finally
        {
            await stack.SqlAsync("ALTER TABLE mail.user_activity_days_away RENAME TO user_activity_days");
        }

        await recorder.RecordAsync(tenant, other, BlueMail.Domain.Identity.LoginProtocol.Web);
        Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.UserActivityDays).Count(a => a.UserId == other && a.Day == today).Should().Be(1);
        await stack.SqlAsync($"DELETE FROM mail.user_activity_days WHERE user_id = '{other}'");

        BlueMail.Domain.Admin.UserActivityDay Used(int ago, bool web, bool imap, bool smtp) =>
            new() { TenantId = tenant, UserId = Guid.NewGuid(), Day = today.AddDays(-ago), Web = web, Imap = imap, Smtp = smtp };
        db.UserActivityDays.AddRange(Used(1, true, false, false), Used(1, true, true, true), Used(1, false, true, false), Used(3, false, false, false));
        await db.SaveChangesAsync();
        var rows = (await Body(await center.GetAsync("/blueadmin/v1/reports/emailApps?period=D7"))).GetProperty("data").GetProperty("rows").EnumerateArray().ToList();
        string Show(int ago) => string.Join(',', new[] { "web", "imap", "smtp" }.Select(k => rows[^ago].GetProperty(k).ToString()));
        (rows.Count, Show(1), Show(2), Show(3)).Should().Be((7, "2,2,1", "0,0,0", ",,"));
        using var csv = new HttpRequestMessage(HttpMethod.Get, "/blueadmin/v1/reports/emailApps?period=D7");
        csv.Headers.Accept.ParseAdd("text/csv");
        (await (await center.SendAsync(csv)).Content.ReadAsStringAsync()).Should().Contain(today.AddDays(-3).ToString("yyyy-MM-dd") + ",,,\r\n");
        _ = tid;
    }

    [Fact]
    public async Task Calendar_sharing_outside_is_one_setting_that_also_stops_links_already_given_out()
    {
        // P-MAIL-23.
        var (center, _, user, _, tid) = await TenantWithDomainAsync();
        using var _c = center;
        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        var email = Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(
            scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>().Users).Single(u => u.Id == user).PrimaryEmail;
        using var person = stack.BlueIdClient(stack.BlueId.UserToken(user.ToString(), tid, email));
        async Task<(string Etag, JsonElement Field)> Shown()
        {
            var d = (await Body(await center.GetAsync("/blueadmin/v1/settings"))).GetProperty("data");
            return (d.GetProperty("etag").GetString()!, d.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("key").GetString() == "calendarExternalSharing"));
        }

        async Task<HttpStatusCode> Set(string value)
        {
            var r = new HttpRequestMessage(HttpMethod.Patch, "/blueadmin/v1/settings")
            {
                Content = JsonContent.Create(new { values = new { calendarExternalSharing = value } }),
            };
            r.Headers.TryAddWithoutValidation("If-Match", (await Shown()).Etag);
            return (await center.SendAsync(r)).StatusCode;
        }

        async Task<string> Allowed() => string.Join(',', (await Body(await person.GetAsync("/api/v1/calendar/feed"))).GetProperty("data").GetProperty("allowed").EnumerateArray().Select(x => x.GetString()));

        var field = (await Shown()).Field;
        (field.GetProperty("type").GetString(), field.GetProperty("value").GetString(), field.GetProperty("tags")[0].GetString()).Should().Be(("enum", "FREE_BUSY", "security"));
        field.GetProperty("constraints").GetProperty("options").EnumerateArray().Select(o => o.GetProperty("value").GetString()).Should().Equal("OFF", "FREE_BUSY", "FULL");
        (await Allowed()).Should().Be("BUSY");
        (await Set("EVERYTHING")).Should().Be(HttpStatusCode.BadRequest);
        (await Set("FULL")).Should().Be(HttpStatusCode.OK);
        ((await Shown()).Field.GetProperty("value").GetString(), await Allowed()).Should().Be(("FULL", "BUSY,FULL"));

        var url = new Uri((await Body(await person.PutAsJsonAsync("/api/v1/calendar/feed", new { detail = "FULL" }))).GetProperty("data").GetProperty("url").GetString()!).PathAndQuery;
        using var anyone = stack.BlueIdApi.CreateClient();
        (await anyone.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Set("OFF")).Should().Be(HttpStatusCode.OK);
        ((await Shown()).Field.GetProperty("value").GetString(), await Allowed()).Should().Be(("OFF", ""));
        (await anyone.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.NotFound, "a link given out before stops too");
        (await Set("FREE_BUSY")).Should().Be(HttpStatusCode.OK);
        (await Allowed()).Should().Be("BUSY");
    }

    [Fact]
    public async Task Reports_count_active_people_and_mail_per_day_and_mailbox_usage_also_as_csv()
    {
        var (center, tenant, user, _, tid) = await TenantWithDomainAsync();
        using var _c = center;
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var yesterday = today.AddDays(-1);
        long storedBytes;
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            // The person's own sign-in (the helper's /me) marked today; the admin center's calls do not count as use.
            (await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.CountAsync(
                Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.UserActivityDays), a => a.UserId == user && a.Day == today))
                .Should().Be(1);
            db.UserActivityDays.Add(new BlueMail.Domain.Admin.UserActivityDay { TenantId = tenant, UserId = user, Day = yesterday });
            db.UserActivityDays.Add(new BlueMail.Domain.Admin.UserActivityDay { TenantId = tenant, UserId = Guid.NewGuid(), Day = yesterday });
            db.UserActivityDays.Add(new BlueMail.Domain.Admin.UserActivityDay { TenantId = Guid.NewGuid(), UserId = Guid.NewGuid(), Day = yesterday });
            var at = new DateTimeOffset(yesterday.ToDateTime(new TimeOnly(10, 0)), TimeSpan.Zero);
            foreach (var (dir, status) in new[]
                     {
                         (BlueMail.Domain.Admin.MailDirection.Outbound, BlueMail.Domain.Admin.MailLogStatus.Delivered),
                         (BlueMail.Domain.Admin.MailDirection.Inbound, BlueMail.Domain.Admin.MailLogStatus.Delivered),
                         (BlueMail.Domain.Admin.MailDirection.Inbound, BlueMail.Domain.Admin.MailLogStatus.Delivered),
                         (BlueMail.Domain.Admin.MailDirection.Internal, BlueMail.Domain.Admin.MailLogStatus.Delivered),
                         (BlueMail.Domain.Admin.MailDirection.Inbound, BlueMail.Domain.Admin.MailLogStatus.Rejected),
                     })
            {
                db.MailLog.Add(new BlueMail.Domain.Admin.MailLogEntry { TenantId = tenant, Direction = dir, Status = status, Rcpt = "x@center.test", OccurredAt = at });
            }

            await db.SaveChangesAsync();
            storedBytes = await PutMailAsync(scope.ServiceProvider, tenant, user); // BUG-221: usage is the mail's size
        }

        center.DefaultRequestHeaders.AcceptLanguage.ParseAdd("vi");
        var list = (await Body(await center.GetAsync("/blueadmin/v1/reports"))).GetProperty("data").GetProperty("items");
        list.EnumerateArray().Select(r => r.GetProperty("name").GetString()).Should().Equal("activeUsers", "mailActivity", "mailboxUsage", "emailApps", "adoption", "groupActivity", "nps");
        list[0].GetProperty("title").GetString().Should().Be("Người dùng thư hoạt động");
        list[0].GetProperty("periods").EnumerateArray().Select(p => p.GetString()).Should().Contain("D30");

        // The application token reads reports too.
        using var app = stack.BlueIdClient(stack.BlueId.AdminCenterAppToken(tid));
        var active = (await Body(await app.GetAsync("/blueadmin/v1/reports/activeUsers?period=D7"))).GetProperty("data");
        active.GetProperty("from").GetString().Should().Be(today.AddDays(-7).ToString("yyyy-MM-dd"));
        active.GetProperty("to").GetString().Should().Be(yesterday.ToString("yyyy-MM-dd"));
        var activeRows = active.GetProperty("rows").EnumerateArray().ToList();
        activeRows.Should().HaveCount(7, "every day, also the quiet ones");
        activeRows[^1].GetProperty("activeUsers").GetInt32().Should().Be(2, "the other organisation's person is not counted");
        activeRows[0].GetProperty("activeUsers").GetInt32().Should().Be(0);

        var mail = (await Body(await center.GetAsync("/blueadmin/v1/reports/mailActivity?period=D7"))).GetProperty("data").GetProperty("rows")[6];
        mail.GetProperty("sent").GetInt32().Should().Be(2, "outbound and internal");
        mail.GetProperty("received").GetInt32().Should().Be(3, "two inbound and internal; a rejection is not received");

        var usage = (await Body(await center.GetAsync("/blueadmin/v1/reports/mailboxUsage?top=1"))).GetProperty("data");
        var row = usage.GetProperty("rows")[0];
        row.GetProperty("user").GetProperty("id").GetString().Should().Be(user.ToString());
        row.GetProperty("storageUsed").GetInt64().Should().Be(storedBytes);
        row.GetProperty("lastActivity").GetString().Should().Be(today.ToString("yyyy-MM-dd"));

        using var csvRequest = new HttpRequestMessage(HttpMethod.Get, "/blueadmin/v1/reports/mailActivity?period=D7");
        csvRequest.Headers.Accept.ParseAdd("text/csv"); // contract 10.2: how BlueAdmin asks for CSV
        var csv = await center.SendAsync(csvRequest);
        csv.StatusCode.Should().Be(HttpStatusCode.OK);
        csv.Content.Headers.ContentType!.MediaType.Should().Be("text/csv");
        var bytes = await csv.Content.ReadAsByteArrayAsync();
        bytes.Take(3).Should().Equal(0xEF, 0xBB, 0xBF);
        var lines = System.Text.Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        lines[0].Should().Be("Ngày,Đã gửi,Đã nhận");
        lines.Should().HaveCount(8);
        lines[^1].Should().Be($"{yesterday:yyyy-MM-dd},2,3");

        await ExpectError(await center.GetAsync("/blueadmin/v1/reports/nothing"), HttpStatusCode.NotFound, "report_not_found");
        await ExpectError(await center.GetAsync("/blueadmin/v1/reports/activeUsers?period=D365"), HttpStatusCode.BadRequest, "period_unsupported");
        await ExpectError(await center.GetAsync("/blueadmin/v1/reports/mailboxUsage?cursor=zz"), HttpStatusCode.BadRequest, "cursor_invalid");
    }

    [Fact]
    public async Task Adoption_counts_the_days_each_person_sent_mail_and_lists_only_people_who_did()
    {
        var (center, tenant, user, domain, tid) = await TenantWithDomainAsync();
        using var _c = center;
        // A second person of the organisation who sent nothing: not listed (contract 10.3).
        var quiet = Guid.NewGuid().ToString();
        using (var other = stack.BlueIdClient(stack.BlueId.UserToken(quiet, tid, $"quiet-{quiet[..6]}@acme-center.test")))
        {
            (await other.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        }

        var today = DateTimeOffset.UtcNow.UtcDateTime.Date;
        DateTimeOffset At(int daysAgo, int hour) => new(today.AddDays(-daysAgo).AddHours(hour), TimeSpan.Zero);
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            var store = scope.ServiceProvider.GetRequiredService<BlueMail.MailStore.PgMailStore>();
            var mailbox = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(
                Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.Mailboxes), m => m.OwnerId == user);
            async Task<Guid> Put(DateTimeOffset at, string label, bool draft = false)
            {
                var s = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
                    $"From: a@{domain}\r\nTo: b@partner.test\r\nSubject: s\r\nMessage-ID: <{Guid.NewGuid():N}@{domain}>\r\n\r\nx\r\n"));
                var facts = BlueMail.MailStore.MessageFacts.Extract(BlueMail.Mime.MimeMessage.Parse(s), s);
                s.Position = 0;
                return (await store.DeliverAsync(new BlueMail.MailStore.DeliveryRequest(tenant, s, facts,
                    [new BlueMail.MailStore.MailboxDelivery(mailbox.Id, [label], Seen: true, Draft: draft)], at)))[0].MessageId;
            }

            await Put(At(1, 9), BlueMail.Domain.Mail.SystemLabels.Sent);
            await Put(At(1, 15), BlueMail.Domain.Mail.SystemLabels.Sent); // the same day counts once
            await Put(At(3, 9), BlueMail.Domain.Mail.SystemLabels.Sent);
            await Put(At(12, 9), BlueMail.Domain.Mail.SystemLabels.Sent); // only in the last 30 days
            await Put(At(0, 0), BlueMail.Domain.Mail.SystemLabels.Sent); // today: not a full day yet (contract 10.2)
            await Put(At(2, 9), BlueMail.Domain.Mail.SystemLabels.Inbox); // received, not sent
            await Put(At(4, 9), BlueMail.Domain.Mail.SystemLabels.Drafts, draft: true);
            var migrated = await Put(At(5, 9), BlueMail.Domain.Mail.SystemLabels.Sent); // brought over from the old system
            db.ImportedMessages.Add(new BlueMail.Domain.Migration.ImportedMessage
            {
                TenantId = tenant, MailboxId = mailbox.Id, SourceKey = "m365:x", ContentSha256 = new byte[32], MessageId = migrated, CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var list = (await Body(await center.GetAsync("/blueadmin/v1/reports"))).GetProperty("data").GetProperty("items").EnumerateArray()
            .Single(r => r.GetProperty("name").GetString() == "adoption");
        list.GetProperty("kind").GetString().Should().Be("PER_USER");
        list.GetProperty("periods").EnumerateArray().Select(p => p.GetString()).Should().Equal("D7", "D30");
        list.GetProperty("columns").EnumerateArray().Select(c => c.GetProperty("key").GetString()).Should().Equal("user", "communication", "lastActivityDate");

        var week = (await Body(await center.GetAsync("/blueadmin/v1/reports/adoption?period=D7"))).GetProperty("data").GetProperty("rows");
        week.GetArrayLength().Should().Be(1, "the person who sent nothing is left out");
        week[0].GetProperty("user").GetProperty("id").GetString().Should().Be(user.ToString());
        week[0].GetProperty("communication").GetInt32().Should().Be(2, "yesterday (twice) and three days ago; not today, a draft, received or migrated mail");
        week[0].GetProperty("lastActivityDate").GetString().Should().Be(DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
        var month = (await Body(await center.GetAsync("/blueadmin/v1/reports/adoption?period=D30"))).GetProperty("data").GetProperty("rows");
        month[0].GetProperty("communication").GetInt32().Should().Be(3);

        await ExpectError(await center.GetAsync("/blueadmin/v1/reports/adoption?period=D90"), HttpStatusCode.BadRequest, "period_unsupported");
    }

    [Fact]
    public async Task Notification_mail_goes_from_the_organisations_signed_domain_and_only_for_the_admin_centers_app()
    {
        // Contract 9.1 (P-MAIL-16): BlueAdmin's application token, a verified domain whose DKIM key is published.
        var (center, tenant, _, domain, tid) = await TenantWithDomainAsync();
        using var _c = center;
        var lanSub = Guid.NewGuid().ToString();
        using (var lan = stack.BlueIdClient(stack.BlueId.UserToken(lanSub, tid, $"lan@{domain}")))
        {
            (await lan.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        }

        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            (await scope.ServiceProvider.GetRequiredService<BlueMail.Application.Features.Sending.DkimKeyService>()
                .GetOrCreateAsync(tenant, domain, CancellationToken.None)).Should().NotBeNull();
            await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ExecuteUpdateAsync(
                Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.Domains).Where(d => d.TenantId == tenant && d.Domain == domain),
                s => s.SetProperty(d => d.DkimOk, false));
        }

        using var app = stack.BlueIdClient(stack.BlueId.AdminCenterAppToken(tid));
        var tag = Guid.NewGuid().ToString("N")[..8];
        object Mail(string from, object to, string subject = "Giấy phép sắp hết hạn", string text = "Gia hạn trước ngày 31.") =>
            new { from = new { address = from, name = "Contoso IT" }, to, subject, text };

        // DKIM key not published yet (DNS check failed): refused, the mail would fail DMARC.
        var unpublished = await app.PostAsJsonAsync("/blueadmin/v1/notifications/mail", Mail($"thongbao@{domain}", new[] { $"lan@{domain}" }));
        unpublished.StatusCode.Should().Be((HttpStatusCode)422, await unpublished.Content.ReadAsStringAsync());
        var refused = await Body(unpublished);
        refused.GetProperty("code").GetString().Should().Be("sender_domain_not_allowed");
        refused.GetProperty("errors")[0].GetProperty("field").GetString().Should().Be("from.address");
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ExecuteUpdateAsync(
                Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.Domains).Where(d => d.TenantId == tenant && d.Domain == domain),
                s => s.SetProperty(d => d.DkimOk, true));
        }

        // Another organisation's domain, or one nobody verified: refused too.
        (await app.PostAsJsonAsync("/blueadmin/v1/notifications/mail", Mail("it@acme.test", new[] { $"lan@{domain}" }))).StatusCode.Should().Be((HttpStatusCode)422);

        var subject = "Giấy phép sắp hết hạn " + tag;
        var ok = await app.PostAsJsonAsync("/blueadmin/v1/notifications/mail", Mail($"thongbao@{domain}", new[] { $"lan@{domain}", $"ngoai-{tag}@partner.test" }, subject));
        ok.StatusCode.Should().Be(HttpStatusCode.Accepted, await ok.Content.ReadAsStringAsync());
        var id = (await Body(ok)).GetProperty("data").GetProperty("id").GetGuid();

        // lan has it in her Inbox, from the organisation's address, DKIM-signed by its domain and marked automatic.
        using (var lan = stack.BlueIdClient(stack.BlueId.UserToken(lanSub, tid, $"lan@{domain}")))
        {
            var list = (await Body(await lan.GetAsync("/api/v1/mail/conversations?view=all&limit=50"))).GetProperty("data").GetProperty("items");
            var conv = list.EnumerateArray().Single(x => x.GetProperty("subject").GetString() == subject);
            var headers = (await Body(await lan.GetAsync($"/api/v1/mail/messages/{conv.GetProperty("latestMessageId").GetGuid()}/original")))
                .GetProperty("data").GetProperty("headers").GetString()!;
            headers.Should().Contain($"From: Contoso IT <thongbao@{domain}>").And.Contain("Auto-Submitted: auto-generated").And.Contain($"d={domain};");
            headers.Should().NotContain($"ngoai-{tag}", "recipients do not see each other");
        }

        // The outside recipient is queued for delivery (BlueMail retries) with a null sender and the domain's signature.
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            var queued = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(
                Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.OutboundRecipients), r => r.Rcpt == $"ngoai-{tag}@partner.test");
            var message = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(
                Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.OutboundMessages), m => m.Id == queued.OutboundMessageId);
            message.EnvelopeFrom.Should().BeEmpty();
            message.IsNotification.Should().BeTrue();

            // BUG-506: a mailbox that fails neither keeps the others from it nor makes the caller send all of it again.
            var lanMailbox = (await scope.ServiceProvider.GetRequiredService<BlueMail.MailStore.RecipientResolver>().ResolveAsync($"lan@{domain}", 0, default)).MailboxIds.Single();
            await using (await stack.RefuseWritesAsync(lanMailbox))
            {
                (await app.PostAsJsonAsync("/blueadmin/v1/notifications/mail", Mail($"thongbao@{domain}", new[] { $"lan@{domain}", $"sau-{tag}@partner.test" })))
                    .StatusCode.Should().Be(HttpStatusCode.Accepted);
            }

            (await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.CountAsync(
                Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.OutboundRecipients), r => r.Rcpt == $"sau-{tag}@partner.test")).Should().Be(1);
        }

        // Nobody could receive it: taken all the same (contract 9.1), and the audit says that it reached no one (BUG-1040).
        var nobody = (await Body(await app.PostAsJsonAsync("/blueadmin/v1/notifications/mail", Mail($"thongbao@{domain}", new[] { $"khong-co-{tag}@{domain}" }))))
            .GetProperty("data").GetProperty("id").GetGuid().ToString();
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            (await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(
                Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.AuditLogs), a => a.EntityId == nobody))
                .Result.Should().Be(BlueMail.Domain.Audit.AuditResult.Failure);
        }

        // In BlueMail's audit, the admin center's application is the actor; nothing of the text is kept.
        var from = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(-5).ToString("O"));
        var to = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(1).ToString("O"));
        var audit = (await Body(await center.GetAsync($"/blueadmin/v1/audit?from={from}&to={to}&action=notification.mail.send"))).GetProperty("data").GetProperty("items");
        var row = audit.EnumerateArray().Single(a => a.GetProperty("target").GetProperty("id").GetString() == id.ToString());
        row.GetProperty("actor").GetProperty("type").GetString().Should().Be("app");
        row.ToString().Should().NotContain(subject).And.NotContain("Gia hạn");

        // Bad input names its field.
        async Task Bad(object body, string field)
        {
            var r = await app.PostAsJsonAsync("/blueadmin/v1/notifications/mail", body);
            r.StatusCode.Should().Be(HttpStatusCode.BadRequest, await r.Content.ReadAsStringAsync());
            (await Body(r)).GetProperty("errors").EnumerateArray().Select(e => e.GetProperty("field").GetString()).Should().Contain(field);
        }

        await Bad(Mail($"thongbao@{domain}", Enumerable.Range(0, 101).Select(i => $"u{i}@partner.test").ToArray()), "to");
        await Bad(Mail($"thongbao@{domain}", Array.Empty<string>()), "to");
        await Bad(Mail($"thongbao@{domain}", new[] { "not an address" }), "to[0]");
        await Bad(Mail($"thongbao@{domain}", new[] { $"lan@{domain}" }, subject: "Hai\r\nBcc: x@evil.test"), "subject");
        await Bad(Mail($"thongbao@{domain}", new[] { $"lan@{domain}" }, text: new string('x', 100_001)), "text");
        await Bad(new { from = new { address = $"thongbao@{domain}", name = new string('n', 65) }, to = new[] { $"lan@{domain}" }, subject = "s", text = "t" }, "from.name");

        // A person (even an administrator through the admin center) cannot send this way.
        (await center.PostAsJsonAsync("/blueadmin/v1/notifications/mail", Mail($"thongbao@{domain}", new[] { $"lan@{domain}" }))).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // The tenant's daily limit, counted in recipients (five so far).
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ExecuteUpdateAsync(
                Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.Tenants).Where(t => t.Id == tenant),
                s => s.SetProperty(t => t.OutboundDailyLimit, 6));
        }

        (await app.PostAsJsonAsync("/blueadmin/v1/notifications/mail", Mail($"thongbao@{domain}", new[] { $"lan@{domain}" }))).StatusCode.Should().Be(HttpStatusCode.Accepted);
        await ExpectError(await app.PostAsJsonAsync("/blueadmin/v1/notifications/mail", Mail($"thongbao@{domain}", new[] { $"lan@{domain}" })),
            HttpStatusCode.TooManyRequests, "rate_limited");
    }

    [Fact]
    public async Task One_person_sends_to_a_bounded_number_of_recipients_a_day_without_an_organisation_limit()
    {
        // BUG-341: with no organisation limit set, a stolen app password sent without end until bounces or complaints locked it.
        var (center, tenant, _, domain, tid) = await TenantWithDomainAsync();
        using var _c = center;
        var sub = Guid.NewGuid().ToString();
        var email = $"lan@{domain}";
        using var lan = stack.BlueIdClient(stack.BlueId.UserToken(sub, tid, email));
        (await lan.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        Guid userId;
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            userId = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(
                Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.Users).Where(u => u.PrimaryEmail == email).Select(u => u.Id));
        }

        var redis = stack.BlueIdApi.Services.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>().GetDatabase();
        var key = $"bm:sendlimit:person:{DateTime.UtcNow:yyyyMMdd}:{userId:N}";
        await redis.StringSetAsync(key, BlueMail.Application.Features.Sending.TenantSendingLimit.MaxRecipientsPerPersonPerDay - 1, TimeSpan.FromHours(1));
        try
        {
            async Task<HttpResponseMessage> Send(params string[] to)
            {
                var draft = await lan.PostAsJsonAsync("/api/v1/mail/drafts", new
                {
                    state = new { from = email, to = to.Select(a => new { address = a }).ToArray(), subject = "Hạn mức", html = "<p>x</p>" },
                });
                draft.EnsureSuccessStatusCode();
                var draftId = (await Body(draft)).GetProperty("data").GetProperty("id").GetGuid();
                return await lan.PostAsJsonAsync($"/api/v1/mail/drafts/{draftId}/send", new { undoSeconds = 0 });
            }

            var over = await Send("a@partner.test", "b@partner.test");
            over.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, await over.Content.ReadAsStringAsync());
            (await Body(over)).GetProperty("code").GetString().Should().Be("personal_daily_send_limit");
            (await Send("c@partner.test")).StatusCode.Should().Be(HttpStatusCode.OK, "the last recipient of the day's bound");

            // A mail program counts for the same person.
            await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
            var allowance = scope.ServiceProvider.GetRequiredService<BlueMail.Application.Features.Sending.TenantSendingLimit>();
            (await allowance.ReserveAsync(tenant, userId, 1, 0, default)).Should().Be("personal_daily_send_limit");
            (await allowance.ReserveAsync(tenant, null, 1, 0, default)).Should().BeNull("the organisation itself has no limit");
        }
        finally
        {
            await redis.KeyDeleteAsync(key);
        }
    }

    [Fact]
    public async Task The_organisations_daily_sending_limit_counts_recipients_from_the_web_mail_programs_and_notifications()
    {
        // BUG-122: tenants.outbound_daily_limit was set by the platform (docs/02 "giới hạn gửi/ngày") and never applied.
        var (center, tenant, _, domain, tid) = await TenantWithDomainAsync();
        using var _c = center;
        var sub = Guid.NewGuid().ToString();
        var email = $"lan@{domain}";
        using var lan = stack.BlueIdClient(stack.BlueId.UserToken(sub, tid, email));
        (await lan.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ExecuteUpdateAsync(
                Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.Tenants).Where(t => t.Id == tenant),
                s => s.SetProperty(t => t.OutboundDailyLimit, 3));
        }

        async Task<HttpResponseMessage> Send(params string[] to)
        {
            var draft = await lan.PostAsJsonAsync("/api/v1/mail/drafts", new
            {
                state = new { from = email, to = to.Select(a => new { address = a }).ToArray(), subject = "Hạn mức", html = "<p>x</p>" },
            });
            draft.EnsureSuccessStatusCode();
            var draftId = (await Body(draft)).GetProperty("data").GetProperty("id").GetGuid();
            return await lan.PostAsJsonAsync($"/api/v1/mail/drafts/{draftId}/send", new { undoSeconds = 0 });
        }

        (await Send("a@partner.test", "b@partner.test")).StatusCode.Should().Be(HttpStatusCode.OK, "2 of 3");
        var over = await Send("c@partner.test", "d@partner.test");
        over.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, await over.Content.ReadAsStringAsync());
        (await Body(over)).GetProperty("code").GetString().Should().Be("daily_send_limit");

        // A mail program (SMTP submission) shares the count: one more is allowed, then refused.
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var submit = ActivatorUtilities.CreateInstance<BlueMail.Application.Features.Sending.RawSubmission>(scope.ServiceProvider); // the submission process's service
            var login = new BlueMail.Application.Features.MailAccess.MailLogin(Guid.Parse(sub), tenant, email, "", null, null);
            byte[] Raw(string rcpt) => System.Text.Encoding.ASCII.GetBytes(
                $"From: {email}\r\nTo: {rcpt}\r\nSubject: smtp\r\nMessage-ID: <{Guid.NewGuid():N}@{domain}>\r\n\r\nx\r\n");
            (await submit.SubmitAsync(login, ["e@partner.test"], new MemoryStream(Raw("e@partner.test")), CancellationToken.None)).Code.Should().Be(250);
            var refused = await submit.SubmitAsync(login, ["f@partner.test"], new MemoryStream(Raw("f@partner.test")), CancellationToken.None);
            refused.Code.Should().Be(550);
        }

        // Notification mail counts against the same allowance.
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            (await scope.ServiceProvider.GetRequiredService<BlueMail.Application.Features.Sending.TenantSendingLimit>()
                .TryReserveAsync(tenant, 1, 0, CancellationToken.None)).Should().BeFalse("the day's 3 recipients are used");
        }

        // BUG-319: meeting invitations to outside guests went out past the limit (an event of 500 guests, changed again and again).
        var start = DateTimeOffset.UtcNow.AddDays(3);
        var invite = await lan.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = "Hạn mức họp", start, end = start.AddMinutes(30), allDay = false, timeZone = "UTC",
            attendees = new[] { new { name = "G", address = "guest-limit@partner.test" } },
        });
        invite.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, await invite.Content.ReadAsStringAsync());
        (await Body(invite)).GetProperty("code").GetString().Should().Be("daily_send_limit");
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            (await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM mta.outbound_recipients WHERE tenant_id = {tenant} AND rcpt = 'guest-limit@partner.test'")
                .SingleAsync()).Should().Be(0);
        }
    }

    [Fact]
    public async Task Settings_are_changed_all_or_nothing_against_the_etag_and_act_where_they_are_read()
    {
        var (center, tenant, _, _, tid) = await TenantWithDomainAsync();
        using var _c = center;
        center.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en");
        var got = await center.GetAsync("/blueadmin/v1/settings");
        got.StatusCode.Should().Be(HttpStatusCode.OK);
        var doc = (await Body(got)).GetProperty("data");
        var etag = doc.GetProperty("etag").GetString()!;
        got.Headers.ETag!.Tag.Should().Be(etag);
        doc.GetProperty("product").GetString().Should().Be("MAIL");
        var fields = doc.GetProperty("fields").EnumerateArray().ToDictionary(f => f.GetProperty("key").GetString()!);
        fields["externalForwarding"].GetProperty("value").GetBoolean().Should().BeTrue();
        fields["externalForwarding"].GetProperty("tags")[0].GetString().Should().Be("security");
        fields["externalForwarding"].GetProperty("editable").GetBoolean().Should().BeTrue();
        fields["defaultQuotaBytes"].GetProperty("value").GetInt64().Should().Be(BlueMail.Domain.Mail.Mailbox.DefaultQuotaBytes);
        fields["logoUrl"].GetProperty("tags")[0].GetString().Should().Be("branding");
        fields["logoUrl"].GetProperty("value").ValueKind.Should().Be(JsonValueKind.Null);

        static HttpRequestMessage Patch(string body, string? ifMatch)
        {
            var r = new HttpRequestMessage(HttpMethod.Patch, "/blueadmin/v1/settings") { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
            if (ifMatch is not null)
            {
                r.Headers.TryAddWithoutValidation("If-Match", ifMatch);
            }

            return r;
        }

        const string change = """{"values":{"externalForwarding":false,"defaultQuotaBytes":1073741824,"mailProgramsForNewUsers":false,"logoUrl":"https://acme.example/logo.png","accentColor":"#0F6CBD"}}""";
        await ExpectError(await center.SendAsync(Patch(change, null)), HttpStatusCode.PreconditionFailed, "if_match_required");
        await ExpectError(await center.SendAsync(Patch(change, "\"old\"")), HttpStatusCode.PreconditionFailed, "etag_mismatch");

        // One bad key: nothing changes.
        var bad = await center.SendAsync(Patch("""{"values":{"externalForwarding":false,"nonsense":1,"defaultQuotaBytes":1073741825,"accentColor":"blue"}}""", etag));
        bad.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Body(bad)).GetProperty("errors").EnumerateArray().Select(e => (e.GetProperty("field").GetString(), e.GetProperty("code").GetString()))
            .Should().BeEquivalentTo([("nonsense", "field_unknown"), ("defaultQuotaBytes", "field_invalid"), ("accentColor", "field_invalid")]);
        (await Body(await center.GetAsync("/blueadmin/v1/settings"))).GetProperty("data").GetProperty("etag").GetString().Should().Be(etag);

        var saved = await center.SendAsync(Patch(change, etag));
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        var after = (await Body(saved)).GetProperty("data");
        after.GetProperty("etag").GetString().Should().NotBe(etag).And.Be(saved.Headers.ETag!.Tag);
        var values = after.GetProperty("fields").EnumerateArray().ToDictionary(f => f.GetProperty("key").GetString()!, f => f.GetProperty("value"));
        values["externalForwarding"].GetBoolean().Should().BeFalse();
        values["defaultQuotaBytes"].GetInt64().Should().Be(1073741824);
        values["accentColor"].GetString().Should().Be("#0f6cbd");

        // Where the values act: the forwarding policy, a new person's mailbox, the web app's branding; and the audit row.
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            (await new BlueMail.Application.Features.Admin.Policies.PolicyService(db).BoolAsync(tenant, null,
                BlueMail.Application.Features.Admin.Policies.PolicyKeys.AllowExternalForwarding, CancellationToken.None)).Should().BeFalse();
        }

        var newcomer = Guid.NewGuid().ToString();
        using (var own = stack.BlueIdClient(stack.BlueId.UserToken(newcomer, tid, $"new-{newcomer[..6]}@acme-center.test")))
        {
            var me = (await Body(await own.GetAsync("/api/v1/me"))).GetProperty("data");
            me.GetProperty("branding").GetString().Should().Contain("https://acme.example/logo.png").And.Contain("#0f6cbd");
        }

        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            var box = Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.Mailboxes).Single(m => m.OwnerId == Guid.Parse(newcomer));
            box.QuotaBytes.Should().Be(1073741824);
            box.ImapEnabled.Should().BeFalse();
            var row = Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.AuditLogs)
                .Where(a => a.TenantId == tenant && a.Action == "settings.update").OrderByDescending(a => a.Id).First();
            row.NewValue.Should().Contain("externalForwarding").And.Contain("1073741824");
            row.OldValue.Should().Contain("true");
        }

        // BUG-578: two administrators save at the same moment. One wins, the others are told to read again; they got a server error.
        var now = after.GetProperty("etag").GetString()!;
        var raced = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() =>
            center.SendAsync(Patch($$"""{"values":{"maxMessageSizeMb":{{30 + i}},"userFeedback":false,"accentColor":"#00000{{i}}"} }""", now)))));
        raced.Select(r => (int)r.StatusCode).Order().Should().Equal(200, 412, 412, 412, 412, 412, 412, 412);

        // A compliance reader of the organisation does not see the settings.
        var (sub, _, email) = NewPerson();
        using var reader = stack.BlueIdClient(stack.BlueId.AdminCenterUserToken(sub, tid, email, ["Mail.ComplianceReader"]));
        (await reader.GetAsync("/blueadmin/v1/settings")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task People_are_asked_once_in_90_days_whether_they_recommend_it_and_only_the_numbers_are_kept()
    {
        // P-MAIL-28, contract 10.5.
        var (center, tenant, user, _, tid) = await TenantWithDomainAsync();
        using var _c = center;
        using var me = stack.BlueIdClient(stack.BlueId.UserToken(user.ToString(), tid, $"nps-{user.ToString()[..6]}@acme-center.test"));
        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
        async Task<bool> Ask() => (await Body(await me.PostAsync("/api/v1/me/survey/ask", null))).GetProperty("data").GetProperty("ask").GetBoolean();
        Task<HttpResponseMessage> Answer(int score) => me.PostAsync("/api/v1/me/survey", new StringContent($$"""{"score":{{score}}}""", System.Text.Encoding.UTF8, "application/json"));
        Task<int> Sql(FormattableString sql) => Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.ExecuteSqlAsync(db.Database, sql);

        (await Ask()).Should().BeFalse("not in the first days");
        var early = await Answer(9);
        early.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await early.Content.ReadAsStringAsync()).Should().Contain("survey_not_asked");
        await Sql($"INSERT INTO mail.user_activity_days (user_id, day, tenant_id, web, imap, smtp) VALUES ({user}, current_date - 15, {tenant}, true, false, false)");
        var asked = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(Ask)));
        asked.Count(a => a).Should().Be(1, "one question, however many tabs");

        (await Answer(11)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => Answer(9))));
        answers.Count(a => a.IsSuccessStatusCode).Should().Be(1, "one answer");
        (await Ask()).Should().BeFalse();
        await Sql($"UPDATE mail.survey_prompts SET asked_at = now() - interval '91 days' WHERE user_id = {user}");
        (await Ask()).Should().BeTrue();

        foreach (var (score, ago) in new[] { (10, 1), (8, 1), (6, 1), (0, 1), (7, 3), (9, 8) })
        {
            await Sql($"INSERT INTO admin.survey_answers (id, tenant_id, day, score) VALUES ({Guid.NewGuid()}, {tenant}, (now() AT TIME ZONE 'UTC')::date - {ago}, {score})");
        }

        var rows = (await Body(await center.GetAsync("/blueadmin/v1/reports/nps?period=D7"))).GetProperty("data").GetProperty("rows").EnumerateArray()
            .Select(r => (r.GetProperty("topic").ValueKind, r.GetProperty("promoters").GetInt32(), r.GetProperty("passives").GetInt32(), r.GetProperty("detractors").GetInt32()));
        rows.Should().Equal((JsonValueKind.Null, 0, 1, 0), (JsonValueKind.Null, 1, 1, 2));
        (await center.GetAsync("/blueadmin/v1/reports/nps?period=D180")).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // The organisation turns it off.
        await Sql($"UPDATE mail.survey_prompts SET asked_at = now() - interval '91 days' WHERE user_id = {user}");
        var patch = new HttpRequestMessage(HttpMethod.Patch, "/blueadmin/v1/settings") { Content = new StringContent("""{"values":{"npsSurvey":false}}""", System.Text.Encoding.UTF8, "application/json") };
        patch.Headers.TryAddWithoutValidation("If-Match", (await Body(await center.GetAsync("/blueadmin/v1/settings"))).GetProperty("data").GetProperty("etag").GetString());
        (await center.SendAsync(patch)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Ask()).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Copies_to_members_are_a_collaboration_groups_choice_and_its_mail_is_counted(bool collaboration)
    {
        // P-MAIL-27.
        var (center, tenant, _, domain, _) = await TenantWithDomainAsync();
        using var _c = center;
        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
        var gid = Guid.NewGuid().ToString();
        db.Groups.Add(new BlueMail.Domain.Identity.Group
        {
            TenantId = tenant, Email = $"team@{domain}", Name = "Team", BlueIdGroupId = gid, BlueIdAliases = [$"duan@{domain}"],
            Type = collaboration ? BlueMail.Domain.Identity.GroupType.Collaboration : BlueMail.Domain.Identity.GroupType.Distribution,
        });
        void Log(string to, int daysAgo, BlueMail.Domain.Admin.MailLogStatus status = BlueMail.Domain.Admin.MailLogStatus.Delivered) => db.MailLog.Add(new BlueMail.Domain.Admin.MailLogEntry
        {
            TenantId = tenant, Rcpt = $"{to}@{domain}", Status = status, Direction = BlueMail.Domain.Admin.MailDirection.Inbound,
            OccurredAt = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero).AddDays(-daysAgo).AddMinutes(1),
        });
        Log("team", 0); // today is not a whole day yet
        Log("team", 1);
        Log("duan", 7);
        Log("team", 8);
        Log("team", 2, BlueMail.Domain.Admin.MailLogStatus.Rejected);
        Log("other", 2);
        await db.SaveChangesAsync();

        async Task<JsonElement> Shown() => (await Body(await center.GetAsync($"/blueadmin/v1/groups/{gid}"))).GetProperty("data");
        async Task<HttpResponseMessage> Patch(string body, string etag)
        {
            var r = new HttpRequestMessage(HttpMethod.Patch, $"/blueadmin/v1/groups/{gid}") { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
            r.Headers.TryAddWithoutValidation("If-Match", etag);
            return await center.SendAsync(r);
        }

        var d = await Shown();
        d.GetProperty("collaboration").GetBoolean().Should().Be(collaboration);
        d.GetProperty("copyToMembers").ValueKind.Should().Be(collaboration ? JsonValueKind.False : JsonValueKind.Null);
        async Task<string> Report(string period) => string.Join(';', (await Body(await center.GetAsync($"/blueadmin/v1/reports/groupActivity?period={period}"))).GetProperty("data").GetProperty("rows")
            .EnumerateArray().Select(r => $"{r.GetProperty("group").GetProperty("id").GetString() == gid} {r.GetProperty("group").GetProperty("displayName").GetString()} {r.GetProperty("mailReceived").GetInt32()} {r.GetProperty("lastActivityDate").GetString()}"));
        var yesterday = DateTime.UtcNow.Date.AddDays(-1).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        (await Report("D7")).Should().Be(collaboration ? $"True Team 2 {yesterday}" : "");
        (await Report("D30")).Should().Be(collaboration ? $"True Team 3 {yesterday}" : "");
        (d.GetProperty("state").GetString(), d.GetProperty("url").GetString()).Should().Be((collaboration ? "PENDING" : null, null), "no mailbox yet");

        var etag = d.GetProperty("etag").GetString()!;
        var saved = await Patch("""{"copyToMembers":true}""", etag);
        if (!collaboration)
        {
            (await Body(saved)).GetProperty("errors")[0].GetProperty("field").GetString().Should().Be("copyToMembers");
            return;
        }

        saved.StatusCode.Should().Be(HttpStatusCode.OK);
        d = await Shown();
        d.GetProperty("copyToMembers").GetBoolean().Should().BeTrue();
        d.GetProperty("etag").GetString().Should().NotBe(etag);
        (await Patch("""{"copyToMembers":"yes"}""", d.GetProperty("etag").GetString()!)).IsSuccessStatusCode.Should().BeFalse();
    }

    [Fact]
    public async Task A_mail_group_takes_outside_senders_and_mail_contacts_and_follows_a_contact_that_changes()
    {
        // P-MAIL-22.
        var (center, tenant, _, domain, _) = await TenantWithDomainAsync();
        using var _c = center;
        var tag = Guid.NewGuid().ToString("N")[..8];
        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
        var gid = Guid.NewGuid().ToString();
        var group = new BlueMail.Domain.Identity.Group { Id = Guid.NewGuid(), TenantId = tenant, Email = $"sales@{domain}", Name = "Sales", BlueIdGroupId = gid };
        db.Groups.Add(group);
        db.GroupMembers.Add(new BlueMail.Domain.Identity.GroupMember { TenantId = tenant, GroupId = group.Id, ExternalEmail = $"typed-{tag}@doitac.test" });
        await db.SaveChangesAsync();
        async Task<Guid> Contact(string name) => (await Body(await center.PostAsync("/blueadmin/v1/contacts",
            new StringContent($$"""{"displayName":"{{name}}","email":"{{name}}-{{tag}}@doitac.test"}""", System.Text.Encoding.UTF8, "application/json")))).GetProperty("data").GetProperty("id").GetGuid();
        var (an, binh) = (await Contact("an"), await Contact("binh"));
        async Task<HttpResponseMessage> Patch(string path, string body, string? etag)
        {
            var r = new HttpRequestMessage(HttpMethod.Patch, "/blueadmin/v1/" + path) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
            if (etag is not null)
            {
                r.Headers.TryAddWithoutValidation("If-Match", etag);
            }

            return await center.SendAsync(r);
        }

        async Task<(string Etag, bool Outside, string Contacts, string Others)> Shown()
        {
            var d = (await Body(await center.GetAsync($"/blueadmin/v1/groups/{gid}"))).GetProperty("data");
            return (d.GetProperty("etag").GetString()!, d.GetProperty("allowExternalSenders").GetBoolean(),
                string.Join(',', d.GetProperty("contacts").EnumerateArray().Select(x => x.GetProperty("email").GetString())),
                string.Join(',', d.GetProperty("otherExternalMembers").EnumerateArray().Select(x => x.GetString())));
        }

        async Task<string> Members() => string.Join(',', (await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(
            Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.GroupMembers)
                .Where(m => m.GroupId == group.Id && m.DeletedAt == null).Select(m => m.ExternalEmail!))).Order(StringComparer.Ordinal));
        async Task<string> Stranger() => (await scope.ServiceProvider.GetRequiredService<BlueMail.Application.Features.Admin.Directory.GroupPosting>()
            .CheckAsync(tenant, group.Id, "stranger@far.test", default)).ToString();

        var typed = $"typed-{tag}@doitac.test";
        var shown = await Shown();
        (shown.Outside, shown.Contacts, shown.Others, await Stranger()).Should().Be((false, "", typed, "Refuse"), "only the organisation, unless an administrator says so");

        await ExpectError(await Patch($"groups/{gid}", "{}", null), HttpStatusCode.PreconditionFailed, "if_match_required");
        await ExpectError(await Patch($"groups/{gid}", "{}", "\"old\""), HttpStatusCode.PreconditionFailed, "etag_mismatch");
        await ExpectError(await center.GetAsync($"/blueadmin/v1/groups/{Guid.NewGuid()}"), HttpStatusCode.NotFound, "group_not_found");
        var bad = await Patch($"groups/{gid}", $$"""{"allowExternalSenders":true,"contacts":["{{Guid.NewGuid()}}"],"name":"x","nonsense":1}""", shown.Etag);
        (await Body(bad)).GetProperty("errors").EnumerateArray().Select(e => (e.GetProperty("field").GetString(), e.GetProperty("code").GetString()))
            .Should().BeEquivalentTo([("contacts", "field_invalid"), ("name", "field_read_only"), ("nonsense", "field_unknown")]);
        (await Shown()).Should().Be(shown, "all or nothing");

        (await Patch($"groups/{gid}", $$"""{"allowExternalSenders":true,"contacts":["{{an}}","{{binh}}"]}""", shown.Etag)).StatusCode.Should().Be(HttpStatusCode.OK);
        shown = await Shown();
        (shown.Outside, shown.Contacts, shown.Others, await Stranger()).Should().Be((true, $"an-{tag}@doitac.test,binh-{tag}@doitac.test", typed, "Allow"));

        // A contact with a new address, also one that is a member already; a deleted contact.
        var contact = (await Body(await center.GetAsync($"/blueadmin/v1/contacts/{an}"))).GetProperty("data");
        (await Patch($"contacts/{an}", $$"""{"email":"moi-{{tag}}@doitac.test"}""", contact.GetProperty("etag").GetString())).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Members()).Should().Be($"binh-{tag}@doitac.test,moi-{tag}@doitac.test,{typed}", "the group writes to the contact's new address");
        contact = (await Body(await center.GetAsync($"/blueadmin/v1/contacts/{an}"))).GetProperty("data");
        (await Patch($"contacts/{an}", $$"""{"email":"{{typed}}"}""", contact.GetProperty("etag").GetString())).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Members()).Should().Be($"binh-{tag}@doitac.test,{typed}", "once, not twice");
        (await center.DeleteAsync($"/blueadmin/v1/contacts/{an}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Members()).Should().Be($"binh-{tag}@doitac.test");

        shown = await Shown();
        (await Patch($"groups/{gid}", """{"contacts":[]}""", shown.Etag)).StatusCode.Should().Be(HttpStatusCode.OK);
        ((await Shown()).Outside, await Members()).Should().Be((true, ""), "a field that is not sent stays");
        Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.AuditLogs)
            .Count(a => a.TenantId == tenant && a.Action == "group.save" && a.EntityId == group.Id.ToString()).Should().Be(2);
    }

    [Fact]
    public async Task Organisation_contacts_are_added_changed_and_removed_with_audit_rows_and_show_in_the_address_book()
    {
        var (center, tenant, user, domain, tid) = await TenantWithDomainAsync();
        using var _c = center;
        var tag = Guid.NewGuid().ToString("N")[..8];
        static StringContent Json(string s) => new(s, System.Text.Encoding.UTF8, "application/json");

        var created = await center.PostAsync("/blueadmin/v1/contacts",
            Json($$"""{"displayName":"Lan Trần {{tag}}","email":"Lan.Tran-{{tag}}@DoiTac.test","company":"Đối Tác","phone":"+84 24 1234 5678"}"""));
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var contact = (await Body(created)).GetProperty("data");
        var id = contact.GetProperty("id").GetGuid();
        contact.GetProperty("email").GetString().Should().Be($"lan.tran-{tag}@doitac.test");
        contact.GetProperty("hiddenFromDirectory").GetBoolean().Should().BeFalse();
        var etag = contact.GetProperty("etag").GetString()!;
        created.Headers.ETag!.Tag.Should().Be(etag);

        // BUG-757: administrators with the same ETag at the same moment: one saves, the others read again; all of them "saved".
        var raced = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
        {
            using var patch = new HttpRequestMessage(HttpMethod.Patch, $"/blueadmin/v1/contacts/{id}") { Content = Json($$"""{"jobTitle":"J{{i}}"}""") };
            patch.Headers.TryAddWithoutValidation("If-Match", etag);
            return (int)(await center.SendAsync(patch)).StatusCode;
        })));
        raced.Order().Should().Equal(200, 412, 412, 412, 412, 412, 412, 412);
        etag = (await Body(await center.GetAsync($"/blueadmin/v1/contacts/{id}"))).GetProperty("data").GetProperty("etag").GetString()!;

        // The rules: a valid outside address, not the organisation's own domain, not already somebody or something here.
        await ExpectError(await center.PostAsync("/blueadmin/v1/contacts", Json($$"""{"displayName":"X","email":"lan.tran-{{tag}}@doitac.test"}""")),
            HttpStatusCode.Conflict, "contact_email_taken");
        await ExpectError(await center.PostAsync("/blueadmin/v1/contacts", Json("""{"displayName":"X","email":"not an address"}""")), HttpStatusCode.BadRequest, "email_invalid");
        await ExpectError(await center.PostAsync("/blueadmin/v1/contacts", Json($$"""{"displayName":"X","email":"someone@{{domain}}"}""")),
            HttpStatusCode.BadRequest, "email_internal_domain");
        foreach (var text in new[] { "a\\u0000b", "a\\ud800b" }) // no text PostgreSQL can keep: a refusal, not a 500
        {
            var refused = await center.PostAsync("/blueadmin/v1/contacts", Json("{\"displayName\":\"" + text + "\",\"email\":\"odd-" + tag + "@doitac.test\"}"));
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        }

        var missing = await center.PostAsync("/blueadmin/v1/contacts", Json("""{"company":"x","nonsense":1}"""));
        missing.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Body(missing)).GetProperty("errors").EnumerateArray().Select(e => (e.GetProperty("field").GetString(), e.GetProperty("code").GetString()))
            .Should().BeEquivalentTo([("nonsense", "field_unknown"), ("displayName", "field_required"), ("email", "field_required")]);

        // Listed and searched (accents ignored), paged with a cursor.
        await center.PostAsync("/blueadmin/v1/contacts", Json($$"""{"displayName":"Binh {{tag}}","email":"binh-{{tag}}@doitac.test"}"""));
        var page = (await Body(await center.GetAsync("/blueadmin/v1/contacts?top=1"))).GetProperty("data");
        page.GetProperty("items").GetArrayLength().Should().Be(1);
        var next = page.GetProperty("nextCursor").GetString()!;
        var second = (await Body(await center.GetAsync($"/blueadmin/v1/contacts?top=1&cursor={next}"))).GetProperty("data");
        second.GetProperty("items")[0].GetProperty("id").GetGuid().Should().NotBe(page.GetProperty("items")[0].GetProperty("id").GetGuid());
        var found = (await Body(await center.GetAsync($"/blueadmin/v1/contacts?search=lan%20tran%20{tag}"))).GetProperty("data").GetProperty("items");
        found.EnumerateArray().Select(x => x.GetProperty("id").GetGuid()).Should().Equal([id]);
        await ExpectError(await center.GetAsync("/blueadmin/v1/contacts?cursor=zz"), HttpStatusCode.BadRequest, "cursor_invalid");

        // In the organisation's address book and the recipient suggestions.
        string personEmail;
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            personEmail = Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.Users).Single(u => u.Id == user).PrimaryEmail;
        }

        using var person = stack.BlueIdClient(stack.BlueId.UserToken(user.ToString(), tid, personEmail));
        async Task<List<string>> Directory()
        {
            var dir = (await Body(await person.GetAsync($"/api/v1/contacts/directory?q={tag}"))).GetProperty("data");
            return [.. dir.EnumerateArray().Where(e => e.GetProperty("kind").GetString() == "CONTACT").Select(e => e.GetProperty("email").GetString()!)];
        }

        async Task<List<string>> Suggested()
        {
            var list = (await Body(await person.GetAsync($"/api/v1/mail/compose/suggest?q=lan.tran-{tag}"))).GetProperty("data");
            return [.. list.EnumerateArray().Where(e => e.GetProperty("kind").GetString() == "orgContact").Select(e => e.GetProperty("address").GetString()!)];
        }

        (await Directory()).Should().Contain($"lan.tran-{tag}@doitac.test");
        (await Suggested()).Should().Contain($"lan.tran-{tag}@doitac.test");

        // Changed against its ETag; hidden from the address book.
        static HttpRequestMessage Patch(Guid id, string body, string? ifMatch)
        {
            var r = new HttpRequestMessage(HttpMethod.Patch, $"/blueadmin/v1/contacts/{id}") { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
            if (ifMatch is not null)
            {
                r.Headers.TryAddWithoutValidation("If-Match", ifMatch);
            }

            return r;
        }

        await ExpectError(await center.SendAsync(Patch(id, """{"hiddenFromDirectory":true}""", null)), HttpStatusCode.PreconditionFailed, "if_match_required");
        await ExpectError(await center.SendAsync(Patch(id, """{"hiddenFromDirectory":true}""", "\"old\"")), HttpStatusCode.PreconditionFailed, "etag_mismatch");
        var saved = await center.SendAsync(Patch(id, """{"hiddenFromDirectory":true,"jobTitle":"Kế toán trưởng","phone":null}""", etag));
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        var after = (await Body(saved)).GetProperty("data");
        (after.GetProperty("jobTitle").GetString(), after.GetProperty("phone").ValueKind).Should().Be(("Kế toán trưởng", JsonValueKind.Null));
        after.GetProperty("etag").GetString().Should().NotBe(etag);
        (await Body(await center.GetAsync($"/blueadmin/v1/contacts/{id}"))).GetProperty("data").GetProperty("hiddenFromDirectory").GetBoolean().Should().BeTrue();
        (await Directory()).Should().NotContain($"lan.tran-{tag}@doitac.test");
        (await Suggested()).Should().BeEmpty();

        // Removed; then gone.
        (await center.DeleteAsync($"/blueadmin/v1/contacts/{id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        await ExpectError(await center.GetAsync($"/blueadmin/v1/contacts/{id}"), HttpStatusCode.NotFound, "contact_not_found");
        await ExpectError(await center.DeleteAsync($"/blueadmin/v1/contacts/{id}"), HttpStatusCode.NotFound, "contact_not_found");

        // One audit row per write, with a label in the admin center's language.
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            var rows = Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.AuditLogs)
                .Where(a => a.TenantId == tenant && a.Action.StartsWith("contact.")).OrderBy(a => a.Id).ToList();
            rows.Where(a => a.EntityId == id.ToString()).Select(a => a.Action).Should().Equal("contact.create", "contact.update", "contact.update", "contact.delete");
            rows.Last(a => a.Action == "contact.update").NewValue.Should().Contain("jobTitle").And.Contain("hiddenFromDirectory").And.NotContain("company");
        }

        center.DefaultRequestHeaders.AcceptLanguage.ParseAdd("vi");
        var audit = (await Body(await center.GetAsync($"/blueadmin/v1/audit?action=contact.delete&from={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddHours(-1).ToString("O"))}&to={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddMinutes(1).ToString("O"))}")))
            .GetProperty("data").GetProperty("items");
        audit[0].GetProperty("actionLabel").GetString().Should().Be("Đã xoá liên hệ thư của tổ chức");

        // A compliance reader of the organisation cannot write contacts.
        var (sub, _, email) = NewPerson();
        using var reader = stack.BlueIdClient(stack.BlueId.AdminCenterUserToken(sub, tid, email, ["Mail.ComplianceReader"]));
        (await reader.PostAsync("/blueadmin/v1/contacts", Json("""{"displayName":"X","email":"x@doitac.test"}"""))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private static HttpRequestMessage PatchCard(string sub, string body, string? ifMatch)
    {
        var r = new HttpRequestMessage(HttpMethod.Patch, $"/blueadmin/v1/users/{sub}/card")
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
        };
        if (ifMatch is not null)
        {
            r.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        }

        return r;
    }

    [Fact]
    public async Task Turning_off_mail_programs_on_a_card_closes_the_persons_open_sessions_after_the_change_is_saved()
    {
        // BUG-382: the card turned IMAP/SMTP off without telling the person's open IMAP sessions (they keep what they opened until
        // asked to check again), and told shared mailbox members before the change was committed (a check then saw the old rows).
        var (center, tenant, user, domain, tid) = await TenantWithDomainAsync();
        using var _c = center;
        var sub = user.ToString();
        var etag = (await Body(await center.GetAsync($"/blueadmin/v1/users/{sub}/card"))).GetProperty("data").GetProperty("etag").GetString()!;
        var told = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var valkey = stack.BlueIdApi.Services.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>();
        var channel = StackExchange.Redis.RedisChannel.Literal(BlueMail.Infrastructure.Security.SessionValidator.Channel);
        var subscriber = valkey.GetSubscriber();
        await subscriber.SubscribeAsync(channel, (_, message) =>
        {
            if (message == user.ToString("D"))
            {
                // What a session checking now would read: the committed rows.
                using var scope = stack.BlueIdApi.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
                told.TrySetResult(db.Mailboxes.IgnoreQueryFilters().Single(m => m.OwnerId == user).ImapEnabled);
            }
        });
        try
        {
            (await center.SendAsync(PatchCard(sub, """{"values":{"mailPrograms":false}}""", etag))).StatusCode.Should().Be(HttpStatusCode.OK);
            var finished = await Task.WhenAny(told.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            finished.Should().Be(told.Task, "the person's sessions are told to check again");
            (await told.Task).Should().BeFalse("they are told after the change is committed");
        }
        finally
        {
            await subscriber.UnsubscribeAsync(channel);
        }
    }

    [Fact]
    public async Task A_persons_card_shows_and_changes_their_mailbox_forwarding_and_automatic_replies()
    {
        var (center, tenant, user, domain, tid) = await TenantWithDomainAsync();
        using var _c = center;
        center.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en");
        var sub = user.ToString();
        var got = await center.GetAsync($"/blueadmin/v1/users/{sub}/card");
        got.StatusCode.Should().Be(HttpStatusCode.OK, await got.Content.ReadAsStringAsync());
        var card = (await Body(got)).GetProperty("data");
        card.GetProperty("status").GetProperty("state").GetString().Should().Be("PROVISIONED");
        got.Headers.ETag!.Tag.Should().Be(card.GetProperty("etag").GetString());
        var fields = card.GetProperty("fields").EnumerateArray().ToDictionary(f => f.GetProperty("key").GetString()!);
        fields["quotaBytes"].GetProperty("editable").GetBoolean().Should().BeTrue();
        fields["aliases"].GetProperty("editable").GetBoolean().Should().BeFalse();
        fields["forwardingAddress"].GetProperty("value").ValueKind.Should().Be(JsonValueKind.Null);
        fields["forwardingAddress"].GetProperty("sensitive").GetBoolean().Should().BeTrue("BlueAdmin asks for a new sign-in before sending mail elsewhere");
        var etag = card.GetProperty("etag").GetString()!;

        // Read-only and invalid values: nothing changes.
        var bad = await center.SendAsync(PatchCard(sub, """{"values":{"aliases":["x@y.test"],"quotaBytes":5,"nonsense":true,"mailPrograms":false}}""", etag));
        bad.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Body(bad)).GetProperty("errors").EnumerateArray().Select(e => (e.GetProperty("field").GetString(), e.GetProperty("code").GetString()))
            .Should().BeEquivalentTo([("aliases", "field_read_only"), ("quotaBytes", "field_invalid"), ("nonsense", "field_unknown")]);
        await ExpectError(await center.SendAsync(PatchCard(sub, """{"values":{"mailPrograms":false}}""", "\"x\"")), HttpStatusCode.PreconditionFailed, "etag_mismatch");

        // Forwarding outside the organisation follows its policy.
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            db.Policies.Add(new BlueMail.Domain.Tenants.Policy { TenantId = tenant, Key = "allow_external_forwarding", Value = "false" });
            await db.SaveChangesAsync();
        }

        var outside = await center.SendAsync(PatchCard(sub, """{"values":{"forwardingAddress":"me@outside.example"}}""", etag));
        outside.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Body(outside)).GetProperty("errors")[0].GetProperty("field").GetString().Should().Be("forwardingAddress");

        var saved = await center.SendAsync(PatchCard(sub, $$$"""
            {"values":{"quotaBytes":2147483648,"mailPrograms":false,"forwardingAddress":"Boss@{{{domain}}}","forwardingKeepCopy":false,
             "autoReplyEnabled":true,"autoReplyMessage":"Away <until> Monday\nThanks"}}
            """, etag));
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        var after = (await Body(saved)).GetProperty("data");
        after.GetProperty("etag").GetString().Should().NotBe(etag);
        var values = after.GetProperty("fields").EnumerateArray().ToDictionary(f => f.GetProperty("key").GetString()!, f => f.GetProperty("value"));
        values["forwardingAddress"].GetString().Should().Be($"boss@{domain}");
        values["autoReplyMessage"].GetString().Should().Be("Away <until> Monday\nThanks");

        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            var q = Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.Mailboxes).Single(m => m.OwnerId == user);
            q.QuotaBytes.Should().Be(2147483648);
            q.ImapEnabled.Should().BeFalse();
            var forward = Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.ForwardingAddresses).Single(f => f.UserId == user);
            (forward.IsActive, forward.VerifiedAt is not null, forward.KeepCopy).Should().Be((true, true, false));
            var vacation = Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.Vacations).Single(v => v.UserId == user);
            vacation.Enabled.Should().BeTrue();
            vacation.Html.Should().Be("Away &lt;until&gt; Monday<br>Thanks");
            Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.AuditLogs)
                .Any(a => a.TenantId == tenant && a.Action == "card.update" && a.EntityId == user.ToString()).Should().BeTrue();
        }

        // Clearing the address stops forwarding.
        var cleared = await center.SendAsync(PatchCard(sub, """{"values":{"forwardingAddress":null}}""", after.GetProperty("etag").GetString()));
        cleared.StatusCode.Should().Be(HttpStatusCode.OK);
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.ForwardingAddresses).Any(f => f.UserId == user && f.IsActive)
                .Should().BeFalse();
        }

        var provisioning = (await Body(await center.GetAsync($"/blueadmin/v1/users/{sub}/provisioning"))).GetProperty("data");
        provisioning.GetProperty("state").GetString().Should().Be("PROVISIONED");
        var unknown = (await Body(await center.GetAsync($"/blueadmin/v1/users/{Guid.NewGuid()}/provisioning"))).GetProperty("data");
        unknown.GetProperty("state").GetString().Should().Be("PENDING");
        unknown.GetProperty("detail").GetString().Should().NotBeNullOrEmpty();
        await ExpectError(await center.GetAsync($"/blueadmin/v1/users/{Guid.NewGuid()}/card"), HttpStatusCode.NotFound, "user_not_found");

        // Someone of another organisation is not found.
        var (_, _, otherUser, _, _) = await TenantWithDomainAsync();
        await ExpectError(await center.GetAsync($"/blueadmin/v1/users/{otherUser}/card"), HttpStatusCode.NotFound, "user_not_found");
        _ = tid;
    }

    [Fact]
    public async Task A_shared_mailbox_card_changes_who_has_access_and_a_room_card_is_read_only()
    {
        var (center, tenant, user, domain, tid) = await TenantWithDomainAsync();
        using var _c = center;
        var (helperSub, _, helperEmail) = NewPerson();
        using (var own = stack.BlueIdClient(stack.BlueId.UserToken(helperSub, tid, helperEmail)))
        {
            (await own.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        }

        var sharedSub = Guid.NewGuid().ToString();
        var roomSub = Guid.NewGuid().ToString();
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            var shared = new BlueMail.Domain.Identity.SharedMailbox
            {
                Id = BlueMail.Infrastructure.Configuration.BlueIdKeys.Of(sharedSub), TenantId = tenant, Email = $"sales@{domain}", Name = "Sales", BlueIdSub = sharedSub,
            };
            db.SharedMailboxes.Add(shared);
            db.SharedMailboxMembers.Add(new BlueMail.Domain.Identity.SharedMailboxMember { TenantId = tenant, SharedMailboxId = shared.Id, UserId = user, CanRead = false, CanSendAs = true });
            db.Rooms.Add(new BlueMail.Domain.Calendar.Room { TenantId = tenant, Name = "Hanoi", Email = $"hanoi@{domain}", Capacity = 8, BlueIdSub = roomSub });
            await db.SaveChangesAsync();
            await scope.ServiceProvider.GetRequiredService<BlueMail.MailStore.PgMailStore>().ProvisionMailboxAsync(tenant, shared.Id,
                BlueMail.Domain.Mail.MailboxOwnerKind.Shared);
        }

        var card = (await Body(await center.GetAsync($"/blueadmin/v1/users/{sharedSub}/card"))).GetProperty("data");
        var fields = card.GetProperty("fields").EnumerateArray().ToDictionary(f => f.GetProperty("key").GetString()!);
        fields["sendAs"].GetProperty("value")[0].GetProperty("id").GetString().Should().Be(user.ToString());
        fields["fullAccess"].GetProperty("value").GetArrayLength().Should().Be(0);

        var saved = await center.SendAsync(PatchCard(sharedSub,
            $$$"""{"values":{"fullAccess":[{"id":"{{{helperSub}}}"}],"sendAs":[],"sendOnBehalf":["{{{helperSub}}}"]}}""", card.GetProperty("etag").GetString()));
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            var members = Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.SharedMailboxMembers)
                .Where(m => m.TenantId == tenant && m.DeletedAt == null).ToList();
            members.Should().ContainSingle();
            (members[0].UserId, members[0].CanRead, members[0].CanSendAs, members[0].CanSendOnBehalf)
                .Should().Be((Guid.Parse(helperSub), true, false, true));
        }

        var unknownPerson = await center.SendAsync(PatchCard(sharedSub, $$$"""{"values":{"fullAccess":["{{{Guid.NewGuid()}}}"]}}""",
            (await Body(saved)).GetProperty("data").GetProperty("etag").GetString()));
        unknownPerson.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // P-MAIL-21: forwarding, the automatic reply, copies of sent mail and mail programs. What the person the mailbox once belonged to
        // had set for themselves does not act, is not shown and is not turned on by the administrator.
        var sharedId = BlueMail.Infrastructure.Configuration.BlueIdKeys.Of(sharedSub);
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            db.Vacations.Add(new BlueMail.Domain.Mail.Vacation { TenantId = tenant, UserId = sharedId, Enabled = true, Html = "Mine", Subject = "Mine" });
            db.ForwardingAddresses.Add(new BlueMail.Domain.Mail.ForwardingAddress { TenantId = tenant, UserId = sharedId, TargetEmail = "mine@outside.example", VerifiedAt = DateTimeOffset.UtcNow, IsActive = true });
            await db.SaveChangesAsync();
        }

        async Task<(string Etag, Dictionary<string, JsonElement> Values)> Shown()
        {
            var d = (await Body(await center.GetAsync($"/blueadmin/v1/users/{sharedSub}/card"))).GetProperty("data");
            return (d.GetProperty("etag").GetString()!, d.GetProperty("fields").EnumerateArray().ToDictionary(f => f.GetProperty("key").GetString()!, f => f.GetProperty("value")));
        }

        var (etag, shown) = await Shown();
        (shown["autoReplyEnabled"].GetBoolean(), shown["autoReplyMessage"].ValueKind, shown["forwardingAddress"].ValueKind, shown["mailPrograms"].GetBoolean(), shown["saveSentAs"].GetBoolean(), shown["saveSentOnBehalf"].GetBoolean())
            .Should().Be((false, JsonValueKind.Null, JsonValueKind.Null, true, false, false));
        var empty = await center.SendAsync(PatchCard(sharedSub, """{"values":{"autoReplyEnabled":true}}""", etag));
        empty.StatusCode.Should().Be(HttpStatusCode.BadRequest, "an answer without words");
        (await center.SendAsync(PatchCard(sharedSub, $$$"""{"values":{"forwardingAddress":"sales@{{{domain}}}"}}""", etag))).StatusCode.Should().Be(HttpStatusCode.BadRequest, "its own address");
        var set = await center.SendAsync(PatchCard(sharedSub, $$$"""
            {"values":{"forwardingAddress":"boss@{{{domain}}}","forwardingKeepCopy":false,"autoReplyEnabled":true,"autoReplyMessage":"We answer soon",
             "mailPrograms":false,"saveSentAs":true,"saveSentOnBehalf":true}}
            """, etag));
        set.StatusCode.Should().Be(HttpStatusCode.OK, await set.Content.ReadAsStringAsync());
        (_, shown) = await Shown();
        (shown["autoReplyEnabled"].GetBoolean(), shown["autoReplyMessage"].GetString(), shown["forwardingAddress"].GetString(), shown["forwardingKeepCopy"].GetBoolean(), shown["mailPrograms"].GetBoolean(), shown["saveSentAs"].GetBoolean(), shown["saveSentOnBehalf"].GetBoolean())
            .Should().Be((true, "We answer soon", $"boss@{domain}", false, false, true, true));
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            var v = Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.Vacations).Single(x => x.UserId == sharedId);
            (v.Subject, v.AdminSetAt is not null).Should().Be(("", true));
            Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.ForwardingAddresses).Where(f => f.UserId == sharedId && f.IsActive)
                .Select(f => f.TargetEmail).ToList().Should().Equal($"boss@{domain}");
        }

        var room = (await Body(await center.GetAsync($"/blueadmin/v1/users/{roomSub}/card"))).GetProperty("data");
        room.GetProperty("status").GetProperty("state").GetString().Should().Be("PROVISIONED");
        room.GetProperty("fields").EnumerateArray().Should().OnlyContain(f => !f.GetProperty("editable").GetBoolean());
        room.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("key").GetString() == "roomCapacity").GetProperty("value").GetInt32().Should().Be(8);
    }

    [Fact]
    public async Task A_persons_card_turns_the_web_off_for_them_and_hides_them_from_the_address_book()
    {
        // P-MAIL-20.
        var (center, tenant, user, _, tid) = await TenantWithDomainAsync();
        using var _c = center;
        var (otherSub, _, otherEmail) = NewPerson();
        using var other = stack.BlueIdClient(stack.BlueId.UserToken(otherSub, tid, otherEmail));
        (await other.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
        var email = Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.Users).Where(u => u.Id == user).Select(u => u.PrimaryEmail).Single();
        using var person = stack.BlueIdClient(stack.BlueId.UserToken(user.ToString(), tid, email));
        async Task<(string Etag, bool Web, bool Listed)> Shown()
        {
            var d = (await Body(await center.GetAsync($"/blueadmin/v1/users/{user}/card"))).GetProperty("data");
            bool On(string key) => d.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("key").GetString() == key).GetProperty("value").GetBoolean();
            return (d.GetProperty("etag").GetString()!, On("webAccess"), On("showInAddressList"));
        }

        async Task<bool> Found() => (await Body(await other.GetAsync("/api/v1/contacts/directory"))).GetProperty("data").EnumerateArray().Any(e => e.GetProperty("email").GetString() == email)
            | (await Body(await other.GetAsync("/api/v1/mail/compose/suggest?q=" + Uri.EscapeDataString(email)))).GetProperty("data").GetArrayLength() > 0;

        var (etag, web, listed) = await Shown();
        (web, listed, await Found()).Should().Be((true, true, true));
        (await person.GetAsync("/api/v1/mail/labels")).StatusCode.Should().Be(HttpStatusCode.OK);

        var off = await center.SendAsync(PatchCard(user.ToString(), """{"values":{"webAccess":false,"showInAddressList":false}}""", etag));
        off.StatusCode.Should().Be(HttpStatusCode.OK, await off.Content.ReadAsStringAsync());
        (etag, web, listed) = await Shown();
        (web, listed, await Found()).Should().Be((false, false, false), "and the administrator, who is that person here, still works in the admin center");
        var refused = await person.GetAsync("/api/v1/mail/labels");
        (refused.StatusCode, (await refused.Content.ReadAsStringAsync()).Contains("web_access_off", StringComparison.Ordinal)).Should().Be((HttpStatusCode.Forbidden, true));
        (await other.GetAsync("/api/v1/mail/labels")).StatusCode.Should().Be(HttpStatusCode.OK, "only that person");
        (await center.SendAsync(PatchCard(user.ToString(), """{"values":{"webAccess":true,"showInAddressList":true}}""", etag))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await person.GetAsync("/api/v1/mail/labels")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Found()).Should().BeTrue();
        Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.AuditLogs)
            .Count(a => a.TenantId == tenant && a.Action == "card.update" && a.EntityId == user.ToString()).Should().Be(2);
    }

    [Fact]
    public async Task A_persons_card_gives_and_takes_colleagues_access_to_their_mailbox()
    {
        // P-MAIL-19.
        var (center, tenant, user, _, tid) = await TenantWithDomainAsync();
        using var _c = center;
        var (helperSub, _, helperEmail) = NewPerson();
        using (var own = stack.BlueIdClient(stack.BlueId.UserToken(helperSub, tid, helperEmail)))
        {
            (await own.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        }

        async Task<(string Etag, Dictionary<string, JsonElement> Fields)> Shown()
        {
            var d = (await Body(await center.GetAsync($"/blueadmin/v1/users/{user}/card"))).GetProperty("data");
            return (d.GetProperty("etag").GetString()!, d.GetProperty("fields").EnumerateArray().ToDictionary(f => f.GetProperty("key").GetString()!));
        }

        var (etag, fields) = await Shown();
        foreach (var key in new[] { "fullAccess", "sendAs", "sendOnBehalf" })
        {
            (fields[key].GetProperty("value").GetArrayLength(), fields[key].GetProperty("editable").GetBoolean(), fields[key].GetProperty("sensitive").GetBoolean()).Should().Be((0, true, true));
        }

        (await center.SendAsync(PatchCard(user.ToString(), $$$"""{"values":{"fullAccess":["{{{user}}}"]}}""", etag))).StatusCode.Should().Be(HttpStatusCode.BadRequest, "the owner has it already");
        var saved = await center.SendAsync(PatchCard(user.ToString(), $$$"""{"values":{"fullAccess":["{{{helperSub}}}"],"sendOnBehalf":["{{{helperSub}}}"]}}""", etag));
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        (etag, fields) = await Shown();
        fields["fullAccess"].GetProperty("value")[0].GetProperty("id").GetString().Should().Be(helperSub);
        (fields["sendAs"].GetProperty("value").GetArrayLength(), fields["sendOnBehalf"].GetProperty("value").GetArrayLength()).Should().Be((0, 1));
        using (var helper = stack.BlueIdClient(stack.BlueId.UserToken(helperSub, tid, helperEmail)))
        {
            (await Body(await helper.GetAsync("/api/v1/mail/mailboxes"))).GetProperty("data").EnumerateArray().Select(b => b.GetProperty("kind").GetString()).Should().Equal("own", "delegated");
            (await center.SendAsync(PatchCard(user.ToString(), """{"values":{"fullAccess":[],"sendOnBehalf":[]}}""", etag))).StatusCode.Should().Be(HttpStatusCode.OK);
            (await Body(await helper.GetAsync("/api/v1/mail/mailboxes"))).GetProperty("data").GetArrayLength().Should().Be(1);
        }

        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
        Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.MailboxDelegates).Count(d => d.TenantId == tenant && d.DeletedAt == null).Should().Be(0);
        Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.AuditLogs)
            .Count(a => a.TenantId == tenant && a.Action == "card.update" && a.EntityId == user.ToString()).Should().Be(2);
    }

    [Fact]
    public async Task An_automatic_reply_turned_on_by_an_administrator_answers_everybody_from_now()
    {
        // BUG-746: the person's old dates, "only colleagues" and text for people outside stayed: the card said "on" and nobody was answered.
        var (center, tenant, user, _, _) = await TenantWithDomainAsync();
        using var _c = center;
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            db.Vacations.Add(new BlueMail.Domain.Mail.Vacation
            {
                TenantId = tenant, UserId = user, Enabled = true, Html = "Old", ExternalHtml = "Old, outside", OnlyOrganization = true, OnlyContacts = true,
                StartAt = DateTimeOffset.UtcNow.AddDays(-20), EndAt = DateTimeOffset.UtcNow.AddDays(-10),
            });
            await db.SaveChangesAsync();
        }

        var card = (await Body(await center.GetAsync($"/blueadmin/v1/users/{user}/card"))).GetProperty("data");
        card.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("key").GetString() == "autoReplyEnabled").GetProperty("value").GetBoolean()
            .Should().BeFalse("the absence is over: nobody is answered");
        var saved = await center.SendAsync(PatchCard(user.ToString(), """{"values":{"autoReplyEnabled":true,"autoReplyMessage":"New"}}""", card.GetProperty("etag").GetString()));
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            var v = Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.Vacations).Single(x => x.UserId == user);
            (v.Enabled, v.Html, v.ExternalHtml, v.StartAt, v.EndAt, v.OnlyOrganization, v.OnlyContacts).Should().Be((true, "New", null, null, null, false, false));
        }
    }

    [Fact]
    public async Task A_leaver_step_that_fails_is_told_and_the_other_steps_still_run()
    {
        // BUG-516: the first step failed, so nothing ran, and the same request again answered with an empty list.
        var (center, tenant, user, domain, _) = await TenantWithDomainAsync();
        using var _c = center;
        var sharedId = Guid.NewGuid();
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            db.SharedMailboxes.Add(new BlueMail.Domain.Identity.SharedMailbox { Id = sharedId, TenantId = tenant, Email = $"desk@{domain}", Name = "Desk" });
            db.SharedMailboxMembers.Add(new BlueMail.Domain.Identity.SharedMailboxMember { TenantId = tenant, SharedMailboxId = sharedId, UserId = user });
            await db.SaveChangesAsync();
        }

        var body = $$"""{"steps":[{"id":"signOutEverywhere"},{"id":"removeFromSharedAccess"},{"id":"exportMailbox"}],"requestId":"{{Guid.NewGuid()}}"}""";
        async Task<List<(string?, string?)>> RunAsync()
        {
            var r = await center.PostAsync($"/blueadmin/v1/users/{user}/offboarding", new StringContent(body, System.Text.Encoding.UTF8, "application/json"));
            r.IsSuccessStatusCode.Should().BeTrue(await r.Content.ReadAsStringAsync());
            return [.. (await Body(r)).GetProperty("data").GetProperty("results").EnumerateArray().Select(x => (x.GetProperty("id").GetString(), x.GetProperty("status").GetString()))];
        }

        (string?, string?)[] expected = [("signOutEverywhere", "FAILED"), ("removeFromSharedAccess", "SUCCEEDED"), ("exportMailbox", "RUNNING")];
        var refuse = "refuse_" + Guid.NewGuid().ToString("N")[..12];
        await stack.SqlAsync($"CREATE FUNCTION identity.{refuse}() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN RAISE EXCEPTION 'refused'; END $f$; "
                             + $"CREATE TRIGGER {refuse} BEFORE UPDATE ON identity.users FOR EACH ROW WHEN (NEW.id = '{user}') EXECUTE FUNCTION identity.{refuse}();");
        try
        {
            (await RunAsync()).Should().Equal(expected);
        }
        finally
        {
            await stack.SqlAsync($"DROP TRIGGER {refuse} ON identity.users; DROP FUNCTION identity.{refuse}();");
        }

        (await RunAsync()).Should().Equal(expected, "the same request again tells the same");
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.SharedMailboxMembers).Any(m => m.UserId == user && m.DeletedAt == null)
                .Should().BeFalse();
        }
    }

    [Fact]
    public async Task Leaver_steps_preview_run_once_per_request_and_follow_the_export_as_an_operation()
    {
        var (center, tenant, user, domain, _) = await TenantWithDomainAsync();
        using var _c = center;
        center.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en");
        var sub = user.ToString();
        string stamp;
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            stamp = Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.Users).Single(u => u.Id == user).SecurityStamp!;
        }

        var steps = (await Body(await center.GetAsync($"/blueadmin/v1/users/{sub}/offboarding"))).GetProperty("data").GetProperty("steps");
        steps.EnumerateArray().Select(s => s.GetProperty("id").GetString()).Should().Equal("signOutEverywhere", "removeFromSharedAccess", "forwardTo", "autoReply", "exportMailbox");
        steps[0].GetProperty("title").GetString().Should().Be("Sign out of mail everywhere");

        static StringContent Json(string s) => new(s, System.Text.Encoding.UTF8, "application/json");
        const string all = """[{"id":"exportMailbox"},{"id":"signOutEverywhere"},{"id":"removeFromSharedAccess"}]""";
        var preview = await center.PostAsync($"/blueadmin/v1/users/{sub}/offboarding", Json($$"""{"steps":{{all}},"dryRun":true}"""));
        preview.StatusCode.Should().Be(HttpStatusCode.OK, await preview.Content.ReadAsStringAsync());
        (await Body(preview)).GetProperty("data").GetProperty("results").EnumerateArray().Select(r => (r.GetProperty("id").GetString(), r.GetProperty("status").GetString()))
            .Should().Equal(("signOutEverywhere", "WOULD_SUCCEED"), ("removeFromSharedAccess", "SKIPPED"), ("exportMailbox", "WOULD_SUCCEED"));

        var noRequestId = await center.PostAsync($"/blueadmin/v1/users/{sub}/offboarding", Json($$"""{"steps":{{all}}}"""));
        noRequestId.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var error = (await Body(noRequestId)).GetProperty("errors")[0];
        (error.GetProperty("field").GetString(), error.GetProperty("code").GetString()).Should().Be(("requestId", "field_required"));
        await ExpectError(await center.PostAsync($"/blueadmin/v1/users/{sub}/offboarding", Json("""{"steps":[{"id":"convertToShared"}],"dryRun":true}""")),
            HttpStatusCode.BadRequest, "step_not_found");

        var sharedId = Guid.NewGuid();
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            db.SharedMailboxes.Add(new BlueMail.Domain.Identity.SharedMailbox { Id = sharedId, TenantId = tenant, Email = $"desk@{domain}", Name = "Desk" });
            db.SharedMailboxMembers.Add(new BlueMail.Domain.Identity.SharedMailboxMember { TenantId = tenant, SharedMailboxId = sharedId, UserId = user });
            await db.SaveChangesAsync();
            stamp.Should().Be(Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.Users).Single(u => u.Id == user).SecurityStamp,
                "a preview changes nothing");
        }

        var requestId = Guid.NewGuid();
        var run = await center.PostAsync($"/blueadmin/v1/users/{sub}/offboarding", Json($$"""{"steps":{{all}},"requestId":"{{requestId}}"}"""));
        run.StatusCode.Should().Be(HttpStatusCode.Accepted, await run.Content.ReadAsStringAsync());
        var data = (await Body(run)).GetProperty("data");
        data.GetProperty("results").EnumerateArray().Select(r => r.GetProperty("status").GetString()).Should().Equal("SUCCEEDED", "SUCCEEDED", "RUNNING");
        var operation = data.GetProperty("operation");
        operation.GetProperty("status").GetString().Should().Be("RUNNING");
        var opId = operation.GetProperty("id").GetString()!;

        // The same request again: the same answer, nothing runs twice.
        var again = await center.PostAsync($"/blueadmin/v1/users/{sub}/offboarding", Json($$"""{"steps":{{all}},"requestId":"{{requestId}}"}"""));
        (await Body(again)).GetProperty("data").GetProperty("operation").GetProperty("id").GetString().Should().Be(opId);

        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.Users).Single(u => u.Id == user).SecurityStamp.Should().NotBe(stamp);
            Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.SharedMailboxMembers).Any(m => m.UserId == user && m.DeletedAt == null)
                .Should().BeFalse();
            var exports = Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.DataExports).Where(e => e.SubjectUserId == user).ToList();
            exports.Should().ContainSingle();
            Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.AuditLogs)
                .Count(a => a.TenantId == tenant && a.Action == "offboarding.run").Should().Be(1);
            await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ExecuteUpdateAsync(
                Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.DataExports).Where(e => e.Id == exports[0].Id),
                s => s.SetProperty(e => e.Status, BlueMail.Domain.Compliance.JobStatus.Done).SetProperty(e => e.FinishedAt, DateTimeOffset.UtcNow));
        }

        var done = (await Body(await center.GetAsync($"/blueadmin/v1/operations/{opId}"))).GetProperty("data");
        done.GetProperty("status").GetString().Should().Be("SUCCEEDED");
        done.GetProperty("progress").GetInt32().Should().Be(100);
        done.GetProperty("results")[2].GetProperty("message").GetString().Should().Be("The export is ready in BlueMail's compliance pages.");
        await ExpectError(await center.GetAsync($"/blueadmin/v1/operations/op_{Guid.NewGuid():N}"), HttpStatusCode.NotFound, "operation_not_found");

        // Another organisation's administrator cannot read the operation.
        var (other, _, _, _, _) = await TenantWithDomainAsync();
        using (other)
        {
            await ExpectError(await other.GetAsync($"/blueadmin/v1/operations/{opId}"), HttpStatusCode.NotFound, "operation_not_found");
        }
    }

    /// <summary>Every text the contract answers with (label, title, …) next to its key; the text equals the key only when a translation is missing.</summary>
    private static IEnumerable<string> Untranslated(JsonElement e)
    {
        string[] pairs = ["label", "title", "description", "message", "detail", "purpose"];
        if (e.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in pairs)
            {
                if (e.TryGetProperty(name + "Key", out var key) && key.ValueKind == JsonValueKind.String
                    && (!e.TryGetProperty(name, out var text) || text.ValueKind != JsonValueKind.String || text.GetString() == key.GetString()))
                {
                    yield return key.GetString()!;
                }
            }

            foreach (var p in e.EnumerateObject())
            {
                foreach (var k in Untranslated(p.Value))
                {
                    yield return k;
                }
            }
        }
        else if (e.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in e.EnumerateArray())
            {
                foreach (var k in Untranslated(item))
                {
                    yield return k;
                }
            }
        }
    }

    [Theory]
    [InlineData("en")]
    [InlineData("vi")]
    public async Task Every_text_of_the_contract_is_translated(string language)
    {
        var (center, tenant, user, domain, _) = await TenantWithDomainAsync();
        using var _c = center;
        center.DefaultRequestHeaders.AcceptLanguage.ParseAdd(language);
        var sharedSub = Guid.NewGuid().ToString();
        var roomSub = Guid.NewGuid().ToString();
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            var shared = new BlueMail.Domain.Identity.SharedMailbox
            {
                Id = BlueMail.Infrastructure.Configuration.BlueIdKeys.Of(sharedSub), TenantId = tenant, Email = $"t-{sharedSub[..6]}@{domain}", Name = "T", BlueIdSub = sharedSub,
            };
            db.SharedMailboxes.Add(shared);
            db.Rooms.Add(new BlueMail.Domain.Calendar.Room { TenantId = tenant, Name = "R", Email = $"r-{roomSub[..6]}@{domain}", BlueIdSub = roomSub });
            db.LegalHolds.Add(new BlueMail.Domain.Compliance.LegalHold { TenantId = tenant, Name = "Case", Scope = BlueMail.Domain.Compliance.HoldScope.User, UserId = user });
            await db.SaveChangesAsync();
            await scope.ServiceProvider.GetRequiredService<BlueMail.MailStore.PgMailStore>().ProvisionMailboxAsync(tenant, shared.Id, BlueMail.Domain.Mail.MailboxOwnerKind.Shared);
        }

        var stackHost = stack.BlueIdApi.Services.GetRequiredService<BlueMail.Infrastructure.Configuration.BmSettings>().MailHostname;
        stack.Dns.Records[("MX", domain)] = [stackHost];
        string[] paths =
        [
            "/blueadmin/v1/health", "/blueadmin/v1/summary", $"/blueadmin/v1/domains/{domain}/records?check=true", "/blueadmin/v1/links",
            "/blueadmin/v1/settings", "/blueadmin/v1/reports", "/blueadmin/v1/reports/mailboxUsage", $"/blueadmin/v1/users/{user}/card",
            $"/blueadmin/v1/users/{sharedSub}/card", $"/blueadmin/v1/users/{roomSub}/card", $"/blueadmin/v1/users/{Guid.NewGuid()}/provisioning",
            $"/blueadmin/v1/users/{user}/offboarding",
        ];
        var missing = new List<string>();
        foreach (var path in paths)
        {
            var r = await center.GetAsync(path);
            r.StatusCode.Should().Be(HttpStatusCode.OK, path);
            missing.AddRange(Untranslated((await Body(r)).GetProperty("data")).Select(k => $"{path}: {k}"));
        }

        var steps = """{"steps":[{"id":"signOutEverywhere"},{"id":"removeFromSharedAccess"},{"id":"autoReply","parameters":{"message":"x"}},{"id":"exportMailbox"}],"dryRun":true}""";
        var preview = await center.PostAsync($"/blueadmin/v1/users/{user}/offboarding", new StringContent(steps, System.Text.Encoding.UTF8, "application/json"));
        missing.AddRange(Untranslated((await Body(preview)).GetProperty("data")).Select(k => "offboarding preview: " + k));
        missing.Should().BeEmpty();
    }

    [Fact]
    public async Task Leaver_forwarding_and_automatic_answer_are_checked_set_by_the_administrator_and_not_run_twice()
    {
        var (center, tenant, user, domain, tid) = await TenantWithDomainAsync();
        using var _c = center;
        var colleague = "col-" + Guid.NewGuid().ToString("N")[..12];
        using (var own = stack.BlueIdClient(stack.BlueId.UserToken(colleague, tid, $"{colleague}@{domain}")))
        {
            (await own.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        }

        async Task<JsonElement> ForwardParameters() => (await Body(await center.GetAsync($"/blueadmin/v1/users/{user}/offboarding"))).GetProperty("data").GetProperty("steps")
            .EnumerateArray().Single(s => s.GetProperty("id").GetString() == "forwardTo").GetProperty("parameters");
        var forward = await ForwardParameters();
        forward[0].GetProperty("value").ValueKind.Should().Be(JsonValueKind.Null, "no manager at BlueID");

        // The manager at BlueID is suggested (contract 6.1), only when mail can go to them.
        async Task SetManager(string? manager)
        {
            await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ExecuteUpdateAsync(
                Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.Users).Where(u => u.Id == user),
                s => s.SetProperty(u => u.ManagerSub, manager));
        }

        await SetManager(colleague);
        (await ForwardParameters())[0].GetProperty("value").GetString().Should().Be(colleague);
        await SetManager("gone-" + Guid.NewGuid().ToString("N"));
        (await ForwardParameters())[0].GetProperty("value").ValueKind.Should().Be(JsonValueKind.Null);
        forward.EnumerateArray().Select(f => (f.GetProperty("key").GetString(), f.GetProperty("type").GetString())).Should().Equal(("address", "user"), ("keepCopy", "bool"));
        forward[0].GetProperty("required").GetBoolean().Should().BeTrue();

        static StringContent Json(string s) => new(s, System.Text.Encoding.UTF8, "application/json");
        async Task<List<(string?, string?)>> Errors(string body)
        {
            var r = await center.PostAsync($"/blueadmin/v1/users/{user}/offboarding", Json(body));
            r.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            return [.. (await Body(r)).GetProperty("errors").EnumerateArray().Select(e => (e.GetProperty("field").GetString(), e.GetProperty("code").GetString()))];
        }

        (await Errors("""{"steps":[{"id":"forwardTo"},{"id":"autoReply","parameters":{"message":" "}}],"dryRun":true}"""))
            .Should().BeEquivalentTo([("forwardTo.address", "field_required"), ("autoReply.message", "field_required")]);
        static string Steps(object steps, object? more = null) => System.Text.Json.JsonSerializer.Serialize(new { steps, dryRun = more is null ? (bool?)true : null, requestId = more });
        (await Errors(Steps(new object[] { new { id = "forwardTo", parameters = new { address = user.ToString(), cc = "x" } } })))
            .Should().BeEquivalentTo([("forwardTo.cc", "field_unknown"), ("forwardTo.address", "field_invalid")], "not to the leaver themself");
        (await Errors(Steps(new object[] { new { id = "forwardTo", parameters = new { address = $"nobody-{Guid.NewGuid():N}" } } })))
            .Should().Equal(("forwardTo.address", "field_invalid"));

        var chosen = new object[]
        {
            new { id = "autoReply", parameters = new { message = $"I left.\nWrite to <{colleague}@{domain}>." } },
            new { id = "forwardTo", parameters = new { address = colleague, keepCopy = false } },
        };
        var preview = await center.PostAsync($"/blueadmin/v1/users/{user}/offboarding", Json(Steps(chosen)));
        (await Body(preview)).GetProperty("data").GetProperty("results").EnumerateArray().Select(r => (r.GetProperty("id").GetString(), r.GetProperty("status").GetString()))
            .Should().Equal(("forwardTo", "WOULD_SUCCEED"), ("autoReply", "WOULD_SUCCEED"));

        var run = await center.PostAsync($"/blueadmin/v1/users/{user}/offboarding", Json(Steps(chosen, Guid.NewGuid())));
        run.StatusCode.Should().Be(HttpStatusCode.OK, await run.Content.ReadAsStringAsync());
        (await Body(run)).GetProperty("data").GetProperty("results").EnumerateArray().Select(r => r.GetProperty("status").GetString()).Should().Equal("SUCCEEDED", "SUCCEEDED");
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            var fw = Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.ForwardingAddresses).Single(f => f.UserId == user && f.IsActive);
            (fw.TargetEmail, fw.KeepCopy, fw.VerifiedAt is not null, fw.AdminSetAt is not null).Should().Be(($"{colleague}@{domain}", false, true, true));
            var v = Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.Vacations).Single(x => x.UserId == user);
            (v.Enabled, v.AdminSetAt is not null).Should().Be((true, true));
            v.Html.Should().Be($"I left.<br>Write to &lt;{colleague}@{domain}&gt;.");
        }

        var second = await center.PostAsync($"/blueadmin/v1/users/{user}/offboarding", Json(Steps(chosen, Guid.NewGuid())));
        (await Body(second)).GetProperty("data").GetProperty("results").EnumerateArray().Select(r => r.GetProperty("status").GetString()).Should().Equal("SKIPPED", "SKIPPED");
    }

    [Fact]
    public async Task People_are_named_by_their_BlueID_sub_even_when_it_is_not_a_uuid()
    {
        var (center, tenant, _, _, tid) = await TenantWithDomainAsync();
        using var _c = center;
        var sub = "ext-" + Guid.NewGuid().ToString("N")[..12];
        using (var own = stack.BlueIdClient(stack.BlueId.UserToken(sub, tid, $"{sub}@acme-center.test")))
        {
            (await own.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        }

        var id = BlueMail.Infrastructure.Configuration.BlueIdKeys.Of(sub);
        id.ToString().Should().NotBe(sub);
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Audit.AuditWriter>().WriteAsync(new(Action: "domain.add",
                Result: BlueMail.Domain.Audit.AuditResult.Success, TenantId: tenant, UserId: id, Entity: "user", EntityId: id.ToString()));
        }

        var from = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddHours(-1).ToString("O"));
        var to = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddHours(1).ToString("O"));
        var items = (await Body(await center.GetAsync($"/blueadmin/v1/audit?from={from}&to={to}&actor={sub}"))).GetProperty("data").GetProperty("items");
        items.GetArrayLength().Should().Be(1);
        items[0].GetProperty("actor").GetProperty("id").GetString().Should().Be(sub);
        items[0].GetProperty("target").GetProperty("id").GetString().Should().Be(sub);

        var rows = (await Body(await center.GetAsync("/blueadmin/v1/reports/mailboxUsage?top=500"))).GetProperty("data").GetProperty("rows");
        rows.EnumerateArray().Select(r => r.GetProperty("user").GetProperty("id").GetString()).Should().Contain(sub);
        (await center.GetAsync($"/blueadmin/v1/users/{sub}/card")).StatusCode.Should().Be(HttpStatusCode.OK);

        // The user_settings link (?sub=) opens the person in BlueMail's console: the console finds their BlueMail id.
        var (adminSub, _, adminEmail) = NewPerson();
        using var console = stack.BlueIdClient(stack.BlueId.UserToken(adminSub, tid, adminEmail, ["Mail.Admin"]));
        (await Body(await console.GetAsync($"/api/v1/admin/users/by-sub/{sub}"))).GetProperty("data").GetGuid().Should().Be(id);
        (await console.GetAsync($"/api/v1/admin/users/by-sub/nobody-{Guid.NewGuid():N}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task An_organisation_without_a_logo_answers_404_for_it()
    {
        var (sub, tid, email) = NewPerson();
        using var own = stack.BlueIdClient(stack.BlueId.UserToken(sub, tid, email));
        var r = await own.GetAsync("/api/v1/me/brand-logo");
        r.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Body(r)).GetProperty("code").GetString().Should().Be("logo_not_found");
    }

    [Fact]
    public async Task An_endpoint_BlueMail_does_not_offer_is_a_404_without_a_code()
    {
        var (sub, tid, email) = NewPerson();
        using var c = stack.BlueIdClient(stack.BlueId.AdminCenterUserToken(sub, tid, email, ["Mail.Admin"]));
        var r = await c.GetAsync("/blueadmin/v1/not-a-thing");
        r.StatusCode.Should().Be(HttpStatusCode.NotFound);
        r.Headers.GetValues("BlueAdmin-Contract").Should().Equal("1.0");
        (await r.Content.ReadAsStringAsync()).Should().NotContain("\"code\"", "contract 3.5: \"not supported\" has no code");
    }

    [Fact]
    public async Task Feedback_reaches_BlueAdmin_names_only_consenting_senders_and_stops_when_the_policy_is_off()
    {
        var (center, tenant, user, _, tid) = await TenantWithDomainAsync();
        using var _c = center;
        using var me = stack.BlueIdClient(stack.BlueId.UserToken(user.ToString(), tid, $"fb-{user.ToString()[..6]}@acme-center.test"));
        static StringContent Json(string s) => new(s, System.Text.Encoding.UTF8, "application/json");
        (await Body(await me.GetAsync("/api/v1/me"))).GetProperty("data").GetProperty("feedback").GetBoolean().Should().BeTrue();

        // Anonymous, then with consent; a bad area and an empty text are refused.
        var anonymous = await me.PostAsync("/api/v1/me/feedback", Json("""{"kind":"PROBLEM","rating":2,"text":"  Tệp lớn không mở được  ","area":"attachments","platform":"web","appVersion":"2026.12.1","contactAllowed":false}"""));
        anonymous.StatusCode.Should().Be(HttpStatusCode.OK, await anonymous.Content.ReadAsStringAsync());
        (await me.PostAsync("/api/v1/me/feedback", Json("""{"kind":"PRAISE","rating":null,"text":"Lịch rất tiện","area":"calendar","platform":"web","contactAllowed":true}""")))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await me.PostAsync("/api/v1/me/feedback", Json("""{"kind":"PRAISE","text":"x","area":"nowhere","platform":"web","contactAllowed":false}""")))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await me.PostAsync("/api/v1/me/feedback", Json("""{"kind":"PRAISE","text":"   ","area":"mail","platform":"web","contactAllowed":false}""")))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // The anonymous row holds nothing that leads back to the person.
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            var rows = await db.ProductFeedback.IgnoreQueryFilters().Where(f => f.TenantId == tenant).OrderBy(f => f.CreatedAt).ToListAsync();
            rows.Should().HaveCount(2);
            rows[0].UserId.Should().BeNull();
            rows[0].Text.Should().Be("Tệp lớn không mở được");
            rows[1].UserId.Should().NotBeNull();
        }

        var from = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddHours(-1).ToString("O"));
        var to = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddHours(1).ToString("O"));
        center.DefaultRequestHeaders.AcceptLanguage.ParseAdd("vi");
        var first = (await Body(await center.GetAsync($"/blueadmin/v1/feedback?from={from}&to={to}&top=1"))).GetProperty("data");
        var newest = first.GetProperty("items")[0];
        newest.GetProperty("kind").GetString().Should().Be("PRAISE");
        newest.GetProperty("rating").ValueKind.Should().Be(JsonValueKind.Null);
        newest.GetProperty("areaLabel").GetString().Should().Be("Lịch");
        newest.GetProperty("contactAllowed").GetBoolean().Should().BeTrue();
        newest.GetProperty("user").GetProperty("id").GetString().Should().Be(user.ToString());
        var second = (await Body(await center.GetAsync($"/blueadmin/v1/feedback?from={from}&to={to}&top=1&cursor={Uri.EscapeDataString(first.GetProperty("nextCursor").GetString()!)}")))
            .GetProperty("data");
        var older = second.GetProperty("items")[0];
        older.GetProperty("kind").GetString().Should().Be("PROBLEM");
        older.GetProperty("rating").GetInt32().Should().Be(2);
        older.GetProperty("areaLabel").GetString().Should().Be("Tệp đính kèm");
        older.GetProperty("appVersion").GetString().Should().Be("2026.12.1");
        older.GetProperty("user").ValueKind.Should().Be(JsonValueKind.Null);
        second.GetProperty("nextCursor").ValueKind.Should().Be(JsonValueKind.Null);
        (await Body(await center.GetAsync($"/blueadmin/v1/feedback?from={from}&to={to}&kind=PROBLEM"))).GetProperty("data").GetProperty("items").GetArrayLength().Should().Be(1);

        // The contract's limits: from/to required, at most 90 days, known kinds; another organisation sees none of it.
        (await center.GetAsync($"/blueadmin/v1/feedback?to={to}")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await ExpectError(await center.GetAsync($"/blueadmin/v1/feedback?from={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddDays(-91).ToString("O"))}&to={to}"),
            HttpStatusCode.BadRequest, "range_too_large");
        (await center.GetAsync($"/blueadmin/v1/feedback?from={from}&to={to}&kind=RANT")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var (other, _, _, _, _) = await TenantWithDomainAsync();
        using (other)
        {
            (await Body(await other.GetAsync($"/blueadmin/v1/feedback?from={from}&to={to}"))).GetProperty("data").GetProperty("items").GetArrayLength().Should().Be(0);
        }

        // The administrator turns feedback off: the web hides it and the server refuses it.
        var etag = (await Body(await center.GetAsync("/blueadmin/v1/settings"))).GetProperty("data").GetProperty("etag").GetString()!;
        var patch = new HttpRequestMessage(HttpMethod.Patch, "/blueadmin/v1/settings") { Content = Json("""{"values":{"userFeedback":false}}""") };
        patch.Headers.TryAddWithoutValidation("If-Match", etag);
        (await center.SendAsync(patch)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Body(await me.GetAsync("/api/v1/me"))).GetProperty("data").GetProperty("feedback").GetBoolean().Should().BeFalse();
        var refused = await me.PostAsync("/api/v1/me/feedback", Json("""{"kind":"SUGGESTION","text":"Thêm chế độ tối","area":"settings","platform":"web","contactAllowed":false}"""));
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("feedback_disabled");
    }

    /// <summary>Delivers one real message to the person's mailbox and returns its stored size.</summary>
    internal static async Task<long> PutMailAsync(IServiceProvider sp, Guid tenant, Guid user)
    {
        var db = sp.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
        var store = sp.GetRequiredService<BlueMail.MailStore.PgMailStore>();
        var mailbox = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(
            Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.Mailboxes), m => m.OwnerId == user && m.TenantId == tenant);
        var s = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(
            $"From: a@partner.test\r\nTo: b@center.test\r\nSubject: size\r\nMessage-ID: <{Guid.NewGuid():N}@partner.test>\r\n\r\n{new string('x', 4000)}\r\n"));
        var facts = BlueMail.MailStore.MessageFacts.Extract(BlueMail.Mime.MimeMessage.Parse(s), s);
        s.Position = 0;
        var id = (await store.DeliverAsync(new BlueMail.MailStore.DeliveryRequest(tenant, s, facts,
            [new BlueMail.MailStore.MailboxDelivery(mailbox.Id, [BlueMail.Domain.Mail.SystemLabels.Inbox], Seen: true, Draft: false)], DateTimeOffset.UtcNow)))[0].MessageId;
        return await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(
            Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.Messages).Where(m => m.Id == id).Select(m => m.Size));
    }
}
