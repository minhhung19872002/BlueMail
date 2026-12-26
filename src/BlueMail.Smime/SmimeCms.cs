using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace BlueMail.Smime;

/// <summary>What a signature turned out to be, worst first after Valid (Outlook's red/yellow banners).</summary>
public enum SmimeSignatureStatus
{
    /// <summary>The signature matches, the chain leads to a trusted root, nothing revoked, the signer is the sender.</summary>
    Valid,

    /// <summary>The content was changed after signing, or the signature is malformed.</summary>
    Invalid,

    /// <summary>The chain does not lead to a root this organisation trusts.</summary>
    Untrusted,

    /// <summary>The certificate was not valid at the signing time (expired or not yet valid).</summary>
    Expired,

    /// <summary>The certificate (or one above it) is revoked.</summary>
    Revoked,

    /// <summary>The signature is good, but the certificate does not name the sender's address.</summary>
    AddressMismatch,

    /// <summary>The signature and chain are good, but revocation could not be checked (no answer from OCSP/CRL).</summary>
    RevocationUnknown,
}

public enum RevocationResult
{
    Good,
    Revoked,
    Unknown,
}

/// <summary>One signer of a message. Capabilities: the content encryption algorithms the signer reads (SMIMECapabilities OIDs).</summary>
public sealed record SmimeSignature(SmimeSignatureStatus Status, X509Certificate2? Signer, DateTimeOffset? SignedAt, IReadOnlyList<string> SignerAddresses,
    string? Detail, IReadOnlyList<string>? Capabilities = null);

/// <summary>
/// The message under its S/MIME layers: the innermost entity (what to show), whether a layer was encrypted, the signatures
/// met on the way, and the certificates carried (the sender's, to encrypt replies to them). Error: a layer could not be opened
/// (no key for it, a damaged structure); Content is then the entity up to that layer.
/// </summary>
public sealed record SmimeOpened(byte[] Content, bool Encrypted, IReadOnlyList<SmimeSignature> Signatures, IReadOnlyList<X509Certificate2> Certificates,
    string? Error)
{
    /// <summary>For a clear-signed message (its top layer is multipart/signed): the bytes that signature covers. Nothing else may be shown as signed.</summary>
    public ReadOnlyMemory<byte>? ClearSigned { get; init; }

    /// <summary>
    /// A layer was encrypted without authentication (CBC, CMS EnvelopedData): whoever held the message may have changed it, even with a
    /// signature around it, so nothing in it may cause a request that carries its text away (EFAIL, BUG-429).
    /// </summary>
    public bool MayBeAltered { get; init; }
}

/// <summary>What verification trusts: the platform's roots and/or the organisation's own CAs, and how revocation is asked.</summary>
public sealed class SmimeTrust
{
    public bool UseSystemRoots { get; init; } = true;

    public X509Certificate2Collection OrganisationRoots { get; init; } = [];

    /// <summary>Checks one certificate against its issuer (OCSP/CRL); null = revocation is not checked.</summary>
    public Func<X509Certificate2, X509Certificate2, CancellationToken, Task<RevocationResult>>? Revocation { get; init; }

    /// <summary>The clock (tests).</summary>
    public DateTimeOffset? Now { get; init; }
}

