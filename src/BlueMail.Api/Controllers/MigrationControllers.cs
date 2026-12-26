using BlueMail.Api.Auth;
using BlueMail.Application.Common;
using BlueMail.Application.Features.Migration;
using BlueMail.Application.Features.Migration.Cloud;
using BlueMail.Application.Web;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace BlueMail.Api.Controllers;

public sealed record MigrationConnectionBody(string? Kind, string? Name, string? DirectoryId, string? ClientId, string? Secret, string? ServiceAccountKey)
{
    private readonly DateTimeOffset? _secretExpiresAt;

    /// <summary>Null clears the date, a body without it keeps the stored one.</summary>
    public DateTimeOffset? SecretExpiresAt
    {
        get => _secretExpiresAt;
        init
        {
            _secretExpiresAt = value;
            SecretExpiresAtGiven = true;
        }
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool SecretExpiresAtGiven { get; private init; }
}

public sealed record MigrationCheckBody(string? TestAddress);

public sealed record MigrationBatchBody(Guid ConnectionId, string? Name, IReadOnlyList<string>? Workloads, IReadOnlyList<MigrationUserInput>? Users, bool? Start,
    DateTimeOffset? MailSince = null);

/// <summary>A list in the BlueAdmin contract's shape (all items fit on one page here).</summary>
public sealed record CenterList<T>(IReadOnlyList<T> Items, string? NextCursor);

/// <summary>Moving the organisation from Microsoft 365 / Google Workspace in BlueMail's own admin console (docs/00 D45).</summary>
[ApiController]
[Route("api/v1/admin/migration")]
public sealed class AdminMigrationController(ISender mediator) : ControllerBase
{
    [HttpGet("connections")]
    [RequirePermission(Permissions.AdminMigrationEdit)]
    public async Task<ApiResponse<IReadOnlyList<MigrationConnectionDto>>> Connections(CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new ListMigrationConnectionsQuery(), ct));

