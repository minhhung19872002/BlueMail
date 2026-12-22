using BlueMail.MailStore;

namespace BlueMail.UnitTests.Mail;

public class MailboxCountCacheTests
{
    [Fact]
    public async Task A_request_that_was_given_up_does_not_take_the_ones_waiting_for_the_same_count_with_it()
    {
        var cache = new MailboxCountCache();
        var mailbox = Guid.NewGuid();
        var started = new TaskCompletionSource();
        using var closedTab = new CancellationTokenSource();
        var first = cache.GetAsync(mailbox, "labels", 7, async () =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, closedTab.Token);
            return "never";
        });
        await started.Task;
        var others = Enumerable.Range(0, 5).Select(_ => cache.GetAsync(mailbox, "labels", 7, () => Task.FromResult("counted"))).ToList();
        await closedTab.CancelAsync();

        await first.Awaiting(t => t).Should().ThrowAsync<OperationCanceledException>("its own request is gone");
        (await Task.WhenAll(others)).Should().OnlyContain(v => v == "counted");
    }

    [Fact]
    public async Task A_count_that_fails_is_not_remembered()
    {
        var cache = new MailboxCountCache();
        var mailbox = Guid.NewGuid();
        var act = () => cache.GetAsync<string>(mailbox, "labels", 7, () => throw new InvalidOperationException("database"));
        await act.Should().ThrowAsync<InvalidOperationException>();
        (await cache.GetAsync(mailbox, "labels", 7, () => Task.FromResult("counted"))).Should().Be("counted");
    }
}
