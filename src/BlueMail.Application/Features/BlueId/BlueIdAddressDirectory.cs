using System.Net;
using System.Text.Json;
using BlueID.AspNetCore;
using BlueMail.Infrastructure.Configuration;
using BlueMail.MailStore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace BlueMail.Application.Features.BlueId;

/// <summary>
/// Contract 10 <c>GET /internal/v1/users/by-address</c> for the MX (docs/13 3.5): the owner of an address BlueMail's copy does
/// not know. Answers (found and not found) are kept for a minute: a burst of mail to one address asks BlueID once.
/// When BlueID cannot be reached the caller gets an exception, so the MX answers with a temporary failure, never "no such user".
/// </summary>
public sealed class BlueIdAddressDirectory(IHttpClientFactory http, BlueIdTokenClient tokens, BlueIdSettings settings, IMemoryCache cache,
    ILogger<BlueIdAddressDirectory> log) : IAddressDirectory
{
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(60);
    public const string Scope = "internal.users.lookup";

    /// <summary>Contract 10: client-credentials token for <c>{issuer}/directory</c>.</summary>
    public string Audience => settings.Issuer.TrimEnd('/') + "/directory";

    public Guid TenantKey(string tid) => BlueIdKeys.Of(tid);

    public async Task<DirectoryAddress?> FindAsync(string address, CancellationToken ct)
    {
        var key = ("bid-by-address", address.ToLowerInvariant());
        if (cache.TryGetValue(key, out DirectoryAddress? hit))
        {
            return hit;
        }

        var token = await tokens.GetAsync(Audience, Scope, ct);
        using var client = http.CreateClient(BlueIdDefaults.HttpClient);
        using var request = new HttpRequestMessage(HttpMethod.Get, settings.Issuer + "internal/v1/users/by-address?address=" + Uri.EscapeDataString(address));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request, ct);
        DirectoryAddress? found = null;
        if (response.StatusCode != HttpStatusCode.NotFound)
        {
            if (!response.IsSuccessStatusCode)
            {
                log.LogWarning("BlueID by-address answered {Status}", (int)response.StatusCode);
                throw new HttpRequestException("BlueID by-address " + (int)response.StatusCode, null, response.StatusCode);
            }

            found = Parse(await response.Content.ReadAsStringAsync(ct));
        }

        cache.Set(key, found, CacheFor);
        return found;
    }

    /// <summary>{ success, data: { sub | groupId, tid, status?, primary, isAlias } }.</summary>
    public static DirectoryAddress? Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var data = root.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object ? d : root;
        string? Str(string name) => data.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        if (Str("tid") is not { } tid || Str("primary") is not { } primary)
        {
            return null;
        }

        var alias = data.TryGetProperty("isAlias", out var a) && a.ValueKind == JsonValueKind.True;
        return new DirectoryAddress(Str("sub"), Str("groupId"), tid, Str("status"), primary, alias);
    }
}
