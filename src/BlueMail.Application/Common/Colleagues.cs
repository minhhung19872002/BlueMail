using BlueMail.Domain.Identity;
using BlueMail.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Common;

/// <summary>Whom a person means by a colleague's address when they give them something in BlueMail (a task, a calendar, contacts).</summary>
public static class Colleagues
{
    /// <summary>
    /// The person of the caller's organisation with this address, primary or alias. Another organisation's address looks like an unknown
    /// one (the tenant query filter). With <paramref name="toUse"/> it must be someone who can open BlueMail: a task given to a person
    /// without a mailbox here was never seen by anybody (BUG-745).
    /// </summary>
    public static async Task<Guid> FindAsync(BlueMailDbContext db, string address, bool toUse, CancellationToken ct)
    {
        var email = address.Trim().ToLowerInvariant();
        var found = await db.Users.AsNoTracking()
            .Where(u => u.DeletedAt == null && (u.PrimaryEmail == email || db.UserAliases.Any(a => a.UserId == u.Id && a.Email == email && a.DeletedAt == null)))
            .OrderBy(u => u.PrimaryEmail != email)
            .Select(u => new { u.Id, Uses = u.Status == UserStatus.Active && db.Mailboxes.Any(m => m.OwnerId == u.Id && m.DeletedAt == null && m.LockedAt == null) })
            .FirstOrDefaultAsync(ct) ?? throw AppException.NotFound("user_not_found");
        return found.Uses || !toUse ? found.Id : throw AppException.BadRequest("colleague_without_mailbox");
    }
}
