using System.Formats.Asn1;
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
    public void A_list_that_does_not_cover_the_certificate_does_not_call_it_good()
    {
        const string Url = "http://crl.ca.test/3.crl", Idp = "2.5.29.28", Delta = "2.5.29.27";
        var gone = Pki.Person("gone@bluemail.test", crlUrl: Url);
        var here = Pki.Person("here@bluemail.test", crlUrl: Url);
        var now = DateTimeOffset.UtcNow;
        static byte[] Scope(string? url, int? flag)
        {
            var w = new AsnWriter(AsnEncodingRules.DER);
            using (w.PushSequence())
            {
                if (url is not null)
                {
                    using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true)))
                    using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true)))
                    {
                        w.WriteCharacterString(UniversalTagNumber.IA5String, url, new Asn1Tag(TagClass.ContextSpecific, 6));
                    }
                }

                if (flag is 3)
                {
                    w.WriteBitString([0x40], 6, new Asn1Tag(TagClass.ContextSpecific, 3));
                }
                else if (flag is { } f)
                {
                    w.WriteBoolean(true, new Asn1Tag(TagClass.ContextSpecific, f));
                }
            }

            return w.Encode();
        }

        RevocationResult Read(string oid, bool critical, byte[] value, X509Certificate2 cert, params X509Certificate2[] listed) =>
            RevocationChecker.ReadCrl(Pki.CrlWith(Pki.Crl(listed), oid, critical, value), cert, Pki.Intermediate, now);

        // Its own part of the issuer's list, and lists of all person certificates.
        Read(Idp, true, Scope(Url, null), here, gone).Should().Be(RevocationResult.Good);
        Read(Idp, true, Scope(Url, 1), here, gone).Should().Be(RevocationResult.Good);
        Read(Idp, true, Scope(Url, null), gone, gone).Should().Be(RevocationResult.Revoked);
        Read("1.2.3.4", false, [5, 0], here, gone).Should().Be(RevocationResult.Good, "an extension that is not critical may be ignored");

        // Someone on the way to the http address puts another list of the same issuer in its place: signed, fresh, and empty of it.
        Read(Idp, true, Scope("http://crl.ca.test/4.crl", null), gone).Should().Be(RevocationResult.Unknown, "another part of the list");
        Read(Idp, true, Scope(null, 2), gone).Should().Be(RevocationResult.Unknown, "certificates of authorities only");
        Read(Idp, true, Scope(null, 3), gone).Should().Be(RevocationResult.Unknown, "some reasons only");
        Read(Idp, true, Scope(null, 5), gone).Should().Be(RevocationResult.Unknown, "attribute certificates only");
        Read(Idp, true, Scope(null, 4), here, here).Should().Be(RevocationResult.Unknown, "an indirect list: the serial number may be another issuer's");
        Read(Delta, true, [2, 1, 1], gone).Should().Be(RevocationResult.Unknown, "only the changes since another list");
        Read("1.2.3.4", true, [5, 0], gone).Should().Be(RevocationResult.Unknown, "critical and not known (RFC 5280 5.2)");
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
    public async Task Only_the_first_addresses_of_a_certificate_are_asked()
    {
        var cert = Pki.Person("many@bluemail.test", crlUrls: [.. Enumerable.Range(0, 200).Select(i => $"http://crl{i}.ca.test/i.crl")]);
        RevocationChecker.CrlUrls(cert).Should().HaveCount(200);
        var asked = 0;
        var checker = new RevocationChecker((_, _, _, _) =>
        {
            asked++;
            return Task.FromResult<byte[]?>(null);
        });
        (await checker.CheckAsync(cert, Pki.Intermediate)).Should().Be(RevocationResult.Unknown);
        asked.Should().Be(RevocationChecker.MaxAddresses, "each may take its whole time, and the reader of the mail waits");
    }

    [Fact]
    public void An_ocsp_answer_without_an_end_is_good_for_a_day_only()
    {
        // OCSP goes over plain http: someone on the way can play back what the issuer said before the certificate was revoked.
        var cert = Pki.Person("x@bluemail.test");
        var now = DateTimeOffset.UtcNow;
        RevocationResult Read(bool revoked, TimeSpan age, TimeSpan? validFor) =>
            RevocationChecker.ReadOcspResponse(Pki.Ocsp(cert, revoked, now - age, validFor is { } v ? now - age + v : null), cert, Pki.Intermediate, now);

        Read(false, TimeSpan.FromMinutes(1), null).Should().Be(RevocationResult.Good, "an answer made for the question");
        Read(false, TimeSpan.FromDays(30), null).Should().Be(RevocationResult.Unknown);
        Read(true, TimeSpan.FromDays(30), null).Should().Be(RevocationResult.Revoked, "what is revoked stays so");
        Read(false, TimeSpan.FromDays(5), TimeSpan.FromDays(7)).Should().Be(RevocationResult.Good, "the issuer says how long");
        Read(false, TimeSpan.FromDays(8), TimeSpan.FromDays(7)).Should().Be(RevocationResult.Unknown);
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