    [HttpPost("connections")]
    [RequirePermission(Permissions.AdminMigrationEdit)]
    public async Task<ApiResponse<MigrationConnectionDto>> CreateConnection([FromBody] MigrationConnectionBody b, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new SaveMigrationConnectionCommand(null, b.Kind, b.Name, b.DirectoryId, b.ClientId, b.Secret, b.ServiceAccountKey, b.SecretExpiresAt), ct));

    [HttpPut("connections/{id:guid}")]
    [RequirePermission(Permissions.AdminMigrationEdit)]
    public async Task<ApiResponse<MigrationConnectionDto>> SaveConnection(Guid id, [FromBody] MigrationConnectionBody b, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new SaveMigrationConnectionCommand(id, b.Kind, b.Name, b.DirectoryId, b.ClientId, b.Secret, b.ServiceAccountKey, b.SecretExpiresAt,
            SecretExpiresAtGiven: b.SecretExpiresAtGiven), ct));

    [HttpDelete("connections/{id:guid}/secret")]
    [RequirePermission(Permissions.AdminMigrationEdit)]
    public async Task<ApiResponse<MigrationConnectionDto>> DeleteSecret(Guid id, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new DeleteMigrationSecretCommand(id), ct));

    [HttpDelete("connections/{id:guid}")]
    [RequirePermission(Permissions.AdminMigrationEdit)]
    public async Task<ApiResponse<bool>> DeleteConnection(Guid id, CancellationToken ct)
    {
        await mediator.Send(new DeleteMigrationConnectionCommand(id), ct);
        return ApiResponses.Ok(true);
    }

    [HttpPost("connections/{id:guid}/check")]
    [RequirePermission(Permissions.AdminMigrationEdit)]
    public async Task<ApiResponse<MigrationConnectionDto>> Check(Guid id, [FromBody] MigrationCheckBody? b, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new CheckMigrationConnectionCommand(id, b?.TestAddress), ct));

    [HttpGet("batches")]
    [RequirePermission(Permissions.AdminMigrationEdit)]
    public async Task<ApiResponse<IReadOnlyList<MigrationBatchDto>>> Batches(CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new ListMigrationBatchesQuery(), ct));

    [HttpPost("batches")]
    [RequirePermission(Permissions.AdminMigrationEdit)]
    public async Task<ApiResponse<MigrationBatchDetailDto>> CreateBatch([FromBody] MigrationBatchBody b, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new CreateMigrationBatchCommand(b.ConnectionId, b.Name, b.Workloads, b.Users, b.Start ?? true, b.MailSince), ct));

    [HttpGet("batches/{id:guid}")]
    [RequirePermission(Permissions.AdminMigrationEdit)]
    public async Task<ApiResponse<MigrationBatchDetailDto>> Batch(Guid id, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new GetMigrationBatchQuery(id), ct));

    [HttpPost("batches/{id:guid}/run")]
    [RequirePermission(Permissions.AdminMigrationEdit)]
    public async Task<ApiResponse<MigrationRunResultDto>> Run(Guid id, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new RunMigrationBatchCommand(id), ct));

    [HttpPost("batches/{id:guid}/cancel")]
    [RequirePermission(Permissions.AdminMigrationEdit)]
    public async Task<ApiResponse<int>> Cancel(Guid id, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new CancelMigrationBatchCommand(id), ct));

    [HttpDelete("batches/{id:guid}")]
    [RequirePermission(Permissions.AdminMigrationEdit)]
    public async Task<ApiResponse<bool>> DeleteBatch(Guid id, CancellationToken ct)
    {
        await mediator.Send(new DeleteMigrationBatchCommand(id), ct);
        return ApiResponses.Ok(true);
    }

    [HttpGet("batches/{id:guid}/jobs/{jobId:guid}/errors.csv")]
    [RequirePermission(Permissions.AdminMigrationEdit)]
    public async Task<IActionResult> Errors(Guid id, Guid jobId, CancellationToken ct) =>
        File(await mediator.Send(new ImportErrorsCsvQuery(jobId, id), ct), "text/csv; charset=utf-8", $"migration-{jobId:N}.csv");
}

/// <summary>
/// P-MAIL-13 under BlueAdmin's contract (docs/15): the same migration for the admin center's "Migration" page. Lists in
/// { items, nextCursor }; changing a connection needs If-Match (contract 3.4).
/// </summary>
[ApiController]
[Route("blueadmin/v1/migration")]
public sealed class AdminCenterMigrationController(ISender mediator) : ControllerBase
{
    [HttpGet("connections")]
    [RequirePermission(Permissions.AdminCenterView)]
    public async Task<ApiResponse<CenterList<MigrationConnectionDto>>> Connections(CancellationToken ct) =>
        ApiResponses.Ok(new CenterList<MigrationConnectionDto>(await mediator.Send(new ListMigrationConnectionsQuery(), ct), null));

    [HttpGet("connections/{id:guid}")]
    [RequirePermission(Permissions.AdminCenterView)]
    public async Task<ApiResponse<MigrationConnectionDto>> Connection(Guid id, CancellationToken ct)
    {
        var c = await mediator.Send(new GetMigrationConnectionQuery(id), ct);
        Response.Headers.ETag = c.Etag;
        return ApiResponses.Ok(c);
    }

    [HttpPost("connections")]
    [RequirePermission(Permissions.AdminCenterEdit)]
    public async Task<IActionResult> CreateConnection([FromBody] MigrationConnectionBody b, CancellationToken ct)
    {
        var c = await mediator.Send(new SaveMigrationConnectionCommand(null, b.Kind, b.Name, b.DirectoryId, b.ClientId, b.Secret, b.ServiceAccountKey, b.SecretExpiresAt), ct);
        Response.Headers.ETag = c.Etag;
        return StatusCode(StatusCodes.Status201Created, ApiResponses.Ok(c));
    }

