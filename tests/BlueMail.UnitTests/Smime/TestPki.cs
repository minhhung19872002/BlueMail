using System.Formats.Asn1;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace BlueMail.UnitTests.SecureMail;

/// <summary>A small certificate authority for S/MIME tests: root, intermediate, and people's certificates (RSA, email protection).</summary>
public sealed class TestPki
{
    public X509Certificate2 Root { get; }
    public X509Certificate2 Intermediate { get; }

    public TestPki(string name = "BlueMail Test")
    {
        using var rootKey = RSA.Create(2048);
        var rootReq = new CertificateRequest($"CN={name} Root CA, O=BlueMail Tests", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        rootReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        rootReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        rootReq.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(rootReq.PublicKey, false));
        Root = rootReq.CreateSelfSigned(DateTimeOffset.UtcNow.AddYears(-5), DateTimeOffset.UtcNow.AddYears(10));

        var interKey = RSA.Create(2048);
        var interReq = new CertificateRequest($"CN={name} Issuing CA, O=BlueMail Tests", interKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        interReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        interReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        interReq.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(interReq.PublicKey, false));
        interReq.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(Root, true, false));
        using var inter = interReq.Create(Root, DateTimeOffset.UtcNow.AddYears(-4), DateTimeOffset.UtcNow.AddYears(5), Serial());
        Intermediate = inter.CopyWithPrivateKey(interKey);
    }

    private static byte[] Serial()
    {
        var s = RandomNumberGenerator.GetBytes(12);
        s[0] &= 0x7f; // positive
        return s;
    }

    /// <summary>A person's certificate with its private key, issued by the intermediate.</summary>
    public X509Certificate2 Person(string email, DateTimeOffset? notBefore = null, DateTimeOffset? notAfter = null, bool emailProtection = true,
        string? subjectEmail = null, string? ocspUrl = null, string? crlUrl = null, string[]? crlUrls = null)
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest($"CN={email}, O=BlueMail Tests" + (subjectEmail is null ? "" : $", E={subjectEmail}"), key, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid(emailProtection ? "1.3.6.1.5.5.7.3.4" : "1.3.6.1.5.5.7.3.1")], false));
        if (subjectEmail is null)
        {
            var san = new SubjectAlternativeNameBuilder();
            san.AddEmailAddress(email);
            req.CertificateExtensions.Add(san.Build());
        }

        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        req.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(Intermediate, true, false));
        if (ocspUrl is not null)
        {
            req.CertificateExtensions.Add(new X509AuthorityInformationAccessExtension([ocspUrl], null));
        }

        if (crlUrl is not null)
        {
            req.CertificateExtensions.Add(CertificateRevocationListBuilder.BuildCrlDistributionPointExtension([crlUrl]));
        }

        if (crlUrls is not null)
        {
            req.CertificateExtensions.Add(CertificateRevocationListBuilder.BuildCrlDistributionPointExtension(crlUrls));
        }

        using var cert = req.Create(Intermediate, notBefore ?? DateTimeOffset.UtcNow.AddDays(-30), notAfter ?? DateTimeOffset.UtcNow.AddYears(1), Serial());
        // Through PKCS#12, as a user's import would be: the key is usable for CMS on every platform.
        var pfx = cert.CopyWithPrivateKey(key).Export(X509ContentType.Pkcs12, "t");
        return X509CertificateLoader.LoadPkcs12(pfx, "t", X509KeyStorageFlags.Exportable);
    }

    /// <summary>A person's elliptic-curve certificate (ECDSA signing and ECDH key agreement on one key), with its private key.</summary>
    public X509Certificate2 PersonEc(string email, ECCurve curve, X509KeyUsageFlags usage = X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyAgreement)
    {
        using var key = ECDsa.Create(curve);
        var req = new CertificateRequest($"CN={email}, O=BlueMail Tests", key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(usage, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.4")], false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddEmailAddress(email);
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        req.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(Intermediate, true, false));
        using var issuerKey = Intermediate.GetRSAPrivateKey()!;
        using var cert = req.Create(Intermediate.SubjectName, X509SignatureGenerator.CreateForRSA(issuerKey, RSASignaturePadding.Pkcs1),
            DateTimeOffset.UtcNow.AddDays(-30), DateTimeOffset.UtcNow.AddYears(1), Serial());
        var pfx = cert.CopyWithPrivateKey(key).Export(X509ContentType.Pkcs12, "t");
        return X509CertificateLoader.LoadPkcs12(pfx, "t", X509KeyStorageFlags.Exportable);
    }

    /// <summary>A delegated OCSP responder of the intermediate (id-kp-OCSPSigning), with its private key.</summary>
    public X509Certificate2 OcspResponder()
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest("CN=OCSP Responder, O=BlueMail Tests", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.9")], false));
        using var cert = req.Create(Intermediate, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30), Serial());
        return X509CertificateLoader.LoadPkcs12(cert.CopyWithPrivateKey(key).Export(X509ContentType.Pkcs12, "t"), "t", X509KeyStorageFlags.Exportable);
    }

    /// <summary>An OCSP answer signed by the intermediate itself (DER).</summary>
    public byte[] Ocsp(X509Certificate2 cert, bool revoked, DateTimeOffset thisUpdate, DateTimeOffset? nextUpdate)
    {
        var id = new AsnReader(BlueMail.Smime.RevocationChecker.OcspRequest(cert, Intermediate), AsnEncodingRules.DER)
            .ReadSequence().ReadSequence().ReadSequence().ReadSequence().ReadEncodedValue();
        var explicit0 = new Asn1Tag(TagClass.ContextSpecific, 0, true);
        var tbs = new AsnWriter(AsnEncodingRules.DER);
        using (tbs.PushSequence())
        {
            using (tbs.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 1, true)))
            {
                tbs.WriteEncodedValue(Intermediate.SubjectName.RawData);
            }

            tbs.WriteGeneralizedTime(thisUpdate, omitFractionalSeconds: true);
            using (tbs.PushSequence())
            using (tbs.PushSequence())
            {
                tbs.WriteEncodedValue(id.Span);
                if (revoked)
                {
                    using (tbs.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 1, true)))
                    {
                        tbs.WriteGeneralizedTime(thisUpdate, omitFractionalSeconds: true);
                    }
                }
                else
                {
                    tbs.WriteNull(new Asn1Tag(TagClass.ContextSpecific, 0));
                }

                tbs.WriteGeneralizedTime(thisUpdate, omitFractionalSeconds: true);
                if (nextUpdate is { } n)
                {
                    using (tbs.PushSequence(explicit0))
                    {
                        tbs.WriteGeneralizedTime(n, omitFractionalSeconds: true);
                    }
                }
            }
        }

        using var key = Intermediate.GetRSAPrivateKey()!;
        var basic = new AsnWriter(AsnEncodingRules.DER);
        using (basic.PushSequence())
        {
            basic.WriteEncodedValue(tbs.Encode());
            using (basic.PushSequence())
            {
                basic.WriteObjectIdentifier("1.2.840.113549.1.1.11");
                basic.WriteNull();
            }

            basic.WriteBitString(key.SignData(tbs.Encode(), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        }

        var w = new AsnWriter(AsnEncodingRules.DER);
        using (w.PushSequence())
        {
            w.WriteEncodedValue([0x0a, 0x01, 0x00]); // successful
            using (w.PushSequence(explicit0))
            using (w.PushSequence())
            {
                w.WriteObjectIdentifier("1.3.6.1.5.5.7.48.1.1");
                w.WriteOctetString(basic.Encode());
            }
        }

        return w.Encode();
    }

    /// <summary>A CRL of the intermediate listing the certificates (DER).</summary>
    public byte[] Crl(IEnumerable<X509Certificate2> revoked, DateTimeOffset? nextUpdate = null, X509Certificate2? signer = null)
    {
        var builder = new CertificateRevocationListBuilder();
        foreach (var c in revoked)
        {
            builder.AddEntry(c, DateTimeOffset.UtcNow.AddHours(-1));
        }

        return builder.Build(signer ?? Intermediate, BigInteger.One, nextUpdate ?? DateTimeOffset.UtcNow.AddDays(7), HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1, DateTimeOffset.UtcNow.AddHours(-1));
    }

    /// <summary>The same list with one more extension in it, signed again by the intermediate.</summary>
    public byte[] CrlWith(byte[] crl, string oid, bool critical, byte[] value)
    {
        var list = new AsnReader(crl, AsnEncodingRules.DER).ReadSequence();
        var tbs = list.ReadSequence();
        var algorithm = list.ReadEncodedValue();
        var w = new AsnWriter(AsnEncodingRules.DER);
        using (w.PushSequence())
        {
            while (tbs.HasData && tbs.PeekTag().TagClass != TagClass.ContextSpecific)
            {
                w.WriteEncodedValue(tbs.ReadEncodedValue().Span);
            }

            var known = tbs.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true)).ReadSequence();
            using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true)))
            using (w.PushSequence())
            {
                while (known.HasData)
                {
                    w.WriteEncodedValue(known.ReadEncodedValue().Span);
                }

                using (w.PushSequence())
                {
                    w.WriteObjectIdentifier(oid);
                    if (critical)
                    {
                        w.WriteBoolean(true);
                    }

                    w.WriteOctetString(value);
                }
            }
        }

        var signed = w.Encode();
        using var key = Intermediate.GetRSAPrivateKey()!;
        var o = new AsnWriter(AsnEncodingRules.DER);
        using (o.PushSequence())
        {
            o.WriteEncodedValue(signed);
            o.WriteEncodedValue(algorithm.Span);
            o.WriteBitString(key.SignData(signed, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        }

        return o.Encode();
    }

    /// <summary>A .pfx as certificate authorities hand them out: the person's certificate and key, with the intermediate.</summary>
    public byte[] Pfx(X509Certificate2 person, string password) =>
        new X509Certificate2Collection { person, X509CertificateLoader.LoadCertificate(Intermediate.RawData) }.Export(X509ContentType.Pkcs12, password)!;

    /// <summary>The PEM of a certificate.</summary>
    public static string Pem(X509Certificate2 cert) => cert.ExportCertificatePem();

    /// <summary>The PEM of a private key (PKCS#8, unencrypted; tests only).</summary>
    public static string KeyPem(X509Certificate2 cert) =>
        ((System.Security.Cryptography.AsymmetricAlgorithm?)cert.GetRSAPrivateKey() ?? cert.GetECDsaPrivateKey())!.ExportPkcs8PrivateKeyPem();
}
