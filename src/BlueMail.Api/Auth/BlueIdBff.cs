using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using BlueID.AspNetCore;
using BlueMail.Application.Web;
using BlueMail.Infrastructure.Configuration;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace BlueMail.Api.Auth;

/// <summary>
/// The web app's sign-in through BlueID as a backend-for-frontend (docs/13 3.3, BlueID docs/11 section 4, contract 1.18):
/// code + PKCE with <c>resource</c>, <c>private_key_jwt</c>, tokens kept in BlueMail's own <c>__Host-</c> cookie (HttpOnly,
/// Secure, SameSite=Lax) and never given to JavaScript. Browser requests carry only the cookie; <see cref="BffTokenRelay"/>
/// puts the session's access token on the request so the BlueID scheme checks it like any other (revocations,
/// insufficient_claims, the BlueMail session of B1). Write requests made with the cookie need the CSRF header.
/// </summary>
internal static class BlueIdBff
{
    public const string CookieScheme = "bm-web";
    public const string OidcScheme = "bm-oidc";
    public const string CookieName = "__Host-bm_session";
    public const string CsrfHeader = "X-BlueMail-Csrf";
    public static readonly string[] Scopes = ["openid", "profile", "email", "offline_access", "mail.read", "mail.send", "mail.settings"];

