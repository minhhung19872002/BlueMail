using BlueMail.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace BlueMail.Application.Common;

/// <summary>
/// A transaction holding a lock of one person's rows of one kind, for the bounds that count those rows before adding one: requests
/// at once all counted the same rows and each added one, past the bound (BUG-306, BUG-307). Commit it after the row is saved.
/// </summary>
public static class PersonLock
{
    public static async Task<IDbContextTransaction> BeginAsync(BlueMailDbContext db, string kind, Guid userId, CancellationToken ct)
    {
        var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtextextended({0}, 0))", [kind + ":" + userId.ToString("N")], ct);
            return tx;
        }
        catch
        {
            await tx.DisposeAsync();
            throw;
        }
    }
}
