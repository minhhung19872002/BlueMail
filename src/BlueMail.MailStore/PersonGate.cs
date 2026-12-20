namespace BlueMail.MailStore;

/// <summary>
/// Places per person for heavy work in one process: a person's calls beyond <see cref="PerPerson"/> wait for one of their own
/// places (cancelling the wait gives up the turn); other people are not held up. Persons without work hold no memory.
/// </summary>
public sealed class PersonGate(int perPerson)
{
    public int PerPerson { get; } = perPerson;

    private sealed class Slot(int places) : IDisposable
    {
        public readonly SemaphoreSlim Places = new(places);
        public int Holders;

        public void Dispose() => Places.Dispose();
    }

    private readonly Dictionary<Guid, Slot> _slots = [];

    /// <summary>Calls of <paramref name="person"/> waiting or running (tests).</summary>
    public int HoldersOf(Guid person)
    {
        lock (_slots)
        {
            return _slots.TryGetValue(person, out var s) ? s.Holders : 0;
        }
    }

    public async Task<IDisposable> EnterAsync(Guid person, CancellationToken ct)
    {
        Slot slot;
        lock (_slots)
        {
            if (!_slots.TryGetValue(person, out slot!))
            {
                _slots[person] = slot = new Slot(PerPerson);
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

        return new Lease(this, person, slot);
    }

    private void Leave(Guid person, Slot slot, bool release)
    {
        if (release)
        {
            slot.Places.Release();
        }

        lock (_slots)
        {
            if (--slot.Holders == 0)
            {
                _slots.Remove(person);
                slot.Dispose();
            }
        }
    }

    private sealed class Lease(PersonGate gate, Guid person, Slot slot) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
            {
                gate.Leave(person, slot, release: true);
            }
        }
    }
}
