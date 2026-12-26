using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueMail.Domain.Common;
using Microsoft.Extensions.Configuration;

namespace BlueMail.Application.Features.Migration.Cloud;

/// <summary>The source refused access to a whole kind of data (missing permission or scope): that workload is reported, the others go on.</summary>
internal sealed class CloudAccessDeniedException(string detail) : Exception(detail);

/// <summary>A message larger than BlueMail takes (<see cref="MailImporter.MaxMessageBytes"/>): reported, not stored.</summary>
internal sealed class CloudTooLargeException : Exception;

/// <summary>
/// HTTP to Microsoft Graph and Google's APIs for migrations (docs/00 D45). Only fixed endpoints are contacted (overridable
/// for tests and sovereign clouds: BM_GRAPH_BASE, BM_M365_AUTHORITY, BM_GOOGLE_TOKEN_URL, BM_GOOGLE_API_BASE); paging links
/// are followed only on the same origin. Throttling (429/503) is waited out as the service asks, a bounded number of times.
/// </summary>
public sealed class CloudHttp(IConfiguration cfg)
{
    /// <summary>Tests reach fake services through an in-memory handler.</summary>
    public HttpMessageHandler? Handler { get; set; }

    /// <summary>Longest wait for one throttled request (tests make it short).</summary>
    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Longest wait for the next bytes of an answer. HttpClient's own timeout ends with the headers: a source that stopped in the middle
    /// held the job, and one of the worker's few lanes, for the 24 hours of a run (BUG-445).
    /// </summary>
    public TimeSpan MaxSilence { get; set; } = TimeSpan.FromMinutes(2);

    internal const int MaxAttempts = 6;

    public string GraphBase => (cfg["BM_GRAPH_BASE"] is { Length: > 0 } b ? b : "https://graph.microsoft.com/v1.0").TrimEnd('/');

    public string M365Authority => (cfg["BM_M365_AUTHORITY"] is { Length: > 0 } a ? a : "https://login.microsoftonline.com").TrimEnd('/');

    public string GoogleTokenUrl => cfg["BM_GOOGLE_TOKEN_URL"] is { Length: > 0 } t ? t : "https://oauth2.googleapis.com/token";

    private string? GoogleOverride => cfg["BM_GOOGLE_API_BASE"] is { Length: > 0 } g ? g.TrimEnd('/') : null;

    public string GmailBase => (GoogleOverride ?? "https://gmail.googleapis.com") + "/gmail/v1";

    public string CalendarBase => (GoogleOverride ?? "https://www.googleapis.com") + "/calendar/v3";

    public string PeopleBase => (GoogleOverride ?? "https://people.googleapis.com") + "/v1";

    internal HttpClient Client()
    {
        var http = Handler is { } h ? new HttpClient(h, disposeHandler: false) : new HttpClient();
        http.Timeout = TimeSpan.FromMinutes(10);
        return http;
    }

    // ---------- tokens ----------

    public const string GraphScope = "https://graph.microsoft.com/.default";

    public static readonly string[] GoogleScopes =
    [
        "https://www.googleapis.com/auth/gmail.readonly", "https://www.googleapis.com/auth/calendar.readonly",
        "https://www.googleapis.com/auth/contacts.readonly",
    ];

