using System.Security.Cryptography.X509Certificates;
using System.Text;
using BlueMail.Smime;
using BlueMail.UnitTests.SecureMail;

namespace BlueMail.InteropTests;

/// <summary>
/// S/MIME against OpenSSL (openssl smime, in the tools container), both directions: what BlueMail signs, encrypts, and signs
/// then encrypts, OpenSSL verifies and decrypts; what OpenSSL produces (clear-signed, opaque-signed, encrypted, signed then
/// encrypted), BlueMail opens to the same content with a valid signature.
/// </summary>
public sealed class SmimeInteropTests
{
    private const string Dir = "tests/interop/out/smime";
    private static readonly string HostDir = Path.Combine(ToolsContainer.RepoRoot, "tests", "interop", "out", "smime");
    private static readonly TestPki Pki = new("Interop");
    private static readonly X509Certificate2 An = Pki.Person("an@bluemail.test");
    private static readonly X509Certificate2 Lan = Pki.Person("lan@doitac.test");
    private static readonly X509Certificate2 Binh = Pki.PersonEc("binh@doitac.test", System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
    private static readonly X509Certificate2 Chi = Pki.PersonEc("chi@doitac.test", System.Security.Cryptography.ECCurve.NamedCurves.nistP384);

    private static readonly byte[] Entity = Encoding.UTF8.GetBytes(
        "Content-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: quoted-printable\r\n\r\n"
        + "K=C3=ADnh g=E1=BB=ADi ch=E1=BB=8B Lan,\r\nB=C3=A1o gi=C3=A1 =C4=91=C3=ADnh k=C3=A8m.\r\n");

    static SmimeInteropTests()
    {
        Directory.CreateDirectory(HostDir);
        foreach (var f in Directory.GetFiles(HostDir))
        {
            File.Delete(f);
        }

        Write("root.pem", TestPki.Pem(Pki.Root));
        Write("inter.pem", TestPki.Pem(Pki.Intermediate));
        Write("an.pem", TestPki.Pem(An));
        Write("an.key", TestPki.KeyPem(An));
        Write("lan.pem", TestPki.Pem(Lan));
        Write("lan.key", TestPki.KeyPem(Lan));
        Write("binh.pem", TestPki.Pem(Binh));
        Write("binh.key", TestPki.KeyPem(Binh));
        Write("chi.pem", TestPki.Pem(Chi));
        Write("chi.key", TestPki.KeyPem(Chi));
        File.WriteAllBytes(Path.Combine(HostDir, "entity.txt"), Entity);
    }

    private static void Write(string name, string text) => File.WriteAllText(Path.Combine(HostDir, name), text.Replace("\r\n", "\n", StringComparison.Ordinal));

    private static string In(string name) => ToolsContainer.InContainer(Dir + "/" + name);

    private static SmimeTrust Trust => new() { UseSystemRoots = false, OrganisationRoots = [Pki.Root] };

    private static byte[] Message(byte[] smime) =>
        [.. Encoding.ASCII.GetBytes("From: an@bluemail.test\r\nTo: lan@doitac.test\r\nSubject: S/MIME\r\nMIME-Version: 1.0\r\n"), .. smime];

    private static string Sh(string script)
    {
        var (code, stdout, stderr) = ToolsContainer.Exec("sh", "-c", script);
        code.Should().Be(0, $"{script}\n{stdout}\n{stderr}");
        return stderr;
    }

    private static byte[] Read(string name) => File.ReadAllBytes(Path.Combine(HostDir, name));

    [Fact]
    public void OpenSSL_verifies_and_decrypts_what_BlueMail_signs_and_encrypts()
    {
        File.WriteAllBytes(Path.Combine(HostDir, "bm-signed.eml"), Message(SmimeCms.Sign(Entity, An, [Pki.Intermediate])));
        File.WriteAllBytes(Path.Combine(HostDir, "bm-encrypted.eml"), Message(SmimeCms.Encrypt(Entity, [Lan, An])));
        File.WriteAllBytes(Path.Combine(HostDir, "bm-both.eml"), Message(SmimeCms.Encrypt(SmimeCms.Sign(Entity, An, [Pki.Intermediate]), [Lan, An])));

        Sh($"openssl smime -verify -in {In("bm-signed.eml")} -CAfile {In("root.pem")} -out {In("bm-signed.out")}").Should().Contain("Verification successful");
        Read("bm-signed.out").Should().Equal(Entity);

        Sh($"openssl smime -decrypt -in {In("bm-encrypted.eml")} -recip {In("lan.pem")} -inkey {In("lan.key")} -out {In("bm-encrypted.out")}");
        Read("bm-encrypted.out").Should().Equal(Entity);
        Sh($"openssl cms -cmsout -print -in {In("bm-encrypted.eml")} -inform SMIME | grep -q aes-256-cbc");

        File.WriteAllBytes(Path.Combine(HostDir, "bm-gcm.eml"), Message(SmimeCms.Encrypt(Entity, [Lan, An], gcm: true)));
        Sh($"openssl cms -decrypt -in {In("bm-gcm.eml")} -recip {In("lan.pem")} -inkey {In("lan.key")} -out {In("bm-gcm.out")}");
        Read("bm-gcm.out").Should().Equal(Entity);
        Sh($"openssl cms -cmsout -print -in {In("bm-gcm.eml")} -inform SMIME | grep -q aes-256-gcm");

        Sh($"openssl smime -decrypt -in {In("bm-both.eml")} -recip {In("an.pem")} -inkey {In("an.key")}"
           + $" | openssl smime -verify -CAfile {In("root.pem")} -out {In("bm-both.out")}").Should().Contain("Verification successful");
        Read("bm-both.out").Should().Equal(Entity);
    }

    [Fact]
    public void OpenSSL_decrypts_what_BlueMail_encrypts_to_elliptic_curve_certificates_rfc_5753()
    {
        File.WriteAllBytes(Path.Combine(HostDir, "bm-ec.eml"), Message(SmimeCms.Encrypt(Entity, [Binh, Chi, Lan])));
        File.WriteAllBytes(Path.Combine(HostDir, "bm-ec-gcm.eml"), Message(SmimeCms.Encrypt(Entity, [Binh, Chi, Lan], gcm: true)));
        foreach (var file in new[] { "bm-ec", "bm-ec-gcm" })
        {
            foreach (var who in new[] { "binh", "chi", "lan" })
            {
                Sh($"openssl cms -decrypt -in {In(file + ".eml")} -recip {In(who + ".pem")} -inkey {In(who + ".key")} -out {In($"{file}-{who}.out")}");
                Read($"{file}-{who}.out").Should().Equal(Entity, $"{who} reads {file}");
            }
        }

        var printed = Sh($"openssl cms -cmsout -print -in {In("bm-ec.eml")} -inform SMIME 1>&2");
        printed.Should().Contain("dhSinglePass-stdDH-sha256kdf-scheme").And.Contain("id-aes128-wrap", "P-256 as RFC 8551 2.7 suggests")
            .And.Contain("dhSinglePass-stdDH-sha384kdf-scheme").And.Contain("id-aes256-wrap");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OpenSSL_answers_BlueMail_s_ocsp_request_and_BlueMail_reads_the_answer(bool delegated)
    {
        var good = Pki.Person("here@bluemail.test");
        var revoked = Pki.Person("gone@bluemail.test");
        var responder = delegated ? Pki.OcspResponder() : Pki.Intermediate;
        var tag = delegated ? "d" : "i";
        Write($"resp-{tag}.pem", TestPki.Pem(responder));
        Write($"resp-{tag}.key", responder.GetRSAPrivateKey()!.ExportPkcs8PrivateKeyPem());
        string Line(X509Certificate2 c, bool r) =>
            $"{(r ? "R" : "V")}\t{c.NotAfter.ToUniversalTime():yyMMddHHmmss}Z\t{(r ? DateTime.UtcNow.AddHours(-1).ToString("yyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture) + "Z" : "")}\t{c.SerialNumber}\tunknown\t/CN={c.GetNameInfo(X509NameType.SimpleName, false)}\n";
        Write($"index-{tag}.txt", Line(good, false) + Line(revoked, true));

