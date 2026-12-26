using System.Security.Cryptography.X509Certificates;
using System.Text;
using BlueMail.Smime;

namespace BlueMail.UnitTests.SecureMail;

public sealed class SmimeTests
{
    private static readonly TestPki Pki = new();
    private static readonly X509Certificate2 An = Pki.Person("an@bluemail.test");
    private static readonly X509Certificate2 Lan = Pki.Person("lan@doitac.test");

    private static readonly byte[] Entity = Encoding.UTF8.GetBytes(
        "Content-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: base64\r\n\r\n"
        + Convert.ToBase64String(Encoding.UTF8.GetBytes("Kính gửi chị Lan,\nBáo giá đính kèm.\n")) + "\r\n");

    // One RecipientInfo as the bytes of a SET's content.
    private static byte[] Info(Action<System.Formats.Asn1.AsnWriter> write)
    {
        var w = new System.Formats.Asn1.AsnWriter(System.Formats.Asn1.AsnEncodingRules.DER);
        write(w);
        return w.Encode();
    }

    private static byte[]? Key(byte[] infos, X509Certificate2 mine, Func<int, bool> valid) =>
        Recipients.ReadKey(new System.Formats.Asn1.AsnReader(infos, System.Formats.Asn1.AsnEncodingRules.BER), [mine], valid);

    [Fact]
    public void Another_recipients_key_we_cannot_read_does_not_hide_ours()
    {
        // BUG-596: a colleague of the reader with an X25519 certificate, or one with a newer algorithm, made the mail unreadable for all.
        var cek = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        var ours = Info(w => Recipients.Write(w, An, cek));
        var context0 = new System.Formats.Asn1.Asn1Tag(System.Formats.Asn1.TagClass.ContextSpecific, 0, true);
        var context1 = new System.Formats.Asn1.Asn1Tag(System.Formats.Asn1.TagClass.ContextSpecific, 1, true);
        var x25519 = Info(w =>
        {
            using (w.PushSequence(context1))
            {
                w.WriteInteger(3);
                using (w.PushSequence(context0))
                using (w.PushSequence(context1))
                {
                    using (w.PushSequence())
                    {
                        w.WriteObjectIdentifier("1.3.101.110");
                    }

                    w.WriteBitString(new byte[32]);
                }
            }
        });
        var unknownTransport = Info(w =>
        {
            using (w.PushSequence())
            {
                w.WriteInteger(2);
                w.WriteOctetString(new byte[20], new System.Formats.Asn1.Asn1Tag(System.Formats.Asn1.TagClass.ContextSpecific, 0));
                using (w.PushSequence())
                {
                    w.WriteObjectIdentifier("1.2.643.2.2.19");
                }

                w.WriteOctetString(new byte[64]);
            }
        });

        Key([.. x25519, .. unknownTransport, .. ours], An, n => n == 32).Should().Equal(cek);
        FluentActions.Invoking(() => Key(x25519, An, n => n == 32)).Should().Throw<System.Security.Cryptography.CryptographicException>("nothing else to say about it");
    }

    [Fact]
    public void A_stranger_does_not_decide_how_many_keys_are_tried()
    {
        // BUG-597: each entry for the reader's certificate, which every signed mail shows, cost a private key operation.
        var wrongSize = Info(w => Recipients.Write(w, An, new byte[24]));
        var tried = 0;
        Key([.. Enumerable.Repeat(wrongSize, 200).SelectMany(x => x)], An, n =>
        {
            tried++;
            return n == 32;
        }).Should().BeNull();
        tried.Should().BeInRange(1, 20);
    }

