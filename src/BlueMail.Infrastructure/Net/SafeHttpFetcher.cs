using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Caching.Memory;

namespace BlueMail.Infrastructure.Net;

public sealed record FetchedImage(byte[] Content, string ContentType);

public enum FetchFailure { BadUrl, Forbidden, NotFound, NotAnImage, NotAPage, TooLarge, Upstream }

/// <summary>The start of an HTML page (for link previews): where it ended up after redirects, and its text.</summary>
public sealed record FetchedPage(Uri Url, string Html);

public sealed class FetchException(FetchFailure reason) : Exception("Image fetch failed: " + reason)
{
    public FetchFailure Reason { get; } = reason;
}

/// <summary>
/// Fetches remote images for the image proxy (PROMPT 6.3) without SSRF: only http/https on ports 80/443, the
/// address is resolved and checked on every connection (so DNS rebinding and redirects to internal hosts fail),
/// redirects are followed by hand with the same checks, size and type are limited, results are cached.
/// No cookies, no referrer, a generic user agent: the sender learns neither the reader's IP nor when they read.
/// </summary>
public sealed class SafeHttpFetcher : IDisposable
{
    public const long MaxBytes = 10L * 1024 * 1024;
    public const int MaxRedirects = 5;

    /// <summary>
    /// Longest time for one image, page or revocation answer, redirects and body included. HttpClient's own timeout ends with the
    /// headers: a server that then sent nothing more kept its download for good, and four of them every image for everyone (BUG-468).
    /// </summary>
    public TimeSpan MaxTime { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Images downloaded at once by the process, and how long a request waits for its turn. One message can name hundreds of
    /// images of up to <see cref="MaxBytes"/>, which a browser asks for at once over HTTP/2: each was held in memory twice, so a
    /// few dozen ran the API (512 MB on the VM) out of memory for everyone (BUG-280).
    /// </summary>
    public const int MaxDownloads = 4;
    public static readonly TimeSpan TurnWait = TimeSpan.FromSeconds(20);

    /// <summary>The cache of fetched images (it was 200 MB, more than the API has to spare).</summary>
    public const long CacheBytes = 32L * 1024 * 1024;

    private static readonly HashSet<string> ImageTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        // No SVG: it is a document format that can carry script if opened directly.
        "image/png", "image/jpeg", "image/gif", "image/webp", "image/avif", "image/bmp", "image/x-icon", "image/vnd.microsoft.icon",
    };

