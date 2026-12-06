using System.Security.Cryptography;
using System.Text.Json;
using BlueMail.Application.Common;
using BlueMail.Application.Features.Contacts;
using BlueMail.Domain.Audit;
using BlueMail.Domain.Identity;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Audit;
using BlueMail.Infrastructure.Persistence;
using BlueMail.Infrastructure.Security;
using BlueMail.MailStore;
using BlueMail.Mime;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using DomainEmail = BlueMail.Domain.Common.EmailAddress;

namespace BlueMail.Application.Features.Admin.Users;

public sealed record LoginDto(string Protocol, string Result, string? Reason, string? Ip, DateTimeOffset At);

public sealed record UserDetailDto(Guid Id, string Email, string DisplayName, string Status, bool IsTenantAdmin, long QuotaBytes, long UsedBytes,
    Guid? OrgUnitId, bool ImapEnabled, IReadOnlyList<string> Aliases, IReadOnlyList<LoginDto> RecentLogins, DateTimeOffset? LastLoginAt,
    bool HasMailbox = true);

public sealed record GetUserQuery(Guid Id) : IRequest<UserDetailDto>;

public sealed class GetUserHandler(BlueMailDbContext db) : IRequestHandler<GetUserQuery, UserDetailDto>
{
    public async Task<UserDetailDto> Handle(GetUserQuery q, CancellationToken ct)
    {
        var u = await db.Users.AsNoTracking().FirstOrDefaultAsync(x => x.Id == q.Id, ct) ?? throw AppException.NotFound("user_not_found");
        var aliases = await db.UserAliases.AsNoTracking().Where(a => a.UserId == u.Id).OrderBy(a => a.Email).Select(a => a.Email).ToListAsync(ct);
        var box = await db.Mailboxes.AsNoTracking().Where(m => m.OwnerId == u.Id && m.DeletedAt == null)
            .Select(m => new { m.Id, m.QuotaBytes, m.ImapEnabled }).FirstOrDefaultAsync(ct);
        var mailbox = box?.Id;
        var used = mailbox is null ? 0 : await db.Messages.AsNoTracking().Where(m => m.MailboxId == mailbox && m.ExpungedAt == null && m.DeletedAt == null).SumAsync(m => (long?)m.Size, ct) ?? 0;
        // Recent sign-ins by protocol (PROMPT 7.3): web now, IMAP/SMTP from Phase 11 on, all in the same table.
        var logins = await db.LoginEvents.AsNoTracking().Where(e => e.UserId == u.Id).OrderByDescending(e => e.OccurredAt).Take(20)
            .Select(e => new LoginDto(e.Protocol.ToString().ToUpper(), e.Result.ToString().ToUpper(), e.Reason, e.Ip, e.OccurredAt)).ToListAsync(ct);
        return new UserDetailDto(u.Id, u.PrimaryEmail, u.DisplayName, EnumNames.ToUpperSnake(u.Status.ToString()), u.IsTenantAdmin,
            box?.QuotaBytes ?? Domain.Mail.Mailbox.DefaultQuotaBytes, used, u.OrgUnitId, box?.ImapEnabled ?? true, aliases, logins, u.LastLoginAt,
            box is not null);
    }
}

public sealed record UpdateUserCommand(Guid Id, string DisplayName, bool IsTenantAdmin, long QuotaBytes, Guid? OrgUnitId, bool ImapEnabled) : IRequest<Unit>;

public sealed class UpdateUserValidator : AbstractValidator<UpdateUserCommand>
{
    public UpdateUserValidator()
    {
        RuleFor(x => x.DisplayName).NotEmpty().MaximumLength(200).WithErrorCode(ValidationCodes.TooLong);
        RuleFor(x => x.QuotaBytes).GreaterThan(0).WithErrorCode(ValidationCodes.InvalidFormat);
    }
}

