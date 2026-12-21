using System.Net;
using BlueMail.Auth;
using BlueMail.Dns;
using FluentAssertions;
using Xunit;

namespace BlueMail.UnitTests.Auth;

/// <summary>
/// BUG-379: a From domain written in Unicode (sếp@côngty.vn, accepted by the MIME parser) went to DNS as "_dmarc.c?ngty.vn"
/// (ASCII encoding turns other characters into '?'): no policy was ever found, so p=reject of an IDN domain never held.
/// </summary>
public sealed class DmarcIdnTests
{
    private static DmarcEvaluator Evaluator() =>
        new(new DnsClient(new DnsClientOptions { Servers = [new IPEndPoint(IPAddress.Loopback, 9)], Timeout = TimeSpan.FromMilliseconds(200), Attempts = 1 }));

    [Theory]
    [InlineData("côngty.vn", "xn--cngty-6ta.vn")]
    [InlineData("CÔNGTY.VN.", "xn--cngty-6ta.vn")]
    [InlineData("xn--cngty-6ta.vn", "xn--cngty-6ta.vn")]
    [InlineData("Example.COM", "example.com")]
    public async Task The_from_domain_is_looked_up_in_its_ascii_form(string from, string expected)
    {
        var outcome = await Evaluator().EvaluateAsync(from, new SpfOutcome(SpfResult.None, from), null, []);
        outcome.FromDomain.Should().Be(expected);
    }

    [Fact]
    public async Task A_from_domain_that_is_not_a_valid_name_is_an_error_not_a_lookup()
    {
        var outcome = await Evaluator().EvaluateAsync("a..b\u0000.vn", new SpfOutcome(SpfResult.None, "x"), null, []);
        outcome.Result.Should().Be(DmarcResult.PermError);
    }
}

/// <summary>BUG-379: block and safe lists compared the domain as written: "côngty.vn" on a list did not match "xn--cngty-6ta.vn".</summary>
public sealed class SenderListIdnTests
{
    [Theory]
    [InlineData("côngty.vn", "x@xn--cngty-6ta.vn")]
    [InlineData("xn--cngty-6ta.vn", "x@côngty.vn")]
    [InlineData("@CÔNGTY.VN", "x@xn--cngty-6ta.vn")]
    [InlineData("*.côngty.vn", "x@mail.xn--cngty-6ta.vn")]
    [InlineData("sếp@côngty.vn", "SẾP@xn--cngty-6ta.vn")]
    public void Organisation_lists_match_both_spellings_of_a_domain(string entry, string from) =>
        BlueMail.Application.Features.Admin.Policies.PolicyService.ListMatches([entry], from).Should().BeTrue();

    [Theory]
    [InlineData("côngty.vn", "xn--cngty-6ta.vn")]
    [InlineData("@côngty.vn.", "xn--cngty-6ta.vn")]
    [InlineData("Sếp@CôngTy.VN", "sếp@xn--cngty-6ta.vn")]
    [InlineData("a@b.test", "a@b.test")]
    public void Personal_list_entries_are_kept_with_the_domain_in_ascii(string entry, string kept) =>
        BlueMail.Application.Features.Rules.BlockSenderHandler.Normalize(entry).Should().Be(kept);

    [Theory]
    [InlineData("x@côngty.vn", "x@xn--cngty-6ta.vn")]
    [InlineData("X@Example.COM.", "x@example.com")]
    [InlineData("not an address", "not an address")]
    public void A_sender_is_compared_in_list_form(string from, string form) =>
        BlueMail.Application.Features.Rules.MailboxRules.ListForm(from).Should().Be(form);
}

/// <summary>BUG-380: a name with non-ASCII letters went on the wire with '?' in their place (another name than asked).</summary>
public sealed class DnsIdnNameTests
{
    [Fact]
    public void A_unicode_name_is_sent_as_its_a_labels() =>
        DnsWire.EncodeQuery(1, "_dmarc.côngty.vn", DnsType.TXT, 1232, false)
            .Should().Equal(DnsWire.EncodeQuery(1, "_dmarc.xn--cngty-6ta.vn", DnsType.TXT, 1232, false));

    [Fact]
    public void A_name_that_has_no_a_label_form_is_refused()
    {
        var act = () => DnsWire.EncodeQuery(1, "a\u0080b.vn", DnsType.A, 1232, false);
        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("CôngTy.VN.", "xn--cngty-6ta.vn.")]
    [InlineData("_dmarc.Example.COM", "_dmarc.example.com.")]
    public void The_client_asks_and_caches_by_the_ascii_name(string name, string expected) =>
        DnsClient.QueryName(name).Should().Be(expected);
}
