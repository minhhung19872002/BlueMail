using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace BlueMail.Api.Controllers;

/// <summary>
/// A small body limit for endpoints anyone may call: a declared length above it is refused before anything is read, and the
/// server's own per-request maximum (Kestrel) is lowered for bodies without a length. Kestrel's default is 30 MB, read in full
/// before the handler could refuse it (BUG-290).
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class SmallBodyAttribute(long bytes) : Attribute, IAsyncResourceFilter
{
    public long Bytes => bytes;

    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        if (!Apply(context.HttpContext, bytes))
        {
            context.Result = new StatusCodeResult(StatusCodes.Status413PayloadTooLarge);
            return;
        }

        await next();
    }

    /// <summary>False when the declared length is above <paramref name="max"/>; otherwise limits what the server reads.</summary>
    public static bool Apply(HttpContext http, long max)
    {
        if (http.Request.ContentLength > max)
        {
            return false;
        }

        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
        {
            feature.MaxRequestBodySize = max;
        }

        return true;
    }
}