public sealed class UpdateUserHandler(BlueMailDbContext db, ICurrentUser me, AuditWriter audit, ISessionValidator sessions, BlueMail.MailStore.PgMailStore store)
    : IRequestHandler<UpdateUserCommand, Unit>
{
    public async Task<Unit> Handle(UpdateUserCommand c, CancellationToken ct)
    {
        var u = await db.Users.FirstOrDefaultAsync(x => x.Id == c.Id, ct) ?? throw AppException.NotFound("user_not_found");
        if (c.Id == me.UserId && !c.IsTenantAdmin && u.IsTenantAdmin)
        {
            throw AppException.BadRequest("cannot_change_own_status"); // an admin cannot lock themselves out
        }

        if (c.DisplayName.Trim() != u.DisplayName || c.OrgUnitId != u.OrgUnitId)
        {
            throw AppException.Conflict("managed_by_blueid"); // the directory sync brings them from BlueID (docs/13)
        }

        // Quota and IMAP are the mailbox's (docs/00 D38); someone without a mailbox here has none to set.
        var box = await db.Mailboxes.FirstOrDefaultAsync(m => m.OwnerId == u.Id && m.OwnerKind == Domain.Mail.MailboxOwnerKind.User && m.DeletedAt == null, ct);
        if (box is null && (c.QuotaBytes != Domain.Mail.Mailbox.DefaultQuotaBytes || !c.ImapEnabled))
        {
            throw AppException.Conflict("mailbox_not_found");
        }

        var old = JsonSerializer.Serialize(new { u.DisplayName, u.IsTenantAdmin, box?.QuotaBytes, u.OrgUnitId, box?.ImapEnabled });
        u.DisplayName = c.DisplayName.Trim();
        u.IsTenantAdmin = c.IsTenantAdmin;
        u.OrgUnitId = c.OrgUnitId;
        if (box is not null)
        {
            box.QuotaBytes = c.QuotaBytes;
            box.ImapEnabled = c.ImapEnabled;
        }

        var unitChanged = db.Entry(u).Property(x => x.OrgUnitId).IsModified;
        await db.SaveChangesAsync(ct);
        if (unitChanged)
        {
            // Org-unit legal holds follow the user (docs/00 D22).
            var boxes = await db.Mailboxes.Where(m => m.OwnerId == u.Id && m.DeletedAt == null).Select(m => m.Id).ToListAsync(ct);
            await store.RecomputeHoldCountsAsync(u.TenantId, boxes, ct);
        }

        await sessions.InvalidateUserAsync(u.Id); // admin rights live in the cached session state
        await audit.WriteAsync(new AuditEntry("user.update", AuditResult.Success, me.TenantId, me.UserId, me.Email, me.Ip, me.UserAgent, "user", u.Id.ToString(), old,
            JsonSerializer.Serialize(c)), ct);
        return Unit.Value;
    }
}

/// <summary>Address checks shared by users, aliases, groups and shared mailboxes: on a domain of the tenant and free everywhere.</summary>
public static class AddressRules
{
    public static async Task<string> FreeOwnedAddressAsync(BlueMailDbContext db, Guid tenant, string raw, CancellationToken ct)
    {
        if (!DomainEmail.TryParse(raw.Trim(), out var parsed))
        {
            throw new ValidationFailedException([new FieldError("email", ValidationCodes.InvalidEmail)]);
        }

        var email = parsed.Value;
        if (!await db.Domains.IgnoreQueryFilters().AnyAsync(d => d.TenantId == tenant && d.Domain == email.Domain && d.DeletedAt == null, ct))
        {
            throw AppException.BadRequest("domain_not_in_tenant", new Dictionary<string, object?> { ["domain"] = email.DisplayDomain });
        }

        var taken = await db.Users.IgnoreQueryFilters().AnyAsync(u => u.PrimaryEmail == email.Value && u.DeletedAt == null, ct)
                    || await db.UserAliases.IgnoreQueryFilters().AnyAsync(a => a.Email == email.Value && a.DeletedAt == null, ct)
                    || await db.Groups.IgnoreQueryFilters().AnyAsync(g => g.Email == email.Value && g.DeletedAt == null, ct)
                    || await db.SharedMailboxes.IgnoreQueryFilters().AnyAsync(s => s.Email == email.Value && s.DeletedAt == null, ct)
                    || await db.Rooms.IgnoreQueryFilters().AnyAsync(r => r.Email == email.Value && r.DeletedAt == null, ct);
        return taken ? throw AppException.Conflict("email_taken") : email.Value;
    }
}

// ---------- CSV import ----------

public sealed record ImportRowError(int Row, string Field, string Code);

public sealed record GeneratedPassword(string Email, string Password);


/// <summary>The BlueMail id of a person named by their BlueID sub (the admin center's links name people by sub, docs/15 P-MAIL-10).</summary>
public sealed record FindUserBySubQuery(string Sub) : IRequest<Guid>;

public sealed class FindUserBySubHandler(BlueMailDbContext db) : IRequestHandler<FindUserBySubQuery, Guid>
{
    public async Task<Guid> Handle(FindUserBySubQuery q, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(q.Sub) || q.Sub.Length > 200)
        {
            throw AppException.NotFound("user_not_found");
        }

        var id = BlueMail.Infrastructure.Configuration.BlueIdKeys.Of(q.Sub);
        return await db.Users.AnyAsync(u => u.Id == id && u.DeletedAt == null, ct) ? id : throw AppException.NotFound("user_not_found");
    }
}
