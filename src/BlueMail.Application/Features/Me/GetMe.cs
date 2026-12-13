using BlueMail.Application.Common;
using BlueMail.Infrastructure.Persistence;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.Me;

public sealed record GetMeQuery : IRequest<MeDto>;

public sealed record MeDto(
    Guid Id,
    string Email,
    string DisplayName,
    Guid TenantId,
    string TenantName,
    string Locale,
    string TimeZone,
    string? HourCycle,
    int? WeekStart,
    bool IsPlatformAdmin,
    bool IsTenantAdmin,
    IReadOnlyCollection<string> Permissions,
    string Branding,
    IReadOnlyList<string> Domains,
    bool ExternalSenderBanner = true,
    bool DriveSave = false,
    string? DriveWebUrl = null,
    bool Feedback = true,
    bool LauncherTiles = false);

public sealed class GetMeHandler(BlueMailDbContext db, ICurrentUser me, Admin.Policies.PolicyService policies,
    BlueMail.Infrastructure.Configuration.BmSettings settings) : IRequestHandler<GetMeQuery, MeDto>
{
    public async Task<MeDto> Handle(GetMeQuery request, CancellationToken ct)
    {
        var row = await db.Users.AsNoTracking()
            .Where(u => u.Id == me.UserId)
            .Select(u => new
            {
                u.Id, u.PrimaryEmail, u.DisplayName, u.TenantId, u.Locale, u.TimeZone, u.HourCycle, u.WeekStart,
                u.IsPlatformAdmin, u.IsTenantAdmin,
                Tenant = db.Tenants.Where(t => t.Id == u.TenantId).Select(t => new { t.Name, t.DefaultLocale, t.DefaultTimeZone, t.Branding }).First(),
            })
            .FirstOrDefaultAsync(ct) ?? throw AppException.NotFound();

        // The tenant's own domains: the web tells "external sender" and look-alike domains from them (PROMPT 6.3).
        var domains = await db.Domains.AsNoTracking().Where(d => d.TenantId == row.TenantId).OrderBy(d => d.Domain).Select(d => d.Domain).ToListAsync(ct);

        // Locale/time zone: user setting -> tenant default (PROMPT 0.2).
        return new MeDto(row.Id, row.PrimaryEmail, row.DisplayName, row.TenantId, row.Tenant.Name,
            row.Locale ?? row.Tenant.DefaultLocale, row.TimeZone ?? row.Tenant.DefaultTimeZone, row.HourCycle, row.WeekStart,
            row.IsPlatformAdmin, row.IsTenantAdmin,
            me.Permissions.OrderBy(p => p, StringComparer.Ordinal).ToList(), row.Tenant.Branding, domains,
            await policies.BoolAsync(row.TenantId, await policies.OrgUnitOfAsync(row.Id, ct), Admin.Policies.PolicyKeys.ExternalSenderBanner, ct),
            settings.DriveApiUrl is not null && settings.DriveResource is not null,
            settings.DriveApiUrl is not null && settings.DriveResource is not null ? settings.DriveWebUrl : null,
            await FeedbackAreas.AllowedAsync(policies, row.TenantId, row.Id, ct),
            settings.AdminCenterUrl is not null && settings.AdminCenterResource is not null);
    }
}
