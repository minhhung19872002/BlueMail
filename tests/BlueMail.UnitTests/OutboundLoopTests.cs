using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;

namespace BlueMail.UnitTests;

public class OutboundLoopTests
{
    [Fact]
    public async Task A_step_that_fails_leaves_the_others_their_turn()
    {
        // BUG-507: a send stuck on a mailbox here ended the round before the queue to the outside had its turn.
        var busy = await OutboundLoop.RoundAsync([_ => throw new InvalidOperationException("stuck"), _ => Task.FromResult(3), _ => Task.FromResult(1)],
            NullLogger.Instance, CancellationToken.None);
        busy.Should().Be(4);
    }
}
