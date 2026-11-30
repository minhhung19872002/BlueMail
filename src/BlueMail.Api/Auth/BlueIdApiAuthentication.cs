using System.Security.Claims;
using BlueID.AspNetCore;
using BlueMail.Application.Common;
using BlueMail.Application.Features.BlueId;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Security;
using BlueMail.Infrastructure.Tenancy;
using Microsoft.AspNetCore.Authentication.JwtBearer;

namespace BlueMail.Api.Auth;

/// <summary>
/// API sign-in with the shared BlueID (docs/13 3.3, contract 5.2): <c>AddBlueId</c> validates BlueID access tokens for
/// BlueMail's resource and refuses revoked ones; after that, the caller becomes a BlueMail session — the copy of the person and
/// tenant (keys derived from sub/tid, docs/00 D38), and permissions from the roles BlueID grants on BlueMail's resource.
/// </summary>
internal static class BlueIdApiAuthentication
{
    public const string AdminRole = "Mail.Admin";
    public const string ComplianceRole = "Mail.ComplianceReader";

    /// <summary>
    /// BlueMail's platform administration (tenants, sending IPs, warm-up): a role of BlueMail's resource that only people of the BlueID
    /// platform tenant are given (docs/13 R8, decided 2026-11-30). Same permissions as the embedded platform administrator.
    /// </summary>
    public const string PlatformRole = "Mail.PlatformAdmin";

    public static void Add(IServiceCollection services, BlueIdSettings blueId, BmSettings settings)
    {
        services.AddBlueMailBlueId(blueId);
        BlueIdBff.Add(services, blueId, settings);
        services.AddScoped<IBlueIdEventHandler, BlueIdMailEvents>();
        services.AddScoped<IBlueIdTenantStatusProvider, BlueIdMailTenantStatus>();
        services.PostConfigure<JwtBearerOptions>(BlueIdDefaults.Scheme, o =>
        {
            // Add to the package's events, never replace them: it checks revocations and answers insufficient_claims (contract 7.6).
            o.Events ??= new JwtBearerEvents();
            var received = o.Events.OnMessageReceived;
            var validated = o.Events.OnTokenValidated;
            o.Events.OnMessageReceived = async ctx =>
            {
                await received(ctx);
                // Browsers cannot set headers on WebSocket requests: SignalR sends the token as access_token, only for the hub.
                if (ctx.Token is null && ctx.HttpContext.Request.Path.StartsWithSegments("/hubs") && ctx.Request.Query["access_token"] is { Count: 1 } t)
                {
                    ctx.Token = t[0];
                }
            };
            o.Events.OnTokenValidated = async ctx =>
            {
                await validated(ctx);
                if (ctx.Result is { Failure: not null } || ctx.Principal is null)
                {
                    return;
                }

                if (Caller(ctx.Principal) is not { } caller)
                {
                    ctx.Fail("token_incomplete");
                    return;
                }

                var mirror = ctx.HttpContext.RequestServices.GetRequiredService<BlueIdDirectoryMirror>();
                var userId = await mirror.EnsureUserAsync(caller.Person, ctx.HttpContext.RequestAborted);
                var tenantId = BlueIdKeys.Of(caller.Person.Tid);
                var state = new SessionState(userId, tenantId, caller.Person.Email, caller.Roles.Contains(AdminRole), IsPlatformAdmin: caller.Roles.Contains(PlatformRole),
                    caller.Person.Locale, caller.Person.TimeZone, TenantLocale: null, SessionRejection.None, GrantedPermissions: PermissionsFor(caller.Roles));
                ctx.HttpContext.RequestServices.GetRequiredService<ITenantContext>().Set(tenantId, userId);
                SessionItem.Set(ctx.HttpContext, state, BlueIdKeys.Of(caller.Sid));
            };
        });
    }

    /// <summary>
    /// Mail.PlatformAdmin: platform and tenant administration; Mail.Admin: the tenant's mail administration; Mail.ComplianceReader:
    /// compliance, read only (docs/13 3.6, R8).
    /// </summary>
    public static IReadOnlySet<string> PermissionsFor(IReadOnlySet<string> roles)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (roles.Contains(PlatformRole))
        {
            set.UnionWith(Permissions.Platform);
        }

        if (roles.Contains(AdminRole) || roles.Contains(PlatformRole))
        {
            set.UnionWith(Permissions.TenantAdmin);
        }

        if (roles.Contains(ComplianceRole))
        {
            set.Add(Permissions.AdminComplianceView);
        }

        return set;
    }

    public sealed record CallerClaims(BlueIdPerson Person, string Sid, IReadOnlySet<string> Roles);

    /// <summary>The claims of a BlueID user access token (contract 5.3); null for app tokens or when a needed claim is missing.</summary>
    public static CallerClaims? Caller(ClaimsPrincipal p)
    {
        string? One(params string[] types) => types.Select(t => p.FindFirst(t)?.Value).FirstOrDefault(v => !string.IsNullOrEmpty(v));
        if (One("idtyp") is { } typ && typ != "user")
        {
            return null; // application tokens have no person and no mailbox
        }

        var sub = One("sub", ClaimTypes.NameIdentifier);
        var tid = One("tid");
        var sid = One("sid");
        var email = One("email", ClaimTypes.Email, "preferred_username");
        if (sub is null || tid is null || sid is null || email is null)
        {
            return null;
        }

        var roles = p.FindAll("roles").Concat(p.FindAll(ClaimTypes.Role)).Select(c => c.Value).ToHashSet(StringComparer.Ordinal);
        var licenses = p.FindAll("lic").Select(c => c.Value).ToHashSet(StringComparer.Ordinal);
        var person = new BlueIdPerson(sub, tid, email, One("name", ClaimTypes.Name) ?? email, One("locale"), One("zoneinfo"),
            BlueIdDirectoryMirror.MailLicenses.Any(licenses.Contains));
        return new CallerClaims(person, sid, roles);
    }
}
