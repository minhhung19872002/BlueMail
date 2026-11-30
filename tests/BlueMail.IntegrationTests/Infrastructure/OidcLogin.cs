using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BlueMail.IntegrationTests.Infrastructure;

/// <summary>
/// Drives the real browser flow against BlueID: /connect/authorize -> login page (antiforgery) ->
/// authorization code -> /connect/token with PKCE. Returns an access token for the API.
/// </summary>
public static partial class OidcLogin
{
    public const string Redirect = StackFixture.WebUrl + "/auth/callback";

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
        if (user.IsPlatformAdmin)
        {
            roles.Add("Mail.PlatformAdmin");
        }

        if (user.IsTenantAdmin)
        {
            roles.Add("Mail.Admin");
        }

        return stack.BlueId.UserToken(user.Id.ToString(), user.TenantId.ToString(), user.PrimaryEmail, [.. roles], ["mail.standard"], tweak: c =>
        {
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

    public static async Task<HttpResponseMessage> PostLoginAsync(StackFixture stack, string email, string password)
    {
        var browser = stack.Identity.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
        var page = await (await browser.GetAsync("/account/login")).Content.ReadAsStringAsync();
        var token = Antiforgery().Match(page).Groups[1].Value;
        return await browser.PostAsync("/account/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Email"] = email,
            ["Password"] = password,
            ["__RequestVerificationToken"] = token,
        }));
    }

    public static HttpClient ApiClient(StackFixture stack, string accessToken)
    {
        var c = stack.Api.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return c;
    }

    private static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    [GeneratedRegex("name=\"__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)\"")]
    private static partial Regex Antiforgery();
}
