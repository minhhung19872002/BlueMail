using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BlueMail.Application.Features.Me;
using BlueMail.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;

namespace BlueMail.IntegrationTests;

/// <summary>
/// The organisation's custom app tiles in BlueMail's app switcher (P-MAIL-18, BlueAdmin contract 2.5, BlueID contract 1.38 section 3.5):
/// BlueMail exchanges the person's token for a <c>launcher.read</c> token of BlueAdmin and reads the tiles of the token's tenant.
/// Whatever goes wrong there, the person gets no tiles and the page goes on: never an error. BlueAdmin is a fake that answers like it.
/// </summary>
[Collection(StackCollection.Name)]
public sealed class LauncherTilesTests(StackFixture stack)
{
    private const string Resource = "https://api.admin.test";

    private sealed class FakeAdmin : HttpMessageHandler
    {
        public ConcurrentQueue<(string Url, string Token)> Calls { get; } = new();

        public ConcurrentQueue<string> Bodies { get; } = new();

        public Func<HttpResponseMessage> Answer { get; set; } = () => new HttpResponseMessage(HttpStatusCode.OK);

        public bool Down { get; set; }

        public TimeSpan Delay { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls.Enqueue((request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.Parameter ?? ""));
            if (request.Content is not null)
            {
                Bodies.Enqueue(await request.Content.ReadAsStringAsync(ct));
            }

            if (Down)
            {
                throw new HttpRequestException("No connection could be made because the target machine actively refused it.");
            }

            await Task.Delay(Delay, ct);
            return Answer();
        }
    }

