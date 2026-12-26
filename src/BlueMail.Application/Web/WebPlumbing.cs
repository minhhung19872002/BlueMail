using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using BlueMail.Application.Common;
using BlueMail.Infrastructure.Localization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Localization;
using Microsoft.Extensions.Logging;

namespace BlueMail.Application.Web;

/// <summary>Success envelope of every API response (PROMPT 5).</summary>
public sealed record ApiResponse<T>(bool Success, T? Data, string Message, IReadOnlyList<object> Errors);

public static class ApiResponses
{
    public static ApiResponse<T> Ok<T>(T data) => new(true, data, "", []);
}

/// <summary>Error body: RFC 9457 problem details plus a stable <c>code</c> and field errors.</summary>
public sealed record ApiProblem(
    string Type, string Title, int Status, string? Detail, string Code, IReadOnlyList<ApiFieldError> Errors, string? TraceId, bool Success = false);

public sealed record ApiFieldError(string Field, string Code, string Message);

public static class Problems
{
    /// <summary>The code of an answer that has only its status (no such route, a body the server refused).</summary>
    public static string CodeOf(int status) => status switch
    {
        StatusCodes.Status401Unauthorized => "unauthenticated",
        StatusCodes.Status403Forbidden => "permission_denied",
        StatusCodes.Status404NotFound => "not_found",
        StatusCodes.Status405MethodNotAllowed => "method_not_allowed",
        StatusCodes.Status413PayloadTooLarge => "request_too_large",
        StatusCodes.Status415UnsupportedMediaType => "unsupported_media_type",
        _ => "bad_request",
    };

    public static ApiProblem Build(HttpContext http, HttpStatusCode status, string code, IReadOnlyDictionary<string, object?>? args = null,
        IReadOnlyList<FieldError>? fields = null)
    {
        // The error middleware runs outside request localization: by the time an exception reaches it, the
        // thread culture is back to the default. The culture chosen for the request stays on the context (BUG-035).
        var culture = http.Features.Get<Microsoft.AspNetCore.Localization.IRequestCultureFeature>()?.RequestCulture.UICulture ?? CultureInfo.CurrentUICulture;
        var title = JsonStringLocalizerFactory.Format(JsonStringLocalizerFactory.Get("error." + code, culture), culture, args);
        var errors = (fields ?? []).Select(f => new ApiFieldError(f.Field, f.Code,
            JsonStringLocalizerFactory.Format(JsonStringLocalizerFactory.Get("error." + f.Code, culture), culture, f.Args))).ToList();
        return new ApiProblem("https://bluemail.dev/errors/" + code, title, (int)status, null, code, errors, http.TraceIdentifier);
    }

    public static Task WriteAsync(HttpContext http, HttpStatusCode status, string code, IReadOnlyDictionary<string, object?>? args = null,
        IReadOnlyList<FieldError>? fields = null)
    {
        http.Response.StatusCode = (int)status;
        if (AdminCenterContract.IsPath(http.Request.Path))
        {
            return WriteAdminCenterAsync(http, status, code, args, fields);
        }

        http.Response.ContentType = "application/problem+json; charset=utf-8";
        return http.Response.WriteAsync(JsonSerializer.Serialize(Build(http, status, code, args, fields), WebJson.Options));
    }

    /// <summary>
    /// BlueAdmin's error shape (its contract 3.1, 14): <c>message</c> in the caller's Accept-Language, the stable codes in
    /// <c>errors[].code</c> (one entry with <c>field = null</c> when the error is not about a field), the 401/403 codes renamed.
    /// </summary>
    private static Task WriteAdminCenterAsync(HttpContext http, HttpStatusCode status, string code, IReadOnlyDictionary<string, object?>? args,
        IReadOnlyList<FieldError>? fields)
    {
        code = code switch
        {
            "unauthenticated" => "unauthorized",
            "permission_denied" => "forbidden",
            _ => code,
        };
        var culture = AdminCenterContract.Culture(http);
        string Text(string c, IReadOnlyDictionary<string, object?>? a) =>
            JsonStringLocalizerFactory.Format(JsonStringLocalizerFactory.Get("error." + c, culture), culture, a);
        var message = Text(code, args);
        IReadOnlyList<object> errors = fields is { Count: > 0 }
            ? [.. fields.Select(f => new { code = f.Code, field = (string?)f.Field, message = Text(f.Code, f.Args) })]
            : [new { code, field = (string?)null, message }];
        http.Response.ContentType = "application/json; charset=utf-8";
        return http.Response.WriteAsync(JsonSerializer.Serialize(new { success = false, data = (object?)null, message, errors, code, traceId = http.TraceIdentifier },
            WebJson.Options));
    }
}