    [Fact]
    public async Task Nor_how_many_signers_are_checked()
    {
        var content = new System.Security.Cryptography.Pkcs.ContentInfo(Entity);
        var cms = new System.Security.Cryptography.Pkcs.SignedCms(content);
        for (var i = 0; i < 40; i++)
        {
            cms.ComputeSignature(new System.Security.Cryptography.Pkcs.CmsSigner(An) { IncludeOption = X509IncludeOption.EndCertOnly }, silent: true);
        }

        var asked = 0;
        var mail = Message(Encoding.ASCII.GetBytes("Content-Type: application/pkcs7-mime; smime-type=signed-data\r\nContent-Transfer-Encoding: base64\r\n\r\n"
            + MimeEntity.Base64Lines(cms.Encode())));
        var opened = await SmimeCms.OpenAsync(mail, [], Trust((_, _, _) =>
        {
            asked++;
            return Task.FromResult(RevocationResult.Good);
        }), "an@bluemail.test");
        opened.Error.Should().Be("malformed_smime");
        opened.Signatures.Should().BeEmpty("a message with that many signers is not shown as signed at all");
        asked.Should().Be(0);
    }

    private static SmimeTrust Trust(Func<X509Certificate2, X509Certificate2, CancellationToken, Task<RevocationResult>>? revocation = null) =>
        new() { UseSystemRoots = false, OrganisationRoots = [Pki.Root], Revocation = revocation };

    private static byte[] Message(byte[] smimeEntity) =>
        [.. Encoding.ASCII.GetBytes("From: an@bluemail.test\r\nTo: lan@doitac.test\r\nSubject: x\r\nMIME-Version: 1.0\r\n"), .. smimeEntity];

    // fuzz "smime" #809403: a sender's certificate with an extension whose OID is empty. .NET throws ArgumentException
    // while listing cert.Extensions; opening the message threw out of the mail view instead of marking the signature (BUG-158).
    private const string CertWithEmptyExtensionOid =
        "MIIDlDCCAnygAwIBAgIMDwUz0SV9IMrUSByWMA0GCSqGSIb3DQEBCwUAMDwxFzAVBgNVBAoTDkJsdWVNYWlsIFRlc3RzMSEwHwYDVQQDExhCbHVlTWFpbCBG"
        + "dXp6IElzc3VpbmcgQ0EwHhcNMjYxMTE0MjEyNTUzWhcNMjcxMjE0MjEyNTUzWjBCMRcwFQYDVQQKEw5CbHVlTWFpbCBUZXN0czEnMCUGA1UEAx4eAGwAYQBu"
        + "AEAAZABvAGkAdABhAGMALgB0AGUAcwB0MIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEA2Ig7XL95KFkDTxaZJqPa8pdBK2cxoLbzPWrBulVe+9wY"
        + "82QTuRna5gpKGC3zqgaCmCvGg6S9gS35psDRtfhS6prCgYLp7XclOu7QRRkOZbYCT/cKOmyXT2r9mlbYH2cw2LwXPiUE39OH0cc21/cYqoVoOoS0ntuj49c6"
        + "3ASyUuUKd5vMaBPQ7CbD0M3BZmFNRlIe6WkzvyFyWjFeEJhp4qHkxmgahdRQW3sC8hnoTiBMp/IaVpSmnZzLJRFaX4d75VrVNrE/IbRcsOPrpT93NGcD+eiA"
        + "oXGYorOT6X7BqnRJwni/Eg+duk5O7oYCmPNrXlFabkadq1G/KJ876VA5NQIDAQABo4GPMIGMMAkGA1UdEwQCMAAwDgYDVR0PAQH/BAQDAgWgMBMGA1UdJQQM"
        + "MAoGCCsGAQUFBwMEMBoGA1UdEQQTMBGBD2xhbkBkb2l0YWMudGVzdDAdBgNVHQ4EFgQUBDCsA0lpQmZ+OishQDQDgi/aPzYwHwYDVR2jBBgwFoAUOCYxQkS2"
        + "B/fwXqsfMgI/vBG8ZxwwDQYJKoZIhvcNAQELBQADggEBAIa2h4/bBiC4PjHcIoeHK+rL0SUoU0L/vWiND0DZDE/RFVBz3BNmzSitOO6TH2GyNrMxXewjUVY/"
        + "navZb/hVClJiS8sroDO162lsXnpAZwfBxFxin2bLNEWI1K1X3hNXQkv8OgsMCdemHxoCpachF0C9ygKk2Zm0K0QoLHtMwRkYgnxQyOgjIszpqX8O1ybCLRgC"
        + "Zq8Mf89IEiu+qYP2lgJQ0pcMsUXFIY2r38i9L6woNfukEuVYni83fc7okiIB82NtMa+in6yzjcZepXbhyBNe8DQ6dCC0oTzQ5FpZo29P2FYRWX0SKiNvqEBc"
        + "1iTkZzBed1a5X4MfQ0yU2Pyfccw=";