    private readonly HttpClient _http;
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = CacheBytes });
    private readonly SemaphoreSlim _downloads = new(MaxDownloads, MaxDownloads);
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;

    public SafeHttpFetcher(Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null)
    {
        _resolve = resolve ?? ((host, ct) => Dns.GetHostAddressesAsync(host, ct));
        var handler = PublicOnlyHandler(_resolve);
        handler.AutomaticDecompression = DecompressionMethods.All;
        handler.PooledConnectionLifetime = TimeSpan.FromMinutes(2);
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = MaxBytes };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("BlueMail-ImageProxy/1.0");
    }

    /// <summary>Tests: another handler in place of the public-only one (the address checks are then the handler's).</summary>
    internal SafeHttpFetcher(HttpMessageHandler handler)
    {
        _resolve = (host, ct) => Dns.GetHostAddressesAsync(host, ct);
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = MaxBytes };
    }

    /// <summary>
    /// A handler for requests to addresses that strangers choose (link previews, images, and in the outbound service MTA-STS
    /// policies and TLS-RPT https reports, whose hosts come from the recipient domain's DNS): it connects to globally routable
    /// addresses only, checked after resolving, never follows redirects, and uses no proxy or cookies.
    /// </summary>
    public static SocketsHttpHandler PublicOnlyHandler(Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null)
    {
        var lookup = resolve ?? ((host, ct) => Dns.GetHostAddressesAsync(host, ct));
        return new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectCallback = (ctx, ct) => ConnectPublicAsync(lookup, ctx, ct),
            // The certificate of the page names further pages for its issuer's; .NET fetched those from any address (BUG-593).
            SslOptions = new System.Net.Security.SslClientAuthenticationOptions
            {
                CertificateChainPolicy = new System.Security.Cryptography.X509Certificates.X509ChainPolicy
                {
                    DisableCertificateDownloads = true, RevocationMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck,
                },
            },
        };
    }

    private static async ValueTask<Stream> ConnectPublicAsync(Func<string, CancellationToken, Task<IPAddress[]>> resolve, SocketsHttpConnectionContext ctx, CancellationToken ct)
    {
        var host = ctx.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await resolve(host, ct);
        var allowed = addresses.Where(IsPublic).ToArray();
        if (allowed.Length == 0)
        {
            throw new FetchException(FetchFailure.Forbidden);
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(allowed, ctx.DnsEndPoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public static bool IsAllowedUrl(Uri u) =>
        u.IsAbsoluteUri && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp) && u.Port is 80 or 443
        && string.IsNullOrEmpty(u.UserInfo) && u.Host.Length > 0 && HasIdnHost(u);

    // Uri accepts hosts that have no ASCII form (U+FFFD…); HttpClient then throws UriFormatException when it connects.
    /// <summary>Where a redirect leads, or null when the stranger's Location cannot be joined to a URL ("//[", "///",
    /// a port past 65535): new Uri(base, relative) would throw instead (BUG-156).</summary>
    internal static Uri? RedirectTarget(Uri from, Uri location) =>
        location.IsAbsoluteUri ? location : Uri.TryCreate(from, location, out var next) ? next : null;

    public static bool HasIdnHost(Uri u)
    {
        try
        {
            return u.IdnHost.Length > 0;
        }
        catch (UriFormatException)
        {
            return false;
        }
    }

    /// <summary>True for globally routable unicast addresses only.</summary>
    public static bool IsPublic(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return !(b[0] == 0 || b[0] == 10 || b[0] == 127 || b[0] >= 224        // this-network, private, loopback, multicast/reserved/broadcast
                     || (b[0] == 100 && b[1] >= 64 && b[1] <= 127)               // carrier-grade NAT
                     || (b[0] == 169 && b[1] == 254)                             // link-local, cloud metadata
                     || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                     || (b[0] == 192 && b[1] == 168)
                     || (b[0] == 192 && b[1] == 0 && (b[2] == 0 || b[2] == 2))   // IETF protocol assignments, TEST-NET-1
                     || (b[0] == 198 && (b[1] == 18 || b[1] == 19))              // benchmarking
                     || (b[0] == 198 && b[1] == 51 && b[2] == 100)
                     || (b[0] == 203 && b[1] == 0 && b[2] == 113));
        }

        if (ip.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return false;
        }

        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.IPv6None) || ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6Multicast || ip.IsIPv6UniqueLocal)
        {
            return false;
        }

        var v6 = ip.GetAddressBytes();
        // NAT64 (64:ff9b::/96) and 6to4 (2002::/16) embed IPv4 addresses: judge the embedded one.
        if (v6[0] == 0x00 && v6[1] == 0x64 && v6[2] == 0xff && v6[3] == 0x9b)
        {
            return IsPublic(new IPAddress(v6.AsSpan(12, 4)));
        }

        if (v6[0] == 0x20 && v6[1] == 0x02)
        {
            return IsPublic(new IPAddress(v6.AsSpan(2, 4)));
        }

        return (v6[0] & 0xE0) == 0x20 && !(v6[0] == 0x20 && v6[1] == 0x01 && v6[2] == 0x0d && v6[3] == 0xb8); // global unicast 2000::/3, not documentation
    }

    /// <summary>
    /// RFC 8058 one-click unsubscribe: POST "List-Unsubscribe=One-Click" to an https URL, through the same public-address
    /// checks as images (no redirects followed: RFC 8058 section 3.2). True when the sender answered 2xx.
    /// </summary>
    public async Task<bool> PostOneClickUnsubscribeAsync(string url, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !IsAllowedUrl(uri))
        {
            throw new FetchException(FetchFailure.BadUrl);
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, uri)
        {
            Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("List-Unsubscribe", "One-Click")]),
        };
        try
        {
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            return resp.IsSuccessStatusCode;
        }
        catch (HttpRequestException ex) when (ex.InnerException is FetchException fe)
        {
            throw fe;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new FetchException(FetchFailure.Upstream);
        }
    }

    public async Task<FetchedImage> FetchAsync(string url, CancellationToken ct)
    {
        if (_cache.TryGetValue(url, out FetchedImage? hit) && hit is not null)
        {
            return hit;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !IsAllowedUrl(uri))
        {
            throw new FetchException(FetchFailure.BadUrl);
        }

        if (!await _downloads.WaitAsync(TurnWait, ct))
        {
            throw new FetchException(FetchFailure.Upstream); // busy: the browser shows a broken image, the page stays
        }

        try
        {
            return await WithinTimeAsync(t => DownloadAsync(url, uri, t), ct);
        }
        finally
        {
            _downloads.Release();
        }
    }

    private async Task<T> WithinTimeAsync<T>(Func<CancellationToken, Task<T>> fetch, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(MaxTime);
        try
        {
            return await fetch(limit.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or HttpRequestException && !ct.IsCancellationRequested)
        {
            throw new FetchException(FetchFailure.Upstream);
        }
    }

    /// <summary>The body, read by hand: a limit on Content-Length says nothing about an answer that names none (BUG-468).</summary>
    private static async Task<byte[]> ReadBodyAsync(HttpResponseMessage resp, CancellationToken ct)
    {
        if (resp.Content.Headers.ContentLength > MaxBytes)
        {
            throw new FetchException(FetchFailure.TooLarge);
        }

        await using var body = await resp.Content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream(resp.Content.Headers.ContentLength is { } known and > 0 ? (int)known : 0);
        var buf = new byte[81920];
        int n;
        while ((n = await body.ReadAsync(buf, ct)) > 0)
        {
            if (ms.Length + n > MaxBytes)
            {
                throw new FetchException(FetchFailure.TooLarge);
            }

            ms.Write(buf, 0, n);
        }

        return ms.Length == ms.Capacity ? ms.GetBuffer() : ms.ToArray();
    }

    /// <summary>The type of a picture from its first bytes, null when it is none of the common ones.</summary>
    private static string? ImageTypeOf(ReadOnlySpan<byte> b) =>
        b.StartsWith((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]) ? "image/png"
        : b.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) ? "image/jpeg"
        : b.StartsWith("GIF87a"u8) || b.StartsWith("GIF89a"u8) ? "image/gif"
        : b.Length >= 12 && b.StartsWith("RIFF"u8) && b[8..12].SequenceEqual("WEBP"u8) ? "image/webp"
        : null;

    private async Task<FetchedImage> DownloadAsync(string url, Uri uri, CancellationToken ct)
    {
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.Accept.ParseAdd("image/*");
            HttpResponseMessage resp;
            try
            {
                resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (HttpRequestException ex) when (ex.InnerException is FetchException fe)
            {
                throw fe;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                throw new FetchException(FetchFailure.Upstream);
            }

            using (resp)
            {
                if ((int)resp.StatusCode is >= 300 and < 400 && resp.Headers.Location is { } loc)
                {
                    var next = RedirectTarget(uri, loc);
                    if (next is null || !IsAllowedUrl(next))
                    {
                        throw new FetchException(FetchFailure.Forbidden);
                    }

                    uri = next; // the next connection is checked again by ConnectAsync
                    continue;
                }

                if (resp.StatusCode == HttpStatusCode.NotFound)
                {
                    throw new FetchException(FetchFailure.NotFound);
                }

                if (!resp.IsSuccessStatusCode)
                {
                    throw new FetchException(FetchFailure.Upstream);
                }

                var type = (resp.Content.Headers.ContentType?.MediaType ?? "").ToLowerInvariant() switch
                {
                    "image/jpg" or "image/pjpeg" => "image/jpeg",
                    "image/x-png" => "image/png",
                    var t => t,
                };
                var unnamed = type is "application/octet-stream" or "binary/octet-stream"; // what file stores say when nobody named a type
                if (!unnamed && !ImageTypes.Contains(type))
                {
                    throw new FetchException(FetchFailure.NotAnImage);
                }

                var content = await ReadBodyAsync(resp, ct);
                var image = new FetchedImage(content, unnamed ? ImageTypeOf(content) ?? throw new FetchException(FetchFailure.NotAnImage) : type);
                _cache.Set(url, image, new MemoryCacheEntryOptions { Size = image.Content.Length + 256, AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(6) });
                return image;
            }
        }

        throw new FetchException(FetchFailure.Upstream);
    }

    /// <summary>
    /// Certificate revocation data for S/MIME (docs/00 D44): a CRL (GET, redirects followed and checked, cached for an hour) or an
    /// OCSP answer (POST of the request, no redirects), with the same public-address checks as images. Null when there is no
    /// usable answer: revocation then counts as not known, never as good.
    /// </summary>
    public async Task<byte[]?> FetchRevocationAsync(Uri url, byte[]? body, string? contentType, CancellationToken ct)
    {
        if (!IsAllowedUrl(url))
        {
            return null;
        }

        var key = "rev:" + url;
        if (body is null && _cache.TryGetValue(key, out byte[]? hit) && hit is not null)
        {
            return hit;
        }

        var uri = url;
        if (!await _downloads.WaitAsync(TurnWait, ct))
        {
            return null; // as many bytes as an image: the same turns
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(MaxTime);
        try
        {
            for (var hop = 0; hop <= (body is null ? MaxRedirects : 0); hop++)
            {
                using var req = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, uri);
                if (body is not null)
                {
                    req.Content = new ByteArrayContent(body);
                    req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType ?? "application/octet-stream");
                }

                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, limit.Token);
                if (body is null && (int)resp.StatusCode is >= 300 and < 400 && resp.Headers.Location is { } loc)
                {
                    var next = RedirectTarget(uri, loc);
                    if (next is null || !IsAllowedUrl(next))
                    {
                        return null;
                    }

                    uri = next;
                    continue;
                }

                if (!resp.IsSuccessStatusCode)
                {
                    return null;
                }

                var data = await ReadBodyAsync(resp, limit.Token);
                if (body is null)
                {
                    _cache.Set(key, data, new MemoryCacheEntryOptions { Size = data.Length + 256, AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1) });
                }

                return data;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or FetchException && !ct.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            _downloads.Release();
        }

        return null;
    }

    /// <summary>The most of a page a link preview reads: its head is near the start.</summary>
    public const int MaxPageBytes = 256 * 1024;

    /// <summary>The page's declared charset, or UTF-8 when it names none, an unknown one, or one .NET refuses (UTF-7
    /// throws NotSupportedException, which would otherwise end a link preview with an error).</summary>
    internal static System.Text.Encoding PageEncoding(string? charset)
    {
        try
        {
            return charset?.Trim('"') is { Length: > 0 } cs ? System.Text.Encoding.GetEncoding(cs) : System.Text.Encoding.UTF8;
        }
        catch (Exception x) when (x is ArgumentException or NotSupportedException)
        {
            return System.Text.Encoding.UTF8;
        }
    }

    /// <summary>
    /// The first <see cref="MaxPageBytes"/> of an HTML page, with the same address checks and hand-followed redirects as
    /// images; anything but text/html is refused. Decoded with the charset the server declares (UTF-8 otherwise).
    /// </summary>
    public Task<FetchedPage> FetchPageAsync(string url, CancellationToken ct) => WithinTimeAsync(t => ReadPageAsync(url, t), ct);

    private async Task<FetchedPage> ReadPageAsync(string url, CancellationToken ct)
    {
        if (_cache.TryGetValue("page:" + url, out FetchedPage? hit) && hit is not null)
        {
            return hit;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !IsAllowedUrl(uri))
        {
            throw new FetchException(FetchFailure.BadUrl);
        }

        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, uri);
            req.Headers.Accept.ParseAdd("text/html");
            HttpResponseMessage resp;
            try
            {
                resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            }
            catch (HttpRequestException ex) when (ex.InnerException is FetchException fe)
            {
                throw fe;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                throw new FetchException(FetchFailure.Upstream);
            }

            using (resp)
            {
                if ((int)resp.StatusCode is >= 300 and < 400 && resp.Headers.Location is { } loc)
                {
                    var next = RedirectTarget(uri, loc);
                    if (next is null || !IsAllowedUrl(next))
                    {
                        throw new FetchException(FetchFailure.Forbidden);
                    }

                    uri = next;
                    continue;
                }

                if (resp.StatusCode == HttpStatusCode.NotFound)
                {
                    throw new FetchException(FetchFailure.NotFound);
                }

                if (!resp.IsSuccessStatusCode)
                {
                    throw new FetchException(FetchFailure.Upstream);
                }

                if (!string.Equals(resp.Content.Headers.ContentType?.MediaType, "text/html", StringComparison.OrdinalIgnoreCase))
                {
                    throw new FetchException(FetchFailure.NotAPage);
                }

                await using var body = await resp.Content.ReadAsStreamAsync(ct);
                var buf = new byte[MaxPageBytes];
                var read = 0;
                int n;
                while (read < buf.Length && (n = await body.ReadAsync(buf.AsMemory(read), ct)) > 0)
                {
                    read += n; // the rest of a long page is not needed
                }

                var encoding = PageEncoding(resp.Content.Headers.ContentType?.CharSet);
                var page = new FetchedPage(uri, encoding.GetString(buf, 0, read));
                _cache.Set("page:" + url, page, new MemoryCacheEntryOptions { Size = (read * 2) + 256, AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(1) });
                return page;
            }
        }

        throw new FetchException(FetchFailure.Upstream);
    }

    public void Dispose()
    {
        _http.Dispose();
        _cache.Dispose();
        _downloads.Dispose();
    }
}
