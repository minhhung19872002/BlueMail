using System.Security.Claims;
using BlueID.AspNetCore;
using BlueMail.Application.Common;
using BlueMail.Application.Features.BlueId;
using BlueMail.Application.Web;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Security;
using BlueMail.Infrastructure.Tenancy;
using Microsoft.AspNetCore.Authentication.JwtBearer;

using Microsoft.EntityFrameworkCore;

namespace BlueMail.Api.Auth;

/// <summary>
/// API sign-in with the shared BlueID (docs/13 3.3, contract 5.2): <c>AddBlueId</c> validates BlueID access tokens for
/// BlueMail's resource and refuses revoked ones; after that, the caller becomes a BlueMail session — the copy of the person and
/// tenant (keys derived from sub/tid, docs/00 D38), and permissions from the roles BlueID grants on BlueMail's resource.
/// </summary>
internal static class BlueIdApiAuthentication
{
    public const string AdminRole = "Mail.Admin";

    /// <summary>BlueID's product admin role for mail (claim bid_admin_roles, BlueID contract 1.27).</summary>
    public const string MailAdminRole = "MAIL_ADMIN";
    public const string ComplianceRole = "Mail.ComplianceReader";

    /// <summary>BlueID's role of the platform operators (claim bid_admin_roles, contract 1.22): only people of the platform tenant have it.</summary>
    public const string PlatformAdminRole = "PLATFORM_ADMIN";

    /// <summary>
    /// BlueMail's platform administration (tenants, sending IPs, warm-up), same permissions as the embedded platform administrator.
    /// An internal role name only: a token gets it from bid_admin_roles PLATFORM_ADMIN + MAIL_ADMIN (docs/13 R8, docs/00 D49), never
    /// from its roles claim.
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

                // The admin center's own token for one tenant (docs/00 D42): no person, status reads and notification mail (contract 9.1),
                // never outside /blueadmin.
                if (AdminCenterAccess.AppTenant(ctx.Principal) is { } appTid && AdminCenterContract.IsPath(ctx.HttpContext.Request.Path))
                {
                    var appTenant = BlueIdKeys.Of(appTid);
                    var appState = new SessionState(Guid.Empty, appTenant, "", IsTenantAdmin: false, IsPlatformAdmin: false, null, null, TenantLocale: null,
                        SessionRejection.None, GrantedPermissions: new HashSet<string>(StringComparer.Ordinal) { Permissions.AdminCenterStatus, Permissions.AdminCenterNotify });
                    ctx.HttpContext.RequestServices.GetRequiredService<ITenantContext>().Set(appTenant, null);
                    SessionItem.Set(ctx.HttpContext, appState, Guid.Empty);
                    AdminCenterAccess.Set(ctx.HttpContext, new AdminCenterToken(IsApp: true, HasScope: false, IsSupport: false));
                    return;
                }

                if (IsGuest(ctx.Principal))
                {
                    ctx.Fail("guest_account"); // a B2B guest's mail is at their home organisation (D52)
                    return;
                }

                if (Caller(ctx.Principal) is not { } caller)
                {
                    ctx.Fail("token_incomplete");
                    return;
                }

                var token = AdminCenterAccess.Read(ctx.Principal);
                AdminCenterAccess.Set(ctx.HttpContext, token);
                var mirror = ctx.HttpContext.RequestServices.GetRequiredService<BlueIdDirectoryMirror>();
                var (userId, locale, timeZone) = await mirror.EnsureUserRegionalAsync(caller.Person, ctx.HttpContext.RequestAborted);
                var tenantId = BlueIdKeys.Of(caller.Person.Tid);
                var granted = new HashSet<string>(PermissionsFor(caller.Roles), StringComparer.Ordinal);
                if (token.HasScope)
                {
                    granted.UnionWith(AdminCenterAccess.PermissionsFor(caller.Roles, AdminCenterAccess.BlueIdAdminRoles(ctx.Principal)));
                }

                var state = new SessionState(userId, tenantId, caller.Person.Email, caller.Roles.Contains(AdminRole), IsPlatformAdmin: caller.Roles.Contains(PlatformRole),
                    locale, timeZone, TenantLocale: null, SessionRejection.None, GrantedPermissions: granted);
                ctx.HttpContext.RequestServices.GetRequiredService<ITenantContext>().Set(tenantId, userId);
                SessionItem.Set(ctx.HttpContext, state, BlueIdKeys.Of(caller.Sid));
                // Links made for this request end with this sign-in (BUG-218): the stamp is read only when one is made.
                var services = ctx.HttpContext.RequestServices;
                SignedLinkBinding.Set(ctx.HttpContext, BlueIdKeys.Of(caller.Sid), () => services.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>()
                    .Users.IgnoreQueryFilters().Where(u => u.Id == userId).Select(u => u.SecurityStamp).FirstOrDefault());
                if (!token.HasScope)
                {
                    // The person used their mail today (usage reports); the admin center acting for them is not their use.
                    await ctx.HttpContext.RequestServices.GetRequiredService<BlueMail.Application.Features.AdminCenter.ActivityRecorder>()
                        .RecordAsync(tenantId, userId, BlueMail.Domain.Identity.LoginProtocol.Web, ctx.HttpContext.RequestAborted);
                }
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

    /// <summary>A B2B guest's token (claim <c>acct = guest</c>, contract 4.1, 5.3): BlueMail serves members only (D52).</summary>
    public static bool IsGuest(ClaimsPrincipal p) => string.Equals(p.FindFirst("acct")?.Value, "guest", StringComparison.Ordinal);

    /// <summary>
    /// The claims of a BlueID user access token (contract 5.3); null for app tokens, guests' tokens (D52) or when a needed claim is missing.
    /// </summary>
    public static CallerClaims? Caller(ClaimsPrincipal p)
    {
        string? One(params string[] types) => types.Select(t => p.FindFirst(t)?.Value).FirstOrDefault(v => !string.IsNullOrEmpty(v));
        if (One("idtyp") is { } typ && typ != "user")
        {
            return null; // application tokens have no person and no mailbox
        }

        if (IsGuest(p))
        {
            return null; // a guest's mailbox is at their home organisation (D52)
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
        // BlueID 1.27 (contract 3.1): the tenant-wide BlueID admin role MAIL_ADMIN ("Mail administrator") is BlueMail's tenant
        // administrator, the same as the application role Mail.Admin (as BlueChat does with CHAT_ADMIN).
        var blueIdAdminRoles = AdminCenterAccess.BlueIdAdminRoles(p);
        if (blueIdAdminRoles.Contains(MailAdminRole))
        {
            roles.Add(AdminRole);
        }

        // docs/13 R8 (BlueID docs/00 D77): BlueID adds no application role for platform operators; the platform administration of
        // mail needs both PLATFORM_ADMIN (only people of BlueID's platform tenant have it) and MAIL_ADMIN in the same token (D49).
        roles.Remove(PlatformRole);
        if (blueIdAdminRoles.Contains(PlatformAdminRole) && blueIdAdminRoles.Contains(MailAdminRole))
        {
            roles.Add(PlatformRole);
        }

        var licenses = p.FindAll("lic").Select(c => c.Value).ToHashSet(StringComparer.Ordinal);
        var person = new BlueIdPerson(sub, tid, email, One("name", ClaimTypes.Name) ?? email, One("locale"), One("zoneinfo"),
            BlueIdDirectoryMirror.MailLicenses.Any(licenses.Contains));
        return new CallerClaims(person, sid, roles);
    }
}
