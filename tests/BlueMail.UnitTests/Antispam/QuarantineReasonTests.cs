using BlueMail.Application.Features.Antispam;

namespace BlueMail.UnitTests.Antispam;

public class QuarantineReasonTests
{
    [Theory]
    [InlineData(true, false, false, "routing_rule")]
    [InlineData(true, true, true, "routing_rule")]
    [InlineData(false, true, false, "spam_score")]
    [InlineData(false, false, true, "group_moderation")]
    [InlineData(false, false, false, "suspicious_attachment")]
    public void A_message_held_by_an_administrators_rule_says_so(bool byRule, bool spamReject, bool onlyModeration, string reason)
    {
        // BUG-263: mail an inbound routing rule held was filed as "suspicious_attachment".
        QuarantineReasons.Of(byRule, spamReject, onlyModeration).Should().Be(reason);
    }
}
