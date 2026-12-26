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

    [Fact]
    public async Task Deliveries_that_take_long_do_not_hold_the_next_ones_and_are_waited_for_at_the_stop()
    {
        using var stop = new CancellationTokenSource();
        var slow = new TaskCompletionSource();
        var again = new TaskCompletionSource();
        var starts = 0;
        var loop = OutboundLoop.DeliverAsync(async _ =>
        {
            await Task.Yield();
            if (Interlocked.Increment(ref starts) == 3)
            {
                again.SetResult();
            }

            return (starts < 3 ? 1 : 0, slow.Task);
        }, NullLogger.Instance, stop.Token);
        await again.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await stop.CancelAsync();
        await Task.Delay(200);
        loop.IsCompleted.Should().BeFalse("a message is still being handed over");
        slow.SetResult();
        await loop.WaitAsync(TimeSpan.FromSeconds(20));
    }
}
