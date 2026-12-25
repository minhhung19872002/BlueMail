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

    [HttpGet("users/{sub}/card")]
    [RequirePermission(Permissions.AdminCenterView)]
    public async Task<ApiResponse<CenterCardDto>> Card(string sub, [FromServices] ICurrentUser me, CancellationToken ct)
    {
        var canEdit = me.Permissions.Contains(Permissions.AdminCenterEdit) && AdminCenterAccess.Get(HttpContext) is not { IsSupport: true };
        var card = await mediator.Send(new GetCenterCardQuery(sub, canEdit, AdminCenterContract.Culture(HttpContext)), ct);
        Response.Headers.ETag = card.Etag;
        return ApiResponses.Ok(card);
    }

    [HttpPatch("users/{sub}/card")]
    [RequirePermission(Permissions.AdminCenterEdit)]
    public async Task<ApiResponse<CenterCardDto>> SaveCard(string sub, [FromBody] System.Text.Json.JsonElement body, CancellationToken ct)
    {
        var card = await mediator.Send(new PatchCenterCardCommand(sub, Request.Headers.IfMatch.ToString(), body, AdminCenterContract.Culture(HttpContext)), ct);
        Response.Headers.ETag = card.Etag;
        return ApiResponses.Ok(card);
    }

    [HttpGet("users/{sub}/provisioning")]
    [RequirePermission(Permissions.AdminCenterView)]
    public async Task<ApiResponse<CenterProvisioningDto>> Provisioning(string sub, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new GetCenterProvisioningQuery(sub, AdminCenterContract.Culture(HttpContext)), ct));

    [HttpGet("users/{sub}/offboarding")]
    [RequirePermission(Permissions.AdminCenterView)]
    public async Task<ApiResponse<CenterStepsDto>> Offboarding(string sub, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new GetCenterOffboardingQuery(sub, AdminCenterContract.Culture(HttpContext)), ct));

    /// <summary>Contract 6.2: 200 when every step finished, 202 with the operation when one runs on.</summary>
    [HttpPost("users/{sub}/offboarding")]
    [RequirePermission(Permissions.AdminCenterEdit)]
    public async Task<IActionResult> RunOffboarding(string sub, [FromBody] System.Text.Json.JsonElement body, CancellationToken ct)
    {
        var result = await mediator.Send(new RunCenterOffboardingCommand(sub, body, AdminCenterContract.Culture(HttpContext)), ct);
        return StatusCode(result.Operation is { Status: "RUNNING" } ? StatusCodes.Status202Accepted : StatusCodes.Status200OK, ApiResponses.Ok(result));
    }

    [HttpGet("operations/{id}")]
    [RequirePermission(Permissions.AdminCenterView)]
    public async Task<ApiResponse<CenterOperationDto>> Operation(string id, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new GetCenterOperationQuery(id, AdminCenterContract.Culture(HttpContext)), ct));

    [HttpGet("settings")]
    [RequirePermission(Permissions.AdminCenterView)]
    public async Task<ApiResponse<CenterSettingsDto>> Settings([FromServices] ICurrentUser me, CancellationToken ct)
    {
        var canEdit = me.Permissions.Contains(Permissions.AdminCenterEdit) && AdminCenterAccess.Get(HttpContext) is not { IsSupport: true };
        var doc = await mediator.Send(new GetCenterSettingsQuery(canEdit, AdminCenterContract.Culture(HttpContext)), ct);
        Response.Headers.ETag = doc.Etag;
        return ApiResponses.Ok(doc);
    }

    /// <summary>Contract 3.4: <c>If-Match</c> required, all values or none, the new document in the answer.</summary>
    [HttpPatch("settings")]
    [RequirePermission(Permissions.AdminCenterEdit)]
    public async Task<ApiResponse<CenterSettingsDto>> SaveSettings([FromBody] System.Text.Json.JsonElement body, CancellationToken ct)
    {
        var doc = await mediator.Send(new PatchCenterSettingsCommand(Request.Headers.IfMatch.ToString(), body, AdminCenterContract.Culture(HttpContext)), ct);
        Response.Headers.ETag = doc.Etag;
        return ApiResponses.Ok(doc);
    }

    /// <summary>Contract 9.1 (P-MAIL-16): a notification mail from the organisation's domain; 202 once queued, BlueMail retries delivery.</summary>
    [HttpPost("notifications/mail")]
    [RequirePermission(Permissions.AdminCenterNotify)]
    public async Task<IActionResult> NotificationMail([FromBody] SendCenterNotificationCommand body, CancellationToken ct) =>
        StatusCode(StatusCodes.Status202Accepted, ApiResponses.Ok(new CenterNotificationDto(await mediator.Send(body, ct))));

    [HttpGet("reports")]
    [RequirePermission(Permissions.AdminCenterStatus)]
    public async Task<ApiResponse<CenterReportListDto>> Reports(CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new ListCenterReportsQuery(AdminCenterContract.Culture(HttpContext)), ct));

    /// <summary>Contract 10.2: JSON by default; <c>Accept: text/csv</c> (or <c>format=csv</c>) gives every row as a UTF-8 CSV file.</summary>
    [HttpGet("reports/{name}")]
    [RequirePermission(Permissions.AdminCenterStatus)]
    public async Task<IActionResult> Report(string name, [FromQuery] string? period, [FromQuery] string? format, [FromQuery] int top = 100,
        [FromQuery] string? cursor = null, CancellationToken ct = default)
    {
        var csv = string.Equals(format, "csv", StringComparison.OrdinalIgnoreCase)
                  || (format is not { Length: > 0 } && Request.GetTypedHeaders().Accept.Any(a => a.MediaType.Equals("text/csv", StringComparison.OrdinalIgnoreCase)));
        if (format is { Length: > 0 } && !csv && !string.Equals(format, "json", StringComparison.OrdinalIgnoreCase))
        {
            throw new ValidationFailedException([new FieldError("format", "field_invalid")]);
        }

        var report = await mediator.Send(new GetCenterReportQuery(name, period, top, cursor, csv, AdminCenterContract.Culture(HttpContext)), ct);
        return csv
            ? File(CenterReportCsv.Write(report), "text/csv; charset=utf-8", $"bluemail-{report.Name}-{report.From}-{report.To}.csv")
            : Ok(ApiResponses.Ok(report));
    }

    [HttpGet("audit")]
    [RequirePermission(Permissions.AdminCenterAudit)]
    public async Task<ApiResponse<CenterAuditPageDto>> Audit([FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to, [FromQuery] string? actor,
        [FromQuery] string? action, [FromQuery] string? target, [FromQuery] string? q, [FromQuery] int top = 100, [FromQuery] string? cursor = null,
        CancellationToken ct = default) =>
        ApiResponses.Ok(await mediator.Send(new GetCenterAuditQuery(from?.ToUniversalTime(), to?.ToUniversalTime(), actor, action, target, q, top, cursor,
            AdminCenterContract.Culture(HttpContext)), ct));

    /// <summary>Contract 11.1: product feedback, newest first, at most 90 days a time.</summary>
    [HttpGet("feedback")]
    [RequirePermission(Permissions.AdminCenterStatus)]
    public async Task<ApiResponse<CenterFeedbackPageDto>> Feedback([FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to, [FromQuery] string? kind,
        [FromQuery] int top = 100, [FromQuery] string? cursor = null, CancellationToken ct = default) =>
        ApiResponses.Ok(await mediator.Send(new GetCenterFeedbackQuery(from?.ToUniversalTime(), to?.ToUniversalTime(), kind, top, cursor,
            AdminCenterContract.Culture(HttpContext)), ct));

    [HttpGet("links")]
    [SelfGuarded("Returns only the pages of BlueMail's console the caller's own permissions open.")]
    public async Task<ApiResponse<CenterLinksDto>> Links(CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new GetCenterLinksQuery(AdminCenterContract.Culture(HttpContext)), ct));

    // P-MAIL-22: a mail group's outside senders and mail contacts; {id} is the BlueID group.
    [HttpGet("groups/{id}")]
    [RequirePermission(Permissions.AdminCenterView)]
    public async Task<ApiResponse<CenterGroupDto>> Group(string id, CancellationToken ct)
    {
        var group = await mediator.Send(new GetCenterGroupQuery(id), ct);
        Response.Headers.ETag = group.Etag;
        return ApiResponses.Ok(group);
    }

    [HttpPatch("groups/{id}")]
    [RequirePermission(Permissions.AdminCenterEdit)]
    public async Task<ApiResponse<CenterGroupDto>> SaveGroup(string id, [FromBody] System.Text.Json.JsonElement body, CancellationToken ct)
    {
        var group = await mediator.Send(new PatchCenterGroupCommand(id, Request.Headers.IfMatch.ToString(), body), ct);
        Response.Headers.ETag = group.Etag;
        return ApiResponses.Ok(group);
    }

    // P-MAIL-12: organisation mail contacts (Microsoft 365 admin center "Users › Contacts").
    [HttpGet("contacts")]
    [RequirePermission(Permissions.AdminCenterView)]
    public async Task<ApiResponse<CenterContactPageDto>> Contacts([FromQuery] string? search, [FromQuery] string? cursor, [FromQuery] int top = 100,
        CancellationToken ct = default) =>
        ApiResponses.Ok(await mediator.Send(new ListCenterContactsQuery(search, cursor, top), ct));

    [HttpGet("contacts/{id:guid}")]
    [RequirePermission(Permissions.AdminCenterView)]
    public async Task<ApiResponse<CenterContactDto>> Contact(Guid id, CancellationToken ct)
    {
        var contact = await mediator.Send(new GetCenterContactQuery(id), ct);
        Response.Headers.ETag = contact.Etag;
        return ApiResponses.Ok(contact);
    }

    [HttpPost("contacts")]
    [RequirePermission(Permissions.AdminCenterEdit)]
    public async Task<IActionResult> CreateContact([FromBody] System.Text.Json.JsonElement body, CancellationToken ct)
    {
        var contact = await mediator.Send(new CreateCenterContactCommand(body), ct);
        Response.Headers.ETag = contact.Etag;
        return StatusCode(StatusCodes.Status201Created, ApiResponses.Ok(contact));
    }

    [HttpPatch("contacts/{id:guid}")]
    [RequirePermission(Permissions.AdminCenterEdit)]
    public async Task<ApiResponse<CenterContactDto>> SaveContact(Guid id, [FromBody] System.Text.Json.JsonElement body, CancellationToken ct)
    {
        var contact = await mediator.Send(new PatchCenterContactCommand(id, Request.Headers.IfMatch.ToString(), body), ct);
        Response.Headers.ETag = contact.Etag;
        return ApiResponses.Ok(contact);
    }

    [HttpDelete("contacts/{id:guid}")]
    [RequirePermission(Permissions.AdminCenterEdit)]
    public async Task<ApiResponse<bool>> DeleteContact(Guid id, CancellationToken ct)
    {
        await mediator.Send(new DeleteCenterContactCommand(id), ct);
        return ApiResponses.Ok(true);
    }
}

/// <summary>A query value of the wrong kind under /blueadmin: the contract's validation_failed, one field_invalid per field (contract 3.4).</summary>
public static class AdminCenterValidation
{
    public static IActionResult Result(Microsoft.AspNetCore.Mvc.ModelBinding.ModelStateDictionary state) =>
        new ProblemResult([.. state.Where(e => e.Value is { Errors.Count: > 0 })
            .Select(e => new FieldError(System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(e.Key), "field_invalid"))]);

    private sealed class ProblemResult(IReadOnlyList<FieldError> fields) : IActionResult
    {
        public Task ExecuteResultAsync(ActionContext context) =>
            Problems.WriteAsync(context.HttpContext, System.Net.HttpStatusCode.BadRequest, "validation_failed", fields: fields);
    }
}
