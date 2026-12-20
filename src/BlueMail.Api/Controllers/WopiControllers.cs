using BlueMail.Application.Features.Mail;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BlueMail.Api.Controllers;

/// <summary>
/// Read-only WOPI host for BlueOffice (docs/16 section 4). BlueOffice calls these with the access_token BlueMail issued
/// (a JWT, aud=blueoffice) and its proof-key headers; <see cref="WopiHost"/> checks both and the person's mailbox access.
/// </summary>
[ApiController]
[Route("api/v1/wopi")]
public sealed class WopiController(WopiHost host, ProductTokens tokens, BmSettings settings) : ControllerBase
{
    /// <summary>BlueMail's public signing keys (JWKS): BlueOffice checks the WOPI access tokens with them.</summary>
    [HttpGet("jwks")]
    [AllowAnonymous]
    public ContentResult Jwks()
    {
        Response.Headers.CacheControl = "public, max-age=3600";
        return Content(tokens.Jwks(), "application/jwk-set+json");
    }

    [HttpGet("files/{fileId}")]
    [AllowAnonymous]
    public async Task<IActionResult> CheckFileInfo(string fileId, [FromQuery(Name = "access_token")] string? accessToken, CancellationToken ct)
    {
        var file = await ReadAsync(fileId, accessToken, ct);
        if (file is null)
        {
            return Unauthorized();
        }

        await using (file.Content)
        {
            return new JsonResult(WopiHost.CheckFileInfo(file));
        }
    }

    [HttpGet("files/{fileId}/contents")]
    [AllowAnonymous]
    public async Task<IActionResult> GetFile(string fileId, [FromQuery(Name = "access_token")] string? accessToken, CancellationToken ct)
    {
        var file = await ReadAsync(fileId, accessToken, ct);
        if (file is null)
        {
            return Unauthorized();
        }

        Response.Headers["X-WOPI-ItemVersion"] = file.Version;
        Response.Headers.CacheControl = "no-store";
        return File(file.Content, "application/octet-stream");
    }

    private async Task<WopiFile?> ReadAsync(string fileId, string? accessToken, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(accessToken))
        {
            return null;
        }

        // The URL BlueOffice signed: the public address (BM_WEB_URL, behind the proxy) of this very request.
        var url = settings.WebUrl + Request.PathBase + Request.Path + Request.QueryString;
        try
        {
            return await host.ReadAsync(fileId, accessToken, url, Request.Headers["X-WOPI-TimeStamp"], Request.Headers["X-WOPI-Proof"],
                Request.Headers["X-WOPI-ProofOld"], ct);
        }
        catch (WopiHost.WopiUnauthorizedException)
        {
            return null;
        }
    }
}
