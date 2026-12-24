using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.Mail;

/// <summary>
/// Who a mailbox is when the system writes for it (an unsubscribe mail, a read receipt): its owner for a personal mailbox, the
/// shared mailbox itself for a shared one. A member's own address never answers for a shared mailbox: that tells a stranger
/// who reads it (BUG-205).
/// </summary>
public static class MailboxIdentity
{
    public sealed record Identity(string Name, string Email, bool Shared);

    public static async Task<Identity> OfAsync(BlueMailDbContext db, MailboxAccess access, CancellationToken ct)
    {
        var box = await db.Mailboxes.IgnoreQueryFilters().AsNoTracking().Where(b => b.TenantId == access.TenantId && b.Id == access.MailboxId)
            .Select(b => new { b.OwnerId, b.OwnerKind }).FirstAsync(ct);
        if (box.OwnerKind == MailboxOwnerKind.User)
        {
            var user = await db.Users.IgnoreQueryFilters().AsNoTracking().Where(u => u.TenantId == access.TenantId && u.Id == box.OwnerId)
                .Select(u => new { u.DisplayName, u.PrimaryEmail }).FirstAsync(ct);
            return new Identity(user.DisplayName, user.PrimaryEmail, false);
        }

        var shared = await db.SharedMailboxes.IgnoreQueryFilters().AsNoTracking().Where(s => s.TenantId == access.TenantId && s.Id == box.OwnerId)
            .Select(s => new { s.Name, s.Email }).FirstAsync(ct);
        return new Identity(shared.Name, shared.Email, true);
    }

    /// <summary>
    /// The addresses this mailbox writes as: a shared mailbox's own, or every address its owner may send from. Mail with another
    /// From that a mail program puts in (IMAP APPEND) proves nothing about its sender (BUG-269).
    /// </summary>
    public static async Task<IReadOnlySet<string>> OwnAddressesAsync(BlueMailDbContext db, MailboxAccess access, CancellationToken ct)
    {
        var identity = await OfAsync(db, access, ct);
        return identity.Shared
            ? new HashSet<string>([identity.Email], StringComparer.OrdinalIgnoreCase)
            : (await new Sending.SenderPolicy(db).OptionsAsync(access, ct)).Select(o => o.Address).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>A person's main address and aliases.</summary>
    public static async Task<IReadOnlySet<string>> PersonalAddressesAsync(BlueMailDbContext db, Domain.Identity.User user, CancellationToken ct) =>
        (await db.UserAliases.IgnoreQueryFilters().AsNoTracking().Where(a => a.TenantId == user.TenantId && a.UserId == user.Id && a.DeletedAt == null)
            .Select(a => a.Email).ToListAsync(ct)).Append(user.PrimaryEmail).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The addresses that mean the reader: their main address and aliases, and the open shared mailbox's (first when one is open). Not those of
    /// the other shared mailboxes they may send as: a colleague writes from there too, and is not the reader (BUG-685..687).
    /// </summary>
    public static async Task<IReadOnlyList<string>> SelfAddressesAsync(BlueMailDbContext db, MailboxAccess access, CancellationToken ct)
    {
        var identity = await OfAsync(db, access, ct);
        return [.. (await new Sending.SenderPolicy(db).OptionsAsync(access, ct))
            .Where(o => o.Kind is "primary" or "alias" || o.Address.Equals(identity.Email, StringComparison.OrdinalIgnoreCase)).Select(o => o.Address)];
    }
}
