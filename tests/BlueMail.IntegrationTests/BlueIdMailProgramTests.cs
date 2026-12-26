using System.Net;
using System.Net.Http.Headers;
using System.Text;
using BlueMail.Application.Features.MailAccess;
using BlueMail.Domain.Identity;
using BlueMail.Domain.Tenants;
using BlueMail.Infrastructure.Persistence;
using BlueMail.Infrastructure.Configuration;
using BlueMail.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BlueMail.IntegrationTests;

/// <summary>docs/13 B4: IMAP and SMTP submission sign in with BlueID app passwords and tokens, and stop when BlueID revokes them.</summary>
[Collection(StackCollection.Name)]
public sealed class BlueIdMailProgramTests(StackFixture stack)
{
    private static readonly IPAddress Client = IPAddress.Parse("203.0.113.7");

    // As in the IMAP/submission processes; the embedded signing keys are not used in BlueID mode.
    private MailLoginService Logins() => ActivatorUtilities.CreateInstance<MailLoginService>(stack.BlueIdApi.Services);

    private async Task<HttpStatusCode> Push(string set)
    {
        using var c = stack.BlueIdApi.CreateClient();
        using var body = new StringContent(set, Encoding.ASCII);
        body.Headers.ContentType = new MediaTypeHeaderValue("application/secevent+jwt");
        return (await c.PostAsync("/blueid/events", body)).StatusCode;
    }

    private async Task<T> Db<T>(Func<BlueMail.Infrastructure.Persistence.BlueMailDbContext, Task<T>> f)
    {
        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        return await f(scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>());
    }

    /// <summary>A licensed person BlueMail knows (signed in to the web once).</summary>
    private async Task<FakeBlueId.Person> PersonAsync()
    {
        var sub = Guid.NewGuid().ToString();
        var who = new FakeBlueId.Person(sub, Guid.NewGuid().ToString(), $"imap-{sub[..6]}@acme-bid.test", [], ["mail.standard"]);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(who.Sub, who.Tid, who.Email));
        (await api.GetAsync("/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);
        return who;
    }

    [Fact]
    public async Task An_app_password_works_and_is_refused_and_cut_after_revocation()
    {
        var who = await PersonAsync();
        var (id, secret) = stack.BlueId.AddAppPassword(who);
        var logins = Logins();

        var (login, failure) = await logins.AuthenticateAsync(who.Email, secret, bearer: false, LoginProtocol.Imap, Client, default);
        failure.Should().Be(MailLoginFailure.None);
        login!.UserId.Should().Be(BlueIdKeys.Of(who.Sub));
        login.AppPasswordId.Should().Be(BlueIdKeys.Of(id));
        (await logins.StillValidAsync(login, default)).Should().BeTrue();
        (await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == login.UserId).Select(u => u.LastLoginAt).SingleAsync()))
            .Should().NotBeNull("a person who only uses a mail program has signed in too");

