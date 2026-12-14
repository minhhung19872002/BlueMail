using System.Text.Json;
using BlueMail.Dns;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Outbound;

namespace BlueMail.UnitTests.Smtp;

/// <summary>The SMTP TLS report BlueMail sends (RFC 8460 4): one policy entry per applied policy, with its policy-string.</summary>
public sealed class TlsReportBuildTests
{
    [Fact]
    public void Rua_keeps_mailto_and_https_urls_that_parse_and_drops_the_rest()
    {
        // BUG-153: "https://[" passed the prefix check, then new Uri threw out of the run and held every domain's reports back.
        TlsReportSender.ParseRua("v=TLSRPTv1; rua=mailto:tls@x.test, https://[, https://ok.example\uFFFDbg/r, ftp://x.test/, https://rpt.x.test/v1 ;")
            .Should().Equal("mailto:tls@x.test", "https://rpt.x.test/v1");
        TlsReportSender.ParseRua("v=TLSRPTv1;").Should().BeEmpty();
    }

    private static readonly BmSettings Settings = new()
    {
        DbConnection = "x", MasterKeyBase64 = "x", Valkey = "x", S3Endpoint = "x", S3AccessKey = "x", S3SecretKey = "x",
        WebUrl = "https://mail.bluemail.test", MailHostname = "mx.bluemail.test",
    };

    private static TlsResult Row(string type, string mx, string? policy, int count, string? failure = null) => new()
    {
        Day = new DateOnly(2026, 12, 13), PolicyDomain = "doitac.test", PolicyType = type, MxHost = mx, ReceivingIp = "10.77.0.40",
        SendingIp = "10.77.0.26", PolicyString = policy, FailureType = failure, Count = count,
    };

    [Fact]
    public void Each_applied_policy_is_one_entry_with_its_policy_string()
    {
        var sts = new StsPolicy(StsMode.Enforce, ["mx1.doitac.test", "*.mail.doitac.test"], TimeSpan.FromDays(7), "20261213");
        string.Join('\n', sts.Lines()).Should().Be("version: STSv1\nmode: enforce\nmx: mx1.doitac.test\nmx: *.mail.doitac.test\nmax_age: 604800");
        var tlsaA = DeliveryWorker.TlsaLines([new TlsaData(3, 1, 1, [0xAB, 0x01])]);
        var tlsaB = DeliveryWorker.TlsaLines([new TlsaData(2, 0, 1, [0x0F]), new TlsaData(3, 1, 1, [0xCD])]);
        tlsaA.Should().Be("3 1 1 ab01");
        tlsaB.Should().Be("2 0 1 0f\n3 1 1 cd");
        DeliveryWorker.TlsaLines([]).Should().BeNull();

        var (json, _) = TlsReportSender.Build(Settings, new DateOnly(2026, 12, 13), "doitac.test",
        [
            Row("tlsa", "mx1.doitac.test", tlsaA, 3),
            Row("tlsa", "mx2.doitac.test", tlsaB, 2),
            Row("tlsa", "mx2.doitac.test", tlsaB, 1, "tlsa-invalid"),
            Row("sts", "mx3.doitac.test", string.Join('\n', sts.Lines()), 4),
            Row("no-policy-found", "mx4.doitac.test", null, 5),
        ]);

        var policies = JsonDocument.Parse(json).RootElement.GetProperty("policies").EnumerateArray().ToList();
        policies.Should().HaveCount(4, "two MX hosts with other TLSA records are two policies");
        JsonElement Of(string mx) => policies.Single(p => p.GetProperty("policy").GetProperty("mx-host").EnumerateArray().Any(m => m.GetString() == mx));
        Of("mx2.doitac.test").GetProperty("policy").GetProperty("policy-string").EnumerateArray().Select(l => l.GetString())
            .Should().Equal("2 0 1 0f", "3 1 1 cd");
        Of("mx2.doitac.test").GetProperty("summary").GetProperty("total-failure-session-count").GetInt32().Should().Be(1);
        Of("mx3.doitac.test").GetProperty("policy").GetProperty("policy-string").EnumerateArray().First().GetString().Should().Be("version: STSv1");
        Of("mx4.doitac.test").GetProperty("policy").TryGetProperty("policy-string", out _).Should().BeFalse("no policy, nothing to quote");
        Of("mx1.doitac.test").GetProperty("policy").GetProperty("policy-type").GetString().Should().Be("tlsa");
    }
}
