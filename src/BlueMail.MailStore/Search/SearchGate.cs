namespace BlueMail.MailStore.Search;

/// <summary>
/// Searches of one person that run in the database at once, and how long one may run. Text conditions are LIKE scans over
/// the whole mailbox (to:/cc: conditions unpack every address list): 250 of them in one query ran for minutes on a mailbox of
/// 6000 messages, and the API's 600 requests a minute let one person keep the shared database busy for everyone (BUG-316).
/// A search waits for one of its person's places; it is stopped after <see cref="Timeout"/> and answered "search_too_slow".
/// </summary>
public static class SearchGate
{
    public const int PerPerson = 2;

    public static TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(15);

    private sealed class Slot : IDisposable
    {
        public readonly SemaphoreSlim Places = new(PerPerson);
        public int Holders;

        public void Dispose() => Places.Dispose();
    }

    private static readonly Dictionary<Guid, Slot> Slots = [];

    /// <summary>Searches of <paramref name="person"/> waiting or running (tests).</summary>
    public static int HoldersOf(Guid person)
    {
        lock (Slots)
        {
            return Slots.TryGetValue(person, out var s) ? s.Holders : 0;
        }
    }

    public static async Task<IDisposable> EnterAsync(Guid person, CancellationToken ct)
    {
        Slot slot;
        lock (Slots)
        {
            if (!Slots.TryGetValue(person, out slot!))
            {
                Slots[person] = slot = new Slot();
            }

            slot.Holders++;
        }

        try
        {
            await slot.Places.WaitAsync(ct);
        }
        catch
        {
            Leave(person, slot, release: false);
            throw;
        }

        return new Lease(person, slot);
    }

    private static void Leave(Guid person, Slot slot, bool release)
    {
        if (release)
        {
            slot.Places.Release();
        }

        lock (Slots)
        {
            if (--slot.Holders == 0)
            {
                Slots.Remove(person);
                slot.Dispose();
            }
        }
    }

    private sealed class Lease(Guid person, Slot slot) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
            {
                Leave(person, slot, release: true);
            }
        }
    }

    /// <summary>True for the database command time limit (Npgsql cancels the statement on the server).</summary>
    public static bool IsTimeout(Exception e) => e is Npgsql.NpgsqlException { InnerException: TimeoutException };
}

/// <summary>A search stopped at <see cref="SearchGate.Timeout"/>.</summary>
public sealed class SearchTooSlowException(Exception inner) : Exception("The search took too long.", inner);
