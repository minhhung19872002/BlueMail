using System.Buffers.Binary;
using System.Formats.Asn1;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace BlueMail.Smime;

/// <summary>
/// CMS RecipientInfos (RFC 5652 6.2) for the enveloped layers written and read here: RSA key transport (ktri, PKCS#1 v1.5 written;
/// PKCS#1 v1.5 and OAEP SHA-1/SHA-256 read) and elliptic-curve key agreement (kari, RFC 5753 with the RFC 8551 2.7 choices):
/// ephemeral-static ECDH on the recipient's curve, the ANSI X9.63 KDF and AES key wrap (RFC 3394). Written: P-256 with SHA-256 and
/// AES-128 wrap, P-384 with SHA-384 and AES-256 wrap, P-521 with SHA-512 and AES-256 wrap. Read: standard or cofactor ECDH (the
/// same for the prime curves) with the SHA-1/224/256/384/512 KDFs and AES-128/192/256 wrap, recipients by issuer and serial or
/// by subject key identifier.
/// </summary>
public static class Recipients
{
    private const string OidRsa = "1.2.840.113549.1.1.1";
    private const string OidRsaOaep = "1.2.840.113549.1.1.7";
    private const string OidSha1 = "1.3.14.3.2.26";
    private const string OidSha256 = "2.16.840.1.101.3.4.2.1";
    private const string OidMgf1 = "1.2.840.113549.1.1.8";
    private const string OidEcPublicKey = "1.2.840.10045.2.1";
    private const string OidAes128Wrap = "2.16.840.1.101.3.4.1.5";
    private const string OidAes192Wrap = "2.16.840.1.101.3.4.1.25";
    private const string OidAes256Wrap = "2.16.840.1.101.3.4.1.45";

    /// <summary>Key agreement schemes (RFC 5753 7.1.4, RFC 8418): OID to the KDF hash; cofactor ECDH equals standard ECDH on prime curves.</summary>
    private static readonly Dictionary<string, HashAlgorithmName> Schemes = new()
    {
        ["1.3.133.16.840.63.0.2"] = HashAlgorithmName.SHA1, // dhSinglePass-stdDH-sha1kdf-scheme
        ["1.3.132.1.11.0"] = new HashAlgorithmName("SHA224"),
        ["1.3.132.1.11.1"] = HashAlgorithmName.SHA256,
        ["1.3.132.1.11.2"] = HashAlgorithmName.SHA384,
        ["1.3.132.1.11.3"] = HashAlgorithmName.SHA512,
        ["1.3.133.16.840.63.0.3"] = HashAlgorithmName.SHA1, // dhSinglePass-cofactorDH-sha1kdf-scheme
        ["1.3.132.1.14.0"] = new HashAlgorithmName("SHA224"),
        ["1.3.132.1.14.1"] = HashAlgorithmName.SHA256,
        ["1.3.132.1.14.2"] = HashAlgorithmName.SHA384,
        ["1.3.132.1.14.3"] = HashAlgorithmName.SHA512,
    };

    /// <summary>Whether mail can be encrypted to this certificate's key here: RSA or an EC key on P-256, P-384 or P-521.</summary>
    public static bool IsSupportedKey(X509Certificate2 cert)
    {
        using var rsa = cert.GetRSAPublicKey();
        if (rsa is not null)
        {
            return true;
        }

        return cert.PublicKey.Oid.Value == OidEcPublicKey && Curve(cert) is not null;
    }

    /// <summary>Whether the certificate's key is an elliptic-curve key (a key agreement recipient).</summary>
    public static bool IsEc(X509Certificate2 cert) => cert.PublicKey.Oid.Value == OidEcPublicKey;

    /// <summary>Writes one RecipientInfo for the certificate carrying the content-encryption key.</summary>
    public static void Write(AsnWriter w, X509Certificate2 cert, byte[] cek)
    {
        if (IsEc(cert))
        {
            WriteKeyAgreement(w, cert, cek);
            return;
        }

        using var rsa = cert.GetRSAPublicKey() ?? throw new NotSupportedException($"Only RSA and EC recipient certificates ({cert.Subject}).");
        using (w.PushSequence())
        {
            w.WriteInteger(0);
            WriteIssuerAndSerial(w, cert);
            using (w.PushSequence())
            {
                w.WriteObjectIdentifier(OidRsa);
                w.WriteNull();
            }

            w.WriteOctetString(rsa.Encrypt(cek, RSAEncryptionPadding.Pkcs1));
        }
    }

