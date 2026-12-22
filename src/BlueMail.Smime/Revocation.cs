using System.Formats.Asn1;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace BlueMail.Smime;

/// <summary>
/// Revocation of a certificate by its issuer: OCSP (RFC 6960) first, then CRLs (RFC 5280 5), each from the URLs in the
/// certificate, fetched by the caller (so the application decides which addresses may be reached). A certificate that names
/// neither is not revocable and counts as good. Answers are checked: the OCSP response must be signed by the issuer or by a
/// responder the issuer delegated (id-kp-OCSPSigning), the CRL by the issuer; stale answers (past nextUpdate) count as none.
/// </summary>
public sealed class RevocationChecker(RevocationChecker.Fetch fetch, TimeProvider? clock = null)
{
    /// <summary>GET (body null) or POST of an HTTP URL; null when there is no usable answer.</summary>
    public delegate Task<byte[]?> Fetch(Uri url, byte[]? body, string? contentType, CancellationToken ct);

    private const string OidOcsp = "1.3.6.1.5.5.7.48.1";
    private const string OidOcspBasic = "1.3.6.1.5.5.7.48.1.1";
    private const string OidOcspSigning = "1.3.6.1.5.5.7.3.9";
    private const string OidSha1 = "1.3.14.3.2.26";
    private const string OidCrlDistributionPoints = "2.5.29.31";
    private const string OidIssuingDistributionPoint = "2.5.29.28";
    private const string OidDeltaCrl = "2.5.29.27";
    private static readonly TimeSpan Skew = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long "good" holds when the responder does not say (RFC 6960 4.2.2.1: such a responder always has newer information). Without
    /// it an answer from before the revocation could be played back for ever, as OCSP goes over plain http (BUG-477).
    /// </summary>
    public static readonly TimeSpan MaxAgeWithoutEnd = TimeSpan.FromDays(1);

    /// <summary>OCSP addresses, and CRL addresses, of one certificate that are asked.</summary>
    public const int MaxAddresses = 3;

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<RevocationResult> CheckAsync(X509Certificate2 cert, X509Certificate2 issuer, CancellationToken ct = default)
    {
        var ocsp = OcspUrls(cert);
        var crl = CrlUrls(cert);
        if (ocsp.Count == 0 && crl.Count == 0)
        {
            return RevocationResult.Good;
        }

        foreach (var url in ocsp.Take(MaxAddresses))
        {
            var answer = await OcspAsync(url, cert, issuer, ct);
            if (answer != RevocationResult.Unknown)
            {
                return answer;
            }
        }

        foreach (var url in crl.Take(MaxAddresses))
        {
            var answer = await CrlAsync(url, cert, issuer, ct);
            if (answer != RevocationResult.Unknown)
            {
                return answer;
            }
        }

        return RevocationResult.Unknown;
    }

    public static IReadOnlyList<Uri> OcspUrls(X509Certificate2 cert) =>
        (SmimeCms.ExtensionsOf(cert) ?? []).OfType<X509AuthorityInformationAccessExtension>()
            .SelectMany(e => e.EnumerateUris(OidOcsp))
            .Select(u => Uri.TryCreate(u, UriKind.Absolute, out var x) ? x : null)
            .Where(u => u is { Scheme: "http" or "https" }).Cast<Uri>().ToList();

    public static IReadOnlyList<Uri> CrlUrls(X509Certificate2 cert)
    {
        var result = new List<Uri>();
        var ext = SmimeCms.ExtensionsOf(cert)?.FirstOrDefault(e => e.Oid?.Value == OidCrlDistributionPoints);
        if (ext is null)
        {
            return result;
        }

        try
        {
            var points = new AsnReader(ext.RawData, AsnEncodingRules.DER).ReadSequence();
            while (points.HasData)
            {
                var dp = points.ReadSequence();
                if (dp.HasData && dp.PeekTag().HasSameClassAndValue(new Asn1Tag(TagClass.ContextSpecific, 0)))
                {
                    result.AddRange(FullName(dp));
                }
            }
        }
        catch (AsnContentException)
        {
            // A damaged extension names no distribution point.
        }

        return result;
    }

