using System.Xml.Linq;
using BlueMail.Application.Features.Sending;
using BlueMail.Auth;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Outbound;

namespace BlueMail.UnitTests.Smtp;

/// <summary>The DMARC aggregate report BlueMail sends to other domains (RFC 7489 7.2, Appendix C).</summary>
public sealed class DmarcReportBuildTests
{
    private static readonly BmSettings Settings = new()
    {
        DbConnection = "x", MasterKeyBase64 = "x", Valkey = "x", S3Endpoint = "x", S3AccessKey = "x", S3SecretKey = "x",
        WebUrl = "https://mail.bluemail.test", MailHostname = "mx.bluemail.test",
    };

    private static DmarcReportRow Row(long id, string ip, int count, bool dkim, bool spf, string disposition = "none", string envelope = "doitac.test") => new()
    {
        Id = id, Day = new DateOnly(2026, 12, 13), PolicyDomain = "doitac.test", Policy = "reject;;s;s;100", HeaderFrom = "doitac.test", SourceIp = ip,
        EnvelopeFrom = envelope, Disposition = disposition, DkimAligned = dkim, SpfAligned = spf,
        DkimResults = dkim ? "doitac.test dev pass" : "other.test s1 fail\nmailer.example dk pass", SpfDomain = "doitac.test", SpfResult = spf ? "pass" : "softfail", Count = count,
    };

    [Fact]
    public void The_report_reads_back_as_the_counts_the_mx_kept()
    {
        var rows = new[]
        {
            Row(1, "10.77.0.30", 3, true, true),
            Row(2, "10.77.0.30", 2, true, true, envelope: "bounce.doitac.test"), // the envelope is not in the report: added up
            Row(3, "203.0.113.9", 4, false, false, "reject"),
        };
        var (xml, id) = DmarcReportSender.Build(Settings, new DateOnly(2026, 12, 13), "doitac.test", rows);
        id.Should().Be("20261213-doitac.test@bluemail.test");

        var report = AggregateReportParser.ParseDmarc(System.Text.Encoding.UTF8.GetBytes(xml));
        report.Domain.Should().Be("doitac.test");
        report.OrgName.Should().Be("bluemail.test");
        report.BeginAt.Should().Be(new DateTimeOffset(2026, 12, 13, 0, 0, 0, TimeSpan.Zero));
        report.EndAt.Should().Be(new DateTimeOffset(2026, 12, 13, 23, 59, 59, TimeSpan.Zero));
        report.Rows.Should().HaveCount(2);
        report.Rows[0].Should().Match<ParsedAggregateRow>(r => r.Source == "10.77.0.30" && r.Count == 5 && r.DkimPass == true && r.SpfPass == true && r.Disposition == "none");
        report.Rows[1].Should().Match<ParsedAggregateRow>(r => r.Source == "203.0.113.9" && r.Count == 4 && r.DkimPass == false && r.Disposition == "reject"
                                                             && r.HeaderFrom == "doitac.test");

        // Appendix C element order and the raw authentication results.
        var doc = XDocument.Parse(xml);
        doc.Root!.Elements().Select(e => e.Name.LocalName).Should().Equal("report_metadata", "policy_published", "record", "record");
        doc.Root.Element("policy_published")!.Elements().Select(e => e.Name.LocalName + "=" + e.Value).Should().Equal("domain=doitac.test", "adkim=s", "aspf=s", "p=reject", "pct=100");
        var auth = doc.Root.Elements("record").Last().Element("auth_results")!;
        auth.Elements("dkim").Select(d => d.Element("domain")!.Value + "/" + d.Element("selector")!.Value + "/" + d.Element("result")!.Value)
            .Should().Equal("other.test/s1/fail", "mailer.example/dk/pass");
        auth.Element("spf")!.Elements().Select(e => e.Value).Should().Equal("doitac.test", "mfrom", "softfail");
    }