    [Fact]
    public void A_certificate_whose_extensions_cannot_be_read_names_no_address()
    {
        var der = Convert.FromBase64String(CertWithEmptyExtensionOid);
        if (OperatingSystem.IsLinux())
        {
            // OpenSSL does not load it at all, so nothing can be asked of it; what a message carrying it does is the test below.
            FluentActions.Invoking(() => X509CertificateLoader.LoadCertificate(der)).Should().Throw<System.Security.Cryptography.CryptographicException>();
            return;
        }

        using var cert = X509CertificateLoader.LoadCertificate(der);
        SmimeCms.Addresses(cert).Should().BeEmpty();
        SmimeCms.CanEncryptTo(cert, DateTimeOffset.UtcNow).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Mail_signed_with_a_certificate_that_cannot_be_read_still_opens(bool opaque)
    {
        // On Linux (the server's image) .NET refuses to list the certificates of such a message: the whole mail was "malformed" and an
        // opaque-signed one showed nothing but smime.p7m, where Windows shows it with a bad signature.
        var broken = Convert.FromBase64String(CertWithEmptyExtensionOid);
        var tbs = new System.Formats.Asn1.AsnReader(broken, System.Formats.Asn1.AsnEncodingRules.DER).ReadSequence().ReadSequence();
        tbs.ReadEncodedValue(); // version
        var serial = tbs.ReadIntegerBytes().ToArray();
        tbs.ReadEncodedValue(); // signature algorithm
        var issuer = tbs.ReadEncodedValue().ToArray();

        var signed = new System.Security.Cryptography.Pkcs.SignedCms(new System.Security.Cryptography.Pkcs.ContentInfo(Entity), detached: !opaque);
        signed.ComputeSignature(new System.Security.Cryptography.Pkcs.CmsSigner(An) { IncludeOption = X509IncludeOption.None }, silent: true);
        var cms = Convert.ToBase64String(WithCertificate(signed.Encode(), broken, issuer, serial), Base64FormattingOptions.InsertLineBreaks);
        var mail = Encoding.ASCII.GetBytes("From: lan@doitac.test\r\nTo: an@bluemail.test\r\nSubject: x\r\nMIME-Version: 1.0\r\n" + (opaque
            ? "Content-Type: application/pkcs7-mime; smime-type=signed-data\r\nContent-Transfer-Encoding: base64\r\n\r\n" + cms + "\r\n"
            : "Content-Type: multipart/signed; protocol=\"application/pkcs7-signature\"; micalg=sha-256; boundary=b1\r\n\r\n--b1\r\n" + Encoding.ASCII.GetString(Entity)
              + "\r\n--b1\r\nContent-Type: application/pkcs7-signature\r\nContent-Transfer-Encoding: base64\r\n\r\n" + cms + "\r\n--b1--\r\n"));

        var opened = await SmimeCms.OpenAsync(mail, [], Trust(), "lan@doitac.test");
        opened.Error.Should().BeNull();
        opened.Content.Should().Equal(Entity);
        opened.Signatures.Should().ContainSingle().Which.Should().Match<SmimeSignature>(s =>
            s.Status == SmimeSignatureStatus.Invalid && s.Detail == "certificate_unreadable" && s.SignerAddresses.Count == 0);
    }

    /// <summary>A SignedData without certificates (RFC 5652 5.1) with this one put in, which its signer info then names.</summary>
    private static byte[] WithCertificate(byte[] cms, byte[] certificate, byte[] issuer, byte[] serial)
    {
        var context0 = new System.Formats.Asn1.Asn1Tag(System.Formats.Asn1.TagClass.ContextSpecific, 0, true);
        var info = new System.Formats.Asn1.AsnReader(cms, System.Formats.Asn1.AsnEncodingRules.BER).ReadSequence();
        var w = new System.Formats.Asn1.AsnWriter(System.Formats.Asn1.AsnEncodingRules.BER);
        using (w.PushSequence())
        {
            w.WriteEncodedValue(info.ReadEncodedValue().Span); // signedData
            var data = info.ReadSequence(context0).ReadSequence();
            using (w.PushSequence(context0))
            using (w.PushSequence())
            {
                w.WriteEncodedValue(data.ReadEncodedValue().Span); // version
                w.WriteEncodedValue(data.ReadEncodedValue().Span); // digest algorithms
                w.WriteEncodedValue(data.ReadEncodedValue().Span); // content
                using (w.PushSetOf(context0))
                {
                    w.WriteEncodedValue(certificate);
                }

                var signer = data.ReadSetOf().ReadSequence();
                using (w.PushSetOf())
                using (w.PushSequence())
                {
                    w.WriteEncodedValue(signer.ReadEncodedValue().Span); // version
                    signer.ReadEncodedValue();
                    using (w.PushSequence())
                    {
                        w.WriteEncodedValue(issuer);
                        w.WriteInteger(serial);
                    }

                    while (signer.HasData)
                    {
                        w.WriteEncodedValue(signer.ReadEncodedValue().Span);
                    }
                }
            }
        }

        return w.Encode();
    }

    [Fact]
    public void Aes_key_wrap_matches_rfc_3394_vectors()
    {
        // RFC 3394 4.1 (128-bit KEK, 128-bit key) and 4.6 (256-bit KEK, 256-bit key).
        var kek = Convert.FromHexString("000102030405060708090A0B0C0D0E0F");
        var key = Convert.FromHexString("00112233445566778899AABBCCDDEEFF");
        var wrapped = AesKeyWrap.Wrap(kek, key);
        Convert.ToHexString(wrapped).Should().Be("1FA68B0A8112B447AEF34BD8FB5A7B829D3E862371D2CFE5");
        AesKeyWrap.Unwrap(kek, wrapped).Should().Equal(key);

        var kek256 = Convert.FromHexString("000102030405060708090A0B0C0D0E0F101112131415161718191A1B1C1D1E1F");
        var key256 = Convert.FromHexString("00112233445566778899AABBCCDDEEFF000102030405060708090A0B0C0D0E0F");
        Convert.ToHexString(AesKeyWrap.Wrap(kek256, key256)).Should().Be("28C9F404C4B810F4CBCCB35CFB87F8263F5786E2D80ED326CBC7F0E71A99F43BFB988B9B7A02DD21");

        wrapped[5] ^= 1;
        FluentActions.Invoking(() => AesKeyWrap.Unwrap(kek, wrapped)).Should().Throw<System.Security.Cryptography.CryptographicException>();
    }

    [Theory]
    [InlineData("nistP256", false)]
    [InlineData("nistP384", false)]
    [InlineData("nistP521", true)]
    [InlineData("nistP256", true)]
    public async Task Mail_is_encrypted_to_an_elliptic_curve_certificate_by_key_agreement_rfc_5753(string curveName, bool gcm)
    {
        var curve = System.Security.Cryptography.ECCurve.CreateFromFriendlyName(curveName);
        var ec = Pki.PersonEc("binh@doitac.test", curve);
        var encrypted = SmimeCms.Encrypt(Entity, [ec, An], gcm);
        var der = Convert.FromBase64String(Encoding.ASCII.GetString(encrypted).Split("\r\n\r\n", 2)[1]);
        var plain = gcm ? AuthEnveloped.Decrypt(der, [ec]) : Enveloped.Decrypt(der, [ec]);
        plain.Should().Equal(Entity, "our own reader opens it, whatever the platform's EnvelopedCms does");

        foreach (var reader in new[] { ec, An })
        {
            var opened = await SmimeCms.OpenAsync(Message(encrypted), [reader], Trust(), null);
            (opened.Error, opened.Encrypted).Should().Be((null, true));
            opened.Content.Should().Equal(Entity, "the EC and the RSA recipient of one message both read it");
        }

        (await SmimeCms.OpenAsync(Message(encrypted), [Pki.PersonEc("binh@doitac.test", curve)], Trust(), null)).Error.Should().Be("no_key");
    }

    [Fact]
    public void An_ec_certificate_is_encrypted_to_only_when_it_allows_key_agreement()
    {
        var now = DateTimeOffset.UtcNow;
        SmimeCms.CanEncryptTo(Pki.PersonEc("binh@doitac.test", System.Security.Cryptography.ECCurve.NamedCurves.nistP256), now).Should().BeTrue();
        SmimeCms.CanEncryptTo(Pki.PersonEc("binh@doitac.test", System.Security.Cryptography.ECCurve.NamedCurves.nistP256,
            X509KeyUsageFlags.DigitalSignature), now).Should().BeFalse("a signing-only EC key is not for key agreement (RFC 8550 4.4.2)");
        SmimeCms.CanEncryptTo(An, now).Should().BeTrue();
    }

    [Fact]
    public async Task A_signed_message_verifies_to_its_content_and_signer()
    {
        var signed = SmimeCms.Sign(Entity, An, [Pki.Intermediate, Pki.Root]);
        Encoding.ASCII.GetString(signed).Should().StartWith("Content-Type: multipart/signed; protocol=\"application/pkcs7-signature\"; micalg=sha-256");

        var opened = await SmimeCms.OpenAsync(Message(signed), [], Trust(), "an@bluemail.test");
        opened.Error.Should().BeNull();
        opened.Encrypted.Should().BeFalse();
        opened.Content.Should().Equal(Entity);
        var s = opened.Signatures.Should().ContainSingle().Subject;
        (s.Status, s.Signer!.Thumbprint).Should().Be((SmimeSignatureStatus.Valid, An.Thumbprint));
        s.SignedAt.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
        opened.Certificates.Select(c => c.Thumbprint).Should().Contain(An.Thumbprint).And.Contain(Pki.Intermediate.Thumbprint)
            .And.NotContain(Pki.Root.Thumbprint, "the root is not sent");
    }

    [Fact]
    public async Task A_changed_body_a_stranger_s_root_a_foreign_address_and_other_uses_are_told_apart()
    {
        var signed = Encoding.ASCII.GetString(SmimeCms.Sign(Entity, An, [Pki.Intermediate]));
        var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("Kính gửi chị Lan,\nBáo giá đính kèm.\n"));
        var tampered = signed.Replace(b64, Convert.ToBase64String(Encoding.UTF8.GetBytes("Kính gửi chị Lan,\nĐổi số tài khoản.\n")), StringComparison.Ordinal);
        (await SmimeCms.OpenAsync(Message(Encoding.ASCII.GetBytes(tampered)), [], Trust(), "an@bluemail.test")).Signatures[0].Status
            .Should().Be(SmimeSignatureStatus.Invalid);

        var other = new TestPki("Other");
        (await SmimeCms.OpenAsync(Message(Encoding.ASCII.GetBytes(signed)), [], new SmimeTrust { UseSystemRoots = false, OrganisationRoots = [other.Root] },
            "an@bluemail.test")).Signatures[0].Status.Should().Be(SmimeSignatureStatus.Untrusted);

        (await SmimeCms.OpenAsync(Message(Encoding.ASCII.GetBytes(signed)), [], Trust(), "ceo@bluemail.test")).Signatures[0].Status
            .Should().Be(SmimeSignatureStatus.AddressMismatch);

        var server = Pki.Person("an@bluemail.test", emailProtection: false);
        (await SmimeCms.OpenAsync(Message(SmimeCms.Sign(Entity, server, [Pki.Intermediate])), [], Trust(), "an@bluemail.test")).Signatures[0]
            .Should().Match<SmimeSignature>(x => x.Status == SmimeSignatureStatus.Untrusted && x.Detail == "not_for_email");
    }

