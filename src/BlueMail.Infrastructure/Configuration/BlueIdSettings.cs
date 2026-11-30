using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;

namespace BlueMail.Infrastructure.Configuration;

/// <summary>Who signs people in: the embedded BlueID (until docs/13 step B7) or the shared BlueID service.</summary>
public enum IdentityMode { Embedded, BlueId }

/// <summary>
/// The shared BlueID (docs/13, contract 1.18): issuer, BlueMail's resource and client, the client's private key file (kept
/// outside the repository) and, in development, the Caddy CA to trust for BlueID only and host overrides. BM_IDENTITY selects
/// the mode during the move; no release ships with the switch (docs/00 D37).
/// </summary>
public sealed class BlueIdSettings
{
    public IdentityMode Mode { get; init; } = IdentityMode.Embedded;

    /// <summary>Issuer exactly as in discovery, with the trailing slash (e.g. https://id.blue.test:54443/).</summary>
    public string Issuer { get; init; } = "";

    /// <summary>BlueMail's resource identifier: the aud of its access tokens and SETs (e.g. https://api.mail.blue.test).</summary>
    public string Resource { get; init; } = "";

    public string ClientId { get; init; } = "bluemail";
    public string KeyId { get; init; } = "bluemail-1";
    public string PrivateKeyPem { get; init; } = "";

    /// <summary>Bearer BlueID sends with pushed events, when the resource is configured with one.</summary>
    public string? EventBearerToken { get; init; }

    /// <summary>Development only: a CA certificate (PEM) trusted for connections to BlueID, nothing else.</summary>
    public string? CaFile { get; init; }

    /// <summary>Development only: "id.blue.test=127.0.0.1" style overrides for reaching BlueID without a hosts entry.</summary>
    public IReadOnlyDictionary<string, string> DevHosts { get; init; } = new Dictionary<string, string>();

    public bool Enabled => Mode == IdentityMode.BlueId;

    public static BlueIdSettings Load(IConfiguration config)
    {
        var mode = (config["BM_IDENTITY"] ?? "embedded").Trim().ToLowerInvariant() switch
        {
            "embedded" => IdentityMode.Embedded,
            "blueid" => IdentityMode.BlueId,
            var other => throw new InvalidOperationException($"BM_IDENTITY must be 'embedded' or 'blueid', not '{other}'."),
        };
        if (mode == IdentityMode.Embedded)
        {
            return new BlueIdSettings();
        }

        string Required(string key) => config[key] is { Length: > 0 } v
            ? v
            : throw new InvalidOperationException($"Required environment variable {key} is not set (BM_IDENTITY=blueid). See docs/04.");

        var issuer = Required("BM_BLUEID_ISSUER");
        var keyFile = Required("BM_BLUEID_KEY_FILE");
        return new BlueIdSettings
        {
            Mode = mode,
            Issuer = issuer.EndsWith('/') ? issuer : issuer + "/",
            Resource = Required("BM_BLUEID_RESOURCE").TrimEnd('/'),
            ClientId = config["BM_BLUEID_CLIENT_ID"] ?? "bluemail",
            KeyId = config["BM_BLUEID_KEY_ID"] ?? "bluemail-1",
            PrivateKeyPem = File.ReadAllText(keyFile),
            EventBearerToken = config["BM_BLUEID_EVENT_TOKEN"] is { Length: > 0 } t ? t : null,
            CaFile = config["BM_BLUEID_CA_FILE"] is { Length: > 0 } ca ? ca : null,
            DevHosts = ParseHosts(config["BM_BLUEID_DEV_HOSTS"]),
        };
    }

    /// <summary>"a=127.0.0.1, b=10.0.0.2" → host to address.</summary>
    public static IReadOnlyDictionary<string, string> ParseHosts(string? value) =>
        (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.Split('=', 2, StringSplitOptions.TrimEntries))
            .Where(p => p.Length == 2 && p[0].Length > 0 && System.Net.IPAddress.TryParse(p[1], out _))
            .ToDictionary(p => p[0], p => p[1], StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// BlueMail's Guid keys for BlueID's opaque <c>sub</c> and <c>tid</c> (docs/00 D38): a UUID string is used as it is, anything
/// else maps to a name-based UUID v5 (RFC 9562) in BlueMail's own namespace. The same string always gives the same key.
/// </summary>
public static class BlueIdKeys
{
    /// <summary>The namespace of BlueMail's v5 keys (fixed forever: changing it would move every mailbox).</summary>
    public static readonly Guid Namespace = new("6b0e4f62-2f7a-4c1e-9f0a-b1e3c0d4a5f6");

    public static Guid Of(string opaque)
    {
        ArgumentException.ThrowIfNullOrEmpty(opaque);
        if (Guid.TryParseExact(opaque, "D", out var g) && opaque == g.ToString("D"))
        {
            return g; // lower-case canonical UUID: the key is the sub itself
        }

        return V5(Namespace, opaque);
    }

    /// <summary>RFC 9562 5.5: SHA-1 of the namespace (network order) and the UTF-8 name, version 5, variant 10.</summary>
    public static Guid V5(Guid nameSpace, string value)
    {
        var ns = nameSpace.ToByteArray(bigEndian: true);
        var name = Encoding.UTF8.GetBytes(value);
        var input = new byte[ns.Length + name.Length];
        ns.CopyTo(input, 0);
        name.CopyTo(input, ns.Length);
#pragma warning disable CA5350 // SHA-1 is what RFC 9562 prescribes for v5 names; not used for security.
        var hash = SHA1.HashData(input);
#pragma warning restore CA5350
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash.AsSpan(0, 16), bigEndian: true);
    }
}
