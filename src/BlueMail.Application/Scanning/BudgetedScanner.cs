using BlueMail.Scanner;

namespace BlueMail.Application.Scanning;

/// <summary>
/// The scanner of a process, within a memory budget of its own. Reading a file for content checks holds up to
/// <see cref="ScannerPolicy.MaxInspectBytes"/> and its decoded text (a 30 MB HTML page inside a 2.4 MB zip: 88 MB at once), far
/// more than the share the caller reserved for the message; many such scans at once ran the MX out of memory (BUG-295). A scan
/// that may need more than <see cref="MessageMemory.SmallBytes"/> waits for its share here. The budget is separate from
/// <see cref="MessageMemory"/>, which callers already hold while they scan: one pool taken twice could deadlock.
/// </summary>
public sealed class BudgetedScanner : IFileScanner, IDisposable
{
    private const long Unit = 1024 * 1024;

    private readonly IFileScanner _inner;
    private readonly int _budgetUnits;
    private readonly SemaphoreSlim _units;
    private readonly SemaphoreSlim _turn = new(1, 1);

    public BudgetedScanner(IFileScanner inner, int budgetMb = 0)
    {
        _inner = inner;
        _budgetUnits = budgetMb > 0 ? budgetMb : DefaultBudgetMb;
        _units = new SemaphoreSlim(_budgetUnits, _budgetUnits);
    }

    /// <summary>One scan of the largest kind (three inspected copies) at a time; small ones beside it.</summary>
    public static int DefaultBudgetMb => (int)(3L * ScannerPolicy.Default.MaxInspectBytes / Unit);

    public void Dispose()
    {
        _units.Dispose();
        _turn.Dispose();
    }

    /// <summary>Units held now (tests).</summary>
    public int InUseMb => _budgetUnits - _units.CurrentCount;

    /// <summary>Memory a scan of this file may hold: an archive expands up to the ratio the scanner allows, other files about three copies.</summary>
    public static long Estimate(long length, ReadOnlySpan<byte> head)
    {
        var archive = head.Length >= 2 && ((head[0] == (byte)'P' && head[1] == (byte)'K') || (head[0] == 0x1F && head[1] == 0x8B));
        return archive ? length * ScannerPolicy.Default.MaxCompressionRatio : length * 3;
    }

    public async Task<ScanResult> ScanAsync(Stream content, string? fileName, CancellationToken ct = default)
    {
        await using var spooled = content.CanSeek ? null
            : new FileStream(Path.GetTempFileName(), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        if (spooled is not null)
        {
            await content.CopyToAsync(spooled, ct);
            content = spooled;
        }

        content.Position = 0;
        var head = new byte[4];
        var read = await content.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, ct);
        content.Position = 0;
        var bytes = Estimate(content.Length, head.AsSpan(0, read));
        var wanted = bytes <= MessageMemory.SmallBytes ? 0 : (int)Math.Min(_budgetUnits, bytes / Unit + (bytes % Unit == 0 ? 0 : 1));
        var taken = 0;
        if (wanted > 0)
        {
            // Shares are taken whole and in turn, as in MessageMemory: two large scans never each hold part of the budget.
            await _turn.WaitAsync(ct);
            try
            {
                for (; taken < wanted; taken++)
                {
                    await _units.WaitAsync(ct);
                }
            }
            catch
            {
                if (taken > 0)
                {
                    _units.Release(taken);
                }

                throw;
            }
            finally
            {
                _turn.Release();
            }
        }

        try
        {
            return await _inner.ScanAsync(content, fileName, ct);
        }
        finally
        {
            if (taken > 0)
            {
                _units.Release(taken);
            }
        }
    }
}
