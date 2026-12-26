using System.Collections.Concurrent;
using System.Diagnostics;
using BlueMail.Dns;

namespace BlueMail.UnitTests.Dns;

public class CacheBoundTests
{
    /// <summary>
    /// Sorting the live dictionary copies it into an array made for the number of entries a moment before: when another message added
    /// one in between, making room threw and the delivery or lookup that only wanted to remember its answer failed.
    /// </summary>
    [Fact]
    public async Task Making_room_while_others_add_entries_never_throws()
    {
        var cache = new ConcurrentDictionary<int, DateTimeOffset>(Enumerable.Range(0, 1000).Select(i => KeyValuePair.Create(i, DateTimeOffset.UnixEpoch.AddSeconds(i))));
        var next = 1000;
        using var stop = new CancellationTokenSource();
        var others = Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                var k = Interlocked.Increment(ref next);
                cache[k] = DateTimeOffset.UnixEpoch.AddSeconds(k);
                cache.TryRemove(k - 3000, out DateTimeOffset _);
            }
        })).ToArray();
        try
        {
            var act = () =>
            {
                for (var clock = Stopwatch.StartNew(); clock.ElapsedMilliseconds < 2000;)
                {
                    CacheBound.MakeRoom(cache, -1, 1000, _ => false, v => v);
                }
            };
            act.Should().NotThrow();
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(others);
        }
    }
}
