using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using BlueMail.Dns;
using BlueMail.Infrastructure.Net;
using BlueMail.Protocols.Imap;
using BlueMail.Protocols.Smtp;

namespace BlueMail.UnitTests.Smtp;

/// <summary>What the certificate of a server that is not ours can make us do.</summary>
public sealed class OutgoingTlsTests : IDisposable
{
    private const string Host = "mx.example.org";
    private readonly ECDsa _authorityKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly ECDsa _serverKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly X509Certificate2 _authority;
    private readonly TcpListener _page = new(IPAddress.Loopback, 0);
    private readonly TcpListener _server = new(IPAddress.Loopback, 0);
    private int _pageVisits;

    public OutgoingTlsTests()
    {
        var r = new CertificateRequest("CN=Published Authority " + Guid.NewGuid().ToString("N"), _authorityKey, HashAlgorithmName.SHA256);
        r.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        _authority = r.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        _page.Start();
        _server.Start();
        _ = ServePageAsync();
    }

    public void Dispose()
    {
        _page.Stop();
        _server.Stop();
        _authority.Dispose();
        _authorityKey.Dispose();
        _serverKey.Dispose();
    }

    private static int Port(TcpListener l) => ((IPEndPoint)l.LocalEndpoint).Port;

    private async Task ServePageAsync()
    {
        try
        {
            while (true)
            {
                using var c = await _page.AcceptTcpClientAsync();
                Interlocked.Increment(ref _pageVisits);
                var body = _authority.RawData;
                await c.GetStream().WriteAsync((byte[])[.. Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"), .. body]);
            }
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException or IOException)
        {
            // the test is over
        }
    }

    /// <summary>A certificate of the host that says its issuer's certificate is at a page of the server's choice.</summary>
    private X509Certificate2 Certificate(ECDsa signer)
    {
        var r = new CertificateRequest("CN=" + Host, _serverKey, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(Host);
        r.CertificateExtensions.Add(san.Build());
        r.CertificateExtensions.Add(new X509AuthorityInformationAccessExtension(null, [$"http://127.0.0.1:{Port(_page)}/{Guid.NewGuid():N}.cer"]));
        using var cert = r.Create(_authority.SubjectName, X509SignatureGenerator.CreateForECDsa(signer), DateTimeOffset.UtcNow.AddDays(-1),
            DateTimeOffset.UtcNow.AddDays(20), RandomNumberGenerator.GetBytes(8));
        using var withKey = cert.CopyWithPrivateKey(_serverKey);
        return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null);
    }

    private async Task ServeAsync(X509Certificate2 cert, bool smtp)
    {
        using var c = await _server.AcceptTcpClientAsync();
        var plain = c.GetStream();
        if (smtp)
        {
            using var reader = new StreamReader(plain, Encoding.ASCII, false, 1024, leaveOpen: true);
            await plain.WriteAsync("220 mx\r\n"u8.ToArray());
            await reader.ReadLineAsync();
            await plain.WriteAsync("250-mx\r\n250 STARTTLS\r\n"u8.ToArray());
            await reader.ReadLineAsync();
            await plain.WriteAsync("220 go\r\n"u8.ToArray());
        }

        try
        {
            await using var tls = new SslStream(plain);
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificateContext = SslStreamCertificateContext.Create(cert, null, offline: true),
            });
            await tls.WriteAsync(smtp ? "250 mx\r\n"u8.ToArray() : "* OK [CAPABILITY IMAP4rev1] ready\r\n"u8.ToArray());
            await tls.ReadAtLeastAsync(new byte[100], 1, throwOnEndOfStream: false);
        }
        catch (Exception e) when (e is IOException or System.Security.Authentication.AuthenticationException)
        {
            // refused by the client
        }
    }

    [Fact]
    public async Task A_mail_servers_certificate_does_not_name_pages_we_fetch()
    {
        // BUG-593: the page in "authority information access" was fetched before any check, by a server inside our network.
        using var cert = Certificate(_authorityKey);
        var serve = ServeAsync(cert, smtp: true);
        await using (var client = new SmtpClient(new SmtpClientOptions { Helo = "mail.test" }))
        {
            await client.ConnectAsync(Host, IPAddress.Loopback, Port(_server), default);
            client.TlsActive.Should().BeTrue("opportunistic TLS takes any certificate");
        }

        await serve;
        Volatile.Read(ref _pageVisits).Should().Be(0);
    }

    [Fact]
    public async Task The_certificate_of_a_mailbox_being_imported_does_not_either()
    {
        using var cert = Certificate(_authorityKey);
        var serve = ServeAsync(cert, smtp: false);
        await using (var client = new ImapClient(new ImapClientOptions { Tls = ImapTls.Implicit, CertificateValidation = ImapCertificates.WithPinned([cert]) }))
        {
            await client.ConnectAsync(Host, IPAddress.Loopback, Port(_server), default);
        }

        await serve;
        Volatile.Read(ref _pageVisits).Should().Be(0);
    }

    [Fact]
    public void Nor_does_the_certificate_of_a_page_strangers_choose()
    {
        using var handler = SafeHttpFetcher.PublicOnlyHandler();
        handler.SslOptions.CertificateChainPolicy.Should().NotBeNull();
        handler.SslOptions.CertificateChainPolicy!.DisableCertificateDownloads.Should().BeTrue();
    }

    [Fact]
    public async Task A_certificate_that_only_names_the_published_authority_is_refused()
    {
        // BUG-592 with a real handshake: signed by somebody else, with the authority as its issuer and its certificate one page away.
        using var cert = Certificate(_serverKey);
        var policy = new DanePolicy(DaneState.Required, [new TlsaData(2, 0, 1, SHA256.HashData(_authority.RawData))]);
        var serve = ServeAsync(cert, smtp: true);
        await using (var client = new SmtpClient(new SmtpClientOptions
        {
            Helo = "mail.test", Tls = TlsRequirement.Required, CertificateCheck = (leaf, chain) => Dane.Matches(policy, Host, leaf, chain),
        }))
        {
            await client.Invoking(c => c.ConnectAsync(Host, IPAddress.Loopback, Port(_server), default)).Should().ThrowAsync<SmtpClientException>();
        }

        await serve.WaitAsync(TimeSpan.FromSeconds(30)); // over once the client is closed
    }
}