public static class WebJson
{
    public static readonly JsonSerializerOptions Options = Configure(new JsonSerializerOptions(JsonSerializerDefaults.Web));

    public static JsonSerializerOptions Configure(JsonSerializerOptions o)
    {
        o.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseUpper));
        o.Converters.Add(new NulStrippingStringConverter());
        o.Converters.Add(new UtcDateTimeOffsetConverter());
        return o;
    }

    /// <summary>
    /// For what callers send: a list with a null in it (<c>"to": [null]</c>) is a malformed request, answered 400. No handler expects
    /// one, and each failed with a 500 and an error in the log (BUG-446).
    /// </summary>
    public static JsonSerializerOptions ConfigureRequests(JsonSerializerOptions o)
    {
        Configure(o);
        o.Converters.Add(new StorableJsonElementConverter());
        o.TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { RefuseNullItems } };
        return o;
    }

    private static void RefuseNullItems(JsonTypeInfo type)
    {
        if (type.Kind != JsonTypeInfoKind.Object)
        {
            return;
        }

        var lists = type.Properties.Where(p => p.Get is not null && p.PropertyType != typeof(string) && HoldsReferences(p.PropertyType)).ToList();
        if (lists.Count == 0)
        {
            return;
        }

        type.OnDeserialized = o =>
        {
            foreach (var p in lists)
            {
                if (p.Get!(o) is System.Collections.IEnumerable items && items.Cast<object?>().Any(i => i is null))
                {
                    throw new JsonException("A list may not contain null.", p.Name, null, null);
                }
            }
        };
    }

    private static bool HoldsReferences(Type t) => t.GetInterfaces().Prepend(t)
        .Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>) && !i.GetGenericArguments()[0].IsValueType);
}

/// <summary>
/// Times go out as UTC with "Z" (BlueAdmin contract 3.1; System.Text.Json would write "+00:00"). The instant is the same; reading
/// accepts any offset.
/// </summary>
public sealed class UtcDateTimeOffsetConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.GetDateTimeOffset();

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", System.Globalization.CultureInfo.InvariantCulture));
}

/// <summary>
/// PostgreSQL text cannot hold U+0000 (PROMPT 8.1, 14.22). Every string read from a JSON body passes here and
/// loses NUL characters at the door, before anything can try to store it.
/// </summary>
public sealed class NulStrippingStringConverter : JsonConverter<string>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var s = reader.GetString();
        return s is null || !s.Contains('\0', StringComparison.Ordinal) ? s : s.Replace("\0", "", StringComparison.Ordinal);
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteStringValue(value);
}

/// <summary>
/// A body a handler reads itself (<see cref="JsonElement"/>) does not pass <see cref="NulStrippingStringConverter"/>: a U+0000 in it
/// failed in PostgreSQL and half a surrogate pair in GetString, each with a 500. Such a body is malformed, answered 400 (BUG-473).
/// </summary>
public sealed class StorableJsonElementConverter : JsonConverter<JsonElement>
{
    public override JsonElement Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var e = JsonElement.ParseValue(ref reader);
        try
        {
            Check(e);
        }
        catch (InvalidOperationException x)
        {
            throw new JsonException("The text is not valid Unicode.", x);
        }

        return e;
    }

    private static void Check(JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.String:
                Check(e.GetString()!);
                break;
            case JsonValueKind.Array:
                foreach (var item in e.EnumerateArray())
                {
                    Check(item);
                }

                break;
            case JsonValueKind.Object:
                foreach (var p in e.EnumerateObject())
                {
                    Check(p.Name);
                    Check(p.Value);
                }

                break;
        }
    }

    private static void Check(string s)
    {
        if (s.Contains('\0', StringComparison.Ordinal))
        {
            throw new JsonException("The text holds U+0000.");
        }
    }

    public override void Write(Utf8JsonWriter writer, JsonElement value, JsonSerializerOptions options) => value.WriteTo(writer);
}

