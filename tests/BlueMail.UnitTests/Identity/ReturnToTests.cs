using BlueMail.Api.Auth;
using FluentAssertions;

namespace BlueMail.UnitTests.Identity;

/// <summary>/signin?returnTo=…: only a path on this site, never another site (BUG-164).</summary>
public class ReturnToTests
{
    [Theory]
    [InlineData("/mail/inbox?x=1#y", "/mail/inbox?x=1#y")]
    [InlineData("/", "/")]
    [InlineData(null, "/")]
    [InlineData("", "/")]
    [InlineData("https://evil.test/", "/")]
    [InlineData("//evil.test/", "/")]
    [InlineData("/\\evil.test/", "/")]
    // Browsers drop tabs and line breaks from URLs and read a backslash as a slash: each of these became //evil.test.
    [InlineData("/\t/evil.test/", "/")]
    [InlineData("/\n/evil.test/", "/")]
    [InlineData("/\r\n/evil.test/", "/")]
    [InlineData("\t//evil.test/", "/")]
    [InlineData("/\t\\evil.test/", "/")]
    public void Only_a_local_path_is_kept(string? returnTo, string expected) =>
        BlueIdBff.LocalPath(returnTo).Should().Be(expected);
}
