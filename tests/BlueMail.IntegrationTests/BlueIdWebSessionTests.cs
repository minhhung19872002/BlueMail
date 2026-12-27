using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BlueMail.Infrastructure.Configuration;
using BlueMail.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BlueMail.IntegrationTests;

/// <summary>docs/13 B3: the web app signs in through BlueID as a backend-for-frontend (BlueID docs/11 section 4).</summary>
[Collection(StackCollection.Name)]
public sealed class BlueIdWebSessionTests(StackFixture stack)
{
    /// <summary>Walks /signin → BlueID → /signin-oidc like a browser; returns a client that holds the session cookie.</summary>
    private async Task<(HttpClient Web, FakeBlueId.Person Who)> SignInAsync()
    {
        var sub = Guid.NewGuid().ToString();
        var who = new FakeBlueId.Person(sub, Guid.NewGuid().ToString(), $"web-{sub[..6]}@acme-bid.test", [], ["mail.standard"]);
        stack.BlueId.NextSignIn = who;
        var web = stack.BlueIdApi.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false, HandleCookies = true, BaseAddress = new Uri("https://localhost"),
        });

        var toBlueId = await web.GetAsync("/signin?returnTo=%2Fmail%2Finbox&ui_locales=vi");
        toBlueId.StatusCode.Should().Be(HttpStatusCode.Redirect);
        var authorize = toBlueId.Headers.Location!;
        authorize.GetLeftPart(UriPartial.Path).Should().Be(FakeBlueId.Issuer + "connect/authorize");

        using var blueId = new HttpClient(stack.BlueId.Handler, disposeHandler: false) { BaseAddress = new Uri(FakeBlueId.Issuer) };
        var back = await blueId.GetAsync(authorize.PathAndQuery);
        back.StatusCode.Should().Be(HttpStatusCode.OK, await back.Content.ReadAsStringAsync());
        var asked = stack.BlueId.LastAuthorize;
        asked["resource"].Should().Be(FakeBlueId.MailResource);
        asked["ui_locales"].Should().Be("vi", "BlueID's page speaks the person's language");
        asked["redirect_uri"].Should().Be(StackFixture.WebUrl + "/signin-oidc");
        asked["claims"].Should().Contain("cp1", "BlueMail declares it handles insufficient_claims (contract 7.6)");
        asked["scope"].Split(' ').Should().Contain(["openid", "offline_access", "mail.read", "mail.send"]);

        asked["response_mode"].Should().Be("form_post", "BlueID's login page CSP blocks a redirect back (docs/13 R6)");
        using var answer = new FormUrlEncodedContent(stack.BlueId.LastFormPost);
        var done = await web.PostAsync(new Uri(stack.BlueId.LastFormPostTarget).PathAndQuery, answer);
        done.StatusCode.Should().Be(HttpStatusCode.Redirect, await done.Content.ReadAsStringAsync());
        done.Headers.Location!.OriginalString.Should().Be("/mail/inbox");
        done.Headers.GetValues("Set-Cookie").Should().Contain(c => c.StartsWith("__Host-bm_session", StringComparison.Ordinal)
            && c.Contains("httponly", StringComparison.OrdinalIgnoreCase) && c.Contains("secure", StringComparison.OrdinalIgnoreCase)
            && c.Contains("samesite=lax", StringComparison.OrdinalIgnoreCase));
        return (web, who);
    }

    [Fact]
    public async Task The_browser_signs_in_through_blueid_and_uses_the_api_with_its_cookie_only()
    {
        var (web, who) = await SignInAsync();
        using (web)
        {
            var me = await web.GetAsync("/api/v1/me");
            var body = await me.Content.ReadAsStringAsync();
            me.StatusCode.Should().Be(HttpStatusCode.OK, body);
            JsonDocument.Parse(body).RootElement.GetProperty("data").GetProperty("email").GetString().Should().Be(who.Email);
            body.Should().NotContain("eyJ", "no token ever reaches the browser");

            // Writes made with the cookie need the CSRF header.
            using var settings = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
            var refused = await web.PutAsync("/api/v1/me/settings", settings);
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await refused.Content.ReadAsStringAsync()).Should().Contain("csrf_required");
            using var withHeader = new HttpRequestMessage(HttpMethod.Put, "/api/v1/me/settings") { Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json") };
            withHeader.Headers.Add("X-BlueMail-Csrf", "1");
            (await web.SendAsync(withHeader)).StatusCode.Should().NotBe(HttpStatusCode.Forbidden);
        }
    }

    [Fact]
    public async Task A_web_sign_in_is_the_last_sign_in_administrators_see()
    {
        // The Users page said "Last sign-in: Never" for everybody: nothing wrote it, nor the web sign-ins of the person's page.
        var before = DateTimeOffset.UtcNow.AddSeconds(-5);
        var (web, who) = await SignInAsync();
        using (web)
        {
            (await web.GetAsync("/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await web.GetAsync("/api/v1/me/settings")).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using var admin = stack.BlueIdClient(stack.BlueId.UserToken(Guid.NewGuid().ToString(), who.Tid, $"boss-{who.Email}", roles: ["Mail.Admin"]));
        var id = BlueMail.Infrastructure.Configuration.BlueIdKeys.Of(who.Sub);
        var user = JsonDocument.Parse(await admin.GetStringAsync($"/api/v1/admin/users/{id}")).RootElement.GetProperty("data");
        user.GetProperty("lastLoginAt").ValueKind.Should().Be(JsonValueKind.String, "the person has just signed in");
        user.GetProperty("lastLoginAt").GetDateTimeOffset().Should().BeAfter(before);
        user.GetProperty("recentLogins").EnumerateArray().Should().ContainSingle("one sign-in, however many requests follow it")
            .Which.GetProperty("protocol").GetString().Should().Be("WEB");
    }

    [Fact]
    public async Task The_background_jobs_pages_work_in_a_browser_that_also_holds_the_web_session()
    {
        // The dashboard's own script cannot send the web app's CSRF header: its figures and its buttons (trigger, retry, delete)
        // were refused in every real browser. Its own check (ticket and same origin) decides there.
        var (web, who) = await SignInAsync();
        using (web)
        {
            (await web.GetAsync("/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);
            await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
            var id = BlueMail.Infrastructure.Configuration.BlueIdKeys.Of(who.Sub);
            var stamp = await scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>().Users.IgnoreQueryFilters()
                .Where(u => u.Id == id).Select(u => u.SecurityStamp).SingleAsync();
            var ticket = BlueMail.Api.Auth.JobsDashboard.Issue(scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>(),
                id, Guid.NewGuid(), stamp!, DateTimeOffset.UtcNow);

            async Task<HttpResponseMessage> Post(string? origin, bool withTicket)
            {
                using var ask = new HttpRequestMessage(HttpMethod.Post, "/hangfire/stats") { Content = new FormUrlEncodedContent([new("metrics[]", "recurring:count")]) };
                ask.Headers.Add("Origin", origin);
                if (withTicket)
                {
                    ask.Headers.Add("Cookie", $"{BlueMail.Api.Auth.JobsDashboard.CookieName}={ticket}");
                }

                return await web.SendAsync(ask);
            }

            var own = await Post("https://localhost", withTicket: true);
            own.StatusCode.Should().Be(HttpStatusCode.OK, await own.Content.ReadAsStringAsync());
            (await Post("https://drive.localhost", withTicket: true)).IsSuccessStatusCode.Should().BeFalse("another app's page");
            (await Post("https://localhost", withTicket: false)).IsSuccessStatusCode.Should().BeFalse("the web session alone opens nothing");
        }
    }

    [Fact]
    public async Task Another_site_cannot_sign_the_person_out()
    {
        // BUG-355: /signout is a GET and the cookie is SameSite=Lax, so a page anywhere that sent the browser to it ended the
        // person's BlueMail session (and asked BlueID to end theirs). Browsers say where a navigation came from (Sec-Fetch-Site).
        var (web, _) = await SignInAsync();
        using (web)
        {
            foreach (var from in new[] { "cross-site", "same-site" })
            {
                using var forged = new HttpRequestMessage(HttpMethod.Get, "/signout");
                forged.Headers.Add("Sec-Fetch-Site", from);
                var r = await web.SendAsync(forged);
                r.StatusCode.Should().Be(HttpStatusCode.Redirect, from);
                r.Headers.Location!.OriginalString.Should().Be("/", from);
                (await web.GetAsync("/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK, $"a {from} page did not end the session");
            }

            using var own = new HttpRequestMessage(HttpMethod.Get, "/signout");
            own.Headers.Add("Sec-Fetch-Site", "same-origin");
            await web.SendAsync(own);
            (await web.GetAsync("/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "the app's own sign-out ends it");
        }
    }

    [Fact]
    public async Task The_mail_hub_uses_the_same_session()
    {
        var (web, _) = await SignInAsync();
        using (web)
        {
            (await web.PostAsync("/hubs/mail/negotiate?negotiateVersion=1", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden, "CSRF header missing");
            using var negotiate = new HttpRequestMessage(HttpMethod.Post, "/hubs/mail/negotiate?negotiateVersion=1");
            negotiate.Headers.Add("X-BlueMail-Csrf", "1");
            var r = await web.SendAsync(negotiate);
            r.StatusCode.Should().Be(HttpStatusCode.OK, await r.Content.ReadAsStringAsync());

            // BUG-270: a WebSocket needs no negotiate; the cookie also comes along from other sites of the same domain.
            using var foreign = new HttpRequestMessage(HttpMethod.Get, "/hubs/mail");
            foreign.Headers.Add("Origin", "https://shop.bluemail.test");
            (await web.SendAsync(foreign)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            using var own = new HttpRequestMessage(HttpMethod.Get, "/hubs/mail");
            own.Headers.Add("Origin", StackFixture.WebUrl);
            (await web.SendAsync(own)).StatusCode.Should().NotBe(HttpStatusCode.Forbidden);
        }
    }

    [Fact]
    public async Task Parallel_requests_refresh_the_rotating_token_once()
    {
        stack.BlueId.AccessTokenSeconds = 30; // under the one-minute margin: the next request refreshes
        try
        {
            var (web, _) = await SignInAsync();
            using (web)
            {
                stack.BlueId.AccessTokenSeconds = 900;
                var before = stack.BlueId.Refreshes;
                var answers = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => web.GetAsync("/api/v1/me")));
                answers.Select(a => a.StatusCode).Should().AllBeEquivalentTo(HttpStatusCode.OK);
                (stack.BlueId.Refreshes - before).Should().Be(1, "BlueID treats a reused refresh token as theft (contract 4)");
            }
        }
        finally
        {
            stack.BlueId.AccessTokenSeconds = 900;
        }
    }

    [Fact]
    public async Task A_refresh_while_blueid_is_away_fails_for_now_and_keeps_the_session()
    {
        // BUG-117: a 502/503 from BlueID's token endpoint was taken as "BlueID said no" and signed the person out.
        stack.BlueId.AccessTokenSeconds = 30;
        try
        {
            var (web, _) = await SignInAsync();
            using (web)
            {
                stack.BlueId.AccessTokenSeconds = 900;
                stack.BlueId.RefreshDown = true;
                HttpResponseMessage away;
                try
                {
                    away = await web.GetAsync("/api/v1/me");
                }
                finally
                {
                    stack.BlueId.RefreshDown = false;
                }

                away.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
                (await away.Content.ReadAsStringAsync()).Should().Contain("signin_unavailable");
                away.Headers.TryGetValues("Set-Cookie", out var cleared).Should().BeFalse("the session cookie stays: {0}", string.Join(" | ", cleared ?? []));

                var before = stack.BlueId.Refreshes;
                var again = await web.GetAsync("/api/v1/me");
                again.StatusCode.Should().Be(HttpStatusCode.OK, "back as soon as BlueID answers, no new sign-in: {0} {1}", again.Headers.WwwAuthenticate, await again.Content.ReadAsStringAsync());
                (stack.BlueId.Refreshes - before).Should().Be(1);
            }
        }
        finally
        {
            stack.BlueId.AccessTokenSeconds = 900;
            stack.BlueId.RefreshDown = false;
        }
    }

    [Fact]
    public async Task Sign_in_while_blueid_is_away_shows_a_page_with_a_way_to_try_again()
    {
        // BUG-1043: the browser opens these addresses itself and showed the raw JSON of an "internal_error".
        using var web = stack.BlueIdApi.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false, HandleCookies = true, BaseAddress = new Uri("https://localhost"),
        });
        const string start = "/signin?returnTo=%2Fmail%2Finbox%3Fq%3D%22%3E%3Cb%3E&ui_locales=vi";
        var retry = "href=\"/signin?returnTo=%2Fmail%2Finbox%3Fq%3D%22%3E%3Cb%3E&amp;ui_locales=vi\"";
        stack.BlueId.SignInDown = true;
        try
        {
            var away = await web.GetAsync(start);
            away.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            away.Content.Headers.ContentType!.MediaType.Should().Be("text/html");
            away.Headers.CacheControl!.NoStore.Should().BeTrue();
            var page = await away.Content.ReadAsStringAsync();
            page.Should().Contain("lang=\"vi\"").And.Contain("Vui lòng thử lại").And.Contain(retry);

            // BlueID goes away between its sign-in page and the code exchange.
            stack.BlueId.SignInDown = false;
            var sub = Guid.NewGuid().ToString();
            stack.BlueId.NextSignIn = new FakeBlueId.Person(sub, Guid.NewGuid().ToString(), $"away-{sub[..6]}@acme-bid.test", [], ["mail.standard"]);
            var toBlueId = await web.GetAsync(start);
            toBlueId.StatusCode.Should().Be(HttpStatusCode.Redirect);
            using var blueId = new HttpClient(stack.BlueId.Handler, disposeHandler: false) { BaseAddress = new Uri(FakeBlueId.Issuer) };
            await blueId.GetAsync(toBlueId.Headers.Location!.PathAndQuery);
            stack.BlueId.SignInDown = true;
            using var answer = new FormUrlEncodedContent(stack.BlueId.LastFormPost);
            var back = await web.PostAsync("/signin-oidc", answer);
            back.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            (await back.Content.ReadAsStringAsync()).Should().Contain("Vui lòng thử lại").And.Contain(retry);
        }
        finally
        {
            stack.BlueId.SignInDown = false;
        }
    }

    [Fact]
    public async Task A_sign_in_that_did_not_finish_shows_a_page_with_a_way_to_try_again()
    {
        using var web = stack.BlueIdApi.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false, HandleCookies = true, BaseAddress = new Uri("https://localhost"),
        });

        // Cancelled at BlueID.
        var toBlueId = await web.GetAsync("/signin?returnTo=%2Fcalendar&ui_locales=vi");
        using var blueId = new HttpClient(stack.BlueId.Handler, disposeHandler: false) { BaseAddress = new Uri(FakeBlueId.Issuer) };
        await blueId.GetAsync(toBlueId.Headers.Location!.PathAndQuery);
        using var cancelled = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["error"] = "access_denied", ["state"] = stack.BlueId.LastAuthorize["state"], ["iss"] = FakeBlueId.Issuer,
        });
        var refused = await web.PostAsync("/signin-oidc", cancelled);
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("Chưa đăng nhập xong").And.Contain("href=\"/signin?returnTo=%2Fcalendar&amp;ui_locales=vi\"");

        // An old page: nothing says where it was going, or in which language.
        using var old = new FormUrlEncodedContent(new Dictionary<string, string> { ["code"] = "x", ["state"] = "old" });
        var stale = await web.PostAsync("/signin-oidc", old);
        stale.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        stale.Content.Headers.ContentType!.MediaType.Should().Be("text/html");
        (await stale.Content.ReadAsStringAsync()).Should().Contain("href=\"/signin?returnTo=%2F\"");
    }

    [Fact]
    public async Task A_suspended_tenant_ends_the_web_session()
    {
        var (web, who) = await SignInAsync();
        using (web)
        {
            (await web.GetAsync("/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);
            using var blueIdCalls = stack.BlueIdApi.CreateClient();
            using var body = new StringContent(stack.BlueId.Set("tenant.suspended", "tenant", who.Tid, who.Tid, new { reason = "admin_action" }), System.Text.Encoding.ASCII);
            body.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/secevent+jwt");
            (await blueIdCalls.PostAsync("/blueid/events", body)).StatusCode.Should().Be(HttpStatusCode.Accepted);
            (await web.GetAsync("/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "sign-in is blocked while the tenant is suspended (PROMPT 7.1)");
        }
    }

    [Fact]
    public async Task A_tenant_the_mail_platform_suspended_cannot_use_the_web()
    {
        // BUG-647: "Suspend" of BlueMail's own administration stopped sending, receiving and mail programs; the web went on as before.
        var (web, who) = await SignInAsync();
        using (web)
        {
            async Task Set(BlueMail.Domain.Tenants.TenantStatus status)
            {
                await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>().Tenants.IgnoreQueryFilters()
                    .Where(t => t.Id == BlueIdKeys.Of(who.Tid)).ExecuteUpdateAsync(u => u.SetProperty(t => t.Status, status));
            }

            (await web.GetAsync("/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);
            await Set(BlueMail.Domain.Tenants.TenantStatus.Suspended);
            foreach (var path in new[] { "/api/v1/me", "/api/v1/mail/labels" })
            {
                using var refused = await web.GetAsync(path);
                refused.StatusCode.Should().Be(HttpStatusCode.Forbidden, "signed in at BlueID, but the organisation's mail is suspended (PROMPT 7.1)");
                var problem = await refused.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
                problem.GetProperty("code").GetString().Should().Be("tenant_suspended");
                problem.GetProperty("title").GetString().Should().Be("Tổ chức này đang bị tạm khoá.", "the web shows this text, and the person's language is Vietnamese");
            }

            await Set(BlueMail.Domain.Tenants.TenantStatus.Active);
            (await web.GetAsync("/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task A_revocation_is_remembered_as_long_as_a_web_cookie_lives()
    {
        // BUG-671 (BlueID BUG-177): the cookie lives 14 days, revocations were forgotten after 75 minutes (the package's default).
        var services = stack.BlueIdApi.Services;
        var cookie = services.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationOptions>>()
            .Get("bm-web").ExpireTimeSpan;
        cookie.Should().BeGreaterThan(TimeSpan.FromDays(1));
        var sub = Guid.NewGuid().ToString();
        await services.GetRequiredService<BlueID.AspNetCore.IBlueIdRevocations>().RevokeUserAsync("t", sub, DateTimeOffset.UtcNow, "user_disabled", default);
        var kept = await services.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>().GetDatabase().KeyTimeToLiveAsync("bm:bid:rev:user:" + sub);
        kept.Should().NotBeNull().And.BeGreaterThan(cookie);
    }

    [Fact]
    public async Task Back_channel_logout_ends_the_web_session()
    {
        var (web, who) = await SignInAsync();
        using (web)
        {
            (await web.GetAsync("/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);
            using var blueIdCalls = stack.BlueIdApi.CreateClient();
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["logout_token"] = stack.BlueId.LogoutToken(who.Sub, stack.BlueId.LastSid!, who.Tid),
            });
            (await blueIdCalls.PostAsync("/blueid/backchannel-logout", form)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await web.GetAsync("/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            // BlueMail's own mark too: it ends the content links made in the session (BUG-218).
            (await stack.Api.Services.GetRequiredService<BlueMail.Application.Features.BlueId.BlueIdMailRevocations>()
                .IsSessionRevokedAsync(BlueMail.Infrastructure.Configuration.BlueIdKeys.Of(stack.BlueId.LastSid!))).Should().BeTrue();

            using var forged = new FormUrlEncodedContent(new Dictionary<string, string> { ["logout_token"] = "not.a.token" });
            (await blueIdCalls.PostAsync("/blueid/backchannel-logout", forged)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            // BUG-290: anyone may post here; a form of 30 MB was read in full.
            using var huge = new FormUrlEncodedContent(new Dictionary<string, string> { ["logout_token"] = new string('a', 200_000) });
            (await blueIdCalls.PostAsync("/blueid/backchannel-logout", huge)).StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        }
    }
}
