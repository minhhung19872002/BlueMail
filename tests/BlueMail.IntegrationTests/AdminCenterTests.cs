using System.Net;
using System.Text.Json;
using BlueMail.Infrastructure.Health;
using BlueMail.IntegrationTests.Infrastructure;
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
            (await center.GetAsync("/blueadmin/v1/health")).StatusCode.Should().Be(HttpStatusCode.OK);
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
        (await Health(null, null)).Should().Be(HttpStatusCode.Forbidden);
        (await Health(null, ["USER_ADMIN"])).Should().Be(HttpStatusCode.Forbidden, "only the whole tenant's administrator counts");
        (await Health(["Mail.ComplianceReader"], null)).Should().Be(HttpStatusCode.Forbidden, "compliance readers read the audit only");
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
            items["user_settings"].GetProperty("urlTemplate").GetString().Should().EndWith("/admin/users?user={sub}");
        }

        // A global administrator of BlueID without a BlueMail role reaches the contract but cannot open BlueMail's own console.
        var (sub2, tid2, email2) = NewPerson();
        using var global = stack.BlueIdClient(stack.BlueId.AdminCenterUserToken(sub2, tid2, email2, blueIdAdminRoles: ["GLOBAL_ADMIN"]));
        (await Body(await global.GetAsync("/blueadmin/v1/links"))).GetProperty("data").GetProperty("items").GetArrayLength().Should().Be(0);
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
}