    /// <summary>A Graph token for the application (client credentials), or null when Microsoft refuses it.</summary>
    internal async Task<(string Token, DateTimeOffset Expires)?> GraphTokenAsync(string directoryId, string clientId, string secret, CancellationToken ct)
    {
        if (!Guid.TryParse(directoryId, out _) || !Guid.TryParse(clientId, out _))
        {
            return null;
        }

        using var http = Client();
        using var body = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials", ["client_id"] = clientId, ["client_secret"] = secret, ["scope"] = GraphScope,
        });
        using var response = await http.PostAsync($"{M365Authority}/{directoryId}/oauth2/v2.0/token", body, ct);
        return await TokenFromAsync(response, ct);
    }

    /// <summary>
    /// A Google token for <paramref name="subject"/> (domain-wide delegation) or for the service account itself (null subject),
    /// with read-only scopes (RFC 7523 JWT bearer grant, RS256); null when Google refuses it.
    /// </summary>
    internal async Task<(string Token, DateTimeOffset Expires)?> GoogleTokenAsync(string clientEmail, string privateKeyPem, string? subject, CancellationToken ct)
    {
        string assertion;
        try
        {
            assertion = GoogleAssertion(clientEmail, privateKeyPem, subject, GoogleTokenUrl, DateTimeOffset.UtcNow);
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException)
        {
            return null;
        }

        using var http = Client();
        using var body = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer", ["assertion"] = assertion,
        });
        using var response = await http.PostAsync(GoogleTokenUrl, body, ct);
        return await TokenFromAsync(response, ct);
    }

    internal static string GoogleAssertion(string clientEmail, string privateKeyPem, string? subject, string audience, DateTimeOffset now)
    {
        static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var header = B64(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", typ = "JWT" }));
        var claims = new Dictionary<string, object>
        {
            ["iss"] = clientEmail, ["scope"] = string.Join(' ', GoogleScopes), ["aud"] = audience,
            ["iat"] = now.ToUnixTimeSeconds(), ["exp"] = now.AddMinutes(60).ToUnixTimeSeconds(),
        };
        if (subject is not null)
        {
            claims["sub"] = subject;
        }

        var payload = B64(JsonSerializer.SerializeToUtf8Bytes(claims));
        using var rsa = RSA.Create();
        rsa.ImportFromPem(privateKeyPem);
        var signature = rsa.SignData(Encoding.ASCII.GetBytes(header + "." + payload), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return header + "." + payload + "." + B64(signature);
    }

    private static async Task<(string, DateTimeOffset)?> TokenFromAsync(HttpResponseMessage response, CancellationToken ct)
    {
        M365AppTokens.RefusedOrAway(response);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if (!json.RootElement.TryGetProperty("access_token", out var t) || t.GetString() is not { Length: > 0 } token)
        {
            return null;
        }

        var seconds = json.RootElement.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var s) ? s : 3600;
        return (token, DateTimeOffset.UtcNow.AddSeconds(seconds));
    }
}

/// <summary>
/// Calls to one source with a bearer token that is renewed before it runs out. GET only: a migration never writes to the
/// source (the applications have read permissions only, and this class has no other verb).
/// </summary>
internal sealed class CloudApi(CloudHttp http, Func<CancellationToken, Task<(string Token, DateTimeOffset Expires)?>> tokenSource, params string[] origins) : IDisposable
{
    private readonly HttpClient _client = http.Client();
    private (string Token, DateTimeOffset Expires)? _token;
    private readonly ConcurrentDictionary<string, string> _headers = new(StringComparer.OrdinalIgnoreCase);

    public void Header(string name, string value) => _headers[name] = value;

    private async Task<string> TokenAsync(CancellationToken ct)
    {
        if (_token is not { } t || t.Expires < DateTimeOffset.UtcNow.AddMinutes(5))
        {
            _token = await tokenSource(ct) ?? throw new ImportFailedException("migration_app_refused");
        }

        return _token.Value.Token;
    }

