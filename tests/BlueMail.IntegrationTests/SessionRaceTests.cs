using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BlueMail.IntegrationTests.Infrastructure;

namespace BlueMail.IntegrationTests;

/// <summary>BUG-041: invalidating a user while their requests are being validated must answer 401, never 500.</summary>
[Collection(StackCollection.Name)]
public class SessionRaceTests(StackFixture stack)
{
    [Fact]
    public async Task Requests_racing_a_suspension_get_200_or_401_never_500()
    {
        for (var round = 0; round < 3; round++)
        {
            // Each round a fresh token: BlueID refuses tokens issued at or before the event (contract 7.5).
            await Task.Delay(TimeSpan.FromSeconds(1.1));
            var token = await OidcLogin.LoginAsync(stack, "yen@bluemail.test", StackFixture.UserPassword);
            using var victim = OidcLogin.ApiClient(stack, token);
            var (sub, tid) = Subject(token);
            var requests = Enumerable.Range(0, 40).Select(_ => Task.Run(() => victim.GetAsync("/api/v1/me"))).ToList();
            var disable = stack.PushBlueIdEventAsync(stack.BlueId.Set("user.disabled", "user", sub, tid, new { reason = "admin_action" },
                toe: DateTimeOffset.UtcNow.AddSeconds(1)));
            var codes = (await Task.WhenAll(requests)).Select(r => r.StatusCode).ToList();
            await disable;
            codes.Should().OnlyContain(c => c == HttpStatusCode.OK || c == HttpStatusCode.Unauthorized);
            (await victim.GetAsync("/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }
    }

    private static (string Sub, string Tid) Subject(string token)
    {
        var jwt = new Microsoft.IdentityModel.JsonWebTokens.JsonWebToken(token);
        return (jwt.Subject, jwt.GetPayloadValue<string>("tid"));
    }
}
