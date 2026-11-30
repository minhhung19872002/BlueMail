using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace BlueMail.IntegrationTests.Infrastructure;

/// <summary>
/// A BlueID that exists only in tests (docs/13 3.8): discovery and JWKS of contract 1.18 section 2, and access tokens shaped
/// like section 5.3 (typ at+jwt, RS256, one aud, sub/tid/sid/scp/roles/lic…). BlueMail reaches it through
/// <see cref="Handler"/>; nothing of it ships.
/// </summary>
public sealed class FakeBlueId : IAsyncDisposable
{
    public const string Issuer = "https://blueid.test/";
    public const string MailResource = "https://api.mail.blue.test";

    private readonly RSA _key = RSA.Create(2048);
    private readonly WebApplication _app;

    public FakeBlueId()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        _app = builder.Build();
        _app.MapGet("/.well-known/openid-configuration", () => Results.Json(new
        {
            issuer = Issuer,
            jwks_uri = Issuer + ".well-known/jwks.json",
            token_endpoint = Issuer + "connect/token",
            authorization_endpoint = Issuer + "connect/authorize",
            end_session_endpoint = Issuer + "connect/logout",
            id_token_signing_alg_values_supported = new[] { "RS256", "ES256" },
        }));
        _app.MapGet("/.well-known/jwks.json", () =>
        {
            var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(_key.ExportParameters(false)) { KeyId = KeyId });
            return Results.Json(new { keys = new[] { new { kty = "RSA", use = "sig", alg = "RS256", kid = KeyId, n = jwk.N, e = jwk.E } } });
        });
        _app.Start();
    }

    public const string KeyId = "fake-2026-11";

    /// <summary>The HTTP handler BlueMail uses to reach this BlueID.</summary>
    public HttpMessageHandler Handler => _app.GetTestServer().CreateHandler();

    /// <summary>A client private key file BlueMail can load (BM_BLUEID_KEY_FILE); this fake does not check client assertions.</summary>
    public static string WriteClientKey()
    {
        var path = Path.Combine(Path.GetTempPath(), "bluemail-test-blueid-" + Guid.NewGuid().ToString("N") + ".pem");
        using var rsa = RSA.Create(2048);
        File.WriteAllText(path, rsa.ExportPkcs8PrivateKeyPem());
        return path;
    }

    /// <summary>A user access token for BlueMail's resource (contract 5.3). Change anything through <paramref name="tweak"/>.</summary>
    public string UserToken(string sub, string tid, string email, string[]? roles = null, string[]? licenses = null, string? sid = null,
        Action<Dictionary<string, object>>? tweak = null, string audience = MailResource, string issuer = Issuer, string type = "at+jwt")
    {
        var now = DateTimeOffset.UtcNow;
        var claims = new Dictionary<string, object>
        {
            ["sub"] = sub, ["tid"] = tid, ["sid"] = sid ?? Guid.NewGuid().ToString(), ["idtyp"] = "user", ["acct"] = "member",
            ["auth_time"] = now.AddMinutes(-1).ToUnixTimeSeconds(), ["amr"] = new[] { "pwd" }, ["acr"] = "urn:blueid:acr:1fa",
            ["client_id"] = "bluemail", ["scp"] = "mail.read mail.send mail.settings", ["scope"] = "openid profile email mail.read mail.send mail.settings",
            ["roles"] = roles ?? [], ["lic"] = licenses ?? ["mail.standard"], ["name"] = email.Split('@')[0], ["preferred_username"] = email,
            ["email"] = email, ["email_verified"] = true, ["locale"] = "vi", ["zoneinfo"] = "Asia/Ho_Chi_Minh", ["hour_cycle"] = "h23", ["ver"] = "1.0",
            ["jti"] = Guid.NewGuid().ToString(),
        };
        tweak?.Invoke(claims);
        return Sign(claims, audience, issuer, type, now);
    }

    /// <summary>An application token (client credentials, idtyp = app): no person.</summary>
    public string AppToken(string tid) => Sign(new Dictionary<string, object>
    {
        ["sub"] = Guid.NewGuid().ToString(), ["tid"] = tid, ["idtyp"] = "app", ["client_id"] = "other-app", ["roles"] = Array.Empty<string>(),
        ["jti"] = Guid.NewGuid().ToString(), ["ver"] = "1.0",
    }, MailResource, Issuer, "at+jwt", DateTimeOffset.UtcNow);

    private long _seq;

    /// <summary>
    /// A Security Event Token (contract 7.1): one event, <c>urn:blueid:event:{type}:v1</c>, for a user/group/tenant subject.
    /// <paramref name="seq"/> defaults to a fresh, higher bid_seq; <paramref name="toe"/> to now.
    /// </summary>
    public string Set(string type, string subjectType, string subjectId, string tid, object payload, long? seq = null, DateTimeOffset? toe = null,
        string? jti = null, string issuer = Issuer)
    {
        var now = DateTimeOffset.UtcNow;
        var claims = new Dictionary<string, object>
        {
            ["jti"] = jti ?? Guid.NewGuid().ToString(),
            ["toe"] = (toe ?? now).ToUnixTimeSeconds(),
            ["txn"] = Guid.NewGuid().ToString("N"),
            ["sub_id"] = new Dictionary<string, object> { ["format"] = "opaque", ["id"] = subjectId },
            ["tid"] = tid,
            ["bid_subject_type"] = subjectType,
            ["bid_seq"] = seq ?? Interlocked.Increment(ref _seq) + 1000,
            ["events"] = new Dictionary<string, object> { [$"urn:blueid:event:{type}:v1"] = JsonSerializer.SerializeToElement(payload) },
        };
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = MailResource,
            IssuedAt = now.UtcDateTime,
            TokenType = "secevent+jwt",
            Claims = claims,
            SigningCredentials = new SigningCredentials(new RsaSecurityKey(_key) { KeyId = KeyId }, SecurityAlgorithms.RsaSha256),
        });
    }

    /// <summary>The token BlueID sends when it asks a product for a tenant's status (contract 7.7).</summary>
    public string StatusToken(string tid)
    {
        var now = DateTimeOffset.UtcNow;
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = MailResource,
            IssuedAt = now.UtcDateTime,
            Expires = now.AddMinutes(1).UtcDateTime,
            TokenType = "blueid-status+jwt",
            Claims = new Dictionary<string, object> { ["tid"] = tid, ["jti"] = Guid.NewGuid().ToString() },
            SigningCredentials = new SigningCredentials(new RsaSecurityKey(_key) { KeyId = KeyId }, SecurityAlgorithms.RsaSha256),
        });
    }

    private string Sign(Dictionary<string, object> claims, string audience, string issuer, string type, DateTimeOffset now) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = now.AddMinutes(15).UtcDateTime,
            TokenType = type,
            Claims = claims,
            SigningCredentials = new SigningCredentials(new RsaSecurityKey(_key) { KeyId = KeyId }, SecurityAlgorithms.RsaSha256),
        });

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        _key.Dispose();
    }

    public override string ToString() => JsonSerializer.Serialize(new { Issuer, KeyId });
}
