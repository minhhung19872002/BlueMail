using BlueMail.Domain.Identity;
using BlueMail.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.MailAccess;

/// <summary>The one writer of the sign-in history: a success is also the person's last sign-in (Users page of the administration).</summary>
public static class SignInLog
{
    public static async Task AddAsync(BlueMailDbContext db, LoginEvent e, CancellationToken ct)
    {
        db.LoginEvents.Add(e);
        await db.SaveChangesAsync(ct);
        if (e is { Result: LoginResult.Success, UserId: { } user })
        {
            await db.Users.IgnoreQueryFilters().Where(u => u.Id == user).ExecuteUpdateAsync(s => s.SetProperty(u => u.LastLoginAt, e.OccurredAt), ct);
        }
    }
}