    private static HttpResponseMessage Tiles(object items, string? cacheControl = "private, max-age=3600")
    {
        var r = new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { items }) };
        if (cacheControl is not null)
        {
            r.Headers.TryAddWithoutValidation("Cache-Control", cacheControl);
        }

        return r;
    }

    private static async Task<JsonElement> Items(HttpClient api)
    {
        var r = await api.GetAsync("/api/v1/me/launcher-tiles");
        var body = await r.Content.ReadAsStringAsync();
        r.StatusCode.Should().Be(HttpStatusCode.OK, "the app switcher never fails because of the tiles: " + body);
        return JsonDocument.Parse(body).RootElement.GetProperty("data").GetProperty("items");
    }

    [Fact]
    public async Task The_organisations_messages_are_the_persons_own_and_what_they_do_with_them_is_reported()
    {
        // P-MAIL-25, BlueAdmin contract 2.6.
        var admin = new FakeAdmin();
        LauncherTileSource.Handler = admin;
        try
        {
            stack.BlueId.ExchangeTargets[Resource] = true;
            var token = await OidcLogin.LoginAsync(stack, "hoa@bluemail.test", StackFixture.UserPassword);
            using var api = OidcLogin.ApiClient(stack, token);
            async Task<List<JsonElement>> Messages(string locale = "vi")
            {
                var r = await api.GetAsync("/api/v1/me/org-messages?locale=" + locale);
                var body = await r.Content.ReadAsStringAsync();
                r.StatusCode.Should().Be(HttpStatusCode.OK, "a page never fails because of the messages: " + body);
                return JsonDocument.Parse(body).RootElement.GetProperty("data").GetProperty("items").EnumerateArray().ToList();
            }

            object M(string id, string? button = null, string? url = null, bool urgent = false, int hours = 24, string title = "Nghỉ lễ") => new
            {
                id, title, body = "Dòng 1\nDòng 2", buttonText = button, buttonUrl = url, urgent, startAt = DateTimeOffset.UtcNow.AddDays(-1), endAt = DateTimeOffset.UtcNow.AddHours(hours),
            };
            admin.Answer = () => Tiles(new[]
            {
                M("gap", "Xem", "https://hr.example.vn/le", urgent: true), M("het", hours: -1), M("la", "Bấm", "javascript:alert(1)"), M("dai", title: new string('x', 5000)), M("cuoi"),
            }, "private, max-age=300");
            var items = await Messages();
            items.Select(i => i.GetProperty("id").GetString()).Should().Equal(["gap", "la", "cuoi"], "not one that is over, nor one BlueAdmin could not have written");
            (items[0].GetProperty("urgent").GetBoolean(), items[0].GetProperty("buttonUrl").GetString(), items[0].GetProperty("body").GetString()).Should().Be((true, "https://hr.example.vn/le", "Dòng 1\nDòng 2"));
            (items[1].GetProperty("buttonText").ValueKind, items[1].GetProperty("buttonUrl").ValueKind).Should().Be((JsonValueKind.Null, JsonValueKind.Null), "a button goes to https or is not there");

            var call = admin.Calls.Should().ContainSingle().Subject;
            call.Url.Should().Be("https://admin.test/api/launcher/messages?product=MAIL&locale=vi");
            call.Token.Should().NotBe(token);
            new JsonWebToken(call.Token).GetClaim("scp").Value.Should().Be("launcher.read");

            // Never one person's answer for another, nor an old one: BlueAdmin is asked each time.
            admin.Answer = () => Tiles(Enumerable.Range(1, 9).Select(i => M("m" + i)));
            (await Messages("fr-FR")).Should().HaveCount(OrgMessages.MaxMessages);
            admin.Calls.Last().Url.Should().EndWith("&locale=en");

            async Task<HttpStatusCode> Report(string id, string what) =>
                (await api.PostAsJsonAsync($"/api/v1/me/org-messages/{Uri.EscapeDataString(id)}/events", new Dictionary<string, string> { ["event"] = what })).StatusCode;
            admin.Answer = () => new HttpResponseMessage(HttpStatusCode.NoContent);
            (await Report("gap", "DISMISSED")).Should().Be(HttpStatusCode.OK);
            admin.Calls.Last().Url.Should().Be("https://admin.test/api/launcher/messages/gap/events");
            JsonDocument.Parse(admin.Bodies.Single()).RootElement.EnumerateObject().Select(p => (p.Name, p.Value.GetString())).Should().BeEquivalentTo([("product", "MAIL"), ("event", "DISMISSED")]);
            (await Report("../tiles?x=", "SHOWN")).Should().NotBe(HttpStatusCode.InternalServerError);
            admin.Calls.Should().OnlyContain(c => c.Url.StartsWith("https://admin.test/api/launcher/messages", StringComparison.Ordinal), "an id stays an id");
            var before = admin.Calls.Count;
            (await Report("gap", "LIKED")).Should().Be(HttpStatusCode.BadRequest);
            admin.Calls.Should().HaveCount(before);

            // Deleted since, refused, away or rubbish: nothing the person notices.
            admin.Answer = () => new HttpResponseMessage(HttpStatusCode.NotFound);
            ((await Report("gap", "CLICKED")), (await Messages()).Count).Should().Be((HttpStatusCode.OK, 0));
            admin.Answer = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>proxy</html>") };
            (await Messages()).Should().BeEmpty();
            admin.Down = true;
            ((await Report("gap", "CLICKED")), (await Messages()).Count).Should().Be((HttpStatusCode.OK, 0));

            // A guest gets no launcher token: BlueAdmin is not asked.
            admin.Down = false;
            stack.BlueId.ExchangeTargets.TryRemove(Resource, out _);
            before = admin.Calls.Count;
            (await Messages()).Should().BeEmpty();
            admin.Calls.Should().HaveCount(before);
        }
        finally
        {
            LauncherTileSource.Handler = null;
            stack.BlueId.ExchangeTargets.TryRemove(Resource, out _);
        }
    }

    [Fact]
    public async Task The_organisations_tiles_come_from_blueadmin_with_a_launcher_token_and_anything_wrong_there_only_hides_them()
    {
        var admin = new FakeAdmin();
        LauncherTileSource.Handler = admin;
        await using var scope = stack.ApiScope();
        var cache = scope.ServiceProvider.GetRequiredService<LauncherTileSource>();
        cache.Forget();
        try
        {
            stack.BlueId.ExchangeTargets[Resource] = true;
            var token = await OidcLogin.LoginAsync(stack, "hoa@bluemail.test", StackFixture.UserPassword);
            using var api = OidcLogin.ApiClient(stack, token);
            var me = JsonDocument.Parse(await api.GetStringAsync("/api/v1/me")).RootElement.GetProperty("data");
            me.GetProperty("launcherTiles").GetBoolean().Should().BeTrue("BM_BLUEADMIN_URL and BM_BLUEADMIN_RESOURCE are set");

            admin.Answer = () => Tiles(new object[]
            {
                new { id = "t1", name = "Chấm công", url = "https://hr.example.vn/cham-cong", description = "Giờ vào, giờ ra", iconUrl = "https://hr.example.vn/i.png" },
                new { id = "t2", name = "Wiki", url = "https://wiki.example.vn", description = (string?)null, iconUrl = (string?)null },
                // Not https (the contract says it never is; BlueMail does not trust that): left out, or its icon left out.
                new { id = "t3", name = "Cũ", url = "http://old.example.vn", description = (string?)null, iconUrl = (string?)null },
                new { id = "t4", name = "Sổ tay", url = "https://so-tay.example.vn", description = (string?)null, iconUrl = "http://so-tay.example.vn/i.png" },
                new { id = "t5", name = "Lạ", url = "javascript:alert(1)", description = (string?)null, iconUrl = (string?)null },
            });
            var items = await Items(api);
            items.EnumerateArray().Select(i => i.GetProperty("id").GetString()).Should().Equal(["t1", "t2", "t4"], "in the administrator's order");
            items[0].GetProperty("name").GetString().Should().Be("Chấm công");
            items[0].GetProperty("url").GetString().Should().Be("https://hr.example.vn/cham-cong");
            items[0].GetProperty("description").GetString().Should().Be("Giờ vào, giờ ra");
            items[0].GetProperty("hasIcon").GetBoolean().Should().BeTrue();
            items[1].GetProperty("hasIcon").GetBoolean().Should().BeFalse();
            items[2].GetProperty("hasIcon").GetBoolean().Should().BeFalse("an icon not on https is not loaded");
            items[0].TryGetProperty("iconUrl", out _).Should().BeFalse("the page loads images only from BlueMail; icons come through it");

            var call = admin.Calls.Should().ContainSingle().Subject;
            call.Url.Should().Be("https://admin.test/api/launcher/tiles");
            call.Token.Should().NotBe(token, "BlueMail's own token never goes to another product");
            var jwt = new JsonWebToken(call.Token);
            jwt.Audiences.Should().Equal(Resource);
            jwt.GetClaim("scp").Value.Should().Be("launcher.read");
            jwt.GetClaim("tid").Value.Should().Be(new JsonWebToken(token).GetClaim("tid").Value);

            // Kept for the organisation as BlueAdmin said (at most an hour): the next page asks BlueAdmin nothing.
            (await Items(api)).GetArrayLength().Should().Be(3);
            admin.Calls.Should().HaveCount(1);

            // Icons: none, or one that is not on https, or an unknown tile: 404 (the web shows the tile's initial).
            (await api.GetAsync("/api/v1/me/launcher-tiles/t2/icon")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await api.GetAsync("/api/v1/me/launcher-tiles/t4/icon")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await api.GetAsync("/api/v1/me/launcher-tiles/nope/icon")).StatusCode.Should().Be(HttpStatusCode.NotFound);

            // More than BlueAdmin's 24: only the first 24.
            cache.Forget();
            admin.Answer = () => Tiles(Enumerable.Range(1, 30).Select(i => new { id = "m" + i, name = "App " + i, url = $"https://app{i}.example.vn", description = (string?)null, iconUrl = (string?)null }));
            (await Items(api)).GetArrayLength().Should().Be(LauncherTileSource.MaxTiles);

            // BlueID gives no launcher token (a guest, or BlueID refuses): no tiles, BlueAdmin is not asked.
            cache.Forget();
            stack.BlueId.ExchangeTargets.TryRemove(Resource, out _);
            var before = admin.Calls.Count;
            (await Items(api)).GetArrayLength().Should().Be(0);
            admin.Calls.Should().HaveCount(before);
            stack.BlueId.ExchangeTargets[Resource] = true;

            // BlueAdmin refuses (403), is down, or answers rubbish: no tiles.
            cache.Forget();
            admin.Answer = () => new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = JsonContent.Create(new { success = false }) };
            (await Items(api)).GetArrayLength().Should().Be(0);
            cache.Forget();
            admin.Answer = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>proxy</html>") };
            (await Items(api)).GetArrayLength().Should().Be(0);
            cache.Forget();
            admin.Down = true;
            (await Items(api)).GetArrayLength().Should().Be(0);

            // BlueAdmin does not answer in time: no tiles, and the page waited only BlueMail's limit.
            cache.Forget();
            admin.Down = false;
            admin.Answer = () => Tiles(new[] { new { id = "late", name = "Late", url = "https://late.example.vn", description = (string?)null, iconUrl = (string?)null } });
            admin.Delay = TimeSpan.FromSeconds(30);
            var started = DateTime.UtcNow;
            (await Items(api)).GetArrayLength().Should().Be(0);
            (DateTime.UtcNow - started).Should().BeLessThan(LauncherTileSource.Timeout + TimeSpan.FromSeconds(5));

            // A BlueAdmin that was away is not asked again on every page: it is tried again a few minutes later.
            admin.Delay = TimeSpan.Zero;
            before = admin.Calls.Count;
            (await Items(api)).GetArrayLength().Should().Be(0);
            admin.Calls.Should().HaveCount(before);
        }
        finally
        {
            LauncherTileSource.Handler = null;
            cache.Forget();
            stack.BlueId.ExchangeTargets.TryRemove(Resource, out _);
        }
    }
}
