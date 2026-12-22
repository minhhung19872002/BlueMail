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

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("7")]
    [InlineData("{\"access_token\":null}")]
    [InlineData("{\"access_token\":\"x\"}")]
    [InlineData("not json")]
    public void A_claims_value_that_is_no_demand_of_ours_signs_in_without_it(string claims) =>
        BlueIdBff.ClaimsRequest(Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Encode(claims)).Should().Be(BlueIdBff.ClaimsRequest(null));

    [Fact]
    public void A_demand_of_the_api_is_passed_on() =>
        BlueIdBff.ClaimsRequest(Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Encode("{\"access_token\":{\"nbf\":{\"essential\":true,\"value\":\"1\"}}}"))
            .Should().Contain("\"nbf\"");
}
