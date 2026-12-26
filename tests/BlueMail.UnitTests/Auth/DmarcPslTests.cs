using System.Net;
using System.Net.Sockets;
using System.Text;
using BlueMail.Dns;
using System.Text.RegularExpressions;
using BlueMail.Auth;

namespace BlueMail.UnitTests.Auth;

public partial class PublicSuffixListTests
{
    /// <summary>The official PSL test vectors (publicsuffix/list tests/test_psl.txt), loaded verbatim.</summary>
    public static TheoryData<string?, string?> Vectors()
    {
        var data = new TheoryData<string?, string?>();
        // Line by line: commented-out vectors ("//checkPublicSuffix(...)") are not part of the suite.
        var active = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Auth", "Data", "psl-tests.txt"))
            .Where(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal));
        foreach (Match m in active.Select(l => Check().Match(l)).Where(m => m.Success))
        {
            static string? Arg(string s) => s == "null" ? null : s.Trim('\'');
            data.Add(Arg(m.Groups[1].Value), Arg(m.Groups[2].Value));
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Vectors))]
    public void Official_vectors(string? domain, string? registrable) =>
        PublicSuffixList.Default.RegistrableDomain(domain).Should().Be(registrable is null ? null : new System.Globalization.IdnMapping().GetAscii(registrable));

    [GeneratedRegex(@"checkPublicSuffix\((null|'[^']*'),\s*(null|'[^']*')\);")]
    private static partial Regex Check();
}

public class DmarcRecordTests
{
    [Fact]
    public void Parses_policy_tags()
    {
        var r = DmarcRecord.Parse("v=DMARC1; p=reject; sp=quarantine; pct=50; adkim=s; aspf=r; rua=mailto:a@x.test,mailto:b@x.test")!;
        r.Policy.Should().Be(DmarcPolicy.Reject);
        r.SubdomainPolicy.Should().Be(DmarcPolicy.Quarantine);
        r.Percent.Should().Be(50);
        r.StrictDkim.Should().BeTrue();
        r.StrictSpf.Should().BeFalse();
        r.Rua.Should().HaveCount(2);
    }

    [Theory]
    [InlineData("v=spf1 -all")]
    [InlineData("p=reject; v=DMARC1")]         // v= must come first
    [InlineData("v=DMARC1; p=bogus")]           // invalid p without rua
    public void Rejects_invalid(string txt) => DmarcRecord.Parse(txt).Should().BeNull();

    [Theory]
    [InlineData("v=DMARC1; p=reject; pct")]
    [InlineData("v=DMARC1; p=reject; =x; rua=mailto:r@x.test")]
    [InlineData("v=DMARC1; p=reject; rua=mailto:r@x.test; rua=mailto:s@x.test")]
    [InlineData("v = DMARC1 ; p = reject")]
    public void A_mistake_in_the_rest_of_the_record_does_not_switch_the_policy_off(string txt) =>
        DmarcRecord.Parse(txt)!.Policy.Should().Be(DmarcPolicy.Reject, "RFC 7489 6.3: syntax errors in the remainder of the record are ignored");

    [Fact]
    public void Invalid_p_with_rua_is_none() => DmarcRecord.Parse("v=DMARC1; p=bogus; rua=mailto:r@x.test")!.Policy.Should().Be(DmarcPolicy.None);
}

public class OrganizationalDomainTests
{
    [Theory]
    [InlineData("mail.doitac.test", "doitac.test")]       // unlisted TLD: default rule "*" (RFC 7489 3.2)
    [InlineData("news.bbc.co.uk", "bbc.co.uk")]
    [InlineData("a.b.c.blogspot.com", "c.blogspot.com")]  // private-section rule
    [InlineData("vnexpress.net", "vnexpress.net")]
    public void Dmarc_organizational_domain(string domain, string org) => PublicSuffixList.Default.OrganizationalDomain(domain).Should().Be(org);
}

/// <summary>Names that are no host names are domains all the same: subdomains with "_" send mail and are written in From.</summary>
public sealed class DmarcUnderscoreTests : IDisposable
{
    private readonly UdpClient _server = new(new IPEndPoint(IPAddress.Loopback, 0));

    public DmarcUnderscoreTests() => _ = ServeAsync();

    /// <summary>One record: _dmarc.example.com TXT "v=DMARC1; p=reject"; every other name does not exist.</summary>
    private async Task ServeAsync()
    {
        try
        {
            while (true)
            {
                var query = await _server.ReceiveAsync();
                var end = 12;
                while (query.Buffer[end] != 0)
                {
                    end += query.Buffer[end] + 1;
                }

                var question = query.Buffer[12..(end + 5)];
                var found = Encoding.ASCII.GetString(question).ToLowerInvariant().StartsWith("\u0006_dmarc\u0007example\u0003com\0", StringComparison.Ordinal);
                var text = "v=DMARC1; p=reject"u8.ToArray();
                byte[] answer = found ? [0xC0, 12, 0, 16, 0, 1, 0, 0, 0, 60, 0, (byte)(text.Length + 1), (byte)text.Length, .. text] : [];
                await _server.SendAsync(new byte[] { query.Buffer[0], query.Buffer[1], 0x81, (byte)(found ? 0x80 : 0x83), 0, 1, 0, (byte)(found ? 1 : 0), 0, 0, 0, 0 }
                    .Concat(question).Concat(answer).ToArray(), query.RemoteEndPoint);
            }
        }
        catch (Exception e) when (e is ObjectDisposedException or SocketException)
        {
            // the test is over
        }
    }

    public void Dispose() => _server.Dispose();

    private DmarcEvaluator Evaluator() => new(new DnsClient(new DnsClientOptions { Servers = [(IPEndPoint)_server.Client.LocalEndPoint!], Timeout = TimeSpan.FromSeconds(5), Attempts = 1 }));

    [Theory]
    [InlineData("bounce_1.example.com")]
    [InlineData("a-.example.com")]
    [InlineData("example.com")]
    public async Task A_bounce_domain_of_the_sender_is_aligned(string mailFrom)
    {
        var outcome = await Evaluator().EvaluateAsync("example.com", new SpfOutcome(SpfResult.Pass, mailFrom), mailFrom, []);
        outcome.Result.Should().Be(DmarcResult.Pass, outcome.Reason);
    }

    [Theory]
    [InlineData("my_dept.example.com")]
    [InlineData("-x.example.com")]
    public async Task A_forged_subdomain_does_not_escape_the_policy(string from)
    {
        var outcome = await Evaluator().EvaluateAsync(from, new SpfOutcome(SpfResult.Pass, "evil.test"), "evil.test", []);
        outcome.Result.Should().Be(DmarcResult.Fail, outcome.Reason);
        outcome.Disposition.Should().Be(DmarcPolicy.Reject);
    }
}
