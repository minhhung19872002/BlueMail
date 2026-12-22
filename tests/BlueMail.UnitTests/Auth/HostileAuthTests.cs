using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using BlueMail.Auth;
using BlueMail.Dkim;
using BlueMail.Dns;

namespace BlueMail.UnitTests.Auth;

/// <summary>Signatures and SPF records a stranger wrote to stop or slow the checks (BUG-448..452).</summary>
public class HostileAuthTests
{
    private static readonly RSA Key = RSA.Create(2048);

    private sealed class Keys : IDkimKeyResolver
    {
        public Task<(DnsStatus Status, IReadOnlyList<string> Records)> LookupAsync(string selector, string domain, CancellationToken ct) =>
            Task.FromResult((DnsStatus.Ok, (IReadOnlyList<string>)["v=DKIM1; p=" + Convert.ToBase64String(Key.ExportSubjectPublicKeyInfo())]));
    }

    private static string BodyHash => Convert.ToBase64String(SHA256.HashData("body\r\n"u8));

    [Fact]
    public async Task A_long_list_of_signed_names_over_many_headers_is_checked_quickly()
    {
        var names = string.Concat(Enumerable.Repeat(":a", 90_000));
        var message = $"DKIM-Signature: v=1; a=rsa-sha256; d=x.test; s=s; bh={BodyHash}; b=AAAA; h=from{names}\r\nFrom: a@x.test\r\n"
                      + string.Concat(Enumerable.Repeat("b:\n", 90_000)) + "\r\nbody\r\n";
        var clock = Stopwatch.StartNew();
        var r = await new DkimVerifier(new Keys()).VerifyAsync(new MemoryStream(Encoding.ASCII.GetBytes(message)));
        r.Single().Reason.Should().Be("signature mismatch");
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(4));
    }

    [Theory]
    [InlineData("bh=!!!; b=AAAA")]
    [InlineData("bh=OK; b=!!!")]
    public async Task An_arc_set_with_broken_base64_is_a_failed_chain(string values)
    {
        var message = $"ARC-Seal: i=1; a=rsa-sha256; cv=none; d=x.test; s=s; b=AAAA\r\nARC-Message-Signature: i=1; a=rsa-sha256; d=x.test; s=s; c=simple/simple; h=from; "
                      + values.Replace("OK", BodyHash) + "\r\nARC-Authentication-Results: i=1; x.test; spf=pass\r\nFrom: a@x.test\r\n\r\nbody\r\n";
        var r = await new ArcVerifier(new Keys()).VerifyAsync(new MemoryStream(Encoding.ASCII.GetBytes(message)));
        r.Status.Should().Be(ArcStatus.Fail);
    }

    [Theory]
    [InlineData("s..x._domainkey.a.test")]
    [InlineData("._domainkey.a.test")]
    [InlineData("0123456789012345678901234567890123456789012345678901234567890123.a.test")]
    [InlineData("\u0378.a.test")]
    public async Task A_name_dns_cannot_carry_does_not_exist(string name)
    {
        var dns = new DnsClient(new DnsClientOptions { Servers = [new IPEndPoint(IPAddress.Loopback, 9)], Timeout = TimeSpan.FromMilliseconds(100), Attempts = 1 });
        (await dns.ResolveAsync(name, DnsType.TXT)).Status.Should().Be(DnsStatus.NxDomain);
    }

    private sealed class OneRecord(string spf) : ISpfDns
    {
        public Task<(DnsStatus Status, IReadOnlyList<string> Records)> TxtAsync(string name, CancellationToken ct) => Task.FromResult((DnsStatus.Ok, (IReadOnlyList<string>)[spf]));
        public Task<(DnsStatus Status, IReadOnlyList<IPAddress> Addresses)> AddressesAsync(string name, AddressFamily family, CancellationToken ct) =>
            Task.FromResult((DnsStatus.Ok, (IReadOnlyList<IPAddress>)(name == "b.test" ? [IPAddress.Parse("192.0.2.1")] : [])));
        public Task<(DnsStatus Status, IReadOnlyList<string> Hosts)> MxAsync(string name, CancellationToken ct) => Task.FromResult((DnsStatus.NoData, (IReadOnlyList<string>)[]));
        public Task<(DnsStatus Status, IReadOnlyList<string> Names)> PtrAsync(IPAddress address, CancellationToken ct) => Task.FromResult((DnsStatus.NoData, (IReadOnlyList<string>)[]));
    }

    [Theory]
    [InlineData("v=spf1 exists:%{d99999999999} -all", "Pass")] // more labels than there are: all of them
    [InlineData("v=spf1 exists:%{d00000000000} -all", "PermError")]
    [InlineData("v=spf1 ip4:010.0.0.1 -all", "PermError")] // octal to the .NET parser: 8.0.0.1
    [InlineData("v=spf1 ip4:0x7f.0.0.1 -all", "PermError")]
    [InlineData("v=spf1 ip4:192.0.2.0/24 -all", "Fail")]
    public async Task Numbers_in_an_spf_record_are_read_as_the_rfc_writes_them(string record, string expected) =>
        (await new SpfEvaluator(new OneRecord(record)).CheckAsync(IPAddress.Parse("8.0.0.1"), "a@b.test", "h.test")).Result.ToString().Should().Be(expected);

    [Fact]
    public void What_a_signature_says_cannot_change_the_results_header()
    {
        var spf = new SpfOutcome(SpfResult.None, "b.test");
        var dkim = new DkimResult(DkimStatus.PermError, "a\rAuthentication-Results: x", "s", null, "unknown algorithm x\\\u0001\r)");
        var dmarc = new DmarcOutcome(DmarcResult.Fail, "b.test", DmarcPolicy.None, null, null, false, false, "");
        var text = AuthenticationResults.Build("mx.test", spf, "a@b.test", [dkim], dmarc, new ArcResult(ArcStatus.None, 0, ""));
        text.Should().NotContain("\\)").And.NotContain("\u0001");
        text.Replace("\r\n", "").Should().NotContain("\r");
        text.Should().Contain("dmarc=fail");
    }

    [Theory]
    [InlineData("Subject: forged")]
    [InlineData("Reply-To: thief@evil.test")]
    [InlineData("")]
    public async Task The_rest_of_a_very_long_line_is_not_a_header_of_its_own(string hidden)
    {
        // DKIM sees one long X header; the mail program must not see a second Subject in it (a replayed, "verified" message).
        var original = "From: a@x.test\r\nReply-To: a@x.test\r\nSubject: real\r\n\r\nbody\r\n"u8.ToArray();
        var signature = new DkimSigner("x.test", "s", Key).Sign(new MemoryStream(original));
        var filler = "X: " + new string('y', BlueMail.Mime.MimeLimits.Default.MaxLineBytes - 3) + hidden + "\r\n";
        byte[] replayed = [.. Encoding.ASCII.GetBytes(filler), .. signature, .. original];
        (await new DkimVerifier(new Keys()).VerifyAsync(new MemoryStream(replayed))).Single().Status.Should().Be(DkimStatus.Pass);
        var m = BlueMail.Mime.MimeMessage.Parse(new MemoryStream(replayed));
        m.Headers.Text("Subject").Should().Be("real");
        m.Headers.Text("Reply-To").Should().Be("a@x.test");
        m.Headers["X"]!.Value().Should().EndWith("y" + hidden);
    }

    [Fact]
    public void The_rest_of_a_very_long_line_is_not_a_boundary()
    {
        var text = "Content-Type: multipart/mixed; boundary=b\r\n\r\n--b\r\n\r\n" + new string('y', BlueMail.Mime.MimeLimits.Default.MaxLineBytes) + "--b\r\nX: 1\r\n\r\nz\r\n--b--\r\n";
        BlueMail.Mime.MimeMessage.Parse(new MemoryStream(Encoding.ASCII.GetBytes(text))).Root.Walk().Count().Should().Be(2);
    }

    private sealed class SlowDns : ISpfDns, IDkimKeyResolver
    {
        public async Task<(DnsStatus Status, IReadOnlyList<string> Records)> TxtAsync(string name, CancellationToken ct)
        {
            await Task.Delay(TimeSpan.FromSeconds(8), ct);
            return (DnsStatus.Ok, ["v=spf1 -all"]);
        }

        public Task<(DnsStatus Status, IReadOnlyList<string> Records)> LookupAsync(string selector, string domain, CancellationToken ct) => TxtAsync(domain, ct);
        public Task<(DnsStatus Status, IReadOnlyList<IPAddress> Addresses)> AddressesAsync(string name, AddressFamily family, CancellationToken ct) => throw new NotSupportedException();
        public Task<(DnsStatus Status, IReadOnlyList<string> Hosts)> MxAsync(string name, CancellationToken ct) => throw new NotSupportedException();
        public Task<(DnsStatus Status, IReadOnlyList<string> Names)> PtrAsync(IPAddress address, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Slow_name_servers_of_the_sender_end_the_checks_in_time()
    {
        var limit = TimeSpan.FromMilliseconds(200);
        (await new SpfEvaluator(new SlowDns()) { MaxTime = limit }.CheckAsync(IPAddress.Loopback, "a@b.test", "h.test")).Result.Should().Be(SpfResult.TempError);
        var signature = $"DKIM-Signature: v=1; a=rsa-sha256; d=x.test; s=s; bh={BodyHash}; b=AAAA; h=from\r\n";
        var message = Encoding.ASCII.GetBytes(signature + signature + "From: a@x.test\r\n\r\nbody\r\n");
        var clock = Stopwatch.StartNew();
        (await new DkimVerifier(new SlowDns()) { MaxTime = limit }.VerifyAsync(new MemoryStream(message))).Should().OnlyContain(r => r.Status == DkimStatus.TempError).And.HaveCount(2);
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(4));
    }
}
