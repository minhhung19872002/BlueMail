namespace BlueMail.Imap;

/// <summary>
/// Messages the selected folders of this process hold in memory at once: a SELECT keeps every message of the folder (about 120
/// bytes each, more while it is compared after a change), so one person with a folder of 100 000 messages, selected in 30
/// connections from one address, filled the 384 MiB container and ended every session (BUG-308). A SELECT takes its share
/// before the rows are read; past the whole budget or a person's part of it, it is refused with [LIMIT] (RFC 5530).
/// </summary>
public sealed class SelectedRows(long maxRows, long maxRowsPerUser)
{
    /// <summary>Process default: 1.5 million rows (about 180 MB), a third of them for one person.</summary>
    public static SelectedRows Default { get; } = new(1_500_000, 500_000);

    private readonly object _sync = new();
    private readonly Dictionary<Guid, long> _perUser = [];
    private long _total;

    public long MaxRows => maxRows;
    public long MaxRowsPerUser => maxRowsPerUser;

    /// <summary>Rows held now (tests).</summary>
    public long Total
    {
        get
        {
            lock (_sync)
            {
                return _total;
            }
        }
    }

    /// <summary>A share of <paramref name="rows"/> rows for <paramref name="userId"/>; null when it does not fit. Dispose to give it back.</summary>
    public IDisposable? TryTake(Guid userId, long rows)
    {
        rows = Math.Max(0, rows);
        lock (_sync)
        {
            var mine = _perUser.GetValueOrDefault(userId);
            if (rows > 0 && (_total + rows > maxRows || mine + rows > maxRowsPerUser))
            {
                return null;
            }

            _total += rows;
            _perUser[userId] = mine + rows;
        }

        return new Share(this, userId, rows);
    }

    private void Release(Guid userId, long rows)
    {
        lock (_sync)
        {
            _total -= rows;
            var left = _perUser.GetValueOrDefault(userId) - rows;
            if (left <= 0)
            {
                _perUser.Remove(userId);
            }
            else
            {
                _perUser[userId] = left;
            }
        }
    }

    private sealed class Share(SelectedRows owner, Guid userId, long rows) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Release(userId, rows);
            }
        }
    }
}
