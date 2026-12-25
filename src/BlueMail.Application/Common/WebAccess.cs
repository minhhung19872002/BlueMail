using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Common;

/// <summary>Whether a signed-in person may use BlueMail on the web: asked by the API's gate and by the hub's connections.</summary>
public static class WebAccess
{
    public const string Locked = "mailbox_locked";
    public const string Off = "web_access_off";

    /// <summary>The error code that refuses them: their mail licence is gone (docs/13 3.4), or an administrator turned the web off for them (P-MAIL-20).</summary>
    public static async Task<string?> RefusalAsync(BlueMailDbContext db, Guid tenantId, Guid userId, CancellationToken ct)
    {
        var box = await db.Mailboxes.IgnoreQueryFilters().AsNoTracking()
            .Where(m => m.TenantId == tenantId && m.OwnerId == userId && m.OwnerKind == MailboxOwnerKind.User && m.DeletedAt == null && (m.LockedAt != null || !m.WebEnabled))
            .Select(m => new { Locked = m.LockedAt != null }).FirstOrDefaultAsync(ct);
        return box is null ? null : box.Locked ? Locked : Off;
    }
}
