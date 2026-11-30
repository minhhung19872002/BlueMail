using System.Net;
using BlueMail.Application.Web;

namespace BlueMail.Api.Auth;

/// <summary>
/// BlueID's bearer scheme answers 401/403 with headers only (WWW-Authenticate with error, insufficient_claims and claims: contract
/// 7.6). BlueMail's API answers every error as problem JSON with a stable code (PROMPT 12): when such a response is still empty,
/// the body is added and the headers are kept.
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

        if (http.Response.StatusCode == StatusCodes.Status401Unauthorized)
        {
            await Problems.WriteAsync(http, HttpStatusCode.Unauthorized, "unauthenticated");
        }
        else if (http.Response.StatusCode == StatusCodes.Status403Forbidden)
        {
            await Problems.WriteAsync(http, HttpStatusCode.Forbidden, "permission_denied");
        }
    }
}
