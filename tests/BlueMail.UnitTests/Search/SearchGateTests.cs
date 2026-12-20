using BlueMail.MailStore.Search;

namespace BlueMail.UnitTests.Search;

/// <summary>BUG-316: one person's searches run at most two at a time; the others wait, and a cancelled wait gives up its turn.</summary>
public sealed class SearchGateTests
{
    [Fact]
    public async Task A_third_search_of_one_person_waits_for_a_place()
    {
        var person = Guid.NewGuid();
        var a = await SearchGate.EnterAsync(person, default);
        var b = await SearchGate.EnterAsync(person, default);
        var third = SearchGate.EnterAsync(person, default);
        await Task.Delay(200);
        third.IsCompleted.Should().BeFalse("two of this person's searches are running");
        (await SearchGate.EnterAsync(Guid.NewGuid(), default)).Dispose(); // someone else is not held up

        using (var cancelled = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
        {
            var act = () => SearchGate.EnterAsync(person, cancelled.Token);
            await act.Should().ThrowAsync<OperationCanceledException>();
        }

        a.Dispose();
        using (await third.WaitAsync(TimeSpan.FromSeconds(5)))
        {
            SearchGate.HoldersOf(person).Should().Be(2);
        }

        b.Dispose();
        SearchGate.HoldersOf(person).Should().Be(0);
    }
}
