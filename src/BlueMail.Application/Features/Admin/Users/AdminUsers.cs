using System.Text.Json;
using BlueMail.Application.Common;
using BlueMail.Domain.Audit;
using BlueMail.Domain.Identity;
using BlueMail.Infrastructure.Audit;
using BlueMail.Infrastructure.Persistence;
using BlueMail.Infrastructure.Security;
using FluentValidation;
using MediatR;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.Admin.Users;

public sealed record UserDto(
    Guid Id,
    string Email,
    string DisplayName,
    UserStatus Status,
    bool IsTenantAdmin,
    long QuotaBytes,
    DateTimeOffset? LastLoginAt,
    DateTimeOffset CreatedAt);

// ---------------- list ----------------

public sealed record ListUsersQuery(string? Search, int Page = 1, int PageSize = 50) : IRequest<Paged<UserDto>>;

public sealed class ListUsersHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<ListUsersQuery, Paged<UserDto>>
{
    public async Task<Paged<UserDto>> Handle(ListUsersQuery q, CancellationToken ct)
    {
        me.Require(Permissions.AdminUsersView);
        var (page, size) = Paging.Clamp(q.Page, q.PageSize);
        var query = db.Users.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(q.Search))
        {
            var s = Common.LikePattern.Contains(q.Search.Trim().ToLowerInvariant());
            query = query.Where(u => EF.Functions.ILike(u.PrimaryEmail, s, Common.LikePattern.Escape) || EF.Functions.ILike(EF.Functions.Unaccent(u.DisplayName), EF.Functions.Unaccent(s), Common.LikePattern.Escape));
        }

        // Count and page run on the same filtered set; order ends with the unique id (PROMPT 14.7).
        var total = await query.CountAsync(ct);
        var items = await query.OrderBy(u => EF.Functions.Collate(u.DisplayName, NameOrder.Collation)).ThenBy(u => u.Id)
            .Skip((page - 1) * size).Take(size)
            .Select(u => new UserDto(u.Id, u.PrimaryEmail, u.DisplayName, u.Status, u.IsTenantAdmin,
                db.Mailboxes.Where(m => m.OwnerId == u.Id && m.OwnerKind == Domain.Mail.MailboxOwnerKind.User && m.DeletedAt == null).Select(m => m.QuotaBytes).FirstOrDefault(),
                u.LastLoginAt, u.CreatedAt))
            .ToListAsync(ct);
        return new Paged<UserDto>(items, total, page, size);
    }
}

// ---------------- create ----------------

// ---------------- suspend / reactivate ----------------