    [Fact]
    public async Task An_expired_certificate_signs_nothing_and_revocation_comes_from_the_caller()
    {
        var old = Pki.Person("an@bluemail.test", DateTimeOffset.UtcNow.AddYears(-2), DateTimeOffset.UtcNow.AddDays(-1));
        (await SmimeCms.OpenAsync(Message(SmimeCms.Sign(Entity, old, [Pki.Intermediate])), [], Trust(), "an@bluemail.test")).Signatures[0].Status
            .Should().Be(SmimeSignatureStatus.Expired);

        var signed = Message(SmimeCms.Sign(Entity, An, [Pki.Intermediate]));
        var asked = new List<string>();
        (await SmimeCms.OpenAsync(signed, [], Trust((c, issuer, _) =>
        {
            asked.Add(c.Subject + " by " + issuer.Subject);
            return Task.FromResult(c.Thumbprint == An.Thumbprint ? RevocationResult.Revoked : RevocationResult.Good);
        }), "an@bluemail.test")).Signatures[0].Status.Should().Be(SmimeSignatureStatus.Revoked);
        asked.Should().HaveCount(1, "the person's certificate is checked first; revoked ends it");

        (await SmimeCms.OpenAsync(signed, [], Trust((_, _, _) => Task.FromResult(RevocationResult.Unknown)), "an@bluemail.test")).Signatures[0].Status
            .Should().Be(SmimeSignatureStatus.RevocationUnknown);
        var all = new List<string>();
        (await SmimeCms.OpenAsync(signed, [], Trust((c, _, _) =>
        {
            all.Add(c.Subject);
            return Task.FromResult(RevocationResult.Good);
        }), "an@bluemail.test")).Signatures[0].Status.Should().Be(SmimeSignatureStatus.Valid);
        all.Should().HaveCount(2, "the person's and the intermediate's, not the root");
    }

