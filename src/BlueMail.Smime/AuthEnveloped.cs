using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace BlueMail.Smime;

/// <summary>
/// CMS AuthEnvelopedData (RFC 5083) with AES-GCM (RFC 5084); recipients through <see cref="Recipients"/> (RSA key transport, EC key agreement). EnvelopedCms does not
/// do. Written: AES-256-GCM, 12-byte nonce, 16-byte tag, no authenticated attributes, RSA PKCS#1 v1.5 key transport (what the
/// S/MIME clients that read GCM accept). Read: AES-128/192/256-GCM, recipients by issuer and serial or by subject key identifier,
/// RSA PKCS#1 v1.5 and RSAES-OAEP (SHA-1/SHA-256), authenticated attributes as additional data.
/// </summary>
public static class AuthEnveloped
{
    public const string OidAes128Gcm = "2.16.840.1.101.3.4.1.6";
    public const string OidAes192Gcm = "2.16.840.1.101.3.4.1.26";
    public const string OidAes256Gcm = "2.16.840.1.101.3.4.1.46";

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
                        Recipients.Write(w, cert, key);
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

        var recipients = aed.ReadSetOf(skipSortOrderValidation: true);
        var eci = aed.ReadSequence();
        eci.ReadObjectIdentifier();
        var alg = eci.ReadSequence();
        var algOid = alg.ReadObjectIdentifier();
        var keyLength = algOid switch { OidAes128Gcm => 16, OidAes192Gcm => 24, OidAes256Gcm => 32, _ => 0 };
        if (keyLength == 0)
        {
            throw new CryptographicException("Unsupported content encryption: " + algOid);
        }

        if (Recipients.ReadKey(recipients, keys, n => n == keyLength) is not { } cek)
        {
            return null;
        }

        var parameters = alg.ReadSequence();
        var nonce = parameters.ReadOctetString();
        if (nonce.Length != 12)
        {
            throw new CryptographicException("Bad AES-GCM nonce length."); // AesGcm throws ArgumentException, which nobody expects (BUG-430)
        }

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
}