        foreach (var (cert, expected) in new[] { (good, RevocationResult.Good), (revoked, RevocationResult.Revoked) })
        {
            var name = $"ocsp-{tag}-{expected}".ToLowerInvariant();
            File.WriteAllBytes(Path.Combine(HostDir, name + ".req"), RevocationChecker.OcspRequest(cert, Pki.Intermediate));
            Sh($"openssl ocsp -index {In($"index-{tag}.txt")} -CA {In("inter.pem")} -rsigner {In($"resp-{tag}.pem")} -rkey {In($"resp-{tag}.key")}"
               + $" -reqin {In(name + ".req")} -respout {In(name + ".resp")} -ndays 1");
            RevocationChecker.ReadOcspResponse(Read(name + ".resp"), cert, Pki.Intermediate, DateTimeOffset.UtcNow).Should().Be(expected);
            RevocationChecker.ReadOcspResponse(Read(name + ".resp"), cert, Pki.Root, DateTimeOffset.UtcNow)
                .Should().Be(RevocationResult.Unknown, "an answer signed for another issuer is no answer");
        }
    }

    [Theory]
    [InlineData("clear","openssl smime -sign -md sha256 -in {entity} -signer {an} -inkey {ankey} -certfile {inter} -out {out}", false)]
    [InlineData("opaque", "openssl smime -sign -nodetach -md sha256 -in {entity} -signer {an} -inkey {ankey} -certfile {inter} -out {out}", false)]
    [InlineData("cms-clear", "openssl cms -sign -md sha256 -in {entity} -signer {an} -inkey {ankey} -certfile {inter} -out {out}", false)]
    [InlineData("encrypted", "openssl smime -encrypt -aes256 -in {entity} -out {out} {lan}", true)]
    [InlineData("gcm", "openssl cms -encrypt -aes-256-gcm -in {entity} -out {out} {lan}", true)]
    [InlineData("gcm-oaep", "openssl cms -encrypt -aes-128-gcm -in {entity} -out {out} -recip {lan} -keyopt rsa_padding_mode:oaep -keyopt rsa_oaep_md:sha256", true)]
    [InlineData("both","openssl smime -sign -md sha256 -in {entity} -signer {an} -inkey {ankey} -certfile {inter} | openssl smime -encrypt -aes128 -out {out} {lan}", true)]
    [InlineData("ec-default", "openssl cms -encrypt -aes-256-cbc -in {entity} -out {out} {binh}", true)]
    [InlineData("ec-sha256", "openssl cms -encrypt -aes-128-cbc -in {entity} -out {out} -recip {binh} -keyopt ecdh_kdf_md:sha256", true)]
    [InlineData("ec-cofactor", "openssl cms -encrypt -aes-192-cbc -in {entity} -out {out} -recip {binh} -keyopt ecdh_cofactor_mode:1 -keyopt ecdh_kdf_md:sha512", true)]
    [InlineData("ec-gcm", "openssl cms -encrypt -aes-256-gcm -in {entity} -out {out} -recip {binh} -keyopt ecdh_kdf_md:sha384", true)]
    [InlineData("ec-skid", "openssl cms -encrypt -aes-256-cbc -keyid -in {entity} -out {out} {binh}", true)]
    [InlineData("ec-sign", "openssl cms -sign -md sha256 -in {entity} -signer {binh} -inkey {binhkey} -certfile {inter} -out {out}", false)]
    public async Task BlueMail_opens_what_OpenSSL_signs_and_encrypts(string name, string command, bool encrypted)
    {
        var output = $"ossl-{name}.eml";
        Sh(command.Replace("{entity}", In("entity.txt"), StringComparison.Ordinal).Replace("{an}", In("an.pem"), StringComparison.Ordinal)
            .Replace("{ankey}", In("an.key"), StringComparison.Ordinal).Replace("{inter}", In("inter.pem"), StringComparison.Ordinal)
            .Replace("{lan}", In("lan.pem"), StringComparison.Ordinal).Replace("{out}", In(output), StringComparison.Ordinal)
            .Replace("{binhkey}", In("binh.key"), StringComparison.Ordinal).Replace("{binh}", In("binh.pem"), StringComparison.Ordinal));

        var opened = await SmimeCms.OpenAsync(Message(Read(output)), [Lan, Binh], Trust, name == "ec-sign" ? "binh@doitac.test" : "an@bluemail.test");
        opened.Error.Should().BeNull();
        opened.Encrypted.Should().Be(encrypted);
        MimeEntity.Canonical(opened.Content).Should().Equal(Entity);
        if (name is "clear" or "opaque" or "cms-clear" or "both" or "ec-sign")
        {
            opened.Signatures.Should().ContainSingle().Which.Status.Should().Be(SmimeSignatureStatus.Valid);
            opened.Certificates.Select(c => c.Thumbprint).Should().Contain(name == "ec-sign" ? Binh.Thumbprint : An.Thumbprint);
        }

        if (name.StartsWith("ec-", StringComparison.Ordinal) && encrypted)
        {
            // Our own readers, as on Linux where EnvelopedCms reads no key agreement recipient.
            var der = MimeEntity.DecodedBody(Read(output));
            var plain = name == "ec-gcm" ? AuthEnveloped.Decrypt(der, [Binh]) : Enveloped.Decrypt(der, [Binh]);
            MimeEntity.Canonical(plain!).Should().Equal(Entity);
        }
    }
}
