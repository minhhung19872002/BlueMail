using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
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
        _ = _key.ExportParameters(false); // .NET makes the key at its first use, and threads that meet there each get another one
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
            pushed_authorization_request_endpoint = Issuer + "connect/par",
            id_token_signing_alg_values_supported = new[] { "RS256", "ES256" },
        }));
        _app.MapGet("/connect/authorize", Authorize);
        _app.MapPost("/connect/par", PushAuthorizationAsync);
        _app.MapPost("/connect/token", TokenAsync);
        _app.MapPost("/internal/v1/app-passwords/verify", VerifyAppPasswordAsync);
        _app.MapGet("/internal/v1/users/by-address", ByAddress);
        _app.MapPut("/internal/v1/users/{sub}/legal-hold", LegalHoldAsync);
        _app.MapPost("/internal/v1/mail/returns", MailReturnAsync);
        _app.MapGet("/internal/v1/tenants", ListTenants);
        _app.MapGet("/directory/v1/domains", Domains);
        _app.MapGet("/directory/v1/users/delta", UsersDelta);
        _app.MapGet("/directory/v1/users/{id}", OneUser);
        _app.MapGet("/directory/v1/groups/delta", GroupsDelta);
        _app.MapGet("/directory/v1/groups/{id}/transitiveMembers", TransitiveMembers);
        _app.MapGet("/directory/v1/orgUnits", OrgUnits);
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
        Action<Dictionary<string, object>>? tweak = null, string audience = MailResource, string issuer = Issuer, string type = "at+jwt", int lifetimeSeconds = 900)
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
        return Sign(claims, audience, issuer, type, now, lifetimeSeconds);
    }

    /// <summary>An application token (client credentials, idtyp = app): no person.</summary>
    public string AppToken(string tid) => Sign(new Dictionary<string, object>
    {
        ["sub"] = Guid.NewGuid().ToString(), ["tid"] = tid, ["idtyp"] = "app", ["client_id"] = "other-app", ["roles"] = Array.Empty<string>(),
        ["jti"] = Guid.NewGuid().ToString(), ["ver"] = "1.0",
    }, MailResource, Issuer, "at+jwt", DateTimeOffset.UtcNow, 900);

    /// <summary>The admin center's own token for one tenant (BlueID contract 1.23, B-06): no scope, role AdminCenter.Read.</summary>
    public string AdminCenterAppToken(string tid) => Sign(new Dictionary<string, object>
    {
        ["sub"] = Guid.NewGuid().ToString(), ["tid"] = tid, ["idtyp"] = "app", ["client_id"] = "blueadmin", ["roles"] = new[] { "AdminCenter.Read" },
        ["jti"] = Guid.NewGuid().ToString(), ["ver"] = "1.0",
    }, MailResource, Issuer, "at+jwt", DateTimeOffset.UtcNow, 900);

    /// <summary>
    /// A delegated token BlueAdmin holds for an administrator (BlueID contract 1.23, B-04): scope mail.admin only, the person's roles
    /// on BlueMail and their BlueID administrator roles (bid_admin_roles, contract 1.22).
    /// </summary>
    public string AdminCenterUserToken(string sub, string tid, string email, string[]? roles = null, string[]? blueIdAdminRoles = null,
        Action<Dictionary<string, object>>? tweak = null) =>
        UserToken(sub, tid, email, roles, tweak: c =>
        {
            c["client_id"] = "blueadmin";
            c["scp"] = "mail.admin";
            c["scope"] = "mail.admin";
            if (blueIdAdminRoles is { Length: > 0 })
            {
                c["bid_admin_roles"] = blueIdAdminRoles;
            }

            tweak?.Invoke(c);
        });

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

    private string Sign(Dictionary<string, object> claims, string audience, string issuer, string type, DateTimeOffset now, int lifetimeSeconds) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = now.AddSeconds(lifetimeSeconds).UtcDateTime,
            TokenType = type,
            Claims = claims,
            SigningCredentials = new SigningCredentials(new RsaSecurityKey(_key) { KeyId = KeyId }, SecurityAlgorithms.RsaSha256),
        });

    // ---------- sign-in (authorization code + PKCE, refresh with rotation): enough for BlueMail's web BFF ----------

    /// <summary>Who signs in at /connect/authorize next (the test chooses; there is no login page).</summary>
    public sealed record Person(string Sub, string Tid, string Email, string[] Roles, string[] Licenses);

    public Person? NextSignIn { get; set; }

    /// <summary>Access token lifetime handed out by /connect/token (short to make the BFF refresh).</summary>
    public int AccessTokenSeconds { get; set; } = 900;

    /// <summary>What the last authorize request asked for (resource, claims…).</summary>
    public IReadOnlyDictionary<string, string> LastAuthorize { get; private set; } = new Dictionary<string, string>();

    public int Refreshes => _refreshes;

    /// <summary>App-password checks asked of BlueID.</summary>
    public int AppPasswordChecks => _appPasswordChecks;

    private int _appPasswordChecks;

    /// <summary>form_post answer of the last authorize request, and where it goes.</summary>
    public IReadOnlyDictionary<string, string> LastFormPost { get; private set; } = new Dictionary<string, string>();

    public string LastFormPostTarget { get; private set; } = "";

    /// <summary>The BlueID session (sid) of the last sign-in.</summary>
    public string? LastSid { get; private set; }

    private sealed record Grant(Person Who, string Sid, string? Nonce, string Challenge);

    private readonly ConcurrentDictionary<string, Grant> _codes = new();
    private readonly ConcurrentDictionary<string, (Person Who, string Sid)> _refresh = new();
    private int _refreshes;

    /// <summary>BlueID is restarting: its proxy answers the pushed authorization request and the code exchange with a 502 page.</summary>
    public bool SignInDown { get; set; }

    private readonly ConcurrentDictionary<string, Dictionary<string, Microsoft.Extensions.Primitives.StringValues>> _pushed = new();

    /// <summary>RFC 9126, as the real BlueID: the browser only carries the request_uri.</summary>
    private async Task<IResult> PushAuthorizationAsync(HttpRequest r)
    {
        if (SignInDown)
        {
            return Results.Text("<html>502 Bad Gateway</html>", "text/html", statusCode: 502);
        }

        var uri = "urn:ietf:params:oauth:request_uri:" + Guid.NewGuid().ToString("N");
        _pushed[uri] = (await r.ReadFormAsync()).ToDictionary(x => x.Key, x => x.Value);
        return Results.Json(new { request_uri = uri, expires_in = 60 }, statusCode: 201);
    }

    private IResult Authorize(HttpRequest r)
    {
        if (_pushed.TryRemove(r.Query["request_uri"].ToString(), out var pushed))
        {
            r.Query = new QueryCollection(pushed);
        }

        LastAuthorize = r.Query.ToDictionary(q => q.Key, q => q.Value.ToString());
        if (NextSignIn is not { } who || r.Query["code_challenge_method"] != "S256" || string.IsNullOrEmpty(r.Query["resource"]))
        {
            return Results.BadRequest(new { error = "invalid_request" });
        }

        var code = Guid.NewGuid().ToString("N");
        LastSid = Guid.NewGuid().ToString();
        _codes[code] = new Grant(who, LastSid, r.Query["nonce"], r.Query["code_challenge"].ToString());
        if (r.Query["response_mode"] == "form_post")
        {
            // The page that posts the answer back to the client (OAuth 2.0 Form Post Response Mode); the test posts LastFormPost itself.
            LastFormPost = new Dictionary<string, string> { ["code"] = code, ["state"] = r.Query["state"].ToString(), ["iss"] = Issuer };
            LastFormPostTarget = r.Query["redirect_uri"].ToString();
            return Results.Content("<!doctype html><form method=post action=\"" + LastFormPostTarget + "\"></form>", "text/html");
        }

        var target = $"{r.Query["redirect_uri"]}?code={code}&state={Uri.EscapeDataString(r.Query["state"].ToString())}&iss={Uri.EscapeDataString(Issuer)}";
        return Results.Redirect(target);
    }

    /// <summary>BlueID is restarting: client-credentials tokens and the legal-hold call answer 503 (a token cached earlier is no help).</summary>
    public bool ClientCredentialsDown { get; set; }

    /// <summary>The token endpoint answers a refresh with 503, as while BlueID restarts.</summary>
    public bool RefreshDown { get; set; }

    private async Task<IResult> TokenAsync(HttpRequest r)
    {
        var f = await r.ReadFormAsync();
        if (SignInDown && f["grant_type"] == "authorization_code")
        {
            return Results.Text("<html>502 Bad Gateway</html>", "text/html", statusCode: 502);
        }

        if (RefreshDown && f["grant_type"] == "refresh_token")
        {
            return Results.Json(new { error = "temporarily_unavailable" }, statusCode: 503);
        }

        if (ClientCredentialsDown && f["grant_type"] == "client_credentials")
        {
            return Results.Json(new { error = "temporarily_unavailable" }, statusCode: 503);
        }

        if (string.IsNullOrEmpty(f["client_assertion"]) || f["client_assertion_type"] != "urn:ietf:params:oauth:client-assertion-type:jwt-bearer")
        {
            return Results.Json(new { error = "invalid_client" }, statusCode: 401);
        }

        LastTokenRequest = f.ToDictionary(x => x.Key, x => x.Value.ToString());
        if (f["grant_type"] == "client_credentials")
        {
            // BlueMail calling BlueID's internal API as itself (contract 3.1), or a served tenant's directory (3.4: tenant=<tid>).
            var tenant = f["tenant"].ToString();
            if (tenant.Length > 0 && !_tenants.ContainsKey(tenant))
            {
                return Results.Json(new { error = "unauthorized_client" }, statusCode: 400);
            }

            var app = Sign(new Dictionary<string, object>
            {
                ["sub"] = "bluemail", ["tid"] = tenant.Length > 0 ? tenant : "BlueID Platform", ["idtyp"] = "app", ["client_id"] = "bluemail",
                ["jti"] = Guid.NewGuid().ToString(), ["scp"] = f["scope"].ToString(),
            }, f["resource"].ToString() is { Length: > 0 } res ? res : Issuer, Issuer, "at+jwt", DateTimeOffset.UtcNow, 900);
            return Results.Json(new { access_token = app, token_type = "Bearer", expires_in = 900 });
        }

        if (f["grant_type"] == "urn:ietf:params:oauth:grant-type:token-exchange")
        {
            // Contract 9: only along a rule BlueMail -> target, only for a person's token issued for BlueMail.
            var target = f["resource"].ToString();
            if (!ExchangeTargets.ContainsKey(target))
            {
                return Results.Json(new { error = "invalid_target" }, statusCode: 400);
            }

            var subject = new JsonWebToken(f["subject_token"].ToString());
            if (!subject.Audiences.Contains(MailResource) || subject.GetClaim("idtyp").Value != "user" || subject.ValidTo < DateTime.UtcNow)
            {
                return Results.Json(new { error = "invalid_grant" }, statusCode: 400);
            }

            var exchanged = Sign(new Dictionary<string, object>
            {
                ["sub"] = subject.Subject, ["tid"] = subject.GetClaim("tid").Value, ["sid"] = subject.GetClaim("sid").Value, ["idtyp"] = "user",
                ["client_id"] = "bluemail", ["scp"] = f["scope"].ToString(), ["act"] = new Dictionary<string, object> { ["sub"] = "bluemail", ["client_id"] = "bluemail" },
                ["jti"] = Guid.NewGuid().ToString(), ["ver"] = "1.0",
            }, target, Issuer, "at+jwt", DateTimeOffset.UtcNow, 900);
            return Results.Json(new { access_token = exchanged, issued_token_type = "urn:ietf:params:oauth:token-type:access_token", token_type = "Bearer", expires_in = 900 });
        }

        if (f["resource"] != MailResource)
        {
            return Results.Json(new { error = "invalid_target" }, statusCode: 400);
        }

        (Person Who, string Sid, string? Nonce) session;
        if (f["grant_type"] == "authorization_code")
        {
            if (!_codes.TryRemove(f["code"].ToString(), out var g)
                || Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(f["code_verifier"].ToString()))) != g.Challenge)
            {
                return Results.Json(new { error = "invalid_grant" }, statusCode: 400);
            }

            session = (g.Who, g.Sid, g.Nonce);
        }
        else if (f["grant_type"] == "refresh_token")
        {
            // Rotation (contract 4): a refresh token works once; a reused one is refused.
            if (!_refresh.TryRemove(f["refresh_token"].ToString(), out var held))
            {
                return Results.Json(new { error = "invalid_grant" }, statusCode: 400);
            }

            Interlocked.Increment(ref _refreshes);
            session = (held.Who, held.Sid, null);
        }
        else
        {
            return Results.Json(new { error = "unsupported_grant_type" }, statusCode: 400);
        }

        var refresh = Guid.NewGuid().ToString("N");
        _refresh[refresh] = (session.Who, session.Sid);
        var w = session.Who;
        var access = UserToken(w.Sub, w.Tid, w.Email, w.Roles, w.Licenses, session.Sid, lifetimeSeconds: AccessTokenSeconds);
        var now = DateTimeOffset.UtcNow;
        var idClaims = new Dictionary<string, object>
        {
            ["sub"] = w.Sub, ["tid"] = w.Tid, ["sid"] = session.Sid, ["name"] = w.Email, ["email"] = w.Email, ["iat"] = now.ToUnixTimeSeconds(),
            ["auth_time"] = now.ToUnixTimeSeconds(), ["roles"] = w.Roles,
        };
        if (session.Nonce is { } nonce)
        {
            idClaims["nonce"] = nonce;
        }

        var id = Sign(idClaims, "bluemail", Issuer, "JWT", now, 900);
        return Results.Json(new { access_token = access, token_type = "Bearer", expires_in = AccessTokenSeconds, refresh_token = refresh, id_token = id });
    }

    /// <summary>An OIDC Back-Channel Logout 1.0 logout token for the client "bluemail".</summary>
    public string LogoutToken(string sub, string sid, string tid) =>
        Sign(new Dictionary<string, object>
        {
            ["sub"] = sub, ["sid"] = sid, ["tid"] = tid, ["jti"] = Guid.NewGuid().ToString(),
            ["events"] = new Dictionary<string, object> { ["http://schemas.openid.net/event/backchannel-logout"] = new Dictionary<string, object>() },
        }, "bluemail", Issuer, "logout+jwt", DateTimeOffset.UtcNow, 120);

    // ---------- app passwords (contract 13, /internal/v1/app-passwords/verify) ----------

    /// <summary>Targets of the platform's exchange rules BlueMail -> X (contract 9); others answer invalid_target.</summary>
    public ConcurrentDictionary<string, bool> ExchangeTargets { get; } = new();

    public IReadOnlyDictionary<string, string> LastTokenRequest { get; private set; } = new Dictionary<string, string>();

    private sealed record AppPassword(string Id, Person Who, string Secret);

    private readonly ConcurrentDictionary<string, AppPassword> _appPasswords = new();

    /// <summary>Creates an app password as the BlueID portal would; returns (id, secret shown once).</summary>
    public (string Id, string Secret) AddAppPassword(Person who)
    {
        var secret = string.Concat(Enumerable.Range(0, 16).Select(_ => (char)('a' + RandomNumberGenerator.GetInt32(26))));
        var id = Guid.NewGuid().ToString();
        _appPasswords[id] = new AppPassword(id, who, secret);
        return (id, string.Join(' ', secret.Chunk(4).Select(c => new string(c))));
    }

    /// <summary>An app password with a chosen secret (spaces, hyphens and case do not matter, as at BlueID).</summary>
    public string AddAppPassword(Person who, string secret)
    {
        var id = Guid.NewGuid().ToString();
        _appPasswords[id] = new AppPassword(id, who, secret.Replace(" ", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal).ToLowerInvariant());
        return id;
    }

    public void RevokeAppPassword(string id) => _appPasswords.TryRemove(id, out _);

    public int Verifications => _verifications;

    private int _verifications;

    /// <summary>Contract 9: BlueID's own APIs answer { success, data, message, errors }.</summary>
    private static IResult Envelope(object data) => Results.Json(new { success = true, data, message = (string?)null, errors = Array.Empty<object>() });

    /// <summary>BlueID's app-password check is down (503), as while BlueID restarts.</summary>
    public bool AppPasswordsDown { get; set; }

    private async Task<IResult> VerifyAppPasswordAsync(HttpRequest r)
    {
        Interlocked.Increment(ref _appPasswordChecks);
        if (AppPasswordsDown)
        {
            return Results.Json(new { code = "unavailable" }, statusCode: 503);
        }

        if (r.Headers.Authorization.ToString() is not { Length: > 7 } auth || !auth.StartsWith("Bearer ", StringComparison.Ordinal))
        {
            return Results.Json(new { code = "unauthenticated" }, statusCode: 401);
        }

        Interlocked.Increment(ref _verifications);
        using var reader = new StreamReader(r.Body);
        var raw = await reader.ReadToEndAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(raw);
        var root = doc.RootElement;
        var user = root.GetProperty("username").GetString() ?? "";
        var given = (root.GetProperty("password").GetString() ?? "").Replace(" ", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();
        if (string.IsNullOrEmpty(root.GetProperty("clientIp").GetString()))
        {
            return Results.Json(new { code = "validation_failed" }, statusCode: 400);
        }

        var hit = _appPasswords.Values.FirstOrDefault(a => a.Who.Email.Equals(user, StringComparison.OrdinalIgnoreCase) && a.Secret == given);
        return hit is null
            ? Envelope(new { valid = false, reason = "invalid" })
            : Envelope(new { valid = true, sub = hit.Who.Sub, tid = hit.Who.Tid, appPasswordId = hit.Id });
    }

    // ---------- addresses (contract 10, /internal/v1/users/by-address) ----------

    private readonly ConcurrentDictionary<string, (Person Who, string Status, bool Alias)> _addresses = new(StringComparer.OrdinalIgnoreCase);

    public int AddressLookups => _addressLookups;

    private int _addressLookups;

    /// <summary>BlueID knows this address: the person's primary one, or an alias of it.</summary>
    public void AddAddress(string address, Person who, string status = "active") =>
        _addresses[address] = (who, status, !address.Equals(who.Email, StringComparison.OrdinalIgnoreCase));

    private IResult ByAddress(HttpRequest r)
    {
        if (!r.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.Ordinal))
        {
            return Results.Json(new { code = "unauthenticated" }, statusCode: 401);
        }

        Interlocked.Increment(ref _addressLookups);
        return _addresses.TryGetValue(r.Query["address"].ToString(), out var a)
            ? Envelope(new { sub = a.Who.Sub, tid = a.Who.Tid, status = a.Status, primary = a.Who.Email, isAlias = a.Alias })
            : Results.Json(new { success = false, data = (object?)null, message = "", errors = new[] { new { code = "address_not_found", field = (string?)null } } }, statusCode: 404);
    }

    // ---------- legal hold (contract 10, PUT /internal/v1/users/{sub}/legal-hold) ----------

    /// <summary>Per sub: the last "until" BlueMail sent (null = released). Absent: never told.</summary>
    public ConcurrentDictionary<string, DateTimeOffset?> LegalHolds { get; } = new();

    private async Task<IResult> LegalHoldAsync(string sub, HttpRequest r)
    {
        if (ClientCredentialsDown)
        {
            return Results.Json(new { code = "unavailable" }, statusCode: 503);
        }

        if (!r.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.Ordinal))
        {
            return Results.Json(new { code = "unauthenticated" }, statusCode: 401);
        }

        using var doc = await System.Text.Json.JsonDocument.ParseAsync(r.Body);
        var until = doc.RootElement.GetProperty("until");
        LegalHolds[sub] = until.ValueKind == System.Text.Json.JsonValueKind.Null ? null : until.GetDateTimeOffset();
        return Results.NoContent();
    }

    // ---------- returned mail (contract 1.82: 10, 13.55) ----------

    public sealed record MailReturn(string MessageId, string Recipient, string? Status, string? Reason, DateTimeOffset? OccurredAt);

    /// <summary>What BlueMail told, in order.</summary>
    public ConcurrentQueue<MailReturn> MailReturns { get; } = new();

    /// <summary>How the call is answered for a message id; 204 when there is none here. The code goes into the errors list.</summary>
    public ConcurrentDictionary<string, (int Status, string? Code)> MailReturnAnswers { get; } = new();

    private async Task<IResult> MailReturnAsync(HttpRequest r)
    {
        if (ClientCredentialsDown)
        {
            return Results.Json(new { success = false }, statusCode: 503);
        }

        if (!r.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.Ordinal))
        {
            return Results.Json(new { success = false }, statusCode: 401);
        }

        var body = (await r.ReadFromJsonAsync<MailReturn>())!;
        if (MailReturnAnswers.TryGetValue(body.MessageId, out var a))
        {
            return a.Code is null ? Results.StatusCode(a.Status)
                : Results.Json(new { success = false, data = (object?)null, message = "", errors = new[] { new { code = a.Code, field = (string?)null } } }, statusCode: a.Status);
        }

        MailReturns.Enqueue(body);
        return Results.NoContent();
    }

    // ---------- directory of served tenants (contract 1.19: 3.4, 8.5, 10) ----------

    /// <summary>A person or resource account as /directory/v1 shows it.</summary>
    public sealed record DirectoryUser(string Sub, string Tid, string Email, string DisplayName, string[] Licenses, string Status = "ACTIVE",
        string[]? Aliases = null, string AccountType = "MEMBER", string? Locale = null, string? TimeZone = null, DirectoryResource? Resource = null,
        string? OrgUnitId = null, string? ManagerId = null);

    /// <summary>Contract 1.19 section 8.6: the resource part of a resource account.</summary>
    public sealed record DirectoryResource(string Kind, int? Capacity = null, string? Location = null);

    private readonly ConcurrentDictionary<string, (string Name, string[] Domains)> _tenants = new();
    private readonly ConcurrentDictionary<(string Tid, string Sub), (long Seq, DirectoryUser? User, string? Removed)> _users = new();
    private long _changeSeq;

    /// <summary>Delta tokens BlueID no longer knows (30 days unused): the next round answers 410.</summary>
    public bool ExpireDeltaTokens { get; set; }

    public int DeltaCalls => _deltaCalls;

    private int _deltaCalls;

    public void ServeTenant(string tid, string name, params string[] domains) => _tenants[tid] = (name, domains);

    /// <summary>Contract 1.21: the services using a domain (<c>supportedServices</c>); not set = the field is left out.</summary>
    private readonly ConcurrentDictionary<(string Tid, string Domain), string[]> _domainServices = new();

    public void SetDomainServices(string tid, string domain, params string[] services) => _domainServices[(tid, domain)] = services;

    /// <summary>Contract 8.4: a tenant's org unit tree (id, parentId, name).</summary>
    private readonly ConcurrentDictionary<(string Tid, string Id), (string? ParentId, string Name)> _orgUnits = new();

    public void PutOrgUnit(string tid, string id, string? parentId, string name) => _orgUnits[(tid, id)] = (parentId, name);

    public void RemoveOrgUnit(string tid, string id) => _orgUnits.TryRemove((tid, id), out _);

    private IResult OrgUnits(HttpRequest r) =>
        TokenTid(r) is { } tid && _tenants.ContainsKey(tid)
            ? Envelope(new
            {
                items = _orgUnits.Where(o => o.Key.Tid == tid).Select(o => new { id = o.Key.Id, parentId = o.Value.ParentId, name = o.Value.Name }),
                nextCursor = (string?)null,
            })
            : Results.Json(new { code = "forbidden" }, statusCode: 403);

    public void PutUser(DirectoryUser u) => _users[(u.Tid, u.Sub)] = (Interlocked.Increment(ref _changeSeq), u, null);

    /// <summary>A group as /directory/v1 shows it; <paramref name="Members"/> are people's subs, <paramref name="Groups"/> nested groups' ids.</summary>
    public sealed record DirectoryGroup(string Id, string Tid, string DisplayName, string? Mail, string[] Members, string Type = "DISTRIBUTION", string? Description = null,
        string[]? Groups = null, string[]? Aliases = null);

    private readonly ConcurrentDictionary<(string Tid, string Id), (long Seq, DirectoryGroup? Group, string[] Before)> _groups = new();

    /// <summary>Members as (type, id) keys, "user:…" / "group:…", to work out a membersDelta.</summary>
    private static string[] Keys(DirectoryGroup? g) => g is null ? [] : [.. g.Members.Select(m => "user:" + m), .. (g.Groups ?? []).Select(m => "group:" + m)];

    private static object Member(string key) =>
        new { type = key[..key.IndexOf(':', StringComparison.Ordinal)], id = key[(key.IndexOf(':', StringComparison.Ordinal) + 1)..] };

    public void PutGroup(DirectoryGroup g) =>
        _groups.AddOrUpdate((g.Tid, g.Id), _ => (Interlocked.Increment(ref _changeSeq), g, []),
            (_, old) => (Interlocked.Increment(ref _changeSeq), g, Keys(old.Group)));

    public void RemoveGroup(string tid, string id) => _groups[(tid, id)] = (Interlocked.Increment(ref _changeSeq), null, []);

    /// <summary>Contract 8.4: people and groups in a group, nested ones included.</summary>
    private IResult TransitiveMembers(HttpRequest r, string id)
    {
        if (TokenTid(r) is not { } tid || !_groups.TryGetValue((tid, id), out var root) || root.Group is null)
        {
            return Results.Json(new { code = "not_found" }, statusCode: 404);
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var items = new List<object>();
        var queue = new Queue<DirectoryGroup>([root.Group]);
        while (queue.TryDequeue(out var g))
        {
            items.AddRange(g.Members.Where(m => seen.Add("user:" + m)).Select(m => new { type = "user", id = m }));
            foreach (var nested in (g.Groups ?? []).Where(n => seen.Add("group:" + n)))
            {
                items.Add(new { type = "group", id = nested });
                if (_groups.TryGetValue((tid, nested), out var n) && n.Group is not null)
                {
                    queue.Enqueue(n.Group);
                }
            }
        }

        return Envelope(new { items, nextCursor = (string?)null });
    }

    /// <summary>The tenant whose groups are refused with 401, and how many more times (BUG-432).</summary>
    public (string Tid, int Times) RefuseGroups { get; set; }

    /// <summary>Contract 8.5: the first round names every member in added; later rounds the net change since the token.</summary>
    private IResult GroupsDelta(HttpRequest r)
    {
        if (RefuseGroups is { Times: > 0 } refuse && TokenTid(r) == refuse.Tid)
        {
            RefuseGroups = refuse with { Times = refuse.Times - 1 };
            return Results.Json(new { code = "unauthenticated" }, statusCode: 401);
        }

        if (TokenTid(r) is not { } tid || !_tenants.ContainsKey(tid))
        {
            return Results.Json(new { code = "forbidden" }, statusCode: 403);
        }

        var since = r.Query["deltaToken"].ToString() is { Length: > 0 } t ? long.Parse(t, System.Globalization.CultureInfo.InvariantCulture) : 0L;
        // A first round lists what there is, and nothing of what is gone.
        var changes = _groups.Where(g => g.Key.Tid == tid && g.Value.Seq > since && (since > 0 || g.Value.Group is not null)).OrderBy(g => g.Value.Seq).ToList();
        var items = changes.Select(c => c.Value.Group is { } g
            ? (object)new
            {
                id = g.Id, displayName = g.DisplayName, description = g.Description, mail = g.Mail, type = g.Type, membership = "ASSIGNED",
                addresses = (g.Mail is null ? [] : new[] { new { address = g.Mail, type = "PRIMARY" } }).Concat((g.Aliases ?? []).Select(a => new { address = a, type = "ALIAS" })),
                membersDelta = new
                {
                    added = (since == 0 ? Keys(g) : Keys(g).Except(c.Value.Before)).Select(Member),
                    removed = (since == 0 ? [] : c.Value.Before.Except(Keys(g))).Select(Member),
                },
            }
            : new Dictionary<string, object> { ["id"] = c.Key.Id, ["@removed"] = new { reason = "deleted" } }).ToList();
        var max = changes.Count == 0 ? since : changes[^1].Value.Seq;
        return Envelope(new { items, deltaToken = max.ToString(System.Globalization.CultureInfo.InvariantCulture) });
    }

    /// <summary>
    /// The person is no longer listed at all, with no @removed: what a first round (no delta token) shows for someone deleted while the
    /// product's delta token had expired (contract 8.5, docs/13 R11).
    /// </summary>
    public void ForgetUser(string tid, string sub)
    {
        _users.TryRemove((tid, sub), out _);
        _forgotten[(tid, sub)] = true;
    }

    private readonly ConcurrentDictionary<(string Tid, string Sub), bool> _forgotten = new();

    public void RemoveUser(string tid, string sub, bool hard = false) =>
        _users[(tid, sub)] = (Interlocked.Increment(ref _changeSeq), null, hard ? "hardDeleted" : "deleted");

    private static string? TokenTid(HttpRequest r)
    {
        var auth = r.Headers.Authorization.ToString();
        if (!auth.StartsWith("Bearer ", StringComparison.Ordinal))
        {
            return null;
        }

        var jwt = new JsonWebToken(auth[7..]);
        return jwt.TryGetPayloadValue<string>("tid", out var tid) ? tid : null;
    }

    private IResult ListTenants(HttpRequest r) =>
        TokenTid(r) is null
            ? Results.Json(new { code = "unauthenticated" }, statusCode: 401)
            : Envelope(new
            {
                items = _tenants.OrderBy(t => t.Key, StringComparer.Ordinal).Select(t => new
                {
                    id = t.Key, name = t.Value.Name, status = "ACTIVE", defaultLocale = "vi", defaultTimeZone = "Asia/Ho_Chi_Minh",
                    subscriptions = new[] { new { sku = "mail.standard", seats = 50, validFrom = "2026-01-01T00:00:00Z", validTo = (string?)null, trial = false } },
                }),
                nextCursor = (string?)null,
            });

    private IResult Domains(HttpRequest r) =>
        TokenTid(r) is { } tid && _tenants.TryGetValue(tid, out var t)
            ? Envelope(new
            {
                items = t.Domains.Select(d => new
                {
                    name = d, verified = true, isDefault = d == t.Domains[0], federated = false,
                    supportedServices = _domainServices.TryGetValue((tid, d), out var s) ? s : null,
                }),
                nextCursor = (string?)null,
            })
            : Results.Json(new { code = "forbidden" }, statusCode: 403);

    /// <summary>Contract 8.5: one page; deltaToken = the highest change seq seen; removed people carry @removed.</summary>
    private static object UserJson(DirectoryUser u) => new
    {
        id = u.Sub, tenantId = u.Tid, userPrincipalName = u.Email, mail = u.Email, displayName = u.DisplayName,
        addresses = new[] { new { address = u.Email, type = "PRIMARY" } }.Concat((u.Aliases ?? []).Select(a => new { address = a, type = "ALIAS" })),
        accountType = u.AccountType, status = u.Status, accountEnabled = u.Status == "ACTIVE", licenses = u.Licenses,
        locale = u.Locale, timeZone = u.TimeZone, orgUnitId = u.OrgUnitId, managerId = u.ManagerId,
        resource = u.Resource is { } r ? new { kind = r.Kind, capacity = r.Capacity, location = r.Location } : null,
    };

    /// <summary>One person (contract 8.4). Someone who only signed in is not in this directory's list, but not deleted either: no answer about them.</summary>
    private IResult OneUser(HttpRequest r, string id)
    {
        if (TokenTid(r) is not { } tid || !_tenants.ContainsKey(tid))
        {
            return Results.Json(new { code = "forbidden" }, statusCode: 403);
        }

        var known = _users.TryGetValue((tid, id), out var entry);
        return known && entry.User is { } u ? Envelope(UserJson(u))
            : known || _forgotten.ContainsKey((tid, id))
                ? Results.Json(new { success = false, data = (object?)null, message = "", errors = new[] { new { code = "user_not_found", field = (string?)null } } }, statusCode: 404)
                : Results.StatusCode(503);
    }

    private IResult UsersDelta(HttpRequest r)
    {
        if (TokenTid(r) is not { } tid || !_tenants.ContainsKey(tid))
        {
            return Results.Json(new { code = "forbidden" }, statusCode: 403);
        }

        Interlocked.Increment(ref _deltaCalls);
        var since = 0L;
        if (r.Query["deltaToken"].ToString() is { Length: > 0 } token)
        {
            if (ExpireDeltaTokens)
            {
                return Results.Json(new { success = false, data = (object?)null, message = "", errors = new[] { new { code = "delta_token_expired", field = (string?)null } } },
                    statusCode: 410);
            }

            since = long.Parse(token, System.Globalization.CultureInfo.InvariantCulture);
        }

        var changes = _users.Where(u => u.Key.Tid == tid && u.Value.Seq > since).OrderBy(u => u.Value.Seq).ToList();
        var items = changes.Select(c => c.Value.User is { } u
            ? UserJson(u)
            : new Dictionary<string, object> { ["id"] = c.Key.Sub, ["@removed"] = new { reason = c.Value.Removed } }).ToList();
        var max = changes.Count == 0 ? since : changes[^1].Value.Seq;
        return Envelope(new { items, deltaToken = max.ToString(System.Globalization.CultureInfo.InvariantCulture) });
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        _key.Dispose();
    }

    public override string ToString() => JsonSerializer.Serialize(new { Issuer, KeyId });
}