    /// <summary>
    /// The content-encryption key from a RecipientInfos SET, with the first key that is for one of its recipients; null when none is.
    /// <paramref name="validLength"/> rejects a key of the wrong size for the content algorithm (the wrong key for a recipient).
    /// </summary>
    public static byte[]? ReadKey(AsnReader recipientInfos, X509Certificate2Collection keys, Func<int, bool> validLength)
    {
        var tries = MaxTries;
        Exception? unreadable = null;
        while (recipientInfos.HasData && tries > 0)
        {
            var tag = recipientInfos.PeekTag();
            var info = new AsnReader(recipientInfos.ReadEncodedValue(), AsnEncodingRules.BER);
            byte[]? cek = null;
            try
            {
                if (tag == Asn1Tag.Sequence)
                {
                    cek = KeyTransport(info.ReadSequence(), keys, ref tries);
                }
                else if (tag.HasSameClassAndValue(new Asn1Tag(TagClass.ContextSpecific, 1)))
                {
                    cek = KeyAgreement(info.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 1)), keys, ref tries);
                }

                // KEK, password, other: not for certificate keys
            }
            catch (Exception e) when (e is CryptographicException or AsnContentException)
            {
                unreadable = e; // an algorithm of another recipient that is not known here does not hide ours (BUG-596)
            }

