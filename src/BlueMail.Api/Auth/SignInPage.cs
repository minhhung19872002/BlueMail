using System.Globalization;
using System.Net;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using BlueMail.Infrastructure.Localization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace BlueMail.Api.Auth;

/// <summary>
/// What a person sees when signing in does not work now. The browser itself opens /signin and /signin-oidc, so a problem JSON would be
/// the whole page, with no way on (BUG-1043). No script and nothing loaded: it also shows while the web app is away.
/// </summary>
internal static class SignInPage
{
    private static readonly HtmlEncoder Html = HtmlEncoder.Create(UnicodeRanges.All);

    /// <summary>BlueID is away: the same sign-in works in a moment.</summary>
    public static Task UnavailableAsync(HttpContext http, AuthenticationProperties? sent)
    {
        http.Response.Headers.RetryAfter = "10";
        return WriteAsync(http, sent, HttpStatusCode.ServiceUnavailable, "error.signin_unavailable");
    }

    /// <summary>Cancelled, too slow, or answered from an old page.</summary>
    public static Task UnfinishedAsync(HttpContext http, AuthenticationProperties? sent) =>
        WriteAsync(http, sent, HttpStatusCode.BadRequest, "signin.unfinished");

    /// <summary>BlueID could not be reached or its proxy answered for it.</summary>
    public static bool IsAway(Exception? e, HttpContext http)
    {
        for (; e is not null; e = e.InnerException)
        {
            if (e is BlueIdUnavailableException or HttpRequestException or IOException or InvalidOperationException
                || e is OpenIdConnectProtocolException { InnerException: not null } // an answer that is no JSON: the proxy's own page
                || e is OperationCanceledException && !http.RequestAborted.IsCancellationRequested)
            {
                return true;
            }
        }

        return false;
    }

    private static async Task WriteAsync(HttpContext http, AuthenticationProperties? sent, HttpStatusCode status, string text)
    {
        // Nobody is signed in yet: the language is the one the web app asked BlueID's page for.
        var locale = sent?.Items.TryGetValue("ui_locales", out var asked) == true ? asked : null;
        var language = locale?.Split(' ').FirstOrDefault(l => JsonStringLocalizerFactory.Languages.Contains(l, StringComparer.OrdinalIgnoreCase))
            ?? JsonStringLocalizerFactory.Fallback;
        var culture = CultureInfo.GetCultureInfo(language);
        string T(string key) => Html.Encode(JsonStringLocalizerFactory.Get(key, culture));

        var retry = "/signin?returnTo=" + Uri.EscapeDataString(BlueIdBff.LocalPath(sent?.RedirectUri))
            + (locale is null ? "" : "&ui_locales=" + Uri.EscapeDataString(locale));
        http.Response.StatusCode = (int)status;
        http.Response.ContentType = "text/html; charset=utf-8";
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
        await http.Response.WriteAsync($$"""
            <!doctype html>
            <html lang="{{culture.Name}}">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>BlueMail</title>
            <style>
            :root { color-scheme: light dark; }
            body { margin: 0; min-height: 100vh; display: grid; place-items: center; font: 16px/1.5 "Segoe UI", system-ui, sans-serif; }
            main { max-width: 26rem; padding: 1.5rem; text-align: center; }
            h1 { font-size: 1.25rem; }
            a { display: inline-block; min-height: 44px; line-height: 44px; padding: 0 1.5rem; border-radius: 4px; background: #0f6cbd; color: #fff; text-decoration: none; }
            </style>
            </head>
            <body><main><h1>BlueMail</h1><p>{{T(text)}}</p><a href="{{Html.Encode(retry)}}">{{T("signin.retry")}}</a></main></body>
            </html>
            """, http.RequestAborted);
    }
}
