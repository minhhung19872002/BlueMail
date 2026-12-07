using System.Formats.Asn1;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace BlueMail.Smime;

/// <summary>
/// CMS AuthEnvelopedData (RFC 5083) with AES-GCM (RFC 5084) and RSA key transport (RFC 5652 6.2.1), which EnvelopedCms does not
/// do. Written: AES-256-GCM, 12-byte nonce, 16-byte tag, no authenticated attributes, RSA PKCS#1 v1.5 key transport (what the
/// S/MIME clients that read GCM accept). Read: AES-128/192/256-GCM, recipients by issuer and serial or by subject key identifier,
/// RSA PKCS#1 v1.5 and RSAES-OAEP (SHA-1/SHA-256), authenticated attributes as additional data.
/// </summary>
public static class AuthEnveloped
{
    public const string OidAes128Gcm = "2.16.840.1.101.3.4.1.6";
    public const string OidAes192Gcm = "2.16.840.1.101.3.4.1.26";
    public const string OidAes256Gcm = "2.16.840.1.101.3.4.1.46";
    private const string OidRsa = "1.2.840.113549.1.1.1";
    private const string OidRsaOaep = "1.2.840.113549.1.1.7";
    private const string OidSha1 = "1.3.14.3.2.26";
    private const string OidSha256 = "2.16.840.1.101.3.4.2.1";
    private const string OidMgf1 = "1.2.840.113549.1.1.8";

    /// <summary>The DER ContentInfo of an AuthEnvelopedData for the recipients.</summary>
    public static byte[] Encrypt(byte[] content, IEnumerable<X509Certificate2> recipients)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[content.Length];
        var tag = new byte[16];
        using (var gcm = new AesGcm(key, 16))
        {
            gcm.Encrypt(nonce, content, cipher, tag);
        }

