using BlueMail.Application.Common;
using BlueMail.Application.Features.AdminCenter;
using BlueMail.Infrastructure.Net;
using BlueMail.Infrastructure.Persistence;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.Me;

public sealed record GetBrandLogoQuery : IRequest<FetchedImage>;

/// <summary>The logo of the caller's organisation (<see cref="TenantBranding.LogoUrl"/>); 404 when there is none or it cannot be fetched.</summary>
public sealed class GetBrandLogoHandler(BlueMailDbContext db, ICurrentUser me, SafeHttpFetcher fetcher) : IRequestHandler<GetBrandLogoQuery, FetchedImage>
{
    public async Task<FetchedImage> Handle(GetBrandLogoQuery q, CancellationToken ct)
    {
        var branding = await db.Tenants.Where(t => t.Id == me.TenantId).Select(t => t.Branding).FirstAsync(ct);
        var url = TenantBranding.Read(branding, TenantBranding.LogoUrl);
        if (url is null || !TenantBranding.IsLogoUrl(url))
        {
            throw AppException.NotFound("logo_not_found");
        }

        try
        {
            return await fetcher.FetchAsync(url, ct);
        }
        catch (FetchException)
        {
            throw AppException.NotFound("logo_not_found");
        }
    }
}
