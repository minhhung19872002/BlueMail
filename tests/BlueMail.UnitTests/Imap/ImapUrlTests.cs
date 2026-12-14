using BlueMail.Imap;
using FluentAssertions;

namespace BlueMail.UnitTests.Imap;

/// <summary>IMAP URLs (RFC 5092) with URLAUTH (RFC 4467).</summary>
public class ImapUrlTests
{
    [Fact]
    public void Relative_url_with_every_part()
    {
        var u = ImapUrl.TryParse("/Work%2FA;UIDVALIDITY=7/;UID=42/;SECTION=1.2/;PARTIAL=10.20")!;
        u.Should().BeEquivalentTo(new { User = (string?)null, Mailbox = "Work/A", UidValidity = 7L, Uid = 42L, Section = "1.2", PartialFrom = 10L, PartialLength = 20L });
        u.Access.Should().BeNull();
    }

    [Fact]
    public void Urlauth_url_splits_rump_access_mechanism_and_token()
    {
        const string rump = "imap://tuan%40x.test;AUTH=*@imap.x.test/INBOX/;uid=5;expire=2030-01-02T03:04:05Z;urlauth=user+tuan%40x.test";
        var u = ImapUrl.TryParse(rump + ":internal:ab12")!;
        u.User.Should().Be("tuan@x.test");
        u.Mailbox.Should().Be("INBOX");
        u.Uid.Should().Be(5);
        u.Expire.Should().Be(new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero));
        (u.Access, u.Mechanism, u.Token, u.Rump).Should().Be(("user+tuan%40x.test", "internal", "ab12", rump));
        ImapUrl.TryParse(rump)!.Token.Should().BeNull("GENURLAUTH gets the URL without mechanism and token");
    }

    [Fact]
    public void The_owner_is_the_whole_address_or_the_user_at_the_host()
    {
        var split = ImapUrl.TryParse("imap://tuan@x.test/INBOX/;uid=1;urlauth=user+tuan")!;
        (split.User, split.Host, split.OwnerAddress).Should().Be(("tuan", "x.test", "tuan@x.test"));
        split.Names("tuan", "tuan@x.test").Should().BeTrue();
        split.Names("tuan", "tuan@y.test").Should().BeFalse();
        var whole = ImapUrl.TryParse("imap://tuan%40x.test@imap.other:993/INBOX/;uid=1")!;
        (whole.User, whole.Host, whole.OwnerAddress).Should().Be(("tuan@x.test", "imap.other", "tuan@x.test"));
        whole.Names("tuan@x.test", "TUAN@x.test").Should().BeTrue();
        whole.Names("tuan", "tuan@x.test").Should().BeFalse("the host is not the domain here");
    }

    [Theory]
    [InlineData("INBOX/;UID=1")]                       // not a path
    [InlineData("/INBOX")]                             // no UID
    [InlineData("/INBOX/;UID=0")]
    [InlineData("/INBOX/;UID=1/;FOO=2")]
    [InlineData("/INBOX/;UID=1/;PARTIAL=1.0")]
    [InlineData("/INBOX/;UID=1;urlauth=")]
    [InlineData("/INBOX/;UID=1;urlauth=anonymous:internal")]
    [InlineData("imap://host")]
    public void Malformed_urls_are_rejected(string url) => ImapUrl.TryParse(url).Should().BeNull();
}