        var w = new AsnWriter(AsnEncodingRules.DER);
        using (w.PushSequence())
        {
            w.WriteObjectIdentifier(SmimeCms.OidAuthEnvelopedData);
            using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true)))
            using (w.PushSequence())
            {
                w.WriteInteger(0);
                using (w.PushSetOf())
                {
                    foreach (var cert in recipients.DistinctBy(c => c.Thumbprint))
                    {
                        using var rsa = cert.GetRSAPublicKey() ?? throw new NotSupportedException($"Only RSA recipient certificates ({cert.Subject}).");
                        using (w.PushSequence())
                        {
                            w.WriteInteger(0);
                            using (w.PushSequence())
                            {
                                w.WriteEncodedValue(cert.IssuerName.RawData);
                                w.WriteIntegerUnsigned(cert.SerialNumberBytes.Span);
                            }

                            using (w.PushSequence())
                            {
                                w.WriteObjectIdentifier(OidRsa);
                                w.WriteNull();
                            }

                            w.WriteOctetString(rsa.Encrypt(key, RSAEncryptionPadding.Pkcs1));
                        }
                    }
                }

                using (w.PushSequence())
                {
                    w.WriteObjectIdentifier(SmimeCms.OidData);
                    using (w.PushSequence())
                    {
                        w.WriteObjectIdentifier(OidAes256Gcm);
                        using (w.PushSequence())
                        {
                            w.WriteOctetString(nonce);
                            w.WriteInteger(16);
                        }
                    }

                    w.WriteOctetString(cipher, new Asn1Tag(TagClass.ContextSpecific, 0));
                }

                w.WriteOctetString(tag);
            }
        }

        CryptographicOperations.ZeroMemory(key);
        return w.Encode();
    }

    /// <summary>
    /// Decrypts an AuthEnvelopedData ContentInfo with one of the keys. Null when no key is for a recipient of it; throws
    /// CryptographicException when the structure is damaged or the tag does not match (the content was changed).
    /// </summary>
    public static byte[]? Decrypt(byte[] der, X509Certificate2Collection keys)
    {
        try
        {
            return DecryptCore(der, keys);
        }
        catch (AsnContentException e)
        {
            throw new CryptographicException("Malformed AuthEnvelopedData.", e);
        }
    }

    private static byte[]? DecryptCore(byte[] der, X509Certificate2Collection keys)
    {
        var outer = new AsnReader(der, AsnEncodingRules.BER).ReadSequence();
        if (outer.ReadObjectIdentifier() != SmimeCms.OidAuthEnvelopedData)
        {
            throw new CryptographicException("Not AuthEnvelopedData.");
        }

        var aed = outer.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true)).ReadSequence();
        aed.ReadInteger();
        if (aed.PeekTag().HasSameClassAndValue(new Asn1Tag(TagClass.ContextSpecific, 0)))
        {
            aed.ReadEncodedValue(); // originatorInfo
        }

        byte[]? cek = null;
        var recipients = aed.ReadSetOf(skipSortOrderValidation: true);
        while (recipients.HasData && cek is null)
        {
            if (recipients.PeekTag() != Asn1Tag.Sequence)
            {
                recipients.ReadEncodedValue(); // key agreement, KEK, password, other: not for RSA keys
                continue;
            }

            cek = KeyTransport(recipients.ReadSequence(), keys);
        }

        if (cek is null)
        {
            return null;
        }

        var eci = aed.ReadSequence();
        eci.ReadObjectIdentifier();
        var alg = eci.ReadSequence();
        var algOid = alg.ReadObjectIdentifier();
        var keyLength = algOid switch { OidAes128Gcm => 16, OidAes192Gcm => 24, OidAes256Gcm => 32, _ => 0 };
        if (keyLength == 0 || cek.Length != keyLength)
        {
            throw new CryptographicException("Unsupported content encryption: " + algOid);
        }

        var parameters = alg.ReadSequence();
        var nonce = parameters.ReadOctetString();
        var tagLength = parameters.HasData && parameters.TryReadInt32(out var icv) ? icv : 12;
        var cipher = eci.HasData ? eci.ReadOctetString(new Asn1Tag(TagClass.ContextSpecific, 0)) : throw new CryptographicException("Detached content.");
        byte[] aad = [];
        if (aed.PeekTag().HasSameClassAndValue(new Asn1Tag(TagClass.ContextSpecific, 1)))
        {
            // The authenticated attributes are authenticated with their SET OF tag (RFC 5083 2.2).
            var raw = aed.ReadEncodedValue().ToArray();
            raw[0] = 0x31;
            aad = raw;
        }

        var tag = aed.ReadOctetString();
        if (tag.Length != tagLength || tagLength is < 12 or > 16)
        {
            throw new CryptographicException("Bad authentication tag length.");
        }

        var plain = new byte[cipher.Length];
        using (var gcm = new AesGcm(cek, tagLength))
        {
            gcm.Decrypt(nonce, cipher, tag, plain, aad);
        }

        CryptographicOperations.ZeroMemory(cek);
        return plain;
    }

    private static byte[]? KeyTransport(AsnReader ktri, X509Certificate2Collection keys)
    {
        ktri.ReadInteger();
        Func<X509Certificate2, bool> matches;
        if (ktri.PeekTag() == Asn1Tag.Sequence)
        {
            var ias = ktri.ReadSequence();
            var issuer = ias.ReadEncodedValue().ToArray();
            var serial = ias.ReadInteger();
            matches = c => c.IssuerName.RawData.AsSpan().SequenceEqual(issuer)
                           && new BigInteger(c.SerialNumberBytes.Span, isUnsigned: true, isBigEndian: true) == serial;
        }
        else
        {
            var ski = Convert.ToHexString(ktri.ReadOctetString(new Asn1Tag(TagClass.ContextSpecific, 0)));
            matches = c => c.Extensions.OfType<X509SubjectKeyIdentifierExtension>().Any(e => string.Equals(e.SubjectKeyIdentifier, ski, StringComparison.OrdinalIgnoreCase));
        }

        var alg = ktri.ReadSequence();
        var padding = Padding(alg);
        var encryptedKey = ktri.ReadOctetString();
        foreach (var cert in keys.Where(c => c.HasPrivateKey && matches(c)))
        {
            using var rsa = cert.GetRSAPrivateKey();
            if (rsa is null)
            {
                continue;
            }

            try
            {
                return rsa.Decrypt(encryptedKey, padding);
            }
            catch (CryptographicException)
            {
                // A wrong key for this recipient entry: try the next.
            }
        }

        return null;
    }

    private static RSAEncryptionPadding Padding(AsnReader alg)
    {
        var oid = alg.ReadObjectIdentifier();
        if (oid == OidRsa)
        {
            return RSAEncryptionPadding.Pkcs1;
        }

        if (oid != OidRsaOaep)
        {
            throw new CryptographicException("Unsupported key transport: " + oid);
        }

        var hash = OidSha1;
        if (alg.HasData && alg.PeekTag() == Asn1Tag.Sequence)
        {
            var p = alg.ReadSequence();
            if (p.HasData && p.PeekTag().HasSameClassAndValue(new Asn1Tag(TagClass.ContextSpecific, 0)))
            {
                hash = p.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true)).ReadSequence().ReadObjectIdentifier();
            }

            if (p.HasData && p.PeekTag().HasSameClassAndValue(new Asn1Tag(TagClass.ContextSpecific, 1)))
            {
                var mgf = p.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 1, true)).ReadSequence();
                if (mgf.ReadObjectIdentifier() != OidMgf1 || mgf.ReadSequence().ReadObjectIdentifier() != hash)
                {
                    throw new CryptographicException("Unsupported OAEP mask generation.");
                }
            }
        }

        return hash switch
        {
            OidSha1 => RSAEncryptionPadding.OaepSHA1,
            OidSha256 => RSAEncryptionPadding.OaepSHA256,
            _ => throw new CryptographicException("Unsupported OAEP hash: " + hash),
        };
    }
}
