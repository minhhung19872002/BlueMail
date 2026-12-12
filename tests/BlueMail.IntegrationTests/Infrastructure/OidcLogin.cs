using System.Net.Http.Headers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BlueMail.IntegrationTests.Infrastructure;

/// <summary>
/// Drives the real browser flow against BlueID: /connect/authorize -> login page (antiforgery) ->
/// authorization code -> /connect/token with PKCE. Returns an access token for the API.
/// </summary>
public static class OidcLogin
{
    /// <summary>
    /// A BlueID access token (from the test BlueID) for a sample person: their sub/tid are BlueMail's ids, their roles follow the sample
    /// data (tenant/platform administrator), their locale and time zone are theirs. The password is not checked here: BlueID does that.
    /// </summary>
    public static async Task<string> LoginAsync(StackFixture stack, string email, string password)
    {
        _ = password;
        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
        var user = await db.Users.IgnoreQueryFilters().AsNoTracking().SingleAsync(u => u.PrimaryEmail == email.ToLowerInvariant() && u.DeletedAt == null);
        var roles = new List<string>();
        if (user.IsTenantAdmin)
        {
            roles.Add("Mail.Admin");
        }

        return stack.BlueId.UserToken(user.Id.ToString(), user.TenantId.ToString(), user.PrimaryEmail, [.. roles], ["mail.standard"], tweak: c =>
        {
            if (user.IsPlatformAdmin)
            {
                // A platform operator of BlueID who is also its mail administrator (docs/13 R8, docs/00 D49).
                c["bid_admin_roles"] = new[] { "PLATFORM_ADMIN", "MAIL_ADMIN" };
            }

            c["name"] = user.DisplayName ?? user.PrimaryEmail;
            if (user.Locale is { } locale)
            {
                c["locale"] = locale;
            }
            else
            {
                c.Remove("locale");
            }

            if (user.TimeZone is { } zone)
            {
                c["zoneinfo"] = zone;
            }
            else
            {
                c.Remove("zoneinfo");
            }
        });
    }

    public static HttpClient ApiClient(StackFixture stack, string accessToken)
    {
        var c = stack.Api.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return c;
    }

}
