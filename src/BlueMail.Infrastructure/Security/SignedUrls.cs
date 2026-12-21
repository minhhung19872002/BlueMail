using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace BlueMail.Infrastructure.Security;

public enum SignedKind { Part, Zip, Raw, Image, Export }

/// <summary>
/// What a signed URL grants. Short-lived; bound to the user and mailbox that were authorised, and to the sign-in it was made in
/// (session and the user's security stamp): signing out, or BlueID ending the person's sessions, ends the links too (BUG-218).
/// </summary>
public sealed record SignedGrant(SignedKind Kind, Guid TenantId, Guid UserId, Guid MailboxId, Guid MessageId, string? Part, string? Url, bool Download, long Expires,
    Guid Session = default, string? Stamp = null);

/// <summary>The sign-in of the current request, for the links made while answering it (set by the API's authentication).</summary>
public static class SignedLinkBinding
{
    private const string Key = "bm.signed-link";

    /// <summary><paramref name="stamp"/> is read at most once per request, and only when a link is made.</summary>
    public static void Set(HttpContext http, Guid session, Func<string?> stamp) => http.Items[Key] = (session, new Lazy<string?>(stamp));

    public static (Guid Session, string? Stamp)? Get(HttpContext http) =>
        http.Items.TryGetValue(Key, out var v) && v is (Guid session, Lazy<string?> stamp) ? (session, stamp.Value) : null;
}

/// <summary>
/// Capability URLs for content that the browser fetches without the bearer token: inline images inside the
/// sandboxed message iframe, attachment downloads, and proxied remote images (PROMPT 6.3). Format:
/// base64url(json) "." base64url(HMAC-SHA256). The image proxy only fetches URLs that BlueMail itself signed,
/// so it can never be used as an open proxy.
/// </summary>
public sealed class SignedUrls(KeyService keys, IHttpContextAccessor? http = null)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(2);
    private readonly byte[] _key = keys.DeriveKey("signed-url");

    public string Sign(SignedGrant grant)
    {
        if (grant.Stamp is null && http?.HttpContext is { } context && SignedLinkBinding.Get(context) is { Stamp: not null } sign)
        {
            grant = grant with { Session = sign.Session, Stamp = StampTag(sign.Stamp) };
        }

        var payload = JsonSerializer.SerializeToUtf8Bytes(grant);
        return Base64Url.EncodeToString(payload) + "." + Base64Url.EncodeToString(HMACSHA256.HashData(_key, payload));
    }

    /// <summary>
    /// What a link carries of the security stamp: the payload is signed, not encrypted, and a pasted or forwarded link must not show the
    /// stamp itself (BUG-408). A change of the stamp still changes the tag, which is all the check needs.
    /// </summary>
    public static string StampTag(string stamp) =>
        Base64Url.EncodeToString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("bluemail.link-stamp\0" + stamp)));

    public static SignedGrant Grant(SignedKind kind, Guid tenant, Guid user, Guid mailbox, Guid message, string? part = null, string? url = null, bool download = false,
        TimeSpan? lifetime = null) =>
        new(kind, tenant, user, mailbox, message, part, url, download, DateTimeOffset.UtcNow.Add(lifetime ?? Lifetime).ToUnixTimeSeconds());

    /// <summary>Null when malformed, tampered with or expired.</summary>
    public SignedGrant? Verify(string token, DateTimeOffset? now = null)
    {
        var dot = token.IndexOf('.');
        if (dot <= 0 || token.Length > 8192)
        {
            return null;
        }

        try
        {
            var payload = Base64Url.DecodeFromChars(token.AsSpan(0, dot));
            var mac = Base64Url.DecodeFromChars(token.AsSpan(dot + 1));
            if (!CryptographicOperations.FixedTimeEquals(mac, HMACSHA256.HashData(_key, payload)))
            {
                return null;
            }

            var grant = JsonSerializer.Deserialize<SignedGrant>(payload);
            return grant is null || grant.Expires < (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds() ? null : grant;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return null;
        }
    }
}