    [Fact]
    public async Task Encrypted_mail_opens_only_with_a_recipient_key_and_sign_then_encrypt_gives_both()
    {
        var sealedMail = Message(SmimeCms.Encrypt(Entity, [Lan, An]));
        Encoding.ASCII.GetString(sealedMail).Should().Contain("application/pkcs7-mime; smime-type=enveloped-data");

        var forLan = await SmimeCms.OpenAsync(sealedMail, [Lan], Trust(), "an@bluemail.test");
        (forLan.Error, forLan.Encrypted).Should().Be(((string?)null, true));
        forLan.Content.Should().Equal(Entity);
        (await SmimeCms.OpenAsync(sealedMail, [An], Trust(), null)).Content.Should().Equal(Entity, "the sender reads the Sent copy");

        var stranger = Pki.Person("x@bluemail.test");
        (await SmimeCms.OpenAsync(sealedMail, [stranger], Trust(), null)).Error.Should().Be("no_key");

        var both = Message(SmimeCms.Encrypt(SmimeCms.Sign(Entity, An, [Pki.Intermediate]), [Lan, An]));
        var opened = await SmimeCms.OpenAsync(both, [Lan], Trust(), "an@bluemail.test");
        (opened.Encrypted, opened.Signatures.Single().Status, opened.Error).Should().Be((true, SmimeSignatureStatus.Valid, (string?)null));
        opened.Content.Should().Equal(Entity);
    }

