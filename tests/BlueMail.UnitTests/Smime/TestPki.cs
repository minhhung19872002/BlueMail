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
        string? subjectEmail = null)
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
        using var cert = req.Create(Intermediate, notBefore ?? DateTimeOffset.UtcNow.AddDays(-30), notAfter ?? DateTimeOffset.UtcNow.AddYears(1), Serial());
        // Through PKCS#12, as a user's import would be: the key is usable for CMS on every platform.
        var pfx = cert.CopyWithPrivateKey(key).Export(X509ContentType.Pkcs12, "t");
        return X509CertificateLoader.LoadPkcs12(pfx, "t", X509KeyStorageFlags.Exportable);
    }

    /// <summary>The PEM of a certificate.</summary>
    public static string Pem(X509Certificate2 cert) => cert.ExportCertificatePem();

    /// <summary>The PEM of a private key (PKCS#8, unencrypted; tests only).</summary>
    public static string KeyPem(X509Certificate2 cert) => cert.GetRSAPrivateKey()!.ExportPkcs8PrivateKeyPem();
}