    public static void Add(IServiceCollection services, BlueIdSettings blueId, BmSettings settings)
    {
        services.AddSingleton<BffSessions>();
        // Three schemes now (BlueID bearer, the web cookie, OIDC): name the default, so every API request — including one whose
        // token the relay took from the cookie — is checked by the BlueID scheme.
        services.AddAuthentication(o => o.DefaultScheme = BlueIdDefaults.Scheme)
            .AddCookie(CookieScheme, o =>
            {
                o.Cookie.Name = CookieName;
                o.Cookie.HttpOnly = true;
                o.Cookie.SecurePolicy = CookieSecurePolicy.Always; // also on http://localhost: browsers treat it as secure
                o.Cookie.SameSite = SameSiteMode.Lax;
                o.Cookie.Path = "/";
                o.ExpireTimeSpan = TimeSpan.FromDays(14);
                o.SlidingExpiration = true;
                o.Events.OnValidatePrincipal = async ctx =>
                {
                    // Back-channel logout and security events end the BlueMail session with the BlueID one (contract 6, 7.5).
                    var revocations = ctx.HttpContext.RequestServices.GetRequiredService<IBlueIdRevocations>();
                    if (ctx.Principal is { } p && await revocations.CheckAsync(p, ctx.HttpContext.RequestAborted) is not null)
                    {
                        ctx.RejectPrincipal();
                        await ctx.HttpContext.SignOutAsync(CookieScheme);
                    }
                };
                // The API never redirects to a login page: the web app sends people to /signin itself.
                o.Events.OnRedirectToLogin = ctx => Problems.WriteAsync(ctx.HttpContext, HttpStatusCode.Unauthorized, "unauthenticated");
                o.Events.OnRedirectToAccessDenied = ctx => Problems.WriteAsync(ctx.HttpContext, HttpStatusCode.Forbidden, "permission_denied");
            })
            .AddOpenIdConnect(OidcScheme, o =>
            {
                o.Authority = blueId.Issuer;
                o.ClientId = blueId.ClientId;
                o.SignInScheme = CookieScheme;
                o.ResponseType = OpenIdConnectResponseType.Code;
                // Contract 4 allows query or form_post. form_post: BlueID's login page has CSP form-action 'self', which Chrome also applies
                // to the redirects after the login POST, so a query-mode redirect back to BlueMail is blocked (docs/13 R6).
                o.ResponseMode = OpenIdConnectResponseMode.FormPost;
                o.UsePkce = true;
                o.MapInboundClaims = false;
                o.SaveTokens = true;
                o.GetClaimsFromUserInfoEndpoint = false;
                o.CallbackPath = "/signin-oidc";
                o.SignedOutCallbackPath = "/signout-callback-oidc";
                o.Scope.Clear();
                foreach (var s in Scopes)
                {
                    o.Scope.Add(s);
                }

                o.TokenValidationParameters.NameClaimType = "name";
                o.ClaimActions.Remove("iat"); // a user-level revocation applies to sign-ins at or before the event (contract 7.5)
                o.Events.OnRedirectToIdentityProvider = ctx =>
                {
                    // The browser reaches BlueMail through the web origin (vite or Caddy): the redirect URI is registered there.
                    ctx.ProtocolMessage.RedirectUri = settings.WebUrl + "/signin-oidc";
                    ctx.ProtocolMessage.SetParameter("resource", blueId.Resource);
                    ctx.ProtocolMessage.SetParameter("claims", ClaimsRequest(ctx.Properties.Items.TryGetValue("claims", out var c) ? c : null));
                    if (ctx.Properties.Items.TryGetValue("ui_locales", out var locales) && locales is not null)
                    {
                        ctx.ProtocolMessage.UiLocales = locales;
                    }
                    return Task.CompletedTask;
                };
                o.Events.OnPushAuthorization = async ctx =>
                {
                    ctx.ProtocolMessage.ClientSecret = null;
                    ctx.ProtocolMessage.ClientAssertionType = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer";
                    ctx.ProtocolMessage.ClientAssertion = await AssertionAsync(ctx.HttpContext, ctx.Options);
                    ctx.HandleClientAuthentication();
                };
                o.Events.OnAuthorizationCodeReceived = async ctx =>
                {
                    ctx.TokenEndpointRequest!.ClientSecret = null;
                    ctx.TokenEndpointRequest.ClientAssertionType = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer";
                    ctx.TokenEndpointRequest.ClientAssertion = await AssertionAsync(ctx.HttpContext, ctx.Options);
                    ctx.TokenEndpointRequest.SetParameter("resource", blueId.Resource);
                    ctx.TokenEndpointRequest.RedirectUri = settings.WebUrl + "/signin-oidc";
                };
                o.Events.OnTicketReceived = RecordSignInAsync;
                o.Events.OnRemoteFailure = async ctx =>
                {
                    ctx.HandleResponse();
                    Log(ctx.HttpContext).LogWarning(ctx.Failure, "A sign-in through BlueID did not finish");
                    await (SignInPage.IsAway(ctx.Failure, ctx.HttpContext)
                        ? SignInPage.UnavailableAsync(ctx.HttpContext, ctx.Properties)
                        : SignInPage.UnfinishedAsync(ctx.HttpContext, ctx.Properties));
                };
                o.Events.OnRedirectToIdentityProviderForSignOut = ctx =>
                {
                    ctx.ProtocolMessage.PostLogoutRedirectUri = settings.WebUrl + "/signout-callback-oidc";
                    return Task.CompletedTask;
                };
            });
        // Reach BlueID through the same handler as the package (tests swap it for the test BlueID).
        services.AddOptions<OpenIdConnectOptions>(OidcScheme)
            .Configure<IOptions<BlueIdOptions>>((o, b) => o.BackchannelHttpHandler = b.Value.BackchannelHandler);
    }

