using System.Net;
using BlueMail.Application.Common;
using BlueMail.Application.Web;
using BlueMail.Infrastructure.Persistence;

namespace BlueMail.Api.Auth;

/// <summary>
/// One gate for "BlueID took the mail licence away" (docs/13 3.4): a signed-in person whose own mailbox is locked gets
/// 403 mailbox_locked (web_access_off when an administrator turned the web off for them, P-MAIL-20; tenant_suspended when the organisation is suspended) from every API endpoint and hub, whatever path the request would take to a mailbox. BlueID's own
/// endpoints (events, tenant status) pass. IMAP and SMTP check the same in MailLoginService.
/// </summary>
internal sealed class MailboxLockGate(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext http, ICurrentUser me, BlueMailDbContext db)
    {
        // An administrator without the web still works in the admin center, where it is turned on again.
        if (me.IsAuthenticated && !http.Request.Path.StartsWithSegments("/blueid")
            && await WebAccess.RefusalAsync(db, me.TenantId, me.UserId, http.RequestAborted) is { } refusal
            && (refusal != WebAccess.Off || !http.Request.Path.StartsWithSegments("/blueadmin")))
        {
            await Problems.WriteAsync(http, HttpStatusCode.Forbidden, refusal);
            return;
        }

        // Suspended by BlueMail's own platform administration: BlueID knows nothing of it and goes on signing its people in (BUG-647).
        // The admin center still reads the state of such an organisation under /blueadmin.
        if (me.IsAuthenticated && !http.Request.Path.StartsWithSegments("/blueid") && !http.Request.Path.StartsWithSegments("/blueadmin")
            && await Application.Features.Admin.Tenants.TenantState.IsSuspendedAsync(db, me.TenantId, http.RequestAborted))
        {
            await Problems.WriteAsync(http, HttpStatusCode.Forbidden, "tenant_suspended");
            return;
        }

        await next(http);
    }
}