    /// <summary>The http(s) addresses of a DistributionPointName (RFC 5280 4.2.1.13), the next value of the reader.</summary>
    private static List<Uri> FullName(AsnReader r)
    {
        var result = new List<Uri>();
        var name = r.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true));
        if (!name.HasData || !name.PeekTag().HasSameClassAndValue(new Asn1Tag(TagClass.ContextSpecific, 0)))
        {
            return result; // nameRelativeToCRLIssuer
        }

        var full = name.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true));
        while (full.HasData)
        {
            var tag = full.PeekTag();
            if (tag.TagClass != TagClass.ContextSpecific || tag.TagValue != 6)
            {
                full.ReadEncodedValue();
            }
            else if (Uri.TryCreate(full.ReadCharacterString(UniversalTagNumber.IA5String, new Asn1Tag(TagClass.ContextSpecific, 6)), UriKind.Absolute, out var u)
                     && u.Scheme is "http" or "https")
            {
                result.Add(u);
            }
        }

        return result;
    }

    /// <summary>
    /// Whether a CRL's extensions leave it a list that speaks for this certificate. CRLs come over plain http: a list for other
    /// certificates of the same issuer, put in the place of the right one, called a revoked certificate good (BUG-461).
    /// </summary>
    private static bool Covers(AsnReader extensions, X509Certificate2 cert)
    {
        while (extensions.HasData)
        {
            var ext = extensions.ReadSequence();
            var oid = ext.ReadObjectIdentifier();
            var critical = ext.HasData && ext.PeekTag() == Asn1Tag.Boolean && ext.ReadBoolean();
            var value = ext.ReadOctetString();
            if (oid == OidDeltaCrl || (critical && oid != OidIssuingDistributionPoint))
            {
                return false; // only the changes since another list, or something we do not know (RFC 5280 5.2)
            }

            if (oid != OidIssuingDistributionPoint)
            {
                continue;
            }

            var scope = new AsnReader(value, AsnEncodingRules.DER).ReadSequence();
            while (scope.HasData)
            {
                var tag = scope.PeekTag();
                if (tag.HasSameClassAndValue(new Asn1Tag(TagClass.ContextSpecific, 0)))
                {
                    if (!FullName(scope).Intersect(CrlUrls(cert)).Any())
                    {
                        return false; // another part of the issuer's list
                    }
                }
                else if (tag.HasSameClassAndValue(new Asn1Tag(TagClass.ContextSpecific, 1)))
                {
                    if (scope.ReadBoolean(new Asn1Tag(TagClass.ContextSpecific, 1))
                        && SmimeCms.ExtensionsOf(cert)?.OfType<X509BasicConstraintsExtension>().Any(b => b.CertificateAuthority) == true)
                    {
                        return false;
                    }
                }
                else
                {
                    return false; // authorities only, some reasons only, indirect (serials of other issuers), attribute certificates only
                }
            }
        }

        return true;
    }

    /// <summary>The DER OCSPRequest for one certificate (SHA-1 CertID, as responders expect; no nonce).</summary>
    public static byte[] OcspRequest(X509Certificate2 cert, X509Certificate2 issuer)
    {
        var w = new AsnWriter(AsnEncodingRules.DER);
        using (w.PushSequence())
        using (w.PushSequence())
        using (w.PushSequence())
        using (w.PushSequence())
        {
            WriteCertId(w, cert, issuer);
        }

        return w.Encode();
    }

    private static void WriteCertId(AsnWriter w, X509Certificate2 cert, X509Certificate2 issuer)
    {
        using (w.PushSequence())
        {
            using (w.PushSequence())
            {
                w.WriteObjectIdentifier(OidSha1);
                w.WriteNull();
            }

#pragma warning disable CA5350 // SHA-1 is what the OCSP CertID uses (RFC 6960 4.1.1, RFC 5019 2.1.1); it identifies, it does not protect
            w.WriteOctetString(SHA1.HashData(issuer.SubjectName.RawData));
            w.WriteOctetString(SHA1.HashData(PublicKeyBits(issuer)));
#pragma warning restore CA5350
            w.WriteIntegerUnsigned(cert.SerialNumberBytes.Span);
        }
    }

    private async Task<RevocationResult> OcspAsync(Uri url, X509Certificate2 cert, X509Certificate2 issuer, CancellationToken ct)
    {
        var response = await fetch(url, OcspRequest(cert, issuer), "application/ocsp-request", ct);
        return response is null ? RevocationResult.Unknown : ReadOcspResponse(response, cert, issuer, _clock.GetUtcNow());
    }

    /// <summary>The status an OCSP response gives the certificate; Unknown when the response is unusable.</summary>
    public static RevocationResult ReadOcspResponse(byte[] der, X509Certificate2 cert, X509Certificate2 issuer, DateTimeOffset now)
    {
        try
        {
            var resp = new AsnReader(der, AsnEncodingRules.BER).ReadSequence();
            if (resp.ReadEnumeratedValue<OcspStatus>() != OcspStatus.Successful || !resp.HasData)
            {
                return RevocationResult.Unknown;
            }

            var bytes = resp.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true)).ReadSequence();
            if (bytes.ReadObjectIdentifier() != OidOcspBasic)
            {
                return RevocationResult.Unknown;
            }

            var basic = new AsnReader(bytes.ReadOctetString(), AsnEncodingRules.DER).ReadSequence();
            var tbs = basic.ReadEncodedValue();
            var sigAlg = basic.ReadSequence();
            var sigOid = sigAlg.ReadObjectIdentifier();
            var signature = basic.ReadBitString(out _);
            var carried = new List<X509Certificate2>();
            if (basic.HasData)
            {
                var certs = basic.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true)).ReadSequence();
                while (certs.HasData)
                {
                    carried.Add(X509CertificateLoader.LoadCertificate(certs.ReadEncodedValue().Span));
                }
            }

            var signer = new[] { issuer }.Concat(carried.Where(c => DelegatedResponder(c, issuer, now)))
                .FirstOrDefault(c => VerifySignature(tbs.Span, sigOid, signature, c));
            if (signer is null)
            {
                return RevocationResult.Unknown;
            }

            var data = new AsnReader(tbs, AsnEncodingRules.DER).ReadSequence();
            if (data.PeekTag().HasSameClassAndValue(new Asn1Tag(TagClass.ContextSpecific, 0)))
            {
                data.ReadEncodedValue(); // version
            }

            data.ReadEncodedValue(); // responderID
            data.ReadGeneralizedTime(); // producedAt
            var wanted = new AsnWriter(AsnEncodingRules.DER);
            WriteCertId(wanted, cert, issuer);
            var wantedId = wanted.Encode();
            var responses = data.ReadSequence();
            while (responses.HasData)
            {
                var single = responses.ReadSequence();
                var id = single.ReadEncodedValue();
                var status = single.PeekTag();
                single.ReadEncodedValue(); // the status (its tag says which)
                var thisUpdate = single.ReadGeneralizedTime();
                DateTimeOffset? nextUpdate = single.HasData && single.PeekTag().HasSameClassAndValue(new Asn1Tag(TagClass.ContextSpecific, 0))
                    ? single.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true)).ReadGeneralizedTime()
                    : null;
                if (!SameCertId(id.Span, wantedId))
                {
                    continue;
                }

                if (thisUpdate > now + Skew || (nextUpdate is { } n && n + Skew < now))
                {
                    return RevocationResult.Unknown; // not yet valid or stale
                }

                return status.TagClass != TagClass.ContextSpecific ? RevocationResult.Unknown : status.TagValue switch
                {
                    0 => nextUpdate is null && thisUpdate + MaxAgeWithoutEnd < now ? RevocationResult.Unknown : RevocationResult.Good,
                    1 => RevocationResult.Revoked,
                    _ => RevocationResult.Unknown,
                };
            }

            return RevocationResult.Unknown;
        }
        catch (Exception e) when (e is AsnContentException or CryptographicException)
        {
            return RevocationResult.Unknown;
        }
    }

    /// <summary>CertIDs compare by hashes and serial (a responder may encode the NULL parameters or not).</summary>
    private static bool SameCertId(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        static (string, byte[], byte[], BigInteger) Read(ReadOnlySpan<byte> der)
        {
            var r = new AsnReader(der.ToArray(), AsnEncodingRules.BER).ReadSequence();
            var alg = r.ReadSequence().ReadObjectIdentifier();
            return (alg, r.ReadOctetString(), r.ReadOctetString(), r.ReadInteger());
        }

        var (algA, nameA, keyA, serialA) = Read(a);
        var (algB, nameB, keyB, serialB) = Read(b);
        return algA == algB && nameA.AsSpan().SequenceEqual(nameB) && keyA.AsSpan().SequenceEqual(keyB) && serialA == serialB;
    }

    private static bool DelegatedResponder(X509Certificate2 responder, X509Certificate2 issuer, DateTimeOffset now)
    {
        if (!responder.IssuerName.RawData.AsSpan().SequenceEqual(issuer.SubjectName.RawData)
            || now < responder.NotBefore.ToUniversalTime() - Skew || now > responder.NotAfter.ToUniversalTime() + Skew)
        {
            return false;
        }

        var eku = SmimeCms.ExtensionsOf(responder)?.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault();
        if (eku is null || !eku.EnhancedKeyUsages.Cast<Oid>().Any(o => o.Value == OidOcspSigning))
        {
            return false;
        }

        // The responder certificate itself must be signed by the issuer.
        var r = new AsnReader(responder.RawData, AsnEncodingRules.DER).ReadSequence();
        var tbs = r.ReadEncodedValue();
        var alg = r.ReadSequence().ReadObjectIdentifier();
        return VerifySignature(tbs.Span, alg, r.ReadBitString(out _), issuer);
    }

    private async Task<RevocationResult> CrlAsync(Uri url, X509Certificate2 cert, X509Certificate2 issuer, CancellationToken ct)
    {
        var crl = await fetch(url, null, null, ct);
        return crl is null ? RevocationResult.Unknown : ReadCrl(crl, cert, issuer, _clock.GetUtcNow());
    }

    /// <summary>Whether a CRL (DER, or PEM) lists the certificate; Unknown when the CRL is unusable (signature, issuer, stale).</summary>
    public static RevocationResult ReadCrl(byte[] crl, X509Certificate2 cert, X509Certificate2 issuer, DateTimeOffset now)
    {
        try
        {
            if (crl.Length > 0 && crl[0] == (byte)'-')
            {
                var pem = System.Text.Encoding.ASCII.GetString(crl);
                var fields = PemEncoding.Find(pem);
                crl = Convert.FromBase64String(pem[fields.Base64Data]);
            }

            var list = new AsnReader(crl, AsnEncodingRules.DER).ReadSequence();
            var tbsBytes = list.ReadEncodedValue();
            var alg = list.ReadSequence().ReadObjectIdentifier();
            if (!VerifySignature(tbsBytes.Span, alg, list.ReadBitString(out _), issuer))
            {
                return RevocationResult.Unknown;
            }

            var tbs = new AsnReader(tbsBytes, AsnEncodingRules.DER).ReadSequence();
            if (tbs.PeekTag() == Asn1Tag.Integer)
            {
                tbs.ReadInteger();
            }

            tbs.ReadSequence(); // signature
            if (!tbs.ReadEncodedValue().Span.SequenceEqual(issuer.SubjectName.RawData))
            {
                return RevocationResult.Unknown;
            }

            var thisUpdate = ReadTime(tbs);
            DateTimeOffset? nextUpdate = tbs.HasData && (tbs.PeekTag() == Asn1Tag.UtcTime || tbs.PeekTag() == Asn1Tag.GeneralizedTime) ? ReadTime(tbs) : null;
            if (thisUpdate > now + Skew || (nextUpdate is { } n && n + Skew < now))
            {
                return RevocationResult.Unknown;
            }

            var serial = new BigInteger(cert.SerialNumberBytes.Span, isUnsigned: true, isBigEndian: true);
            var listed = false;
            if (tbs.HasData && tbs.PeekTag() == Asn1Tag.Sequence)
            {
                var revoked = tbs.ReadSequence();
                while (revoked.HasData && !listed)
                {
                    listed = revoked.ReadSequence().ReadInteger() == serial;
                }
            }

            var extensions = new Asn1Tag(TagClass.ContextSpecific, 0, true);
            if (tbs.HasData && !Covers(tbs.ReadSequence(extensions).ReadSequence(), cert))
            {
                return RevocationResult.Unknown;
            }

            return listed ? RevocationResult.Revoked : RevocationResult.Good;
        }
        catch (Exception e) when (e is AsnContentException or CryptographicException or FormatException or ArgumentException)
        {
            return RevocationResult.Unknown;
        }
    }

    private static DateTimeOffset ReadTime(AsnReader r) => r.PeekTag() == Asn1Tag.UtcTime ? r.ReadUtcTime() : r.ReadGeneralizedTime();

    /// <summary>The subjectPublicKey bits of a certificate (what the OCSP issuerKeyHash covers).</summary>
    private static byte[] PublicKeyBits(X509Certificate2 cert)
    {
        var spki = new AsnReader(cert.PublicKey.ExportSubjectPublicKeyInfo(), AsnEncodingRules.DER).ReadSequence();
        spki.ReadSequence();
        return spki.ReadBitString(out _);
    }

    /// <summary>An X.509-style signature (RSA PKCS#1 v1.5 or ECDSA with SHA-1/2) by a certificate's key.</summary>
    internal static bool VerifySignature(ReadOnlySpan<byte> data, string algorithm, byte[] signature, X509Certificate2 signer)
    {
        var (hash, ecdsa) = algorithm switch
        {
            "1.2.840.113549.1.1.5" => (HashAlgorithmName.SHA1, false),
            "1.2.840.113549.1.1.11" => (HashAlgorithmName.SHA256, false),
            "1.2.840.113549.1.1.12" => (HashAlgorithmName.SHA384, false),
            "1.2.840.113549.1.1.13" => (HashAlgorithmName.SHA512, false),
            "1.2.840.10045.4.3.2" => (HashAlgorithmName.SHA256, true),
            "1.2.840.10045.4.3.3" => (HashAlgorithmName.SHA384, true),
            "1.2.840.10045.4.3.4" => (HashAlgorithmName.SHA512, true),
            _ => (default(HashAlgorithmName), false),
        };
        if (hash == default)
        {
            return false;
        }

        if (ecdsa)
        {
            using var ec = signer.GetECDsaPublicKey();
            return ec?.VerifyData(data, signature, hash, DSASignatureFormat.Rfc3279DerSequence) == true;
        }

        using var rsa = signer.GetRSAPublicKey();
        return rsa?.VerifyData(data, signature, hash, RSASignaturePadding.Pkcs1) == true;
    }

    private enum OcspStatus
    {
        Successful = 0,
        MalformedRequest = 1,
        InternalError = 2,
        TryLater = 3,
        SigRequired = 5,
        Unauthorized = 6,
    }
}