    public static void Map(WebApplication app, BmSettings settings)
    {
        // /signin?returnTo=/mail/inbox[&claims=<base64url from WWW-Authenticate>] after a 401 (contract 7.6).
        app.MapGet("/signin", async (HttpContext http, string? returnTo, string? claims, [Microsoft.AspNetCore.Mvc.FromQuery(Name = "ui_locales")] string? uiLocales) =>
        {
            var props = new AuthenticationProperties { RedirectUri = LocalPath(returnTo) };
            if (claims is { Length: > 0 and < 2048 })
            {
                props.Items["claims"] = claims;
            }

            // The language of BlueID's sign-in page (OIDC ui_locales): only language tags, nothing else passes.
            if (uiLocales is { Length: > 0 and < 64 } && uiLocales.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or ' '))
            {
                props.Items["ui_locales"] = uiLocales;
            }

            try
            {
                await http.ChallengeAsync(OidcScheme, props);
            }
            catch (Exception e) when (!http.Response.HasStarted && SignInPage.IsAway(e, http))
            {
                Log(http).LogWarning(e, "BlueID could not start a sign-in now");
                await SignInPage.UnavailableAsync(http, props);
            }
        }).AllowAnonymous();
        // A GET (the app navigates to it) with a SameSite=Lax cookie: a page of another site, or of another app of the same site, that
        // sent the browser here ended the session and BlueID's (BUG-355). Browsers say where a navigation came from; only the app's
        // own pages ("same-origin") and an address typed in ("none", or an old browser without the header) sign out.
        app.MapGet("/signout", (HttpContext http) => http.Request.Headers["Sec-Fetch-Site"].ToString() is "cross-site" or "same-site"
            ? Results.Redirect("/")
            : Results.SignOut(new AuthenticationProperties { RedirectUri = "/" }, [CookieScheme, OidcScheme])).AllowAnonymous();
        // A logout token is a few KB; the form of anyone calling here is not read past that (BUG-290).
        app.MapPost("/blueid/backchannel-logout", BackchannelLogoutAsync).AllowAnonymous().DisableAntiforgery();
    }

    private static ILogger Log(HttpContext http) => http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(BlueIdBff));

    /// <summary>
    /// Only paths of this site, never another origin (no open redirect): a path or "/". Browsers drop tabs and line breaks from a URL and read a backslash as "/", so a value with control
    /// characters is refused whole: "/\t/evil.test" would be read as "//evil.test" (BUG-164).
    /// </summary>
    public static string LocalPath(string? returnTo) =>
        returnTo is { Length: > 0 and < 2048 } r && r.StartsWith('/') && !r.StartsWith("//", StringComparison.Ordinal) && !r.StartsWith("/\\", StringComparison.Ordinal)
        && !r.Any(char.IsControl)
            ? r
            : "/";

    /// <summary>
    /// The sign-in goes to the person's sign-in history and to "last sign-in", which administrators see. The access token comes straight
    /// from BlueID's token endpoint; every request checks it again. Never fails the sign-in itself.
    /// </summary>
    private static async Task RecordSignInAsync(TicketReceivedContext ctx)
    {
        var services = ctx.HttpContext.RequestServices;
        try
        {
            if (ctx.Properties?.GetTokenValue("access_token") is not { } token
                || BlueIdApiAuthentication.Caller(new ClaimsPrincipal(new ClaimsIdentity(new JsonWebTokenHandler().ReadJsonWebToken(token).Claims))) is not { } caller)
            {
                return;
            }

            var person = await services.GetRequiredService<BlueMail.Application.Features.BlueId.BlueIdDirectoryMirror>()
                .EnsureUserRegionalAsync(caller.Person, ctx.HttpContext.RequestAborted);
            await using var scope = services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            var agent = ctx.Request.Headers.UserAgent.ToString();
            await BlueMail.Application.Features.MailAccess.SignInLog.AddAsync(db, new BlueMail.Domain.Identity.LoginEvent
            {
                TenantId = BlueIdKeys.Of(caller.Person.Tid), UserId = person.UserId, Protocol = BlueMail.Domain.Identity.LoginProtocol.Web,
                Result = BlueMail.Domain.Identity.LoginResult.Success, Ip = ctx.HttpContext.Connection.RemoteIpAddress?.ToString(),
                UserAgent = agent.Length > 300 ? agent[..300] : agent, OccurredAt = DateTimeOffset.UtcNow,
            }, CancellationToken.None);
        }
        catch (Exception e)
        {
            services.GetRequiredService<ILogger<BffSessions>>().LogWarning(e, "A web sign-in was not recorded");
        }
    }

    private static async Task<string> AssertionAsync(HttpContext http, OpenIdConnectOptions oidc)
    {
        var metadata = await oidc.ConfigurationManager!.GetConfigurationAsync(http.RequestAborted);
        return BlueIdTokenClient.CreateAssertion(http.RequestServices.GetRequiredService<IOptions<BlueIdOptions>>().Value, metadata.Issuer);
    }

    /// <summary>{"access_token":{"xms_cc":{"values":["cp1"]}, "nbf": …}}: always cp1; nbf only from a well-formed demand of the API.</summary>
    public static string ClaimsRequest(string? demandBase64Url)
    {
        var accessToken = new Dictionary<string, object> { ["xms_cc"] = new { values = new[] { "cp1" } } };
        if (demandBase64Url is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(Base64UrlEncoder.Decode(demandBase64Url));
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("access_token", out var at)
                    && at.ValueKind == JsonValueKind.Object && at.TryGetProperty("nbf", out var nbf))
                {
                    accessToken["nbf"] = nbf.Clone();
                }
            }
            catch (Exception e) when (e is JsonException or FormatException or ArgumentException or InvalidOperationException)
            {
                // Not a demand of BlueMail's API: sign in without it.
            }
        }

        return JsonSerializer.Serialize(new { access_token = accessToken });
    }

    /// <summary>A logout token is a few KB: the form of anyone calling the logout endpoint is not read past this (BUG-290).</summary>
    public const long MaxLogoutBody = 64 * 1024;

    /// <summary>OIDC Back-Channel Logout 1.0 section 2.6: BlueID ends this session; it is revoked for the cookie and for its tokens.</summary>
    private static async Task<IResult> BackchannelLogoutAsync(HttpContext http, IBlueIdRevocations revocations, IOptionsMonitor<OpenIdConnectOptions> oidc,
        ILogger<BffSessions> log)
    {
        if (!Controllers.SmallBodyAttribute.Apply(http, MaxLogoutBody))
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        if (!http.Request.HasFormContentType)
        {
            return Results.BadRequest();
        }

        var form = await http.Request.ReadFormAsync(http.RequestAborted);
        var options = oidc.Get(OidcScheme);
        var config = await options.ConfigurationManager!.GetConfigurationAsync(http.RequestAborted);
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(form["logout_token"].ToString(), new TokenValidationParameters
        {
            ValidIssuer = config.Issuer,
            ValidAudience = options.ClientId,
            IssuerSigningKeys = config.SigningKeys,
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256, SecurityAlgorithms.EcdsaSha256],
            ValidTypes = ["logout+jwt"],
            ClockSkew = TimeSpan.FromSeconds(60),
        });
        if (!result.IsValid || result.SecurityToken is not JsonWebToken jwt || !HasLogoutEvent(jwt) || jwt.TryGetPayloadValue<string>("nonce", out _)
            || !jwt.TryGetPayloadValue<string>("sid", out var sid))
        {
            log.LogWarning("Refused a logout token: {Error}", result.Exception?.Message ?? "claims");
            return Results.BadRequest();
        }

        await revocations.RevokeSessionsAsync([sid], DateTimeOffset.UtcNow, "backchannel_logout", http.RequestAborted);
        // Also BlueMail's own mark, which outlives the content links made in the session (BUG-218) and ends IMAP sessions signed in with its tokens.
        await http.RequestServices.GetRequiredService<BlueMail.Application.Features.BlueId.BlueIdMailRevocations>().RevokeSessionsAsync([BlueIdKeys.Of(sid)]);
        return Results.Ok();
    }

    private static bool HasLogoutEvent(JsonWebToken jwt)
    {
        if (!jwt.TryGetClaim("events", out var claim))
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(claim.Value);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("http://schemas.openid.net/event/backchannel-logout", out _);
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

/// <summary>
/// Per BlueID session: one refresh at a time (BlueID rotates refresh tokens and treats a reused one as theft, revoking the whole
/// chain — contract 4), and the newest tokens for requests that still carry the older cookie.
/// </summary>
internal sealed class BffSessions(IMemoryCache cache)
{
    // A lock lives while someone holds or waits for it: one per session ever seen stayed until the process ended (BUG-346).
    private readonly Dictionary<string, Gate> _gates = new(StringComparer.Ordinal);

    private sealed class Gate : IDisposable
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int Users;

        public void Dispose() => Semaphore.Dispose();
    }

    public sealed record Tokens(string AccessToken, string? RefreshToken, DateTimeOffset ExpiresAt);

    /// <summary>Waits for the session's refresh lock; disposing the result releases it.</summary>
    public async Task<IDisposable> EnterAsync(string sid, CancellationToken ct)
    {
        Gate gate;
        lock (_gates)
        {
            if (!_gates.TryGetValue(sid, out gate!))
            {
                _gates[sid] = gate = new Gate();
            }

            gate.Users++;
        }

        try
        {
            await gate.Semaphore.WaitAsync(ct);
        }
        catch
        {
            Leave(sid, gate);
            throw;
        }

        return new Held(this, sid, gate);
    }

    internal int Tracked
    {
        get
        {
            lock (_gates)
            {
                return _gates.Count;
            }
        }
    }

    private void Leave(string sid, Gate gate)
    {
        lock (_gates)
        {
            if (--gate.Users == 0)
            {
                _gates.Remove(sid);
                gate.Dispose(); // nobody holds or waits for it any more
            }
        }
    }

    private sealed class Held(BffSessions owner, string sid, Gate gate) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
            {
                gate.Semaphore.Release();
                owner.Leave(sid, gate);
            }
        }
    }

    public Tokens? Newest(string sid) => cache.TryGetValue(("bff", sid), out Tokens? t) ? t : null;

    public void Remember(string sid, Tokens t) => cache.Set(("bff", sid), t, t.ExpiresAt.AddMinutes(1));
}

