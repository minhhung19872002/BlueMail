using System.Security.Cryptography.X509Certificates;
using BlueMail.Smime;

namespace BlueMail.UnitTests.SecureMail;

public sealed class RevocationTests
{
    private static readonly TestPki Pki = new("Revocation");

    [Fact]
    public void A_crl_of_the_issuer_tells_revoked_from_good_and_a_stale_or_foreign_one_tells_nothing()
    {
        var revoked = Pki.Person("gone@bluemail.test");
        var good = Pki.Person("here@bluemail.test");
        var now = DateTimeOffset.UtcNow;
        var crl = Pki.Crl([revoked]);
        RevocationChecker.ReadCrl(crl, revoked, Pki.Intermediate, now).Should().Be(RevocationResult.Revoked);
        RevocationChecker.ReadCrl(crl, good, Pki.Intermediate, now).Should().Be(RevocationResult.Good);
        RevocationChecker.ReadCrl(crl, good, Pki.Intermediate, now.AddDays(8)).Should().Be(RevocationResult.Unknown, "past nextUpdate");

        var pem = System.Text.Encoding.ASCII.GetBytes(System.Security.Cryptography.PemEncoding.WriteString("X509 CRL", crl));
        RevocationChecker.ReadCrl(pem, revoked, Pki.Intermediate, now).Should().Be(RevocationResult.Revoked);

        var other = new TestPki("Other");
        RevocationChecker.ReadCrl(other.Crl([]), revoked, Pki.Intermediate, now).Should().Be(RevocationResult.Unknown, "not signed by the issuer");
        RevocationChecker.ReadCrl([1, 2, 3], revoked, Pki.Intermediate, now).Should().Be(RevocationResult.Unknown);
    }

    [Fact]
    public async Task The_checker_asks_ocsp_first_falls_back_to_the_crl_and_treats_a_certificate_without_urls_as_good()
    {
        var revoked = Pki.Person("gone@bluemail.test", ocspUrl: "http://ocsp.ca.test/", crlUrl: "http://crl.ca.test/i.crl");
        RevocationChecker.OcspUrls(revoked).Select(u => u.ToString()).Should().Equal("http://ocsp.ca.test/");
        RevocationChecker.CrlUrls(revoked).Select(u => u.ToString()).Should().Equal("http://crl.ca.test/i.crl");

        var asked = new List<string>();
        var checker = new RevocationChecker((url, body, type, _) =>
        {
            asked.Add($"{(body is null ? "GET" : "POST")} {url} {type}");
            return Task.FromResult(url.Host == "crl.ca.test" ? Pki.Crl([revoked]) : null);
        });
        (await checker.CheckAsync(revoked, Pki.Intermediate)).Should().Be(RevocationResult.Revoked);
        asked.Should().Equal("POST http://ocsp.ca.test/ application/ocsp-request", "GET http://crl.ca.test/i.crl ");

        var silent = new RevocationChecker((_, _, _, _) => Task.FromResult<byte[]?>(null));
        (await silent.CheckAsync(revoked, Pki.Intermediate)).Should().Be(RevocationResult.Unknown);
        (await silent.CheckAsync(Pki.Person("plain@bluemail.test"), Pki.Intermediate)).Should().Be(RevocationResult.Good);
    }

    [Fact]
    public void An_unusable_ocsp_answer_tells_nothing()
    {
        var cert = Pki.Person("x@bluemail.test");
        RevocationChecker.ReadOcspResponse([0x30, 0x03, 0x0a, 0x01, 0x01], cert, Pki.Intermediate, DateTimeOffset.UtcNow)
            .Should().Be(RevocationResult.Unknown, "malformedRequest");
        RevocationChecker.ReadOcspResponse([0x30, 0x80], cert, Pki.Intermediate, DateTimeOffset.UtcNow).Should().Be(RevocationResult.Unknown);
        var request = new System.Formats.Asn1.AsnReader(RevocationChecker.OcspRequest(cert, Pki.Intermediate), System.Formats.Asn1.AsnEncodingRules.DER);
        request.ReadSequence().HasData.Should().BeTrue();
    }
}
