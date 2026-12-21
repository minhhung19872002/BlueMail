using System.Security.Claims;
using BlueID.AspNetCore;
using BlueMail.Application.Features.BlueId;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace BlueMail.UnitTests.Security;

/// <summary>BUG-357: BlueID revocations shared in Valkey, and this process's own when Valkey cannot be reached.</summary>
public class SharedBlueIdRevocationsTests
{
    private static ClaimsPrincipal Token(string sub, DateTimeOffset issued, string sid = "s1", string tid = "t1") =>
        new(new ClaimsIdentity([new Claim("sub", sub), new Claim("sid", sid), new Claim("tid", tid),
            new Claim("iat", issued.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture))], "test"));

    [Fact]
    public async Task Without_valkey_the_process_still_refuses_what_it_was_told_and_answers_the_rest()
    {
        // Valkey down must not take every API request down with it (the API is built to work on, see ActivityRecorder):
        // the revocations this process received still apply, the rest pass as before BUG-357.
        var down = ConfigurationOptions.Parse("127.0.0.1:1");
        down.AbortOnConnectFail = false;
        down.ConnectTimeout = 300;
        down.AsyncTimeout = 300;
        down.ConnectRetry = 0;
        using var valkey = await ConnectionMultiplexer.ConnectAsync(down);
        var store = new SharedBlueIdRevocations(Options.Create(new BlueIdOptions()), null, valkey);

        var toe = DateTimeOffset.UtcNow;
        await store.RevokeUserAsync("t1", "revoked", toe, "password_changed", default);
        await store.RevokeSessionsAsync(["ended"], toe, "sessions_revoked", default);

        (await store.CheckAsync(Token("revoked", toe.AddSeconds(-30)), default)).Should().NotBeNull("a token from before the password change");
        (await store.CheckAsync(Token("revoked", toe.AddSeconds(30)), default)).Should().BeNull("a token issued after it");
        (await store.CheckAsync(Token("someone", toe, sid: "ended"), default)).Should().NotBeNull("the ended session");
        (await store.CheckAsync(Token("someone", toe), default)).Should().BeNull("everyone else signs in");
    }

    [Fact]
    public async Task Without_valkey_configured_it_keeps_the_rules_of_the_package()
    {
        var store = new SharedBlueIdRevocations(Options.Create(new BlueIdOptions()));
        var toe = DateTimeOffset.UtcNow;
        await store.SuspendTenantAsync("t9", toe, default);
        (await store.CheckAsync(Token("a", toe.AddMinutes(5), tid: "t9"), default)).Should().NotBeNull("a suspended tenant refuses every token");
        await store.ResumeTenantAsync("t9", default);
        (await store.CheckAsync(Token("a", toe.AddMinutes(5), tid: "t9"), default)).Should().BeNull();

        await store.RevokeUserAsync("t1", "b", toe, "password_changed", default);
        await store.RevokeUserAsync("t1", "b", toe.AddMinutes(-10), "user_disabled", default); // older: does not weaken it
        (await store.CheckAsync(Token("b", toe.AddSeconds(-1)), default)).Should().NotBeNull();
    }
}
