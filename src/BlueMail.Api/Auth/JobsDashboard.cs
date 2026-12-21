using System.Globalization;
using System.Security.Cryptography;
using BlueMail.Infrastructure.Security;
using Hangfire.Dashboard;
using Microsoft.AspNetCore.DataProtection;

namespace BlueMail.Api.Auth;

/// <summary>
/// Access to the Hangfire dashboard (PROMPT 9: platform administrators only). The browser opens it without the API's
/// bearer token, so a platform administrator first asks the API for a short-lived, signed cookie bound to their session
/// (POST /api/v1/admin/platform/jobs-dashboard); every dashboard request checks the cookie and the session again
/// against BlueID's revocations (signed out, disabled: no access).
/// </summary>
public sealed class JobsDashboard : IDashboardAsyncAuthorizationFilter
{
    public const string Path = "/hangfire";
    public const string CookieName = "bm_jobs";
    public const string Purpose = "BlueMail.JobsDashboard.v1";
    // No longer than a BlueID access token (15 min): the platform role is only in the token, and BlueID sends no event when it is
    // taken away, so a longer ticket outlived the role (BUG-241). The web asks for a new one each time the dashboard is opened.
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    public static string Issue(IDataProtectionProvider dp, Guid userId, Guid sessionId, string stamp, DateTimeOffset now) =>
        dp.CreateProtector(Purpose).Protect(string.Join('|', userId.ToString("N"), sessionId.ToString("N"), stamp,
            (now + Lifetime).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)));

    /// <summary>
    /// A change (retry, delete, trigger) only from the dashboard's own pages: the ticket is SameSite=Strict, which a page of another app
    /// on the same site (*.company domain) still sends with its form (BUG-404). Reading stays open to the ticket alone.
    /// </summary>
    public static bool SameOriginOrRead(HttpRequest request)
    {
        if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method))
        {
            return true;
        }

        if (request.Headers["Sec-Fetch-Site"] is [{ } site] && site != "same-origin")
        {
            return false;
        }

        return request.Headers.Origin is not [{ } origin]
               || string.Equals(origin.TrimEnd('/'), request.Scheme + "://" + request.Host.Value, StringComparison.OrdinalIgnoreCase);
    }

    public async Task<bool> AuthorizeAsync(DashboardContext context)
    {
        var http = context.GetHttpContext();
        if (!SameOriginOrRead(http.Request) || http.Request.Cookies[CookieName] is not { Length: > 0 } cookie)
        {
            return false;
        }

        string[] parts;
        try
        {
            parts = http.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector(Purpose).Unprotect(cookie).Split('|');
        }
        catch (CryptographicException)
        {
            return false;
        }

        if (parts.Length != 4 || !Guid.TryParseExact(parts[0], "N", out var userId) || !Guid.TryParseExact(parts[1], "N", out var sessionId)
            || !long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var expires)
            || DateTimeOffset.FromUnixTimeSeconds(expires) < DateTimeOffset.UtcNow)
        {
            return false;
        }

        // The ticket was given to a Mail.PlatformAdmin (docs/13 R8); it ends with the person's revocations (new stamp in BlueMail's
        // copy) or the end of that BlueID session.
        var db = http.RequestServices.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
        var stamp = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstOrDefaultAsync(
            Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.Users).Where(u => u.Id == userId && u.DeletedAt == null)
                .Select(u => u.SecurityStamp), http.RequestAborted);
        return stamp == parts[2]
            && !await http.RequestServices.GetRequiredService<BlueMail.Application.Features.BlueId.BlueIdMailRevocations>().IsSessionRevokedAsync(sessionId);
    }
}
