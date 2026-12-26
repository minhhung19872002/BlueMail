using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BlueMail.Infrastructure.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace BlueMail.UnitTests.Infrastructure;

public sealed class ServerCertificateTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("bm-cert").FullName;
    private int _writes;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static (string Cert, string Key) Pem(string name)
    {
        using var rsa = RSA.Create(2048);
        using var cert = new CertificateRequest("CN=" + name, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return (cert.ExportCertificatePem(), rsa.ExportPkcs8PrivateKeyPem());
    }

    private string Write(string file, string text)
    {
        var path = Path.Combine(_dir, file);
        File.WriteAllText(path, text);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(++_writes)); // later than the last one, however coarse the clock
        return path;
    }

    private ServerCertificate Source() => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["BM_TLS_CERT"] = Path.Combine(_dir, "c.pem"), ["BM_TLS_KEY"] = Path.Combine(_dir, "k.pem"),
    }).Build(), "mail.test", NullLogger<ServerCertificate>.Instance);

    [Fact]
    public void A_broken_renewal_keeps_the_certificate_in_use_until_it_is_whole()
    {
        var (cert, key) = Pem("old");
        var (cert2, key2) = Pem("new");
        Write("k.pem", key);
        Write("c.pem", cert);
        var source = Source();
        source.Get()!.Subject.Should().Be("CN=old");

        Write("c.pem", cert2[..(cert2.Length / 2)]);
        source.Get()!.Subject.Should().Be("CN=old", "half a file");
        Write("c.pem", cert2);
        source.Get()!.Subject.Should().Be("CN=old", "the key is not renewed yet");
        Write("k.pem", key2);
        source.Get()!.Subject.Should().Be("CN=new", "the certificate file itself did not change again");
        source.Get()!.HasPrivateKey.Should().BeTrue();
    }

    [Fact]
    public void A_broken_file_at_the_start_gives_a_self_signed_certificate_until_it_is_whole()
    {
        var (cert, key) = Pem("real");
        Write("k.pem", key);
        Write("c.pem", "not a certificate");
        var source = Source();
        source.Get()!.Subject.Should().Be("CN=mail.test");
        Write("c.pem", cert);
        source.Get()!.Subject.Should().Be("CN=real");
    }
}
