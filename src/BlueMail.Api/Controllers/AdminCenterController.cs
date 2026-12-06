using BlueMail.Api.Auth;
using BlueMail.Application.Common;
using BlueMail.Application.Features.AdminCenter;
using BlueMail.Application.Web;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace BlueMail.Api.Controllers;

/// <summary>
/// BlueAdmin's product admin contract 1.0 (BlueAdmin docs/05, docs/00 D42). Reached only with the admin center's tokens
/// (<see cref="AdminCenterScopeGate"/>); texts follow Accept-Language.
/// </summary>
[ApiController]
[Route("blueadmin/v1")]
public sealed class AdminCenterController(ISender mediator) : ControllerBase
{
    [HttpGet("health")]
    [RequirePermission(Permissions.AdminCenterStatus)]
    public async Task<ApiResponse<HealthDto>> Health(CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new GetCenterHealthQuery(AdminCenterContract.Culture(HttpContext)), ct));

    [HttpGet("summary")]
    [RequirePermission(Permissions.AdminCenterStatus)]
    public async Task<ApiResponse<CenterSummaryDto>> Summary(CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new GetCenterSummaryQuery(AdminCenterContract.Culture(HttpContext)), ct));

    [HttpGet("domains/{domain}/records")]
    [RequirePermission(Permissions.AdminCenterView)]
    public async Task<ApiResponse<CenterDnsRecordsDto>> DomainRecords(string domain, [FromQuery] bool check = false, CancellationToken ct = default) =>
        ApiResponses.Ok(await mediator.Send(new GetCenterDomainRecordsQuery(domain, check, AdminCenterContract.Culture(HttpContext)), ct));

    [HttpGet("links")]
    [SelfGuarded("Returns only the pages of BlueMail's console the caller's own permissions open.")]
    public async Task<ApiResponse<CenterLinksDto>> Links(CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new GetCenterLinksQuery(AdminCenterContract.Culture(HttpContext)), ct));
}
