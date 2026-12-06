using System.Globalization;
using Microsoft.AspNetCore.Http;

namespace BlueMail.Application.Web;

/// <summary>
/// BlueAdmin's product admin contract (BlueAdmin docs/05, docs/00 D42): where it is served, which version BlueMail implements, and
/// the language its texts are in. BlueAdmin knows nothing of BlueMail's inside; everything it shows comes through here.
/// </summary>
public static class AdminCenterContract
{
    public const string PathPrefix = "/blueadmin";
    public const string Version = "1.0";
    public const string VersionHeader = "BlueAdmin-Contract";

    /// <summary>Delegated scope of BlueMail's resource that only the admin center gets (BlueID contract 1.23, B-04).</summary>
    public const string Scope = "mail.admin";

    /// <summary>App role of the admin center's own tokens for one tenant (BlueID contract 1.23, B-06).</summary>
    public const string AppRole = "AdminCenter.Read";

    /// <summary>BlueID administrator role of the whole tenant (claim bid_admin_roles, BlueID contract 1.22) the contract counts as admin.</summary>
    public const string GlobalAdminRole = "GLOBAL_ADMIN";

    public static bool IsPath(PathString path) => path.StartsWithSegments(PathPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The contract's texts follow Accept-Language (BlueAdmin sends en or vi, maybe with a region), not the caller's BlueMail settings:
    /// they are shown inside BlueAdmin. Anything else is English.
    /// </summary>
    public static CultureInfo Culture(HttpContext http)
    {
        foreach (var lang in http.Request.GetTypedHeaders().AcceptLanguage.OrderByDescending(l => l.Quality ?? 1))
        {
            var tag = lang.Value.Value ?? "";
            if (tag.StartsWith("vi", StringComparison.OrdinalIgnoreCase))
            {
                return CultureInfo.GetCultureInfo("vi");
            }

            if (tag.StartsWith("en", StringComparison.OrdinalIgnoreCase))
            {
                return CultureInfo.GetCultureInfo("en");
            }
        }

        return CultureInfo.GetCultureInfo("en");
    }
}