            if (cek is not null && validLength(cek.Length))
            {
                return cek;
            }
        }

        return unreadable is null ? null : throw new CryptographicException("No readable recipient: " + unreadable.Message, unreadable);
    }

    /// <summary>
    /// Private key operations per message: the sender decides how many entries name the reader's certificate, and a message of the
    /// largest size held a hundred thousand of them (BUG-597).
    /// </summary>
    private const int MaxTries = 16;

    // ---------------------------------------------------------------- key transport (RSA)

    private static byte[]? KeyTransport(AsnReader ktri, X509Certificate2Collection keys, ref int tries)
    {
        ktri.ReadInteger();
        var matches = RecipientMatcher(ktri);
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

            if (tries-- <= 0)
            {
                return null;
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

    // ---------------------------------------------------------------- key agreement (ECDH, RFC 5753)

    private static void WriteKeyAgreement(AsnWriter w, X509Certificate2 cert, byte[] cek)
    {
        var curve = Curve(cert) ?? throw new NotSupportedException($"Unsupported EC curve ({cert.Subject}).");
        var (scheme, hash, wrap, kekLength) = curve.Oid.Value switch
        {
            "1.2.840.10045.3.1.7" => ("1.3.132.1.11.1", HashAlgorithmName.SHA256, OidAes128Wrap, 16),
            "1.3.132.0.34" => ("1.3.132.1.11.2", HashAlgorithmName.SHA384, OidAes256Wrap, 32),
            _ => ("1.3.132.1.11.3", HashAlgorithmName.SHA512, OidAes256Wrap, 32),
        };
        using var recipient = cert.GetECDiffieHellmanPublicKey() ?? throw new NotSupportedException($"No EC key ({cert.Subject}).");
        using var ephemeral = ECDiffieHellman.Create(curve);
        var z = ephemeral.DeriveRawSecretAgreement(recipient.PublicKey);
        var kek = Kdf(hash, z, SharedInfo(wrap, null, kekLength), kekLength);
        CryptographicOperations.ZeroMemory(z);
        var wrapped = AesKeyWrap.Wrap(kek, cek);
        CryptographicOperations.ZeroMemory(kek);
        var q = ephemeral.ExportParameters(false).Q;

        using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 1, true)))
        {
            w.WriteInteger(3);
            using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true)))
            using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 1, true)))
            {
                using (w.PushSequence())
                {
                    w.WriteObjectIdentifier(OidEcPublicKey); // parameters absent (RFC 5753 7.1.2): the recipient's curve
                }

                w.WriteBitString([0x04, .. q.X!, .. q.Y!]);
            }

            using (w.PushSequence())
            {
                w.WriteObjectIdentifier(scheme);
                using (w.PushSequence())
                {
                    w.WriteObjectIdentifier(wrap);
                }
            }

            using (w.PushSequence())
            using (w.PushSequence())
            {
                WriteIssuerAndSerial(w, cert);
                w.WriteOctetString(wrapped);
            }
        }
    }

    private static byte[]? KeyAgreement(AsnReader kari, X509Certificate2Collection keys, ref int tries)
    {
        if (!kari.TryReadInt32(out var version) || version != 3)
        {
            throw new CryptographicException("Bad KeyAgreeRecipientInfo version.");
        }

        var originator = kari.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true));
        if (!originator.PeekTag().HasSameClassAndValue(new Asn1Tag(TagClass.ContextSpecific, 1)))
        {
            return null; // a static originator key named by certificate: not written by S/MIME clients (RFC 8551 2.7.1.2)
        }

        var originatorKey = originator.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 1));
        if (originatorKey.ReadSequence().ReadObjectIdentifier() != OidEcPublicKey)
        {
            throw new CryptographicException("Unsupported originator key.");
        }

        var point = originatorKey.ReadBitString(out _);
        byte[]? ukm = null;
        if (kari.PeekTag().HasSameClassAndValue(new Asn1Tag(TagClass.ContextSpecific, 1)))
        {
            ukm = kari.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 1, true)).ReadOctetString();
        }

        var alg = kari.ReadSequence();
        var scheme = alg.ReadObjectIdentifier();
        if (!Schemes.TryGetValue(scheme, out var hash))
        {
            throw new CryptographicException("Unsupported key agreement: " + scheme);
        }

        var wrap = alg.ReadSequence().ReadObjectIdentifier();
        var kekLength = wrap switch { OidAes128Wrap => 16, OidAes192Wrap => 24, OidAes256Wrap => 32, _ => 0 };
        if (kekLength == 0)
        {
            throw new CryptographicException("Unsupported key wrap: " + wrap);
        }

        var encryptedKeys = kari.ReadSequence();
        while (encryptedKeys.HasData)
        {
            var rek = encryptedKeys.ReadSequence();
            Func<X509Certificate2, bool> matches;
            if (rek.PeekTag() == Asn1Tag.Sequence)
            {
                matches = IssuerAndSerial(rek.ReadSequence());
            }
            else
            {
                var rKeyId = rek.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0));
                matches = Ski(rKeyId.ReadOctetString());
            }

            var wrapped = rek.ReadOctetString();
            foreach (var cert in keys.Where(c => c.HasPrivateKey && IsEc(c) && matches(c)))
            {
                using var mine = PrivateKey(cert);
                if (mine is null)
                {
                    continue;
                }

                if (tries-- <= 0)
                {
                    return null;
                }

                var p = mine.ExportParameters(false);
                var size = p.Q.X!.Length;
                if (point.Length != 1 + 2 * size || point[0] != 0x04)
                {
                    throw new CryptographicException("Unsupported originator point.");
                }

                using var theirs = ECDiffieHellman.Create(new ECParameters
                {
                    Curve = p.Curve, Q = new ECPoint { X = point[1..(1 + size)], Y = point[(1 + size)..] },
                });
                var z = mine.DeriveRawSecretAgreement(theirs.PublicKey);
                var kek = Kdf(hash, z, SharedInfo(wrap, ukm, kekLength), kekLength);
                CryptographicOperations.ZeroMemory(z);
                try
                {
                    return AesKeyWrap.Unwrap(kek, wrapped);
                }
                catch (CryptographicException)
                {
                    // Not this key: try the next.
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(kek);
                }
            }
        }

        return null;
    }

    /// <summary>The recipient's EC private key for ECDH; an ECDSA key of the same pair works too (one key, two uses).</summary>
    private static ECDiffieHellman? PrivateKey(X509Certificate2 cert)
    {
        try
        {
            if (cert.GetECDiffieHellmanPrivateKey() is { } dh)
            {
                return dh;
            }
        }
        catch (CryptographicException)
        {
            // A key the platform marks for signing only: below.
        }

        using var dsa = cert.GetECDsaPrivateKey();
        return dsa is null ? null : ECDiffieHellman.Create(dsa.ExportParameters(true));
    }

    private static ECCurve? Curve(X509Certificate2 cert)
    {
        using var ec = cert.GetECDiffieHellmanPublicKey();
        var oid = ec?.ExportParameters(false).Curve.Oid.Value;
        return oid switch
        {
            "1.2.840.10045.3.1.7" => ECCurve.NamedCurves.nistP256,
            "1.3.132.0.34" => ECCurve.NamedCurves.nistP384,
            "1.3.132.0.35" => ECCurve.NamedCurves.nistP521,
            _ => null,
        };
    }

    /// <summary>ECC-CMS-SharedInfo (RFC 5753 7.2): the wrap algorithm (parameters absent), the UKM if any, the KEK length in bits.</summary>
    private static byte[] SharedInfo(string wrapOid, byte[]? ukm, int kekLength)
    {
        var w = new AsnWriter(AsnEncodingRules.DER);
        using (w.PushSequence())
        {
            using (w.PushSequence())
            {
                w.WriteObjectIdentifier(wrapOid);
            }

            if (ukm is not null)
            {
                using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true)))
                {
                    w.WriteOctetString(ukm);
                }
            }

            using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 2, true)))
            {
                var bits = new byte[4];
                BinaryPrimitives.WriteInt32BigEndian(bits, kekLength * 8);
                w.WriteOctetString(bits);
            }
        }

        return w.Encode();
    }

    /// <summary>ANSI X9.63 KDF (SEC 1 3.6.1): Hash(Z || counter || SharedInfo) for counter = 1, 2, … until enough bytes.</summary>
    internal static byte[] Kdf(HashAlgorithmName hash, byte[] z, byte[] sharedInfo, int length)
    {
        var output = new byte[length];
        var done = 0;
        for (uint counter = 1; done < length; counter++)
        {
            using var h = IncrementalHash.CreateHash(hash);
            h.AppendData(z);
            var c = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(c, counter);
            h.AppendData(c);
            h.AppendData(sharedInfo);
            var block = h.GetHashAndReset();
            var take = Math.Min(block.Length, length - done);
            block.AsSpan(0, take).CopyTo(output.AsSpan(done));
            done += take;
        }

        return output;
    }

    // ---------------------------------------------------------------- identifiers

    private static void WriteIssuerAndSerial(AsnWriter w, X509Certificate2 cert)
    {
        using (w.PushSequence())
        {
            w.WriteEncodedValue(cert.IssuerName.RawData);
            w.WriteIntegerUnsigned(cert.SerialNumberBytes.Span);
        }
    }

    private static Func<X509Certificate2, bool> RecipientMatcher(AsnReader r) =>
        r.PeekTag() == Asn1Tag.Sequence ? IssuerAndSerial(r.ReadSequence()) : Ski(r.ReadOctetString(new Asn1Tag(TagClass.ContextSpecific, 0)));

    private static Func<X509Certificate2, bool> IssuerAndSerial(AsnReader ias)
    {
        var issuer = ias.ReadEncodedValue().ToArray();
        var serial = ias.ReadInteger();
        return c => c.IssuerName.RawData.AsSpan().SequenceEqual(issuer)
                    && new BigInteger(c.SerialNumberBytes.Span, isUnsigned: true, isBigEndian: true) == serial;
    }

    private static Func<X509Certificate2, bool> Ski(byte[] id)
    {
        var hex = Convert.ToHexString(id);
        return c => c.Extensions.OfType<X509SubjectKeyIdentifierExtension>().Any(e => string.Equals(e.SubjectKeyIdentifier, hex, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>AES key wrap without padding (RFC 3394), the key-encryption algorithm of CMS key agreement (RFC 3565).</summary>
public static class AesKeyWrap
{
    private static readonly byte[] Iv = [0xA6, 0xA6, 0xA6, 0xA6, 0xA6, 0xA6, 0xA6, 0xA6];

    public static byte[] Wrap(byte[] kek, byte[] key)
    {
        if (key.Length < 16 || key.Length % 8 != 0)
        {
            throw new CryptographicException("Key wrap needs a multiple of 8 bytes, at least 16.");
        }

        using var aes = Aes.Create();
        aes.Key = kek;
        var n = key.Length / 8;
        var a = Iv.ToArray();
        var r = key.ToArray();
        var b = new byte[16];
        for (var j = 0; j <= 5; j++)
        {
            for (var i = 1; i <= n; i++)
            {
                a.CopyTo(b, 0);
                Array.Copy(r, (i - 1) * 8, b, 8, 8);
                var e = aes.EncryptEcb(b, PaddingMode.None);
                var t = (ulong)(n * j + i);
                BinaryPrimitives.WriteUInt64BigEndian(a, BinaryPrimitives.ReadUInt64BigEndian(e) ^ t);
                Array.Copy(e, 8, r, (i - 1) * 8, 8);
            }
        }

        return [.. a, .. r];
    }

    public static byte[] Unwrap(byte[] kek, byte[] wrapped)
    {
        if (wrapped.Length < 24 || wrapped.Length % 8 != 0)
        {
            throw new CryptographicException("Bad wrapped key length.");
        }

        using var aes = Aes.Create();
        aes.Key = kek;
        var n = wrapped.Length / 8 - 1;
        var a = wrapped[..8];
        var r = wrapped[8..];
        var b = new byte[16];
        for (var j = 5; j >= 0; j--)
        {
            for (var i = n; i >= 1; i--)
            {
                var t = (ulong)(n * j + i);
                BinaryPrimitives.WriteUInt64BigEndian(b, BinaryPrimitives.ReadUInt64BigEndian(a) ^ t);
                Array.Copy(r, (i - 1) * 8, b, 8, 8);
                var d = aes.DecryptEcb(b, PaddingMode.None);
                Array.Copy(d, 0, a, 0, 8);
                Array.Copy(d, 8, r, (i - 1) * 8, 8);
            }
        }

        if (!CryptographicOperations.FixedTimeEquals(a, Iv))
        {
            CryptographicOperations.ZeroMemory(r);
            throw new CryptographicException("Key unwrap integrity check failed.");
        }

        return r;
    }
}