    [Fact]
    public void Names_xml_cannot_hold_do_not_stop_the_report()
    {
        // BUG-498: d= and s= of a damaged signature are any text; one control character made the XML writer throw, and the domain stayed
        // first in line: no DMARC report of that day or a later one was ever sent.
        const string bad = "a\u0001b\uFFFE";
        var row = Row(1, "203.0.113.9", 1, false, false);
        (row.DkimResults, row.SpfDomain, row.HeaderFrom) = ($"{bad}.test {bad} fail", bad + ".test", bad + ".test");
        var (xml, _) = DmarcReportSender.Build(Settings, row.Day, "doitac.test", [row]);
        var record = XDocument.Parse(xml).Root!.Element("record")!;
        record.Descendants("domain").Select(e => e.Value).Should().Equal("ab.test", "ab.test");
        record.Descendants("selector").Single().Value.Should().Be("ab");

        DmarcTally.DkimLines([
            new BlueMail.Dkim.DkimResult(BlueMail.Dkim.DkimStatus.PermError, "x.test", bad, null, ""),
            new BlueMail.Dkim.DkimResult(BlueMail.Dkim.DkimStatus.PermError, "bank.test s1 pass\nx.test", "s", null, ""),
            new BlueMail.Dkim.DkimResult(BlueMail.Dkim.DkimStatus.PermError, "x.test", new string('s', 5000), null, ""),
            new BlueMail.Dkim.DkimResult(BlueMail.Dkim.DkimStatus.PermError, "x.test", "", null, ""),
            new BlueMail.Dkim.DkimResult(BlueMail.Dkim.DkimStatus.Pass, "X.test", "s1", null, ""),
        ]).Should().Be("x.test  permerror\nx.test s1 pass");
    }

    [Fact]
    public void Only_mailto_targets_count_and_a_size_limit_is_dropped()
    {
        DmarcReportSender.Targets(["mailto:dmarc@doitac.test!10m", "https://x.test/r", "mailto:Agg%40x@khach.test", "mailto:DMARC@doitac.test", "mailto:a,b@x.test",
                "mailto:nobody@", "mailto:@x.test", "mailto:a b@x.test", "mailto:"]) // the domain owner's text: no local part or no domain is no target
            .Should().Equal("dmarc@doitac.test", "Agg@x@khach.test");
    }

    [Fact]
    public async Task An_address_in_another_organization_must_agree_first()
    {
        var asked = new List<string>();
        Task<IReadOnlyList<string>> Txt(string name, CancellationToken ct)
        {
            asked.Add(name);
            return Task.FromResult<IReadOnlyList<string>>(name == "doitac.test._report._dmarc.reports.example" ? ["v=DMARC1"] : []);
        }

        (await DmarcReportSender.AcceptsAsync("doitac.test", "dmarc@doitac.test", Txt, default)).Should().BeTrue();
        (await DmarcReportSender.AcceptsAsync("mail.doitac.test", "dmarc@doitac.test", Txt, default)).Should().BeTrue("same organizational domain");
        asked.Should().BeEmpty();
        (await DmarcReportSender.AcceptsAsync("doitac.test", "agg@reports.example", Txt, default)).Should().BeTrue();
        (await DmarcReportSender.AcceptsAsync("doitac.test", "victim@third.example", Txt, default)).Should().BeFalse("a third party never asked for these reports");
        asked.Should().Equal("doitac.test._report._dmarc.reports.example", "doitac.test._report._dmarc.third.example");
    }

    [Fact]
    public void The_published_policy_is_kept_as_the_report_shows_it()
    {
        DmarcTally.Policy(DmarcRecord.Parse("v=DMARC1; p=quarantine; sp=reject; adkim=s; pct=50; rua=mailto:a@b.test")!).Should().Be("quarantine;reject;s;r;50");
        DmarcTally.Policy(DmarcRecord.Parse("v=DMARC1; p=none")!).Should().Be("none;;r;r;100");
    }
}
