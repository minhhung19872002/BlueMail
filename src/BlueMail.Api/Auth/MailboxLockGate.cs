using System.Net;
using BlueMail.Application.Common;
using BlueMail.Application.Web;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Api.Auth;

/// <summary>
/// One gate for "BlueID took the mail licence away" (docs/13 3.4): a signed-in person whose own mailbox is locked gets
/// 403 mailbox_locked from every API endpoint and hub, whatever path the request would take to a mailbox. BlueID's own
/// endpoints (events, tenant status) pass. IMAP and SMTP check the same in MailLoginService.
/// </summary>
internal sealed class MailboxLockGate(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext http, ICurrentUser me, BlueMailDbContext db)
    {
        if (me.IsAuthenticated && !http.Request.Path.StartsWithSegments("/blueid")
            && await db.Mailboxes.IgnoreQueryFilters().AnyAsync(m => m.TenantId == me.TenantId && m.OwnerId == me.UserId
                && m.OwnerKind == MailboxOwnerKind.User && m.LockedAt != null && m.DeletedAt == null, http.RequestAborted))
        {
            await Problems.WriteAsync(http, HttpStatusCode.Forbidden, "mailbox_locked");
            return;
        }

        await next(http);
    }
}
