using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace BlueMail.Infrastructure.Net;

/// <summary>
/// TLS certificate of a mail service (MX, submission, IMAP): PEM files from BM_TLS_CERT / BM_TLS_KEY, reloaded when they
/// change so a renewal needs no restart (PROMPT 8.1). Without them a self-signed certificate for the host name is made;
/// mail programs will warn about it, so production always sets the files. (Between mail servers, opportunistic TLS does not
/// validate it, RFC 7435; MTA-STS needs a real one, docs/03.)
/// </summary>
public sealed class ServerCertificate(IConfiguration config, string hostname, ILogger<ServerCertificate> log)
{
    private readonly Lock _gate = new();
    private X509Certificate2? _cert;
    private DateTime _loadedStamp;
    private (DateTime, DateTime) _brokenStamp;

    public X509Certificate2 Get()
    {
        var certPath = config["BM_TLS_CERT"];
        var keyPath = config["BM_TLS_KEY"];
        lock (_gate)
        {
            if (!string.IsNullOrEmpty(certPath) && !string.IsNullOrEmpty(keyPath) && File.Exists(certPath) && File.Exists(keyPath))
            {
                var stamp = File.GetLastWriteTimeUtc(certPath);
                if (_cert is null || stamp != _loadedStamp)
                {
                    try
                    {
                        using var pem = X509Certificate2.CreateFromPemFile(certPath, keyPath);
                        _cert = X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null); // SslStream needs an exportable key
                        _loadedStamp = stamp;
                        log.LogInformation("Loaded TLS certificate {Subject}, expires {Expiry}", _cert.Subject, _cert.NotAfter);
                    }
                    catch (Exception ex) when (ex is CryptographicException or ArgumentException or IOException or UnauthorizedAccessException)
                    {
                        // Half written, or the key is not renewed yet: every connection failed until the next renewal. The one in use stays,
                        // the files are read again for the next connection, and it is said once for each state of the files.
                        var broken = (stamp, File.GetLastWriteTimeUtc(keyPath));
                        if (broken != _brokenStamp)
                        {
                            _brokenStamp = broken;
                            log.LogError(ex, "TLS certificate {Cert} with key {Key} cannot be used: {InUse} stays in use", certPath, keyPath, _cert?.Subject ?? "a self-signed certificate");
                        }
                    }
                }

                if (_cert is not null)
                {
                    return _cert;
                }
            }
            else if (_cert is null && !string.IsNullOrEmpty(certPath))
            {
                // Set but not readable (a folder of root's, BUG-420): said as such, not as "not set".
                log.LogError("TLS certificate {Cert} or key {Key} cannot be read: falling back to a self-signed certificate", certPath, keyPath);
            }

            if (_cert is null)
            {
                using var rsa = RSA.Create(2048);
                var req = new CertificateRequest("CN=" + hostname, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                var san = new SubjectAlternativeNameBuilder();
                san.AddDnsName(hostname);
                req.CertificateExtensions.Add(san.Build());
                using var self = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
                _cert = X509CertificateLoader.LoadPkcs12(self.Export(X509ContentType.Pkcs12), null);
                log.LogWarning("No usable BM_TLS_CERT/BM_TLS_KEY: using a self-signed certificate for {Host}", hostname);
            }

            return _cert;
        }
    }
}
