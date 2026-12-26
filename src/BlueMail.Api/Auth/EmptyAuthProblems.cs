using System.Net;
using BlueMail.Application.Web;

namespace BlueMail.Api.Auth;

/// <summary>
/// BlueID's bearer scheme answers 401/403 with headers only (WWW-Authenticate with error, insufficient_claims and claims: contract
/// 7.6). BlueMail's API answers every error as problem JSON with a stable code (PROMPT 12): when such a response is still empty,
/// the body is added and the headers are kept. So for every other 4xx of the API that has only its status.
/// </summary>
internal sealed class EmptyAuthProblems(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext http)
    {
        await next(http);
        if (http.Response.HasStarted || http.Response.ContentLength is > 0 || http.Response.ContentType is not null)
        {
            return;
        }

        var status = http.Response.StatusCode;
        // To the admin center a 404 without a code says "not offered here" (contract 3.5).
        var api = http.Request.Path.StartsWithSegments("/api") || (AdminCenterContract.IsPath(http.Request.Path) && status != StatusCodes.Status404NotFound);
        if (status is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden || (api && status is >= 400 and < 500))
        {
            await Problems.WriteAsync(http, (HttpStatusCode)status, Problems.CodeOf(status));
        }
    }
}