        // BUG-756: a connection still open on another day counts that day too; what is not written is tried again.
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        async Task<bool> Used() => await Db(db => db.UserActivityDays.IgnoreQueryFilters().AnyAsync(a => a.UserId == login.UserId && a.Day == today && a.Imap));
        (await Used()).Should().BeTrue("the sign-in");
        await Db(db => db.UserActivityDays.IgnoreQueryFilters().Where(a => a.UserId == login.UserId).ExecuteDeleteAsync());
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            var mark = $"bm:act:{today:yyyyMMdd}:{login.UserId:N}:{LoginProtocol.Imap}";
            (await scope.ServiceProvider.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>().GetDatabase().KeyDeleteAsync(mark)).Should().BeTrue("a new day");
        }

        await logins.StillUsedAsync(login, LoginProtocol.Imap);
        (await Used()).Should().BeTrue("the open connection");
        (await logins.AuthenticateAsync(who.Email, "wrong wrong wrong wrong", false, LoginProtocol.Smtp, Client, default)).Failure.Should().Be(MailLoginFailure.Wrong);

        // Revoked at the portal: BlueID refuses new sign-ins and tells BlueMail, which closes the open connection.
        var closed = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        logins.OnUserInvalidated(u => { if (u == login.UserId) { closed.TrySetResult(u); } });
        stack.BlueId.RevokeAppPassword(id);
        (await Push(stack.BlueId.Set("user.credentials_changed", "user", who.Sub, who.Tid, new { kind = "app_password_revoked", appPasswordId = id })))
            .Should().Be(HttpStatusCode.Accepted);
        (await closed.Task.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(login.UserId, "open connections are told within 5 s");
        (await logins.StillValidAsync(login, default)).Should().BeFalse();
        (await logins.AuthenticateAsync(who.Email, secret, false, LoginProtocol.Imap, Client, default)).Failure.Should().Be(MailLoginFailure.Wrong);
    }

    [Fact]
    public async Task Disabling_the_person_or_taking_the_licence_cuts_mail_programs()
    {
        var who = await PersonAsync();
        var (_, secret) = stack.BlueId.AddAppPassword(who);
        var logins = Logins();
        var (first, _) = await logins.AuthenticateAsync(who.Email, secret, false, LoginProtocol.Imap, Client, default);
        var (other, _) = await logins.AuthenticateAsync(who.Email, secret, false, LoginProtocol.Smtp, Client, default);

        (await Push(stack.BlueId.Set("user.disabled", "user", who.Sub, who.Tid, new { reason = "admin_action" }))).Should().Be(HttpStatusCode.Accepted);
        (await logins.StillValidAsync(first!, default)).Should().BeFalse("the person's stamp changed");
        (await logins.StillValidAsync(other!, default)).Should().BeFalse();

        var who2 = await PersonAsync();
        var (_, secret2) = stack.BlueId.AddAppPassword(who2);
        var (login2, _) = await logins.AuthenticateAsync(who2.Email, secret2, false, LoginProtocol.Imap, Client, default);
        (await Push(stack.BlueId.Set("user.license_changed", "user", who2.Sub, who2.Tid, new { added = Array.Empty<string>(), removed = new[] { "mail.standard" } })))
            .Should().Be(HttpStatusCode.Accepted);
        (await logins.StillValidAsync(login2!, default)).Should().BeFalse("the mailbox is locked");
        (await logins.AuthenticateAsync(who2.Email, secret2, false, LoginProtocol.Imap, Client, default)).Failure.Should().Be(MailLoginFailure.Disabled);
    }

    [Fact]
    public async Task A_trial_tenant_uses_mail_programs_and_a_suspended_one_does_not()
    {
        var who = await PersonAsync();
        var (_, secret) = stack.BlueId.AddAppPassword(who);
        var tenant = BlueIdKeys.Of(who.Tid);
        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().Tenants.IgnoreQueryFilters().Where(t => t.Id == tenant)
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.Status, TenantStatus.Trial));
        }

        var logins = Logins();
        (await logins.AuthenticateAsync(who.Email, secret, false, LoginProtocol.Imap, Client, default)).Failure
            .Should().Be(MailLoginFailure.None, "a trial tenant reads and sends mail on the web too (BUG-246)");

        (await Push(stack.BlueId.Set("tenant.suspended", "tenant", who.Tid, who.Tid, new { reason = "admin_action" }))).Should().Be(HttpStatusCode.Accepted);
        (await logins.AuthenticateAsync(who.Email, secret, false, LoginProtocol.Imap, Client, default)).Failure.Should().Be(MailLoginFailure.Disabled);
    }

    [Fact]
    public async Task A_password_change_refuses_the_blueid_tokens_issued_before_it_in_every_mail_program()
    {
        // BUG-357: a password change (or "sign out everywhere") refuses the person's tokens issued at or before it (contract 7.5).
        // Only the API process kept that, in its memory: IMAP and SMTP submission took a token from before for 15 minutes more,
        // and a restart of the API (every deployment) forgot it.
        var who = await PersonAsync();
        var before = stack.BlueId.UserToken(who.Sub, who.Tid, who.Email);
        var logins = Logins();
        (await logins.AuthenticateAsync(who.Email, before, true, LoginProtocol.Imap, Client, default)).Failure.Should().Be(MailLoginFailure.None);

        await Task.Delay(TimeSpan.FromSeconds(1.1));
        (await Push(stack.BlueId.Set("user.credentials_changed", "user", who.Sub, who.Tid, new { kind = "password" }))).Should().Be(HttpStatusCode.Accepted);
        foreach (var protocol in new[] { LoginProtocol.Imap, LoginProtocol.Smtp })
        {
            (await logins.AuthenticateAsync(who.Email, before, true, protocol, Client, default)).Failure.Should().Be(MailLoginFailure.Wrong, protocol.ToString());
        }

        using (var api = stack.BlueIdClient(before))
        {
            (await api.GetAsync("/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        // Another process, or the API after a restart: a new instance of the store still knows it.
        var sp = stack.BlueIdApi.Services;
        var fresh = (BlueID.AspNetCore.IBlueIdRevocations)ActivatorUtilities.CreateInstance(sp, sp.GetRequiredService<BlueID.AspNetCore.IBlueIdRevocations>().GetType());
        var principal = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
            new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(before).Claims, "test"));
        (await fresh.CheckAsync(principal, default)).Should().NotBeNull("the revocation is shared, not kept in one process's memory");

        await Task.Delay(TimeSpan.FromSeconds(1.1));
        (await logins.AuthenticateAsync(who.Email, stack.BlueId.UserToken(who.Sub, who.Tid, who.Email), true, LoginProtocol.Imap, Client, default))
            .Failure.Should().Be(MailLoginFailure.None, "a token issued after the change works");
    }

    [Fact]
    public async Task A_blueid_support_session_reads_but_changes_nothing_and_opens_no_mail_program()
    {
        // BUG-358: a BlueID operator signed in as the person (support session, contract 5.3 act.bid_support) had all of the person's
        // rights: send mail as them, set forwarding, export their data, sign in to IMAP/SMTP. It is read only, as under /blueadmin.
        var who = await PersonAsync();
        static void Support(Dictionary<string, object> c)
        {
            c["act"] = new Dictionary<string, object> { ["sub"] = Guid.NewGuid().ToString(), ["bid_support"] = true };
            c["amr"] = new[] { "support" };
        }

        var token = stack.BlueId.UserToken(who.Sub, who.Tid, who.Email, tweak: Support);
        using (var api = stack.BlueIdClient(token))
        {
            (await api.GetAsync("/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK, "reading is what support is for");
            (await api.GetAsync("/api/v1/me/settings")).StatusCode.Should().Be(HttpStatusCode.OK);
            using var settings = new StringContent("{}", Encoding.UTF8, "application/json");
            var put = await api.PutAsync("/api/v1/me/settings", settings);
            put.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await put.Content.ReadAsStringAsync()).Should().Contain("support_session_read_only");
            using var action = new StringContent("{\"action\":\"trash\",\"threadIds\":[\"" + Guid.NewGuid() + "\"]}", Encoding.UTF8, "application/json");
            (await api.PostAsync("/api/v1/mail/actions", action)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        var logins = Logins();
        foreach (var protocol in new[] { LoginProtocol.Imap, LoginProtocol.Smtp })
        {
            (await logins.AuthenticateAsync(who.Email, token, true, protocol, Client, default)).Failure.Should().Be(MailLoginFailure.Wrong, protocol.ToString());
        }

        using (var own = stack.BlueIdClient(stack.BlueId.UserToken(who.Sub, who.Tid, who.Email)))
        {
            using var settings = new StringContent("{}", Encoding.UTF8, "application/json");
            (await own.PutAsync("/api/v1/me/settings", settings)).StatusCode.Should().NotBe(HttpStatusCode.Forbidden, "the person's own sign-in writes");
        }
    }

    [Fact]
    public async Task Xoauth2_takes_blueid_tokens_for_blueMail_only()
    {
        var who = await PersonAsync();
        var sid = Guid.NewGuid().ToString();
        var logins = Logins();
        var (login, failure) = await logins.AuthenticateAsync(who.Email, stack.BlueId.UserToken(who.Sub, who.Tid, who.Email, sid: sid), true, LoginProtocol.Imap, Client, default);
        failure.Should().Be(MailLoginFailure.None);
        (await logins.StillValidAsync(login!, default)).Should().BeTrue();

        (await logins.AuthenticateAsync(who.Email, stack.BlueId.UserToken(who.Sub, who.Tid, who.Email, audience: "https://api.other.test"), true, LoginProtocol.Imap, Client, default))
            .Failure.Should().Be(MailLoginFailure.Wrong, "a token for another product");
        (await logins.AuthenticateAsync(who.Email, stack.BlueId.UserToken(who.Sub, who.Tid, who.Email, tweak: c => c["scp"] = "mail.read"), true, LoginProtocol.Smtp, Client, default))
            .Failure.Should().Be(MailLoginFailure.Wrong, "sending needs mail.send");
        (await logins.AuthenticateAsync("someone.else@acme-bid.test", stack.BlueId.UserToken(who.Sub, who.Tid, who.Email), true, LoginProtocol.Imap, Client, default))
            .Failure.Should().Be(MailLoginFailure.Wrong);

        (await Push(stack.BlueId.Set("user.sessions_revoked", "user", who.Sub, who.Tid, new { reason = "user_action", sessionIds = new[] { sid } }))).Should().Be(HttpStatusCode.Accepted);
        (await logins.StillValidAsync(login!, default)).Should().BeFalse("that BlueID session ended");
    }
}
