using System.Net.Http.Json;
using System.Net;
using System.Text.Json;
using BlueMail.Infrastructure.Configuration;
using BlueMail.IntegrationTests.Infrastructure;
using BlueMail.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BlueMail.IntegrationTests;

/// <summary>docs/13 B1: the API in BM_IDENTITY=blueid mode takes BlueID access tokens (contract 1.18, 5.2–5.3).</summary>
[Collection(StackCollection.Name)]
public sealed class BlueIdSignInTests(StackFixture stack)
{
    private static async Task<JsonElement> Data(HttpResponseMessage r)
    {
        var body = await r.Content.ReadAsStringAsync();
        r.IsSuccessStatusCode.Should().BeTrue(body);
        return JsonDocument.Parse(body).RootElement.GetProperty("data");
    }

    [Fact]
    public async Task A_licensed_person_signs_in_and_gets_a_mailbox_keyed_by_sub()
    {
        var sub = Guid.NewGuid().ToString();
        var tid = Guid.NewGuid().ToString();
        var email = $"lan-{sub[..6]}@acme-bid.test";
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(sub, tid, email));

        var me = await Data(await api.GetAsync("/api/v1/me"));
        me.GetProperty("email").GetString().Should().Be(email);
        (await api.GetAsync("/api/v1/mail/labels")).StatusCode.Should().Be(HttpStatusCode.OK);

        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var user = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == email);
        user.Id.Should().Be(Guid.Parse(sub), "the mailbox owner key is BlueID's sub (docs/00 D38)");
        user.TenantId.Should().Be(BlueIdKeys.Of(tid));
        (await db.Mailboxes.IgnoreQueryFilters().CountAsync(m => m.OwnerId == user.Id)).Should().Be(1);
        user.Locale.Should().Be("vi");

        // Signing in again changes nothing (one copy, one mailbox).
        (await api.GetAsync("/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await db.Mailboxes.IgnoreQueryFilters().CountAsync(m => m.OwnerId == user.Id)).Should().Be(1);
    }

    [Fact]
    public async Task Language_and_time_zone_chosen_in_bluemail_stay_when_blueid_sends_its_profile_again()
    {
        // BUG-107: the copy took BlueID's locale at every refresh, so a choice made in BlueMail's settings was lost within minutes.
        var sub = Guid.NewGuid().ToString();
        var tid = Guid.NewGuid().ToString();
        var email = $"reg-{sub[..6]}@acme-bid.test";
        string Token(string name, string locale) => stack.BlueId.UserToken(sub, tid, email, tweak: c => { c["name"] = name; c["locale"] = locale; c["zoneinfo"] = "Europe/London"; });

        using (var api = stack.BlueIdClient(Token("Lan", "en")))
        {
            var me = await Data(await api.GetAsync("/api/v1/me"));
            (me.GetProperty("locale").GetString(), me.GetProperty("timeZone").GetString()).Should().Be(("en", "Europe/London"), "BlueID's profile is the default");
            (await api.PutAsJsonAsync("/api/v1/me/profile", new { locale = "vi", timeZone = "Asia/Ho_Chi_Minh" })).EnsureSuccessStatusCode();
        }

        // BlueID sends the profile again (a changed name makes the copy refresh): the name follows BlueID, the regional choice stays,
        // and the server answers in the chosen language.
        using (var api = stack.BlueIdClient(Token("Lan Nguyen", "en")))
        {
            var me = await Data(await api.GetAsync("/api/v1/me"));
            me.GetProperty("displayName").GetString().Should().Be("Lan Nguyen");
            (me.GetProperty("locale").GetString(), me.GetProperty("timeZone").GetString()).Should().Be(("vi", "Asia/Ho_Chi_Minh"));
            var refused = await api.PutAsJsonAsync("/api/v1/me/profile", new { locale = "xx" });
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            JsonDocument.Parse(await refused.Content.ReadAsStringAsync()).RootElement.GetProperty("errors")[0].GetProperty("message").GetString().Should().Be("Lựa chọn không hợp lệ.");
        }
    }

    [Fact]
    public async Task Tokens_for_another_resource_issuer_or_type_and_app_tokens_are_refused()
    {
        var sub = Guid.NewGuid().ToString();
        var tid = Guid.NewGuid().ToString();
        var email = $"x-{sub[..6]}@acme-bid.test";
        var fake = stack.BlueId;
        foreach (var (name, token) in new[]
                 {
                     ("aud", fake.UserToken(sub, tid, email, audience: "https://api.drive.blue.test")),
                     ("iss", fake.UserToken(sub, tid, email, issuer: "https://evil.test/")),
                     ("typ", fake.UserToken(sub, tid, email, type: "JWT")),
                     ("app", fake.AppToken(tid)),
                 })
        {
            using var api = stack.BlueIdClient(token);
            (await api.GetAsync("/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized, name);
        }

        using var none = stack.BlueIdApi.CreateClient();
        (await none.GetAsync("/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Mail_admin_role_opens_mail_administration_and_nothing_else_does()
    {
        var tid = Guid.NewGuid().ToString();
        string Token(params string[] roles)
        {
            var sub = Guid.NewGuid().ToString();
            return stack.BlueId.UserToken(sub, tid, $"u-{sub[..6]}@acme-bid.test", roles: roles);
        }

        using (var admin = stack.BlueIdClient(Token("Mail.Admin")))
        {
            (await admin.GetAsync("/api/v1/admin/trace")).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        foreach (var roles in new[] { Array.Empty<string>(), ["Mail.ComplianceReader"], ["Drive.Admin"] })
        {
            using var user = stack.BlueIdClient(Token(roles));
            (await user.GetAsync("/api/v1/admin/trace")).StatusCode.Should().Be(HttpStatusCode.Forbidden, string.Join(",", roles));
        }
    }

    [Fact]
    public async Task Account_management_is_left_to_the_blueid_portal()
    {
        var tid = Guid.NewGuid().ToString();
        using var admin = stack.BlueIdClient(stack.BlueId.UserToken(Guid.NewGuid().ToString(), tid, "boss@acme-port.test", roles: ["Mail.Admin"]));
        var create = await admin.PostAsJsonAsync("/api/v1/admin/users", new { email = "new@acme-port.test", displayName = "New", password = "Correct-horse-9" });
        create.StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed, "people are created in BlueID; BlueMail offers no such endpoint");

        (await admin.GetAsync("/api/v1/admin/users")).StatusCode.Should().Be(HttpStatusCode.OK, "reading the mail side of people stays");

        // The mail side (quota, IMAP) stays BlueMail's; the name and the department are BlueID's.
        var me = await admin.GetFromJsonAsync<JsonElement>("/api/v1/me");
        var id = me.GetProperty("data").GetProperty("id").GetString();
        var detail = (await admin.GetFromJsonAsync<JsonElement>($"/api/v1/admin/users/{id}")).GetProperty("data");
        var name = detail.GetProperty("displayName").GetString();
        object Body(string displayName) => new { displayName, isTenantAdmin = false, quotaBytes = 2L << 30, orgUnitId = (Guid?)null, imapEnabled = true };
        (await admin.PutAsJsonAsync($"/api/v1/admin/users/{id}", Body(name!))).StatusCode.Should().Be(HttpStatusCode.OK);
        var saved = (await admin.GetFromJsonAsync<JsonElement>($"/api/v1/admin/users/{id}")).GetProperty("data");
        saved.GetProperty("hasMailbox").GetBoolean().Should().BeTrue();
        saved.GetProperty("quotaBytes").GetInt64().Should().Be(2L << 30, "the quota is kept on the mailbox (docs/00 D38)");
        var renamed = await admin.PutAsJsonAsync($"/api/v1/admin/users/{id}", Body("Someone Else"));
        renamed.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await renamed.Content.ReadAsStringAsync()).Should().Contain("managed_by_blueid");
    }

    [Fact]
    public async Task Every_refusal_of_the_api_says_its_code_and_reason()
    {
        // Some answered with a status alone, or with ASP.NET's own English text and no code.
        using var user = stack.BlueIdClient(stack.BlueId.UserToken(Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), $"loi-{Guid.NewGuid():N}@acme-port.test"));
        user.DefaultRequestHeaders.Add("Tus-Resumable", "1.0.0");
        async Task<(int, string?, string?)> Refused(HttpMethod method, string url, HttpContent? body = null)
        {
            using var request = new HttpRequestMessage(method, url) { Content = body };
            var r = await user.SendAsync(request);
            r.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json", url);
            var p = await r.Content.ReadFromJsonAsync<JsonElement>();
            return ((int)r.StatusCode, p.TryGetProperty("code", out var c) ? c.GetString() : null, p.GetProperty("title").GetString());
        }

        (await Refused(HttpMethod.Get, "/api/v1/no-such-thing")).Should().Be((404, "not_found", "Không tìm thấy."));
        (await Refused(HttpMethod.Put, "/api/v1/me")).Should().Be((405, "method_not_allowed", "Thao tác này không dùng được ở đây."));
        (await Refused(HttpMethod.Post, "/api/v1/uploads")).Should().Be((400, "bad_request", "Yêu cầu không hợp lệ."));
        (await Refused(HttpMethod.Patch, "/api/v1/uploads/" + Guid.NewGuid(), new StringContent("x"))).Should()
            .Be((415, "unsupported_media_type", "Loại nội dung này không được chấp nhận ở đây."));
        (await Refused(HttpMethod.Post, "/api/v1/confidential/x/open", new StringContent("{\"code\":\"" + new string('1', 100_000) + "\"}", System.Text.Encoding.UTF8, "application/json")))
            .Should().Be((413, "request_too_large", "Yêu cầu quá lớn."));
    }
}
