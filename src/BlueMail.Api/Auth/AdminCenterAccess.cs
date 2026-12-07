using System.Net;
using System.Security.Claims;
using System.Text.Json;
using BlueMail.Application.Common;
using BlueMail.Application.Web;

namespace BlueMail.Api.Auth;

/// <summary>What the bearer token says about the admin center (BlueAdmin, docs/00 D42).</summary>
/// <param name="IsApp">The admin center's own token for one tenant (role AdminCenter.Read, no person).</param>
/// <param name="HasScope">A delegated token with the scope mail.admin: BlueAdmin acting for an administrator.</param>
/// <param name="IsSupport">A BlueID support session (act.bid_support): read only here.</param>
public sealed record AdminCenterToken(bool IsApp, bool HasScope, bool IsSupport);

/// <summary>
/// Tokens of the admin center reach <c>/blueadmin/v1</c> and nothing else; BlueMail's own tokens never reach it (docs/00 D42). Who may
/// do what there is BlueMail's decision (BlueAdmin contract 2.3): BlueMail administrators (Mail.Admin, Mail.PlatformAdmin) and BlueID
/// global administrators of the tenant; compliance readers read the audit; the admin center's own token reads status only.
/// </summary>
public static class AdminCenterAccess
{
    private const string ItemKey = "bm.admincenter";

    public static void Set(HttpContext http, AdminCenterToken token) => http.Items[ItemKey] = token;

    public static AdminCenterToken? Get(HttpContext http) => http.Items.TryGetValue(ItemKey, out var v) ? v as AdminCenterToken : null;

    /// <summary>The tenant of an admin center application token (idtyp app, role AdminCenter.Read); null for any other token.</summary>
    public static string? AppTenant(ClaimsPrincipal p) =>
        p.FindFirst("idtyp")?.Value == "app" && Roles(p).Contains(AdminCenterContract.AppRole) && p.FindFirst("tid")?.Value is { Length: > 0 } tid ? tid : null;

    public static AdminCenterToken Read(ClaimsPrincipal p)
    {
        var scopes = (p.FindFirst("scp")?.Value ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return new AdminCenterToken(IsApp: false, HasScope: scopes.Contains(AdminCenterContract.Scope, StringComparer.Ordinal), IsSupport: IsSupportSession(p));
    }

    /// <summary>BlueID administrator roles of the whole tenant (claim bid_admin_roles, BlueID contract 1.22); unknown codes are kept and ignored.</summary>
    public static IReadOnlySet<string> BlueIdAdminRoles(ClaimsPrincipal p) =>
        p.FindAll("bid_admin_roles").Select(c => c.Value).ToHashSet(StringComparer.Ordinal);

    public static IReadOnlySet<string> PermissionsFor(IReadOnlySet<string> roles, IReadOnlySet<string> blueIdAdminRoles)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        if (roles.Contains(BlueIdApiAuthentication.AdminRole) || roles.Contains(BlueIdApiAuthentication.PlatformRole)
            || blueIdAdminRoles.Contains(AdminCenterContract.GlobalAdminRole))
        {
            set.UnionWith(Permissions.AdminCenter);
        }
        else if (roles.Contains(BlueIdApiAuthentication.ComplianceRole))
        {
            set.Add(Permissions.AdminCenterAudit);
        }

        return set;
    }

    private static HashSet<string> Roles(ClaimsPrincipal p) =>
        p.FindAll("roles").Concat(p.FindAll(ClaimTypes.Role)).Select(c => c.Value).ToHashSet(StringComparer.Ordinal);

    /// <summary>BlueID contract 5.3: a support session's token carries <c>act</c> with <c>bid_support = true</c>.</summary>
    private static bool IsSupportSession(ClaimsPrincipal p)
    {
        if (p.FindFirst("act")?.Value is not { Length: > 0 } act)
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(act);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("bid_support", out var s) && s.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return true; // an act claim we cannot read: someone acts for the person, so no writes
        }
    }
}

/// <summary>Every answer under /blueadmin, errors included, names the contract version BlueMail implements (BlueAdmin contract 1).</summary>
internal sealed class AdminCenterVersionHeader(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext http)
    {
        if (AdminCenterContract.IsPath(http.Request.Path))
        {
            http.Response.OnStarting(() =>
            {
                http.Response.Headers[AdminCenterContract.VersionHeader] = AdminCenterContract.Version;
                return Task.CompletedTask;
            });
        }

        return next(http);
    }
}

/// <summary>
/// Runs after authentication. A token with the scope mail.admin is BlueAdmin's: it opens /blueadmin only, never mail, settings or the
/// web console, even for an administrator's own mailbox. /blueadmin in turn takes only such tokens (and the admin center's own), so a
/// BlueMail web session cannot use it. A support session may read but not change anything there.
/// </summary>
internal sealed class AdminCenterScopeGate(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext http)
    {
        var token = AdminCenterAccess.Get(http);
        var adminPath = AdminCenterContract.IsPath(http.Request.Path);
        if (token is { HasScope: true } && !adminPath)
        {
            await Problems.WriteAsync(http, HttpStatusCode.Forbidden, "insufficient_scope");
            return;
        }

        if (adminPath && token is { IsApp: false, HasScope: false })
        {
            await Problems.WriteAsync(http, HttpStatusCode.Forbidden, "insufficient_scope");
            return;
        }

        // The admin center's own token is for background status reads (BlueAdmin contract 2.2) and notification mail (9.1).
        if (adminPath && token is { IsApp: true } && !(HttpMethods.IsGet(http.Request.Method) && AppReadable(http.Request.Path))
            && !(HttpMethods.IsPost(http.Request.Method) && http.Request.Path.Equals(AppNotificationPath, StringComparison.OrdinalIgnoreCase)))
        {
            await Problems.WriteAsync(http, HttpStatusCode.Forbidden, "insufficient_scope");
            return;
        }

        if (adminPath && token is { IsSupport: true } && !HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method))
        {
            await Problems.WriteAsync(http, HttpStatusCode.Forbidden, "support_session_read_only");
            return;
        }

        await next(http);
    }

    private static readonly string[] AppPaths = ["/blueadmin/v1/health", "/blueadmin/v1/summary", "/blueadmin/v1/reports"];

    private static readonly PathString AppNotificationPath = AdminCenterContract.PathPrefix + "/v1/notifications/mail";

    private static bool AppReadable(PathString path) => AppPaths.Any(p => path.StartsWithSegments(p, StringComparison.OrdinalIgnoreCase));
}