    [Fact]
    public async Task Gcm_is_announced_by_signers_and_a_changed_byte_does_not_open()
    {
        var signed = await SmimeCms.OpenAsync(Message(SmimeCms.Sign(Entity, An, [Pki.Intermediate])), [], Trust(), "an@bluemail.test");
        var capabilities = signed.Signatures[0].Capabilities;
        capabilities.Should().StartWith(AuthEnveloped.OidAes256Gcm);
        SmimeCms.ReadsGcm(capabilities).Should().BeTrue();
        SmimeCms.ReadsGcm([SmimeCms.OidAes256Cbc]).Should().BeFalse();

        var sealedMail = SmimeCms.Encrypt(Entity, [Lan, An], gcm: true);
        Encoding.ASCII.GetString(sealedMail).Should().Contain("smime-type=authEnveloped-data");
        var opened = await SmimeCms.OpenAsync(Message(sealedMail), [Lan], Trust(), null);
        (opened.Error, opened.Encrypted).Should().Be(((string?)null, true));
        opened.Content.Should().Equal(Entity);
        (await SmimeCms.OpenAsync(Message(sealedMail), [Pki.Person("x@bluemail.test")], Trust(), null)).Error.Should().Be("no_key");

        var der = MimeEntity.DecodedBody(sealedMail);
        der[^20] ^= 1; // inside the ciphertext, before the tag
        var changed = Encoding.ASCII.GetBytes("Content-Type: application/pkcs7-mime; smime-type=authEnveloped-data\r\nContent-Transfer-Encoding: base64\r\n\r\n"
                                              + MimeEntity.Base64Lines(der));
        (await SmimeCms.OpenAsync(Message(changed), [Lan], Trust(), null)).Error.Should().Be("malformed_smime");
    }

