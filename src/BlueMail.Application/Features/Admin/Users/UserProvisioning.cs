using BlueMail.Application.Common;
using BlueMail.Domain.Common;
using BlueMail.Domain.Identity;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BlueMail.Application.Features.Admin.Users;

public sealed record NewUser(
    Guid TenantId,
    string Email,
    string DisplayName,
    bool IsTenantAdmin = false,
    bool IsPlatformAdmin = false,
    long? QuotaBytes = null,
    string? Locale = null,
    string? TimeZone = null);

/// <summary>
/// Creates a person with a mailbox directly in BlueMail's copy: the sample data of the tests only (until docs/13 B6). People of
/// real tenants come from BlueID (BlueIdDirectoryMirror); nobody here has a password.
/// </summary>
public sealed class UserProvisioning(BlueMailDbContext db, IMailStore store)
{
    public async Task<User> CreateAsync(NewUser n, CancellationToken ct)
    {
        if (!EmailAddress.TryParse(n.Email, out var address))
        {
            throw new ValidationFailedException([new FieldError("email", ValidationCodes.InvalidEmail)]);
        }

        var email = address.Value;
        var tenant = await db.Tenants.IgnoreQueryFilters().FirstOrDefaultAsync(t => t.Id == n.TenantId && t.DeletedAt == null, ct)
                     ?? throw AppException.NotFound("tenant_not_found");
        var domainOwned = await db.Domains.IgnoreQueryFilters()
            .AnyAsync(d => d.TenantId == n.TenantId && d.Domain == email.Domain && d.DeletedAt == null, ct);
        if (!domainOwned)
        {
            throw AppException.BadRequest("domain_not_in_tenant", new Dictionary<string, object?> { ["domain"] = email.DisplayDomain });
        }

        if (tenant.UserLimit > 0)
        {
            var count = await db.Users.IgnoreQueryFilters().CountAsync(u => u.TenantId == n.TenantId && u.DeletedAt == null, ct);
            if (count >= tenant.UserLimit)
            {
                throw AppException.Conflict("user_limit_reached", new Dictionary<string, object?> { ["limit"] = tenant.UserLimit });
            }
        }

        if (n.IsPlatformAdmin && tenant.Kind != Domain.Tenants.TenantKind.Platform)
        {
            throw AppException.BadRequest("platform_admin_outside_platform_tenant");
        }

        var taken = await db.UserAliases.IgnoreQueryFilters().AnyAsync(a => a.Email == email.Value && a.DeletedAt == null, ct)
                    || await db.Groups.IgnoreQueryFilters().AnyAsync(g => g.Email == email.Value && g.DeletedAt == null, ct)
                    || await db.SharedMailboxes.IgnoreQueryFilters().AnyAsync(s => s.Email == email.Value && s.DeletedAt == null, ct);
        if (taken)
        {
            throw AppException.Conflict("email_taken");
        }

        var user = new User
        {
            Id = Guid.NewGuid(),
            TenantId = n.TenantId,
            PrimaryEmail = email.Value,
            SecurityStamp = Guid.NewGuid().ToString("N"),
            DisplayName = n.DisplayName.Trim().Normalize(System.Text.NormalizationForm.FormC),
            IsTenantAdmin = n.IsTenantAdmin,
            IsPlatformAdmin = n.IsPlatformAdmin,
            Locale = n.Locale,
            TimeZone = n.TimeZone,
        };

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            db.Users.Add(user);
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // The unique index on primary_email is the real guard against two concurrent creations.
            throw AppException.Conflict("email_taken");
        }

        var mailbox = await store.ProvisionMailboxAsync(n.TenantId, user.Id, MailboxOwnerKind.User, ct);
        if (n.QuotaBytes is { } quota)
        {
            await db.Mailboxes.Where(m => m.Id == mailbox).ExecuteUpdateAsync(m => m.SetProperty(x => x.QuotaBytes, quota), ct);
        }

        await tx.CommitAsync(ct);
        return user;
    }
}