/// <summary>
/// Before authentication: a request with the session cookie and no Authorization header gets the session's access token
/// (refreshed when it is about to expire). Unsafe methods made with the cookie need the CSRF header, which another site cannot
/// send without CORS.
/// </summary>
internal sealed class BffTokenRelay(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext http, BffSessions sessions, IHttpClientFactory httpClients, IOptionsMonitor<OpenIdConnectOptions> oidc,
        IOptions<BlueIdOptions> blueIdOptions, ILogger<BffTokenRelay> log)
    {
        if (http.Request.Headers.Authorization.Count > 0 || http.Request.Path.StartsWithSegments("/blueid")
            || http.Request.Path.StartsWithSegments("/signin-oidc") || http.Request.Path.StartsWithSegments("/signout-callback-oidc") // BlueID's own POSTs
            || http.Request.Path.StartsWithSegments(JobsDashboard.Path) // its own ticket and origin check; its script cannot send our header
            || !http.Request.Cookies.ContainsKey(BlueIdBff.CookieName))
        {
            await next(http);
            return;
        }

        var auth = await http.AuthenticateAsync(BlueIdBff.CookieScheme);
        if (!auth.Succeeded || auth.Properties is null)
        {
            await next(http);
            return;
        }

        if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method) && !HttpMethods.IsOptions(http.Request.Method)
            && http.Request.Headers[BlueIdBff.CsrfHeader] != "1")
        {
            await Problems.WriteAsync(http, HttpStatusCode.Forbidden, "csrf_required");
            return;
        }

        var sid = auth.Principal?.FindFirstValue("sid") ?? "";
        var tokens = Current(auth.Properties, sessions.Newest(sid));
        if (tokens is not null && tokens.ExpiresAt <= DateTimeOffset.UtcNow.AddSeconds(60) && tokens.RefreshToken is not null)
        {
            var gate = await sessions.EnterAsync(sid, http.RequestAborted);
            try
            {
                tokens = Current(auth.Properties, sessions.Newest(sid))!; // another request may have refreshed meanwhile
                if (tokens.ExpiresAt <= DateTimeOffset.UtcNow.AddSeconds(60) && tokens.RefreshToken is { } refresh)
                {
                    BffSessions.Tokens? refreshed;
                    try
                    {
                        refreshed = await RefreshAsync(http, refresh, httpClients, oidc.Get(BlueIdBff.OidcScheme), blueIdOptions.Value, log);
                    }
                    catch (Exception e) when (e is BlueIdUnavailableException or HttpRequestException or IOException or InvalidOperationException
                                              || e is OperationCanceledException && !http.RequestAborted.IsCancellationRequested)
                    {
                        // BlueID is away (restarting, discovery or token endpoint down): try later, the session stays (BUG-117).
                        log.LogWarning(e, "BlueID could not refresh a web session now");
                        await Problems.WriteAsync(http, HttpStatusCode.ServiceUnavailable, "signin_unavailable");
                        return;
                    }

                    tokens = refreshed;
                    if (tokens is null)
                    {
                        // BlueID said no (revoked, policy, expired): the BlueMail session ends; the web app signs in again.
                        await http.SignOutAsync(BlueIdBff.CookieScheme);
                        await Problems.WriteAsync(http, HttpStatusCode.Unauthorized, "unauthenticated");
                        return;
                    }

                    sessions.Remember(sid, tokens);
                    auth.Properties.UpdateTokenValue("access_token", tokens.AccessToken);
                    auth.Properties.UpdateTokenValue("expires_at", tokens.ExpiresAt.ToString("o", CultureInfo.InvariantCulture));
                    if (tokens.RefreshToken is { } next1)
                    {
                        auth.Properties.UpdateTokenValue("refresh_token", next1);
                    }

                    await http.SignInAsync(BlueIdBff.CookieScheme, auth.Principal!, auth.Properties);
                }
            }
            finally
            {
                gate.Dispose();
            }
        }

        if (tokens is not null)
        {
            http.Request.Headers.Authorization = "Bearer " + tokens.AccessToken;
        }

        await next(http);
    }

    private static BffSessions.Tokens? Current(AuthenticationProperties p, BffSessions.Tokens? newest)
    {
        if (p.GetTokenValue("access_token") is not { } access)
        {
            return newest;
        }

        var expires = DateTimeOffset.TryParse(p.GetTokenValue("expires_at"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var e) ? e : DateTimeOffset.MinValue;
        var fromCookie = new BffSessions.Tokens(access, p.GetTokenValue("refresh_token"), expires);
        return newest is not null && newest.ExpiresAt > fromCookie.ExpiresAt ? newest : fromCookie;
    }

    private static async Task<BffSessions.Tokens?> RefreshAsync(HttpContext http, string refreshToken, IHttpClientFactory httpClients, OpenIdConnectOptions oidc,
        BlueIdOptions blueId, ILogger log)
    {
        var metadata = await oidc.ConfigurationManager!.GetConfigurationAsync(http.RequestAborted);
        using var client = httpClients.CreateClient(BlueIdDefaults.HttpClient);
        using var body = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken,
            ["resource"] = blueId.Resource ?? "",
            ["client_id"] = blueId.ClientId ?? "",
            ["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
            ["client_assertion"] = BlueIdTokenClient.CreateAssertion(blueId, metadata.Issuer),
        });
        using var response = await client.PostAsync(metadata.TokenEndpoint, body, http.RequestAborted);
        if ((int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new BlueIdUnavailableException((int)response.StatusCode);
        }

        if (!response.IsSuccessStatusCode)
        {
            log.LogInformation("BlueID refused to refresh a web session: {Status}", (int)response.StatusCode);
            return null;
        }

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(http.RequestAborted));
        var root = json.RootElement;
        if (!root.TryGetProperty("access_token", out var at) || at.GetString() is not { } access)
        {
            return null;
        }

        var seconds = root.TryGetProperty("expires_in", out var ei) && ei.TryGetInt32(out var s) ? s : 300;
        var rotated = root.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : null;
        return new BffSessions.Tokens(access, rotated ?? refreshToken, DateTimeOffset.UtcNow.AddSeconds(seconds));
    }
}

/// <summary>BlueID answered a refresh with 5xx or 429: it is away for now, it did not refuse the session.</summary>
internal sealed class BlueIdUnavailableException(int status) : Exception("BlueID token endpoint answered " + status);
