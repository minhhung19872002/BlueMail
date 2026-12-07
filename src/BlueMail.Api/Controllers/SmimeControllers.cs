using BlueMail.Api.Auth;
using BlueMail.Application.Common;
using BlueMail.Application.Features.SecureMail;
using BlueMail.Application.Web;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace BlueMail.Api.Controllers;

/// <summary>The caller's S/MIME certificates (Outlook Trust Center "Email Security"; docs/00 D44).</summary>
[ApiController]
[Route("api/v1/smime")]
public sealed class SmimeController(ISender mediator) : ControllerBase
{
    private const string Own = "acts only on the caller's own certificates";

    [HttpGet]
    [SelfGuarded(Own)]
    public async Task<ApiResponse<SmimeStateDto>> Get(CancellationToken ct) => ApiResponses.Ok(await mediator.Send(new GetSmimeQuery(), ct));

    [HttpPost("identities")]
    [SelfGuarded(Own)]
    [RequestSizeLimit(SmimeService.MaxFileBytes + 64 * 1024)]
    public async Task<ApiResponse<SmimeIdentityDto>> Import(IFormFile file, [FromForm] string? password, CancellationToken ct)
    {
        if (file.Length > SmimeService.MaxFileBytes)
        {
            throw AppException.BadRequest("smime_file_unreadable");
        }

        using var ms = new MemoryStream();
        await file.CopyToAsync(ms, ct);
        return ApiResponses.Ok(await mediator.Send(new ImportSmimeIdentityCommand(ms.ToArray(), password), ct));
    }

    [HttpPost("identities/{id:guid}/default")]
    [SelfGuarded(Own)]
    public async Task<ApiResponse<bool>> SetDefault(Guid id, CancellationToken ct)
    {
        await mediator.Send(new SetDefaultSmimeIdentityCommand(id), ct);
        return ApiResponses.Ok(true);
    }

    [HttpDelete("identities/{id:guid}")]
    [SelfGuarded(Own)]
    public async Task<ApiResponse<bool>> Delete(Guid id, CancellationToken ct)
    {
        await mediator.Send(new DeleteSmimeIdentityCommand(id), ct);
        return ApiResponses.Ok(true);
    }

    [HttpDelete("certificates/{id:guid}")]
    [SelfGuarded(Own)]
    public async Task<ApiResponse<bool>> DeleteCertificate(Guid id, CancellationToken ct)
    {
        await mediator.Send(new DeleteSmimeCertificateCommand(id), ct);
        return ApiResponses.Ok(true);
    }

    public sealed record RecipientsBody(IReadOnlyList<string> Addresses);

    [HttpPost("recipients")]
    [SelfGuarded(Own)]
    public async Task<ApiResponse<IReadOnlyList<SmimeRecipientDto>>> Recipients([FromBody] RecipientsBody body, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new SmimeRecipientsQuery(body.Addresses ?? []), ct));
}
