using BlueMail.Domain.Tenants;
using BlueMail.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.Admin.Tenants;

/// <summary>
/// A suspended tenant serves nothing to anyone (PROMPT 7.1: sign-in blocked, sending stopped), links that carry their own
/// credential included: published calendars, large file links, confidential messages (BUG-245). A trial tenant works as an active one.
/// Data exports stay downloadable: leaving the service is when a suspended tenant needs them.
/// </summary>
public static class TenantState
{
    public static Task<bool> IsSuspendedAsync(BlueMailDbContext db, Guid tenantId, CancellationToken ct) =>
        db.Tenants.IgnoreQueryFilters().AnyAsync(t => t.Id == tenantId && t.Status == TenantStatus.Suspended, ct);
}
