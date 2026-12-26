using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;

namespace BlueMail.Application.Features.Migration;

/// <summary>Microsoft 365 app-only access for an import: the Entra ID tenant, the application and its client secret.</summary>
public sealed record M365AppDto(string TenantId, string ClientId, string ClientSecret);

/// <summary>
/// Access tokens for IMAP to Exchange Online without each person's password (docs/14 section 9): the OAuth 2.0 client
/// credentials grant at Microsoft's identity platform for the scope https://outlook.office365.com/.default. The application
/// needs the IMAP.AccessAsApp permission and, per mailbox, FullAccess (Exchange: New-ServicePrincipal, Add-MailboxPermission).
/// Only the fixed authority is contacted (BM_M365_AUTHORITY, default https://login.microsoftonline.com); the tenant is checked to
/// be a GUID or a domain name before it becomes a path segment.
/// </summary>
public sealed partial class M365AppTokens(IConfiguration cfg)
{
    public const string Scope = "https://outlook.office365.com/.default";

    /// <summary>Tests reach a fake identity platform through an in-memory handler.</summary>
    public HttpMessageHandler? BackchannelHandler { get; set; }

    private string Authority => (cfg["BM_M365_AUTHORITY"] is { Length: > 0 } a ? a : "https://login.microsoftonline.com").TrimEnd('/');

    public static bool IsTenant(string? tenant) => tenant is { Length: > 0 and <= 253 } && (Guid.TryParse(tenant, out _) || DomainName().IsMatch(tenant));

    public static bool IsClientId(string? clientId) => Guid.TryParse(clientId, out _);

    /// <summary>An access token, or null when the identity platform refuses the application (wrong tenant, id or secret, no consent).</summary>
    public async Task<string?> TokenAsync(string tenant, string clientId, string secret, CancellationToken ct)
    {
        if (!IsTenant(tenant) || !IsClientId(clientId))
        {
            return null;
        }

        using var http = BackchannelHandler is { } h ? new HttpClient(h, disposeHandler: false) : new HttpClient();
        http.Timeout = TimeSpan.FromSeconds(30);
        using var body = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials", ["client_id"] = clientId, ["client_secret"] = secret, ["scope"] = Scope,
        });
        using var response = await http.PostAsync($"{Authority}/{Uri.EscapeDataString(tenant)}/oauth2/v2.0/token", body, ct);
        RefusedOrAway(response);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return json.RootElement.TryGetProperty("access_token", out var token) && token.GetString() is { Length: > 0 } t ? t : null;
    }

    /// <summary>
    /// A token endpoint that is busy or down (429, 5xx) says nothing about the application: a lost connection, not a refusal that sends the
    /// administrator looking for a wrong secret. Without a status code: it is not the answer to one message of a move.
    /// </summary>
    internal static void RefusedOrAway(HttpResponseMessage response)
    {
        if (response.StatusCode == System.Net.HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
        {
            throw new HttpRequestException($"The token endpoint answered {(int)response.StatusCode}");
        }
    }

    [GeneratedRegex(@"^(?=.{1,253}$)([a-zA-Z0-9]([a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?\.)+[a-zA-Z]{2,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex DomainName();
}

/// <summary>Signs an import's IMAP connection in: the person's (app) password, or a Microsoft 365 application token.</summary>
internal static class ImportSignIn
{
    public static async Task SignInAsync(BlueMail.Protocols.Imap.ImapClient client, string username, string secret, string? oauthTenant, string? oauthClientId,
        M365AppTokens tokens, CancellationToken ct)
    {
        if (oauthClientId is null)
        {
            await client.LoginAsync(username, secret, ct);
            return;
        }

        var token = await tokens.TokenAsync(oauthTenant ?? "", oauthClientId, secret, ct) ?? throw new ImportFailedException("import_app_refused");
        await client.AuthenticateXOAuth2Async(username, token, ct);
    }
}