    [Fact]
    public async Task A_gcm_nonce_of_another_length_is_a_malformed_message()
    {
        // BUG-430: AesGcm throws ArgumentException for it, which went past the reader's error handling.
        var entity = SmimeCms.Encrypt(Entity, [An], gcm: true);
        var text = Encoding.ASCII.GetString(entity);
        var at = text.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4;
        var der = Convert.FromBase64String(text[at..].Replace("\r\n", "", StringComparison.Ordinal));
        // The parameters: OCTET STRING (12 bytes) then INTEGER 16, 17 bytes in all.
        var p = der.AsSpan().LastIndexOf(new byte[] { 0x04, 0x0C });
        while (p >= 0 && !(der[p + 14] == 0x02 && der[p + 15] == 0x01 && der[p + 16] == 0x10))
        {
            p = der.AsSpan(0, p).LastIndexOf(new byte[] { 0x04, 0x0C });
        }

        p.Should().BeGreaterThan(0, "the nonce is found");
        // The same 17 bytes as a nonce of 8, the INTEGER 16 and something nobody reads: every other length stays right.
        new byte[] { 0x04, 0x08, 1, 2, 3, 4, 5, 6, 7, 8, 0x02, 0x01, 0x10, 0x04, 0x02, 0, 0 }.CopyTo(der, p);
        var bad = Encoding.ASCII.GetBytes(text[..at] + Convert.ToBase64String(der) + "\r\n");
        var opened = await SmimeCms.OpenAsync(bad, new X509Certificate2Collection(An), Trust(), "an@bluemail.test");
        opened.Error.Should().Be("malformed_smime");
    }

    [Fact]
    public void Multipart_parts_keep_their_bytes_and_the_delimiter_owns_the_line_break()
    {
        var body = Encoding.ASCII.GetBytes("preamble\r\n--b\r\nA: 1\r\n\r\nx\r\n\r\n--b \r\nB: 2\r\n\r\ny\r\n--b--\r\nepilogue");
        var parts = MimeEntity.Parts(body, "b")!;
        parts.Select(p => Encoding.ASCII.GetString(p.Span)).Should().Equal("A: 1\r\n\r\nx\r\n", "B: 2\r\n\r\ny");
        MimeEntity.Parts(Encoding.ASCII.GetBytes("--a\nA: 1\n\nx\n--a--\n"), "a")!.Select(p => Encoding.ASCII.GetString(p.Span)).Should().Equal("A: 1\n\nx");
        MimeEntity.Parts(body, "zz").Should().BeNull();
        MimeEntity.Canonical("a\nb\rc\r\n"u8).Should().Equal("a\r\nb\r\nc\r\n"u8.ToArray());
    }

