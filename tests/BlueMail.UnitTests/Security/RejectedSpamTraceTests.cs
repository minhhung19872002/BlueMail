using BlueMail.Mx;
using FluentAssertions;

namespace BlueMail.UnitTests.Security;

public sealed class RejectedSpamTraceTests
{
    [Fact]
    public void Each_organisation_sees_only_its_own_spam_report()
    {
        // BUG-423: spam to two organisations, refused by both, put the first one's report and the highest score in both traces.
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), relayOnly = Guid.NewGuid(), none = Guid.NewGuid();
        MailboxVerdict V(double score, string report) => new(Guid.NewGuid(), SpamDecision.Reject, score, report);
        var plan = new[] { (a, V(40, "a-low")), (a, V(60, "a-high")), (b, V(20, "b")) };
        var relayed = new Dictionary<Guid, MailboxVerdict> { [relayOnly] = V(30, "relay"), [b] = V(99, "b-relay") };

        MxHandler.VerdictOf(a, plan, relayed)!.ReportJson.Should().Be("a-high");
        MxHandler.VerdictOf(b, plan, relayed)!.ReportJson.Should().Be("b");
        MxHandler.VerdictOf(relayOnly, plan, relayed)!.ReportJson.Should().Be("relay");
        MxHandler.VerdictOf(none, plan, relayed).Should().BeNull();
    }
}
