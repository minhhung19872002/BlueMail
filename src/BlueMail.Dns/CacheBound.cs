using System.Collections.Concurrent;

namespace BlueMail.Dns;

/// <summary>
/// Room in a process-wide cache whose keys strangers choose (domains mail goes to): at the bound, expired entries go first,
/// then the oldest tenth (BUG-333).
/// </summary>
public static class CacheBound
{
    public static void MakeRoom<TKey, TValue>(ConcurrentDictionary<TKey, TValue> cache, TKey adding, int max, Func<TValue, bool> expired,
        Func<TValue, DateTimeOffset> age)
        where TKey : notnull
    {
        if (cache.Count < max || cache.ContainsKey(adding))
        {
            return;
        }

        foreach (var (k, v) in cache)
        {
            if (expired(v))
            {
                cache.TryRemove(k, out _);
            }
        }

        if (cache.Count >= max)
        {
            // ToArray: a snapshot under the dictionary's locks; sorting the live one throws when another thread adds an entry meanwhile.
            foreach (var k in cache.ToArray().OrderBy(kv => age(kv.Value)).Take(Math.Max(1, max / 10)).Select(kv => kv.Key).ToList())
            {
                cache.TryRemove(k, out _);
            }
        }
    }
}