    /// <summary>The response of a GET, retried while throttled; null on 404. 401/403 mean no permission for this data.</summary>
    public async Task<HttpResponseMessage?> SendAsync(string url, CancellationToken ct)
    {
        if (!origins.Any(o => url.StartsWith(o + "/", StringComparison.OrdinalIgnoreCase)))
        {
            throw new ImportFailedException("migration_bad_link"); // a paging link to another site is never followed
        }

        for (var attempt = 1; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(ct));
            foreach (var (k, v) in _headers)
            {
                request.Headers.TryAddWithoutValidation(k, v);
            }

            var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            switch (response.StatusCode)
            {
                case HttpStatusCode.NotFound:
                    response.Dispose();
                    return null;
                case HttpStatusCode.Unauthorized when attempt == 1:
                    response.Dispose();
                    _token = null; // revoked or expired early: one new token
                    continue;
                case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                    var detail = await response.Content.ReadAsStringAsync(ct);
                    if (response.StatusCode == HttpStatusCode.Forbidden && IsRateLimit(detail))
                    {
                        // Google's way to say "slow down" on several of its APIs: taken for a missing permission, the rest of the data was left out.
                        if (attempt < CloudHttp.MaxAttempts)
                        {
                            await WaitAsync(response, attempt, ct);
                            continue;
                        }

                        response.Dispose();
                        throw new HttpRequestException("Source answered 403: rate limit", null, HttpStatusCode.TooManyRequests);
                    }

                    response.Dispose();
                    throw new CloudAccessDeniedException(TextCut.At(detail, 500));
                case HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout
                    or HttpStatusCode.InternalServerError when attempt < CloudHttp.MaxAttempts:
                    await WaitAsync(response, attempt, ct);
                    continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                var code = (int)response.StatusCode;
                response.Dispose();
                throw new HttpRequestException("Source answered " + code.ToString(CultureInfo.InvariantCulture), null, (HttpStatusCode)code);
            }

            return response;
        }
    }

    /// <summary>As long as the service asks, else longer at each attempt.</summary>
    private async Task WaitAsync(HttpResponseMessage response, int attempt, CancellationToken ct)
    {
        var wait = response.Headers.RetryAfter?.Delta
                   ?? (response.Headers.RetryAfter?.Date is { } d ? d - DateTimeOffset.UtcNow : TimeSpan.FromSeconds(Math.Pow(2, attempt)));
        response.Dispose();
        await Task.Delay(wait < TimeSpan.Zero ? TimeSpan.Zero : wait > http.MaxRetryDelay ? http.MaxRetryDelay : wait, ct);
    }

    /// <summary>Google's error body: <c>{"error":{"errors":[{"reason":"userRateLimitExceeded"}]}}</c>. A used-up daily quota is not one to wait for here.</summary>
    internal static bool IsRateLimit(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object
                && error.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array
                && errors.EnumerateArray().Any(e => CloudMapping.Str(e, "reason") is "rateLimitExceeded" or "userRateLimitExceeded");
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public async Task<JsonDocument?> JsonAsync(string url, CancellationToken ct)
    {
        using var response = await SendAsync(url, ct);
        if (response is null)
        {
            return null;
        }

        await using var s = await response.Content.ReadAsStreamAsync(ct);
        using var body = new MemoryStream();
        var buffer = new byte[81920];
        int n;
        while ((n = await ReadAsync(s, buffer, ct)) > 0)
        {
            body.Write(buffer, 0, n);
        }

        return JsonDocument.Parse(body.GetBuffer().AsMemory(0, (int)body.Length));
    }

    private async Task<int> ReadAsync(Stream s, byte[] buffer, CancellationToken ct)
    {
        using var silence = CancellationTokenSource.CreateLinkedTokenSource(ct);
        silence.CancelAfter(http.MaxSilence);
        try
        {
            return await s.ReadAsync(buffer, silence.Token);
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new HttpRequestException("The source stopped in the middle of an answer.", e);
        }
    }

    /// <summary>Every item of a paged list; <paramref name="next"/> gives the next page's URL from a page (null at the end).</summary>
    public async IAsyncEnumerable<JsonElement> PagesAsync(string url, string items, Func<JsonElement, string, string?> next,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        string? page = url;
        var guard = 0;
        while (page is not null && guard++ < 1_000_000)
        {
            using var doc = await JsonAsync(page, ct);
            if (doc is null)
            {
                yield break;
            }

            if (doc.RootElement.TryGetProperty(items, out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in arr.EnumerateArray())
                {
                    yield return e.Clone();
                }
            }

            page = next(doc.RootElement, page);
        }
    }

    /// <summary>The body to a temporary file; null when it is gone. Larger than <paramref name="max"/>: <see cref="CloudTooLargeException"/>.</summary>
    public async Task<FileStream?> DownloadAsync(string url, long max, CancellationToken ct)
    {
        using var response = await SendAsync(url, ct);
        if (response is null)
        {
            return null;
        }

        if (response.Content.Headers.ContentLength > max)
        {
            throw new CloudTooLargeException();
        }

        var file = Temp();
        try
        {
            await using var s = await response.Content.ReadAsStreamAsync(ct);
            var buffer = new byte[81920];
            long total = 0;
            int n;
            while ((n = await ReadAsync(s, buffer, ct)) > 0)
            {
                total += n;
                if (total > max)
                {
                    throw new CloudTooLargeException();
                }

                await file.WriteAsync(buffer.AsMemory(0, n), ct);
            }

            file.Position = 0;
            return file;
        }
        catch
        {
            await file.DisposeAsync();
            throw;
        }
    }

    internal static FileStream Temp() => new(Path.Combine(Path.GetTempPath(), "bm-migrate-" + Guid.NewGuid().ToString("N")), FileMode.CreateNew, FileAccess.ReadWrite,
        FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);

    public void Dispose() => _client.Dispose();
}
