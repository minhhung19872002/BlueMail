using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace BlueMail.Smime;

/// <summary>
/// CMS EnvelopedData (RFC 5652 6) with AES-CBC (RFC 3565) for what EnvelopedCms cannot do on every platform: elliptic-curve
/// recipients (key agreement, <see cref="Recipients"/>). Written: AES-256-CBC, version 2, recipients by issuer and serial.
/// Read: AES-128/192/256-CBC with any recipient <see cref="Recipients"/> reads. RSA-only mail keeps going through EnvelopedCms.
/// </summary>
public static class Enveloped
{
    private const string OidAes128Cbc = "2.16.840.1.101.3.4.1.2";
    private const string OidAes192Cbc = "2.16.840.1.101.3.4.1.22";
    private const string OidAes256Cbc = "2.16.840.1.101.3.4.1.42";

    /// <summary>The DER ContentInfo of an EnvelopedData for the recipients.</summary>
    public static byte[] Encrypt(byte[] content, IEnumerable<X509Certificate2> recipients)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var iv = RandomNumberGenerator.GetBytes(16);
        byte[] cipher;
        using (var aes = Aes.Create())
        {
            aes.Key = key;
            cipher = aes.EncryptCbc(content, iv, PaddingMode.PKCS7);
        }

        var w = new AsnWriter(AsnEncodingRules.DER);
        using (w.PushSequence())
        {
            w.WriteObjectIdentifier(SmimeCms.OidEnvelopedData);
            using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true)))
            using (w.PushSequence())
            {
                w.WriteInteger(2); // a key agreement recipient (version 3) makes it 2 (RFC 5652 6.1)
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
                        w.WriteObjectIdentifier(OidAes256Cbc);
                        w.WriteOctetString(iv);
                    }

                    w.WriteOctetString(cipher, new Asn1Tag(TagClass.ContextSpecific, 0));
                }
            }
        }

        CryptographicOperations.ZeroMemory(key);
        return w.Encode();
    }

    /// <summary>
    /// Decrypts an EnvelopedData ContentInfo with one of the keys. Null when no key is for a recipient of it or the content
    /// algorithm is not AES-CBC; throws CryptographicException when the structure is damaged.
    /// </summary>
    public static byte[]? Decrypt(byte[] der, X509Certificate2Collection keys)
    {
        try
        {
            return DecryptCore(der, keys);
        }
        catch (AsnContentException e)
        {
            throw new CryptographicException("Malformed EnvelopedData.", e);
        }
    }

    private static byte[]? DecryptCore(byte[] der, X509Certificate2Collection keys)
    {
        var outer = new AsnReader(der, AsnEncodingRules.BER).ReadSequence();
        if (outer.ReadObjectIdentifier() != SmimeCms.OidEnvelopedData)
        {
            throw new CryptographicException("Not EnvelopedData.");
        }

        var ed = outer.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true)).ReadSequence();
        ed.ReadInteger();
        if (ed.PeekTag().HasSameClassAndValue(new Asn1Tag(TagClass.ContextSpecific, 0)))
        {
            ed.ReadEncodedValue(); // originatorInfo
        }

        var recipients = ed.ReadSetOf(skipSortOrderValidation: true);
        var eci = ed.ReadSequence();
        eci.ReadObjectIdentifier();
        var alg = eci.ReadSequence();
        var keyLength = alg.ReadObjectIdentifier() switch { OidAes128Cbc => 16, OidAes192Cbc => 24, OidAes256Cbc => 32, _ => 0 };
        if (keyLength == 0)
        {
            return null; // older algorithms: EnvelopedCms reads those
        }

        var iv = alg.ReadOctetString();
        if (iv.Length != 16)
        {
            throw new CryptographicException("Bad AES-CBC IV.");
        }

        var cipher = eci.HasData ? ReadContent(eci) : throw new CryptographicException("Detached content.");
        if (Recipients.ReadKey(recipients, keys, n => n == keyLength) is not { } cek)
        {
            return null;
        }

        try
        {
            using var aes = Aes.Create();
            aes.Key = cek;
            return aes.DecryptCbc(cipher, iv, PaddingMode.PKCS7);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(cek);
        }
    }

    /// <summary>[0] IMPLICIT OCTET STRING, primitive (DER) or constructed in segments (BER, as some clients stream it).</summary>
    private static byte[] ReadContent(AsnReader eci)
    {
        var tag = new Asn1Tag(TagClass.ContextSpecific, 0);
        if (eci.TryReadPrimitiveOctetString(out var primitive, tag))
        {
            return primitive.ToArray();
        }

        return eci.ReadOctetString(tag);
    }
}