/// <summary>
/// S/MIME 4.0 (RFC 8551) on top of CMS (RFC 5652): clear-signed messages (multipart/signed, RFC 1847, signature
/// application/pkcs7-signature), opaque signed and enveloped messages (application/pkcs7-mime). Signing: SHA-256, signing time
/// and SMIMECapabilities attributes, certificates up to (not including) the root. Encryption: AES-256-CBC with RSA key transport
/// (what every S/MIME client reads; RFC 8551 2.7), or AES-256-GCM (authEnveloped-data, <see cref="AuthEnveloped"/>) when every
/// recipient said it reads it. Verification: the signature, the chain to a trusted root at the signing time,
/// the email-protection usage, revocation through the caller, and the signer's address (RFC 8550 3).
/// </summary>
public static class SmimeCms
{
    public const string OidData = "1.2.840.113549.1.7.1";
    public const string OidSignedData = "1.2.840.113549.1.7.2";
    public const string OidEnvelopedData = "1.2.840.113549.1.7.3";
    public const string OidAuthEnvelopedData = "1.2.840.113549.1.9.16.1.23";
    public const string OidSha256 = "2.16.840.1.101.3.4.2.1";
    public const string OidAes256Cbc = "2.16.840.1.101.3.4.1.42";
    public const string OidAes128Cbc = "2.16.840.1.101.3.4.1.2";
    public const string OidEmailProtection = "1.3.6.1.5.5.7.3.4";
    private const string OidSmimeCapabilities = "1.2.840.113549.1.9.15";
    private const int MaxDepth = 4;

    // Mail has one signer, rarely two, and a chain of a few certificates. Each signer costs a signature check, a chain and questions
    // about revocation over the network, and the sender decides how many there are (BUG-597).
    private const int MaxSigners = 16;
    private const int MaxCertificates = 100;

    /// <summary>
    /// Signs an entity (its header fields, a blank line and its body; CRLF lines, a 7-bit safe body) and returns the
    /// multipart/signed entity that replaces it. The signer certificate must carry its private key; chain: intermediates to include.
    /// </summary>
    public static byte[] Sign(ReadOnlySpan<byte> entity, X509Certificate2 signer, IEnumerable<X509Certificate2>? chain = null, string? boundary = null)
    {
        var content = MimeEntity.Canonical(entity);
        var signature = SignDetached(content, signer, chain);
        boundary ??= "----=_smime_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        var sb = new StringBuilder();
        sb.Append("Content-Type: multipart/signed; protocol=\"application/pkcs7-signature\"; micalg=sha-256;\r\n\tboundary=\"").Append(boundary).Append("\"\r\n\r\n");
        sb.Append("This is an S/MIME signed message\r\n\r\n--").Append(boundary).Append("\r\n");
        var head = Encoding.ASCII.GetBytes(sb.ToString());
        var tail = Encoding.ASCII.GetBytes("\r\n--" + boundary + "\r\n"
                                           + "Content-Type: application/pkcs7-signature; name=\"smime.p7s\"\r\n"
                                           + "Content-Transfer-Encoding: base64\r\n"
                                           + "Content-Disposition: attachment; filename=\"smime.p7s\"\r\n\r\n"
                                           + MimeEntity.Base64Lines(signature)
                                           + "\r\n--" + boundary + "--\r\n");
        return [.. head, .. content, .. tail];
    }

    /// <summary>A detached CMS SignedData over the bytes.</summary>
    public static byte[] SignDetached(byte[] content, X509Certificate2 signer, IEnumerable<X509Certificate2>? chain = null)
    {
        var cms = new SignedCms(new ContentInfo(content), detached: true);
        var s = new CmsSigner(SubjectIdentifierType.IssuerAndSerialNumber, signer)
        {
            DigestAlgorithm = new Oid(OidSha256),
            IncludeOption = X509IncludeOption.EndCertOnly,
        };
        foreach (var c in chain ?? [])
        {
            if (!c.SubjectName.RawData.AsSpan().SequenceEqual(c.IssuerName.RawData))
            {
                s.Certificates.Add(c); // intermediates; the root is the reader's to trust, not ours to send
            }
        }

        s.SignedAttributes.Add(new Pkcs9SigningTime(DateTime.UtcNow));
        s.SignedAttributes.Add(new AsnEncodedData(OidSmimeCapabilities, Capabilities()));
        cms.ComputeSignature(s, silent: true);
        return cms.Encode();
    }

