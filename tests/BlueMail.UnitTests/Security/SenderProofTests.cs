using BlueMail.Application.Features.Mail;
using FluentAssertions;

namespace BlueMail.UnitTests.Security;

public class SenderProofTests
{
    [Theory]
    [InlineData("""{"dmarc":"pass"}""", "pass")]
    [InlineData("""{"dmarc":"none","spf":"pass","spfDomain":"ours.test"}""", "pass")]
    [InlineData("""{"dmarc":"none","spf":"fail","spfDomain":"other.test","dkim":[{"result":"pass","domain":"Ours.test"}]}""", "pass")]
    [InlineData("""{"dmarc":"none","spf":"pass","spfDomain":"other.test","dkim":[{"result":"pass","domain":"other.test"}]}""", "none")]
    [InlineData("""{"dmarc":"none","spf":"pass","spfDomain":"mail.ours.test"}""", "none")] // exactly the domain, no relative of it
    [InlineData("""{"dmarc":"none","spf":"softfail","spfDomain":"ours.test","dkim":[{"result":"fail","domain":"ours.test"}]}""", "none")]
    [InlineData("""{"dmarc":"none","arc":"pass"}""", "none")]
    [InlineData("""{"dmarc":"fail","spf":"pass","spfDomain":"ours.test"}""", "fail")]
    [InlineData("""{"dmarc":"temperror","spf":"pass","spfDomain":"ours.test"}""", "temperror")]
    [InlineData("""spf=pass smtp.mailfrom=ours.test; dmarc=none header.from=ours.test""", "none")] // the header form names no checked domain
    [InlineData(null, null)]
    public void A_domain_without_a_dmarc_record_is_proven_by_its_own_spf_or_dkim(string? auth, string? result) =>
        SenderProof.Result(auth, "a@ours.test").Should().Be(result); // BUG-748
}
