using BlueMail.Api.Auth;
using FluentAssertions;
using Microsoft.Extensions.Caching.Memory;

namespace BlueMail.UnitTests.Identity;

/// <summary>One token refresh at a time per BlueID session, without keeping a lock for every session ever seen (BUG-346).</summary>
public class BffSessionLockTests
{
    [Fact]
    public async Task A_session_refreshes_one_at_a_time_and_its_lock_goes_when_nobody_holds_it()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var sessions = new BffSessions(cache);

        var first = await sessions.EnterAsync("sid-1", CancellationToken.None);
        var second = sessions.EnterAsync("sid-1", CancellationToken.None);
        await Task.Delay(50);
        second.IsCompleted.Should().BeFalse("the same session waits for the refresh under way");
        var other = await sessions.EnterAsync("sid-2", CancellationToken.None); // another session does not wait
        other.Dispose();

        first.Dispose();
        (await second.WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
        sessions.Tracked.Should().Be(0);

        // A waiter that gives up leaves nothing behind either.
        var held = await sessions.EnterAsync("sid-3", CancellationToken.None);
        using (var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(50)))
        {
            await FluentActions.Awaiting(() => sessions.EnterAsync("sid-3", cancel.Token)).Should().ThrowAsync<OperationCanceledException>();
        }

        held.Dispose();
        sessions.Tracked.Should().Be(0);

        // Many sessions over the process's life: none stays once its refresh is done.
        await Parallel.ForAsync(0, 2000, async (i, ct) => (await sessions.EnterAsync("s" + (i % 300), ct)).Dispose());
        sessions.Tracked.Should().Be(0);
    }
}