    [Fact]
    public void The_smime_layer_is_not_counted_as_an_attachment()
    {
        static BlueMail.MailStore.MessageFacts Facts(byte[] raw)
        {
            var stream = new MemoryStream(raw);
            return BlueMail.MailStore.MessageFacts.Extract(BlueMail.Mime.MimeMessage.Parse(stream), stream);
        }

        var head = "From: an@bluemail.test\r\nTo: lan@doitac.test\r\nSubject: x\r\nMIME-Version: 1.0\r\n";
        var signed = Encoding.ASCII.GetBytes(head + Encoding.ASCII.GetString(SmimeCms.Sign(Entity, An, [])));
        Facts(signed).HasAttachments.Should().BeFalse();
        var encrypted = Encoding.ASCII.GetBytes(head + Encoding.ASCII.GetString(SmimeCms.Encrypt(Entity, [Lan])));
        var facts = Facts(encrypted);
        facts.HasAttachments.Should().BeFalse();
        facts.Attachments.Should().ContainSingle().Which.Inline.Should().BeTrue();
    }

    [Fact]
    public void The_trusted_roots_policy_takes_only_authority_certificates()
    {
        var roots = TestPki.Pem(Pki.Root) + "\n" + TestPki.Pem(Pki.Intermediate) + "\n";
        BlueMail.Application.Features.SecureMail.SmimeService.ValidOrganisationRoots("").Should().BeTrue();
        BlueMail.Application.Features.SecureMail.SmimeService.ValidOrganisationRoots(roots).Should().BeTrue();
        BlueMail.Application.Features.SecureMail.SmimeService.OrganisationRoots(roots).Count.Should().Be(2);
        BlueMail.Application.Features.SecureMail.SmimeService.ValidOrganisationRoots(TestPki.Pem(An)).Should().BeFalse();
        BlueMail.Application.Features.SecureMail.SmimeService.ValidOrganisationRoots("not a certificate").Should().BeFalse();
        BlueMail.Application.Features.SecureMail.SmimeService.ValidOrganisationRoots(roots + "trailing text").Should().BeFalse();
        BlueMail.Application.Features.SecureMail.SmimeService.ValidOrganisationRoots("-----BEGIN CERTIFICATE-----\nAAAA\n-----END CERTIFICATE-----\n").Should().BeFalse();
    }

    [Fact]
    public void Protecting_a_message_keeps_its_addressing_outside_and_its_content_inside()
    {
        var message = Encoding.ASCII.GetBytes("From: an@bluemail.test\r\nTo: lan@doitac.test,\r\n\tbinh@doitac.test\r\nSubject: x\r\nMIME-Version: 1.0\r\n"
                                              + "Content-Type: multipart/alternative;\r\n\tboundary=\"b\"\r\nMessage-ID: <1@t>\r\n\r\n--b\r\n\r\nhi\r\n--b--\r\n");
        byte[]? seen = null;
        var result = Encoding.ASCII.GetString(MimeEntity.Protect(message, e =>
        {
            seen = e;
            return Encoding.ASCII.GetBytes("Content-Type: application/pkcs7-mime\r\n\r\nX\r\n");
        }));
        Encoding.ASCII.GetString(seen!).Should().Be("Content-Type: multipart/alternative;\r\n\tboundary=\"b\"\r\n\r\n--b\r\n\r\nhi\r\n--b--\r\n");
        result.Should().Be("From: an@bluemail.test\r\nTo: lan@doitac.test,\r\n\tbinh@doitac.test\r\nSubject: x\r\nMIME-Version: 1.0\r\nMessage-ID: <1@t>\r\n"
                           + "Content-Type: application/pkcs7-mime\r\n\r\nX\r\n");
    }

    [Fact]
    public void A_certificate_names_its_addresses_and_whether_mail_can_be_encrypted_to_it()
    {
        SmimeCms.Addresses(An).Should().Equal("an@bluemail.test");
        SmimeCms.Addresses(Pki.Person("Old Style", subjectEmail: "Old@Bluemail.Test")).Should().Equal("old@bluemail.test");
        SmimeCms.CanEncryptTo(Lan, DateTimeOffset.UtcNow).Should().BeTrue();
        SmimeCms.CanEncryptTo(Lan, DateTimeOffset.UtcNow.AddYears(3)).Should().BeFalse("expired by then");
        SmimeCms.CanEncryptTo(Pki.Person("s@bluemail.test", emailProtection: false), DateTimeOffset.UtcNow).Should().BeFalse();
    }
}