    /// <summary>SMIMECapabilities (RFC 8551 2.5.2): what this side decrypts, preferred first.</summary>
    private static byte[] Capabilities()
    {
        var w = new AsnWriter(AsnEncodingRules.DER);
        using (w.PushSequence())
        {
            foreach (var oid in new[] { AuthEnveloped.OidAes256Gcm, OidAes256Cbc, OidAes128Cbc })
            {
                using (w.PushSequence())
                {
                    w.WriteObjectIdentifier(oid);
                }
            }
        }

        return w.Encode();
    }

    /// <summary>
    /// Encrypts an entity for the recipients (RSA or EC certificates; include the sender's own to read the Sent copy) and returns the
    /// application/pkcs7-mime entity that replaces it. Gcm: authEnveloped-data with AES-256-GCM (only when every recipient reads it).
    /// </summary>
    public static byte[] Encrypt(ReadOnlySpan<byte> entity, IReadOnlyCollection<X509Certificate2> recipients, bool gcm = false)
    {
        if (recipients.Count == 0)
        {
            throw new ArgumentException("At least one recipient certificate is needed.", nameof(recipients));
        }

        var unusable = recipients.FirstOrDefault(c => !Recipients.IsSupportedKey(c));
        if (unusable is not null)
        {
            throw new NotSupportedException($"Only RSA and EC (P-256, P-384, P-521) recipient certificates can be encrypted to ({unusable.Subject}).");
        }

        if (gcm)
        {
            return Encoding.ASCII.GetBytes("Content-Type: application/pkcs7-mime; smime-type=authEnveloped-data; name=\"smime.p7m\"\r\n"
                                           + "Content-Transfer-Encoding: base64\r\n"
                                           + "Content-Disposition: attachment; filename=\"smime.p7m\"\r\n\r\n"
                                           + MimeEntity.Base64Lines(AuthEnveloped.Encrypt(MimeEntity.Canonical(entity), recipients)));
        }

        if (recipients.Any(Recipients.IsEc))
        {
            // Key agreement recipients: EnvelopedCms writes them only on some platforms.
            return Encoding.ASCII.GetBytes("Content-Type: application/pkcs7-mime; smime-type=enveloped-data; name=\"smime.p7m\"\r\n"
                                           + "Content-Transfer-Encoding: base64\r\n"
                                           + "Content-Disposition: attachment; filename=\"smime.p7m\"\r\n\r\n"
                                           + MimeEntity.Base64Lines(Enveloped.Encrypt(MimeEntity.Canonical(entity), recipients)));
        }

        var env = new EnvelopedCms(new ContentInfo(MimeEntity.Canonical(entity)), new AlgorithmIdentifier(new Oid(OidAes256Cbc), 256));
        var list = new CmsRecipientCollection();
        foreach (var c in recipients.DistinctBy(c => c.Thumbprint))
        {
            list.Add(new CmsRecipient(SubjectIdentifierType.IssuerAndSerialNumber, c));
        }

        env.Encrypt(list);
        return Encoding.ASCII.GetBytes("Content-Type: application/pkcs7-mime; smime-type=enveloped-data; name=\"smime.p7m\"\r\n"
                                       + "Content-Transfer-Encoding: base64\r\n"
                                       + "Content-Disposition: attachment; filename=\"smime.p7m\"\r\n\r\n"
                                       + MimeEntity.Base64Lines(env.Encode()));
    }