/// <summary>Maps exceptions to problem responses. Registered after request logging (PROMPT 12).</summary>
public sealed class ErrorHandlingMiddleware(RequestDelegate next, ILogger<ErrorHandlingMiddleware> log)
{
    public async Task InvokeAsync(HttpContext http)
    {
        try
        {
            await next(http);
        }
        catch (ValidationFailedException ex) when (!http.Response.HasStarted)
        {
            await Problems.WriteAsync(http, ex.Status, ex.Code, ex.Args, ex.Errors);
        }
        catch (AppException ex) when (!http.Response.HasStarted)
        {
            await Problems.WriteAsync(http, ex.Status, ex.Code, ex.Args);
        }
        catch (BlueMail.MailStore.Search.SearchTooSlowException) when (!http.Response.HasStarted)
        {
            // Stopped at its time limit (BUG-316): the person narrows the search, the database is not held.
            await Problems.WriteAsync(http, HttpStatusCode.BadRequest, "search_too_slow");
        }
        catch (BlueMail.MailStore.MailboxAccessDeniedException) when (!http.Response.HasStarted)
        {
            // A right the caller does not hold on an opened mailbox (send-as only, read only): a refusal, never a 500 (BUG-240).
            await Problems.WriteAsync(http, HttpStatusCode.Forbidden, "forbidden");
        }
        catch (BadHttpRequestException ex) when (!http.Response.HasStarted)
        {
            await Problems.WriteAsync(http, (HttpStatusCode)ex.StatusCode, Problems.CodeOf(ex.StatusCode));
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
            // Client went away; nothing to answer.
        }
        catch (Exception ex) when (!http.Response.HasStarted && IsCollision(ex))
        {
            // Two requests at once met in the database and this one was rolled back: the same request works a moment later (BUG-583).
            // Not a 4xx: BlueID's events and the offline queue try again only after a 5xx.
            log.LogWarning(ex, "Collision in the database for {Method} {Path}", http.Request.Method, http.Request.Path);
            http.Response.Headers.RetryAfter = "1";
            await Problems.WriteAsync(http, HttpStatusCode.ServiceUnavailable, "try_again");
        }
        catch (Exception ex) when (!http.Response.HasStarted)
        {
            log.LogError(ex, "Unhandled exception for {Method} {Path}", http.Request.Method, http.Request.Path);
            await Problems.WriteAsync(http, HttpStatusCode.InternalServerError, "internal_error");
        }
    }

    /// <summary>Unique index, deadlock or serialization failure, also inside the exceptions EF puts around it.</summary>
    private static bool IsCollision(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
        {
            if (e is Npgsql.PostgresException
                { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation or Npgsql.PostgresErrorCodes.DeadlockDetected or Npgsql.PostgresErrorCodes.SerializationFailure })
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>Refuses query strings that carry U+0000 (raw or %00) with a clear 400.</summary>
public sealed class NulQueryFilterMiddleware(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext http)
    {
        foreach (var (_, values) in http.Request.Query)
        {
            foreach (var v in values)
            {
                if (v is not null && v.Contains('\0', StringComparison.Ordinal))
                {
                    return Problems.WriteAsync(http, HttpStatusCode.BadRequest, "invalid_characters");
                }
            }
        }

        return next(http);
    }
}

/// <summary>Strict security headers (PROMPT 8.1). The CSP has no 'unsafe-inline' for scripts.</summary>
public sealed class SecurityHeadersMiddleware(RequestDelegate next, string contentSecurityPolicy)
{
    public Task InvokeAsync(HttpContext http)
    {
        var h = http.Response.Headers;
        h["X-Content-Type-Options"] = "nosniff";
        h["X-Frame-Options"] = "DENY";
        h["Referrer-Policy"] = "no-referrer";
        h["Content-Security-Policy"] = contentSecurityPolicy;
        h["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
        if (http.Request.Path.StartsWithSegments("/api"))
        {
            // API answers carry mail and settings: the browser keeps none on disk, unless an endpoint says otherwise (BUG-218).
            http.Response.OnStarting(() =>
            {
                if (!http.Response.Headers.ContainsKey("Cache-Control"))
                {
                    http.Response.Headers.CacheControl = "no-store";
                }

                return Task.CompletedTask;
            });
        }

        if (http.Request.IsHttps)
        {
            h["Strict-Transport-Security"] = "max-age=31536000; includeSubDomains";
        }

        return next(http);
    }
}

/// <summary>Culture of a request: user setting, then tenant default (from the validated session), then English.</summary>
public sealed class SessionCultureProvider(Func<HttpContext, (string? UserLocale, string? TenantLocale)?> read) : RequestCultureProvider
{
    public override Task<ProviderCultureResult?> DetermineProviderCultureResult(HttpContext httpContext)
    {
        var locales = read(httpContext);
        var pick = locales?.UserLocale ?? locales?.TenantLocale;
        return Task.FromResult(pick is null ? null : new ProviderCultureResult(pick));
    }
}
