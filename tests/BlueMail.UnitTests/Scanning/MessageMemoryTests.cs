using BlueMail.Application.Scanning;

namespace BlueMail.UnitTests.Scanning;

/// <summary>BUG-272: large messages at once share a budget instead of running a mail container out of memory.</summary>
public class MessageMemoryTests
{
    private const long Mb = 1024 * 1024;

    [Fact]
    public async Task Large_messages_wait_for_the_budget_small_ones_never_do()
    {
        var before = MessageMemory.BudgetMb;
        MessageMemory.BudgetMb = 8;
        try
        {
            using (await MessageMemory.ReserveAsync(MessageMemory.SmallBytes, default))
            {
                MessageMemory.InUseMb.Should().Be(0);
            }

            var first = await MessageMemory.ReserveAsync(6 * Mb, default);
            MessageMemory.InUseMb.Should().Be(6);
            using (await MessageMemory.ReserveAsync(MessageMemory.SmallBytes, default))
            {
            }

            var second = MessageMemory.ReserveAsync(5 * Mb, default);
            var third = MessageMemory.ReserveAsync(100 * Mb, default); // more than the budget: the whole budget, in its turn
            await Task.Delay(300);
            second.IsCompleted.Should().BeFalse();
            third.IsCompleted.Should().BeFalse();

            first.Dispose();
            first.Dispose(); // twice gives back once
            using (await second.WaitAsync(TimeSpan.FromSeconds(5)))
            {
                // The third, in its turn, already holds what is free while it waits for the rest.
                MessageMemory.InUseMb.Should().BeInRange(5, 8);
                await Task.Delay(200);
                third.IsCompleted.Should().BeFalse();
            }

            using (await third.WaitAsync(TimeSpan.FromSeconds(5)))
            {
                MessageMemory.InUseMb.Should().Be(8);
            }

            MessageMemory.InUseMb.Should().Be(0);
        }
        finally
        {
            MessageMemory.BudgetMb = before;
        }
    }

    [Fact]
    public async Task A_cancelled_wait_gives_back_what_it_held()
    {
        var before = MessageMemory.BudgetMb;
        MessageMemory.BudgetMb = 4;
        try
        {
            var held = await MessageMemory.ReserveAsync(2 * Mb, default);
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            var waiting = () => MessageMemory.ReserveAsync(4 * Mb, cts.Token);
            await waiting.Should().ThrowAsync<OperationCanceledException>();
            MessageMemory.InUseMb.Should().Be(2, "the two units the cancelled wait had taken came back");
            held.Dispose();
            using (await MessageMemory.ReserveAsync(4 * Mb, default).WaitAsync(TimeSpan.FromSeconds(5)))
            {
                MessageMemory.InUseMb.Should().Be(4);
            }
        }
        finally
        {
            MessageMemory.BudgetMb = before;
        }
    }
}
