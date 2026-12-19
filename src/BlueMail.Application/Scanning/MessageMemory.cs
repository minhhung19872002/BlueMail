namespace BlueMail.Application.Scanning;

/// <summary>
/// The memory a mail process gives whole messages at once (MX, submission, IMAP APPEND each hold a message, or copies of it, in
/// memory while they take it in). Small messages pass; a large one reserves its share and waits while others hold the budget, so
/// that many large messages at once (twenty connections of one sender, a MULTIAPPEND) wait instead of running the container out of
/// memory, which ends every session of the process (BUG-271, BUG-272). A share is at most the whole budget: one message always goes.
/// </summary>
public static class MessageMemory
{
    /// <summary>Messages up to this size need no share.</summary>
    public const long SmallBytes = 1024 * 1024;

    private const long Unit = 1024 * 1024;

    private static readonly object Sync = new();
    private static SemaphoreSlim _units = new(128, 128);
    private static int _budgetUnits = 128;

    // Shares are taken whole and in turn: two large messages never each hold part of the budget waiting for the rest.
    private static readonly SemaphoreSlim Turn = new(1, 1);

    /// <summary>The budget in MB (BM_MESSAGE_MEMORY_MB). Set once at start.</summary>
    public static int BudgetMb
    {
        get => _budgetUnits;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            lock (Sync)
            {
                _budgetUnits = value;
                _units = new SemaphoreSlim(value, value);
            }
        }
    }

    /// <summary>Units held now (tests).</summary>
    public static int InUseMb
    {
        get
        {
            lock (Sync)
            {
                return _budgetUnits - _units.CurrentCount;
            }
        }
    }

    /// <summary>Reserves memory for <paramref name="bytes"/> (the message size times the copies the caller holds); dispose to give it back.</summary>
    public static async Task<IDisposable> ReserveAsync(long bytes, CancellationToken ct)
    {
        if (bytes <= SmallBytes)
        {
            return Nothing.Instance;
        }

        SemaphoreSlim units;
        int wanted;
        lock (Sync)
        {
            units = _units;
            wanted = (int)Math.Min(_budgetUnits, bytes / Unit + (bytes % Unit == 0 ? 0 : 1));
        }

        var taken = 0;
        await Turn.WaitAsync(ct);
        try
        {
            for (; taken < wanted; taken++)
            {
                await units.WaitAsync(ct);
            }
        }
        catch
        {
            if (taken > 0)
            {
                units.Release(taken);
            }

            throw;
        }
        finally
        {
            Turn.Release();
        }

        return new Share(units, wanted);
    }

    private sealed class Share(SemaphoreSlim units, int count) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
            {
                units.Release(count);
            }
        }
    }

    private sealed class Nothing : IDisposable
    {
        public static readonly Nothing Instance = new();

        public void Dispose()
        {
        }
    }
}
