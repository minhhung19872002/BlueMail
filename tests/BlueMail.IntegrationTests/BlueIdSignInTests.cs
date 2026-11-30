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
        user.PasswordHash.Should().BeNull("BlueID keeps the password");
        (await db.Mailboxes.IgnoreQueryFilters().CountAsync(m => m.OwnerId == user.Id)).Should().Be(1);
        user.Locale.Should().Be("vi");

        // Signing in again changes nothing (one copy, one mailbox).
        (await api.GetAsync("/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await db.Mailboxes.IgnoreQueryFilters().CountAsync(m => m.OwnerId == user.Id)).Should().Be(1);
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
        create.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await create.Content.ReadAsStringAsync()).Should().Contain("managed_by_blueid");

        var app = await admin.PostAsJsonAsync("/api/v1/me/app-passwords", new { name = "Thunderbird" });
        app.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await app.Content.ReadAsStringAsync()).Should().Contain("managed_by_blueid");

        (await admin.GetAsync("/api/v1/admin/users")).StatusCode.Should().Be(HttpStatusCode.OK, "reading the mail side of people stays");
    }
}
