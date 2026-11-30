using BlueMail.Infrastructure.Configuration;
using Microsoft.Extensions.Configuration;

namespace BlueMail.UnitTests.Identity;

/// <summary>docs/00 D38: BlueMail's Guid keys for BlueID's opaque sub/tid.</summary>
public class BlueIdKeysTests
{
    [Fact]
    public void A_lower_case_uuid_sub_is_the_key_itself()
    {
        BlueIdKeys.Of("6f1c2a7e-6c0e-4b0e-9a55-0c1c8f3d2b11").Should().Be(Guid.Parse("6f1c2a7e-6c0e-4b0e-9a55-0c1c8f3d2b11"));
    }

    [Fact]
    public void Other_strings_map_to_a_stable_version_5_uuid()
    {
        // RFC 9562 appendix A.4 test vector: DNS namespace, "www.example.com".
        BlueIdKeys.V5(Guid.Parse("6ba7b810-9dad-11d1-80b4-00c04fd430c8"), "www.example.com")
            .Should().Be(Guid.Parse("2ed6657d-e927-568b-95e1-2665a8aea6a2"));

        var a = BlueIdKeys.Of("user-42");
        a.Should().Be(BlueIdKeys.Of("user-42"));
        a.ToString()[14].Should().Be('5');
        "89ab".Should().Contain(a.ToString()[19].ToString());
        BlueIdKeys.Of("user-43").Should().NotBe(a);
        // Opaque strings compare exactly (contract 1): an upper-case form is another string, so another key.
        BlueIdKeys.Of("6F1C2A7E-6C0E-4B0E-9A55-0C1C8F3D2B11").Should().NotBe(Guid.Parse("6f1c2a7e-6c0e-4b0e-9a55-0c1c8f3d2b11"));
        FluentActions.Invoking(() => BlueIdKeys.Of("")).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Settings_default_to_the_embedded_identity_and_name_what_blueid_mode_needs()
    {
        BlueIdSettings.Load(new ConfigurationBuilder().Build()).Mode.Should().Be(IdentityMode.Embedded);
        FluentActions.Invoking(() => BlueIdSettings.Load(Config(("BM_IDENTITY", "both")))).Should().Throw<InvalidOperationException>().WithMessage("*BM_IDENTITY*");
        FluentActions.Invoking(() => BlueIdSettings.Load(Config(("BM_IDENTITY", "blueid")))).Should().Throw<InvalidOperationException>().WithMessage("*BM_BLUEID_ISSUER*");

        var key = Path.GetTempFileName();
        try
        {
            File.WriteAllText(key, "pem");
            var s = BlueIdSettings.Load(Config(("BM_IDENTITY", "BlueID"), ("BM_BLUEID_ISSUER", "https://id.blue.test:54443"), ("BM_BLUEID_KEY_FILE", key),
                ("BM_BLUEID_RESOURCE", "https://api.mail.blue.test/"), ("BM_BLUEID_DEV_HOSTS", "id.blue.test=127.0.0.1, bad=notanip")));
            s.Enabled.Should().BeTrue();
            s.Issuer.Should().Be("https://id.blue.test:54443/");
            s.Resource.Should().Be("https://api.mail.blue.test");
            s.ClientId.Should().Be("bluemail");
            s.PrivateKeyPem.Should().Be("pem");
            s.DevHosts.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, string>("id.blue.test", "127.0.0.1"));
        }
        finally
        {
            File.Delete(key);
        }
    }

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();
}