    /// <summary>Whether an entity is S/MIME at its top (a signed or enveloped layer to open).</summary>
    public static bool IsSmime(ReadOnlyMemory<byte> entity)
    {
        var (header, _) = MimeEntity.Split(entity);
        var (media, parameters) = MimeEntity.ContentType(MimeEntity.Header(header, "Content-Type"));
        return media is "application/pkcs7-mime" or "application/x-pkcs7-mime"
               || (media == "multipart/signed" && parameters.TryGetValue("protocol", out var p)
                   && p.ToLowerInvariant() is "application/pkcs7-signature" or "application/x-pkcs7-signature")
               || (media == "application/octet-stream" && (parameters.GetValueOrDefault("name") ?? "").EndsWith(".p7m", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Opens the S/MIME layers of an entity (a whole message works: its other header fields are ignored): decrypts with the keys
    /// given, verifies every signature, and returns the innermost entity.
    /// </summary>
    public static async Task<SmimeOpened> OpenAsync(ReadOnlyMemory<byte> entity, X509Certificate2Collection keys, SmimeTrust trust, string? senderAddress,
        CancellationToken ct = default)
    {
        var signatures = new List<SmimeSignature>();
        var certificates = new List<X509Certificate2>();
        var encrypted = false;
        var current = entity;
        ReadOnlyMemory<byte>? clearSigned = null;
        var mayBeAltered = false;
        for (var depth = 0; depth < MaxDepth && IsSmime(current); depth++)
        {
            var (header, body) = MimeEntity.Split(current);
            var (media, parameters) = MimeEntity.ContentType(MimeEntity.Header(header, "Content-Type"));
            try
            {
                if (media == "multipart/signed")
                {
                    var parts = parameters.TryGetValue("boundary", out var boundary) ? MimeEntity.Parts(body, boundary) : null;
                    // Exactly the content and its signature (RFC 1847 2.1): a third part, or a "signature" that calls itself text,
                    // was unsigned content under a good signature (BUG-425).
                    if (parts is not { Count: 2 } || !IsSignaturePart(parts[1]))
                    {
                        return new SmimeOpened(current.ToArray(), encrypted, signatures, certificates, "malformed_signed");
                    }

                    var cms = new SignedCms(new ContentInfo(parts[0].ToArray()), detached: true);
                    cms.Decode(MimeEntity.DecodedBody(parts[1]));
                    await VerifyAsync(cms, trust, senderAddress, signatures, certificates, ct);
                    current = parts[0];
                    clearSigned ??= depth == 0 ? parts[0] : null;
                    continue;
                }

                var der = MimeEntity.DecodedBody(current);
                var type = ContentType(der);
                if (type == OidEnvelopedData)
                {
                    // Ours first (AES-CBC, RSA and EC recipients alike on every platform), EnvelopedCms for older algorithms.
                    mayBeAltered = true;
                    if (Enveloped.Decrypt(der, keys) is { } plain)
                    {
                        encrypted = true;
                        current = plain;
                        continue;
                    }

                    var env = new EnvelopedCms();
                    env.Decode(der);
                    try
                    {
                        env.Decrypt(keys);
                    }
                    catch (Exception e) when (e is CryptographicException or PlatformNotSupportedException)
                    {
                        return new SmimeOpened(current.ToArray(), true, signatures, certificates, "no_key");
                    }

                    encrypted = true;
                    current = env.ContentInfo.Content;
                }
                else if (type == OidSignedData)
                {
                    var cms = new SignedCms();
                    cms.Decode(der);
                    await VerifyAsync(cms, trust, senderAddress, signatures, certificates, ct);
                    current = cms.ContentInfo.Content;
                }
                else if (type == OidAuthEnvelopedData)
                {
                    var plain = AuthEnveloped.Decrypt(der, keys);
                    if (plain is null)
                    {
                        return new SmimeOpened(current.ToArray(), true, signatures, certificates, "no_key");
                    }

                    encrypted = true;
                    current = plain;
                }
                else
                {
                    return new SmimeOpened(current.ToArray(), encrypted, signatures, certificates, "unsupported_smime_type");
                }
            }
            catch (CryptographicException)
            {
                return new SmimeOpened(current.ToArray(), encrypted, signatures, certificates, "malformed_smime");
            }
        }

        return new SmimeOpened(current.ToArray(), encrypted, signatures, certificates, null) { ClearSigned = clearSigned, MayBeAltered = mayBeAltered };
    }

    private static bool IsSignaturePart(ReadOnlyMemory<byte> part) =>
        MimeEntity.ContentType(MimeEntity.Header(MimeEntity.Split(part).Header, "Content-Type")).MediaType is "application/pkcs7-signature" or "application/x-pkcs7-signature";

    private static async Task VerifyAsync(SignedCms cms, SmimeTrust trust, string? sender, List<SmimeSignature> signatures, List<X509Certificate2> certificates,
        CancellationToken ct)
    {
        X509Certificate2Collection carried;
        try
        {
            carried = cms.Certificates;
        }
        catch (Exception e) when (e is ArgumentException or CryptographicException)
        {
            // On Linux one certificate that OpenSSL cannot read (Windows lists it) makes .NET refuse them all: the signature is bad,
            // the message can still be read.
            signatures.Add(new SmimeSignature(SmimeSignatureStatus.Invalid, null, null, [], "certificate_unreadable"));
            return;
        }

        if (cms.SignerInfos.Count > MaxSigners || carried.Count > MaxCertificates)
        {
            throw new CryptographicException("Too many signers or certificates.");
        }

        certificates.AddRange(carried.Where(c => certificates.All(x => x.Thumbprint != c.Thumbprint)));
        if (cms.SignerInfos.Count == 0)
        {
            signatures.Add(new SmimeSignature(SmimeSignatureStatus.Invalid, null, null, [], "no_signer"));
            return;
        }

        foreach (var si in cms.SignerInfos)
        {
            try
            {
                signatures.Add(await VerifySignerAsync(si, carried, trust, sender, ct));
            }
            catch (Exception e) when (e is ArgumentException or CryptographicException)
            {
                // A sender's certificate (or one carried for the chain) that .NET cannot read is a bad signature, not a broken message.
                signatures.Add(new SmimeSignature(SmimeSignatureStatus.Invalid, null, null, [], "certificate_unreadable"));
            }
        }
    }

    private static async Task<SmimeSignature> VerifySignerAsync(SignerInfo si, X509Certificate2Collection carried, SmimeTrust trust, string? sender,
        CancellationToken ct)
    {
        var signer = si.Certificate;
        var signedAt = si.SignedAttributes.Cast<CryptographicAttributeObject>()
            .SelectMany(a => a.Values.Cast<AsnEncodedData>())
            .OfType<Pkcs9SigningTime>().Select(t => (DateTimeOffset?)new DateTimeOffset(DateTime.SpecifyKind(t.SigningTime, DateTimeKind.Utc)))
            .FirstOrDefault();
        if (signer is null)
        {
            return new SmimeSignature(SmimeSignatureStatus.Untrusted, null, signedAt, [], "signer_certificate_missing");
        }

        if (ExtensionsOf(signer) is null)
        {
            return new SmimeSignature(SmimeSignatureStatus.Invalid, signer, signedAt, [], "certificate_unreadable");
        }

        var addresses = Addresses(signer);
        var capabilities = CapabilitiesOf(si);
        try
        {
            si.CheckSignature(verifySignatureOnly: true);
        }
        catch (CryptographicException)
        {
            return new SmimeSignature(SmimeSignatureStatus.Invalid, signer, signedAt, addresses, "signature_mismatch");
        }

        // The chain at the signing time (a signature stays good after its certificate expires), never later than now.
        var now = trust.Now ?? DateTimeOffset.UtcNow;
        var at = signedAt is { } t && t <= now ? t : now;
        var (status, chain, detail) = Chain(signer, carried, trust, at);
        if (status != SmimeSignatureStatus.Valid)
        {
            return new SmimeSignature(status, signer, signedAt, addresses, detail, capabilities);
        }

        if (trust.Revocation is { } check && chain is not null)
        {
            var unknown = false;
            for (var i = 0; i + 1 < chain.Count; i++)
            {
                switch (await check(chain[i], chain[i + 1], ct))
                {
                    case RevocationResult.Revoked:
                        return new SmimeSignature(SmimeSignatureStatus.Revoked, signer, signedAt, addresses, i == 0 ? "certificate_revoked" : "issuer_revoked", capabilities);
                    case RevocationResult.Unknown:
                        unknown = true;
                        break;
                }
            }

            if (unknown)
            {
                return new SmimeSignature(SmimeSignatureStatus.RevocationUnknown, signer, signedAt, addresses, "revocation_unknown", capabilities);
            }
        }

        if (sender is not null && !addresses.Contains(sender.Trim().ToLowerInvariant()))
        {
            return new SmimeSignature(SmimeSignatureStatus.AddressMismatch, signer, signedAt, addresses, "address_mismatch", capabilities);
        }

        return new SmimeSignature(SmimeSignatureStatus.Valid, signer, signedAt, addresses, null, capabilities);
    }

    private static (SmimeSignatureStatus, List<X509Certificate2>?, string?) Chain(X509Certificate2 signer, X509Certificate2Collection carried, SmimeTrust trust,
        DateTimeOffset at)
    {
        (bool Ok, X509ChainStatusFlags Flags, List<X509Certificate2> Elements) Build(bool system)
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck; // asked separately, through the caller (no fetching from here)
            chain.ChainPolicy.VerificationTime = at.UtcDateTime;
            chain.ChainPolicy.VerificationTimeIgnored = false;
            chain.ChainPolicy.DisableCertificateDownloads = true;
            chain.ChainPolicy.ExtraStore.AddRange(carried);
            if (!system)
            {
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.AddRange(trust.OrganisationRoots);
            }

            var ok = chain.Build(signer);
            var flags = chain.ChainStatus.Aggregate(X509ChainStatusFlags.NoError, (f, s) => f | s.Status);
            return (ok, flags, [.. chain.ChainElements.Select(e => e.Certificate)]);
        }

        (bool Ok, X509ChainStatusFlags Flags, List<X509Certificate2> Elements)? result = null;
        if (trust.UseSystemRoots)
        {
            result = Build(system: true);
        }

        if (result is not { Ok: true } && trust.OrganisationRoots.Count > 0)
        {
            var custom = Build(system: false);
            if (custom.Ok || result is null)
            {
                result = custom;
            }
        }

        if (result is not { } r)
        {
            return (SmimeSignatureStatus.Untrusted, null, "no_trust_anchor");
        }

        if (!r.Ok)
        {
            return r.Flags.HasFlag(X509ChainStatusFlags.NotTimeValid) ? (SmimeSignatureStatus.Expired, r.Elements, "certificate_not_time_valid")
                : r.Flags.HasFlag(X509ChainStatusFlags.Revoked) ? (SmimeSignatureStatus.Revoked, r.Elements, "certificate_revoked")
                : r.Flags.HasFlag(X509ChainStatusFlags.NotSignatureValid) ? (SmimeSignatureStatus.Invalid, r.Elements, "chain_signature_invalid")
                : (SmimeSignatureStatus.Untrusted, r.Elements, "untrusted_root");
        }

        // A certificate limited to other purposes does not sign mail (RFC 8550 4.4.4).
        var eku = signer.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault();
        if (eku is not null && !eku.EnhancedKeyUsages.Cast<Oid>().Any(o => o.Value is OidEmailProtection or "2.5.29.37.0"))
        {
            return (SmimeSignatureStatus.Untrusted, r.Elements, "not_for_email");
        }

        return (SmimeSignatureStatus.Valid, r.Elements, null);
    }

    /// <summary>The content type of a CMS ContentInfo (ContentInfo.GetContentType refuses types it does not know, such as authEnveloped-data).</summary>
    private static string ContentType(byte[] der)
    {
        try
        {
            return new AsnReader(der, AsnEncodingRules.BER).ReadSequence().ReadObjectIdentifier();
        }
        catch (AsnContentException e)
        {
            throw new CryptographicException("Not a CMS ContentInfo.", e);
        }
    }

    /// <summary>The SMIMECapabilities a signer announced (algorithm OIDs, preferred first); empty when none.</summary>
    private static List<string> CapabilitiesOf(SignerInfo si)
    {
        var result = new List<string>();
        foreach (var attribute in si.SignedAttributes)
        {
            if (attribute.Oid.Value != OidSmimeCapabilities)
            {
                continue;
            }

            foreach (var value in attribute.Values)
            {
                try
                {
                    var list = new AsnReader(value.RawData, AsnEncodingRules.BER).ReadSequence();
                    while (list.HasData)
                    {
                        result.Add(list.ReadSequence().ReadObjectIdentifier());
                    }
                }
                catch (AsnContentException)
                {
                    // A damaged list announces nothing.
                }
            }
        }

        return result;
    }

    /// <summary>Whether announced capabilities include AES-GCM (authEnveloped-data).</summary>
    public static bool ReadsGcm(IEnumerable<string>? capabilities) =>
        capabilities?.Any(c => c is AuthEnveloped.OidAes256Gcm or AuthEnveloped.OidAes128Gcm) == true;

    /// <summary>
    /// The certificate's extensions, or null when .NET cannot list them (an extension with an empty OID throws
    /// ArgumentException). Such a certificate is used for nothing: reading it as "no extensions" would drop its key and
    /// extended key usage limits (BUG-158).
    /// </summary>
    public static IReadOnlyList<X509Extension>? ExtensionsOf(X509Certificate2 cert)
    {
        try
        {
            return cert.Extensions.Cast<X509Extension>().ToList();
        }
        catch (Exception e) when (e is ArgumentException or CryptographicException)
        {
            return null;
        }
    }

    /// <summary>The email addresses a certificate is for: subjectAltName rfc822Name, else the subject's emailAddress (RFC 8550 3).</summary>
    public static IReadOnlyList<string> Addresses(X509Certificate2 cert)
    {
        var result = new List<string>();
        if (ExtensionsOf(cert) is not { } extensions)
        {
            return result;
        }

        foreach (var ext in extensions)
        {
            if (ext.Oid?.Value != "2.5.29.17")
            {
                continue;
            }

            try
            {
                var reader = new AsnReader(ext.RawData, AsnEncodingRules.DER);
                var names = reader.ReadSequence();
                while (names.HasData)
                {
                    var tag = names.PeekTag();
                    if (tag.TagClass == TagClass.ContextSpecific && tag.TagValue == 1)
                    {
                        result.Add(names.ReadCharacterString(UniversalTagNumber.IA5String, new Asn1Tag(TagClass.ContextSpecific, 1)).Trim().ToLowerInvariant());
                    }
                    else
                    {
                        names.ReadEncodedValue();
                    }
                }
            }
            catch (AsnContentException)
            {
                // A damaged extension names nobody.
            }
        }

        if (result.Count == 0 && cert.GetNameInfo(X509NameType.EmailName, false) is { Length: > 0 } e)
        {
            result.Add(e.Trim().ToLowerInvariant());
        }

        return result.Distinct().ToList();
    }

    /// <summary>
    /// Whether a certificate may encrypt mail to its holder: an RSA key with key usage allowing key encipherment, or an EC key
    /// (P-256/384/521) allowing key agreement (RFC 8550 4.4.2), within its validity, for email protection.
    /// </summary>
    public static bool CanEncryptTo(X509Certificate2 cert, DateTimeOffset now)
    {
        if (!Recipients.IsSupportedKey(cert) || now < cert.NotBefore.ToUniversalTime() || now > cert.NotAfter.ToUniversalTime())
        {
            return false;
        }

        if (ExtensionsOf(cert) is not { } extensions)
        {
            return false;
        }

        var ku = extensions.OfType<X509KeyUsageExtension>().FirstOrDefault();
        var eku = extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault();
        return (ku is null || ku.KeyUsages.HasFlag(Recipients.IsEc(cert) ? X509KeyUsageFlags.KeyAgreement : X509KeyUsageFlags.KeyEncipherment))
               && (eku is null || eku.EnhancedKeyUsages.Cast<Oid>().Any(o => o.Value is OidEmailProtection or "2.5.29.37.0"));
    }
}