    [HttpPatch("connections/{id:guid}")]
    [RequirePermission(Permissions.AdminCenterEdit)]
    public async Task<ApiResponse<MigrationConnectionDto>> SaveConnection(Guid id, [FromBody] MigrationConnectionBody b, CancellationToken ct)
    {
        var c = await mediator.Send(new SaveMigrationConnectionCommand(id, b.Kind, b.Name, b.DirectoryId, b.ClientId, b.Secret, b.ServiceAccountKey, b.SecretExpiresAt,
            Request.Headers.IfMatch.ToString(), RequireIfMatch: true, SecretExpiresAtGiven: b.SecretExpiresAtGiven), ct);
        Response.Headers.ETag = c.Etag;
        return ApiResponses.Ok(c);
    }

    [HttpDelete("connections/{id:guid}/secret")]
    [RequirePermission(Permissions.AdminCenterEdit)]
    public async Task<ApiResponse<MigrationConnectionDto>> DeleteSecret(Guid id, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new DeleteMigrationSecretCommand(id), ct));

    [HttpDelete("connections/{id:guid}")]
    [RequirePermission(Permissions.AdminCenterEdit)]
    public async Task<ApiResponse<bool>> DeleteConnection(Guid id, CancellationToken ct)
    {
        await mediator.Send(new DeleteMigrationConnectionCommand(id), ct);
        return ApiResponses.Ok(true);
    }

    [HttpPost("connections/{id:guid}/check")]
    [RequirePermission(Permissions.AdminCenterEdit)]
    public async Task<ApiResponse<MigrationConnectionDto>> Check(Guid id, [FromBody] MigrationCheckBody? b, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new CheckMigrationConnectionCommand(id, b?.TestAddress), ct));

    [HttpGet("batches")]
    [RequirePermission(Permissions.AdminCenterView)]
    public async Task<ApiResponse<CenterList<MigrationBatchDto>>> Batches(CancellationToken ct) =>
        ApiResponses.Ok(new CenterList<MigrationBatchDto>(await mediator.Send(new ListMigrationBatchesQuery(), ct), null));

    [HttpPost("batches")]
    [RequirePermission(Permissions.AdminCenterEdit)]
    public async Task<IActionResult> CreateBatch([FromBody] MigrationBatchBody b, CancellationToken ct) =>
        StatusCode(StatusCodes.Status201Created,
            ApiResponses.Ok(await mediator.Send(new CreateMigrationBatchCommand(b.ConnectionId, b.Name, b.Workloads, b.Users, b.Start ?? true, b.MailSince), ct)));

    [HttpGet("batches/{id:guid}")]
    [RequirePermission(Permissions.AdminCenterView)]
    public async Task<ApiResponse<MigrationBatchDetailDto>> Batch(Guid id, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new GetMigrationBatchQuery(id), ct));

    [HttpPost("batches/{id:guid}/run")]
    [RequirePermission(Permissions.AdminCenterEdit)]
    public async Task<ApiResponse<MigrationRunResultDto>> Run(Guid id, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new RunMigrationBatchCommand(id), ct));

    [HttpPost("batches/{id:guid}/cancel")]
    [RequirePermission(Permissions.AdminCenterEdit)]
    public async Task<ApiResponse<int>> Cancel(Guid id, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new CancelMigrationBatchCommand(id), ct));

    [HttpDelete("batches/{id:guid}")]
    [RequirePermission(Permissions.AdminCenterEdit)]
    public async Task<ApiResponse<bool>> DeleteBatch(Guid id, CancellationToken ct)
    {
        await mediator.Send(new DeleteMigrationBatchCommand(id), ct);
        return ApiResponses.Ok(true);
    }

    [HttpGet("batches/{id:guid}/jobs/{jobId:guid}/errors.csv")]
    [RequirePermission(Permissions.AdminCenterView)]
    public async Task<IActionResult> Errors(Guid id, Guid jobId, CancellationToken ct) =>
        File(await mediator.Send(new ImportErrorsCsvQuery(jobId, id), ct), "text/csv; charset=utf-8", $"migration-{jobId:N}.csv");
}
