using System.Buffers.Text;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BlueMail.Infrastructure.Security;

/// <summary>
/// JWTs BlueMail issues to other Blue products (docs/16: the WOPI access token BlueOffice checks through BlueMail's JWKS).
/// ES256 (JWS, RFC 7515/7518) with a P-256 key derived from the master key (HKDF), so every API instance signs with the
/// same key and there is no extra secret to store; rotating BM_MASTER_KEY rotates it. The key id is a hash of the public key.
/// </summary>
public sealed class ProductTokens : IDisposable
{
    private readonly ECDsa _key;

    public ProductTokens(KeyService keys)
    {
        _key = ECDsa.Create();
        _key.ImportParameters(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, D = PrivateScalar(keys) });
        var p = _key.ExportParameters(false);
        X = Base64Url.EncodeToString(p.Q.X);
        Y = Base64Url.EncodeToString(p.Q.Y);
        KeyId = Base64Url.EncodeToString(SHA256.HashData([.. p.Q.X!, .. p.Q.Y!]).AsSpan(0, 12));
    }

    public string KeyId { get; }
    private string X { get; }
    private string Y { get; }

    /// <summary>The JWKS document (RFC 7517) with the one public key.</summary>
    public string Jwks() => new JsonObject
    {
        ["keys"] = new JsonArray(new JsonObject { ["kty"] = "EC", ["crv"] = "P-256", ["x"] = X, ["y"] = Y, ["kid"] = KeyId, ["use"] = "sig", ["alg"] = "ES256" }),
    }.ToJsonString();

    /// <summary>A signed compact JWT. The claims must hold iss, aud, exp; <c>iat</c> is added.</summary>
    public string Sign(JsonObject claims)
    {
        claims["iat"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var header = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new { alg = "ES256", typ = "JWT", kid = KeyId }));
        var body = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(claims.ToJsonString()));
        var input = header + "." + body;
        // IEEE P1363 (r || s) is the JWS encoding of an ES256 signature.
        var signature = _key.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return input + "." + Base64Url.EncodeToString(signature);
    }

    /// <summary>The claims of a token BlueMail signed, when the signature holds, it has not expired and its audience matches.</summary>
    public JsonObject? Verify(string token, string audience, DateTimeOffset? now = null)
    {
        var parts = token.Split('.');
        if (parts.Length != 3 || token.Length > 8192)
        {
            return null;
        }

        try
        {
            var signature = Base64Url.DecodeFromChars(parts[2]);
            if (!_key.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            {
                return null;
            }

            var header = JsonNode.Parse(Base64Url.DecodeFromChars(parts[0]));
            if (header?["alg"]?.GetValue<string>() != "ES256" || JsonNode.Parse(Base64Url.DecodeFromChars(parts[1])) is not JsonObject claims)
            {
                return null;
            }

            var exp = claims["exp"]?.GetValue<long>() ?? 0;
            return exp > (now ?? DateTimeOffset.UtcNow).ToUnixTimeSeconds() && claims["aud"]?.GetValue<string>() == audience ? claims : null;
        }
        catch (Exception e) when (e is FormatException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    public void Dispose() => _key.Dispose();

    /// <summary>A valid P-256 private scalar (1 ≤ d &lt; n) from the master key; a candidate out of range (chance ~2^-32) is derived again.</summary>
    private static byte[] PrivateScalar(KeyService keys)
    {
        var n = BigInteger.Parse("0FFFFFFFF00000000FFFFFFFFFFFFFFFFBCE6FAADA7179E84F3B9CAC2FC632551", System.Globalization.NumberStyles.HexNumber);
        for (var i = 0; ; i++)
        {
            var d = keys.DeriveKey("product-token-es256:" + i);
            var v = new BigInteger(d, isUnsigned: true, isBigEndian: true);
            if (v > 0 && v < n)
            {
                return d;
            }
        }
    }
}
