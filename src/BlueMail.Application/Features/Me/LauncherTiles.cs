using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using BlueID.AspNetCore;
using BlueMail.Application.Common;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Net;
using MediatR;
using Microsoft.Extensions.Logging;

namespace BlueMail.Application.Features.Me;

// The organisation's custom app tiles in the app switcher (P-MAIL-18, BlueAdmin contract 2.5): BlueMail exchanges the person's token
// at BlueID for one of BlueAdmin with scope launcher.read (BlueID contract 1.38 section 3.5: no platform rule, members only) and reads
// GET {BlueAdmin}/api/launcher/tiles. The tiles are an extra: anything wrong there gives no tiles, never an error or a slow page.

/// <summary>A tile as the web gets it; its icon comes through BlueMail (<c>hasIcon</c>), since the page loads images only from itself.</summary>
public sealed record LauncherTileDto(string Id, string Name, string Url, string? Description, bool HasIcon);

public sealed record LauncherTilesDto(IReadOnlyList<LauncherTileDto> Items);

public sealed record GetLauncherTilesQuery(string UserAccessToken) : IRequest<LauncherTilesDto>;

public sealed record GetLauncherTileIconQuery(string Id, string UserAccessToken) : IRequest<FetchedImage>;

public sealed record LauncherTile(string Id, string Name, string Url, string? Description, string? IconUrl);

/// <summary>BlueAdmin's tiles per organisation, kept as long as BlueAdmin says (at most an hour); <see cref="Handler"/> replaces the network in tests.</summary>
public sealed class LauncherTileSource(BmSettings settings, ILogger<LauncherTileSource> log) : IDisposable
{
    public const string Scope = "launcher.read";

    /// <summary>BlueAdmin's own limit (contract 2.5); more is ignored.</summary>
    public const int MaxTiles = 24;

    /// <summary>How long a page may wait for BlueAdmin before it shows the switcher without tiles.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan MaxKeep = TimeSpan.FromHours(1);

    /// <summary>A BlueAdmin that did not answer is tried again after this, not on every page.</summary>
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(5);

    public static HttpMessageHandler? Handler { get; set; }

    private readonly HttpClient shared = new(Network(settings)) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };

    /// <summary>System roots, plus BM_BLUEADMIN_CA_FILE when set (certificate checking stays on, as for BlueID).</summary>
    private static SocketsHttpHandler Network(BmSettings settings)
    {
        var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
        if (settings.AdminCenterCaFile is { } file)
        {
            var ca = X509CertificateLoader.LoadCertificateFromFile(file);
            handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, chain, errors) => BlueIdHttp.Trusted(ca, cert, chain, errors);
        }

        return handler;
    }

    private readonly ConcurrentDictionary<Guid, (IReadOnlyList<LauncherTile> Tiles, DateTimeOffset Until)> kept = new();

    public bool Enabled => settings.AdminCenterUrl is not null && settings.AdminCenterResource is not null;

    public void Dispose() => shared.Dispose();

    /// <summary>Drops what is kept (tests; the next page asks BlueAdmin again).</summary>
    public void Forget() => kept.Clear();

    /// <param name="token">The person's launcher.read token; null when BlueID gives none (a guest, or BlueID refuses).</param>
    public async Task<IReadOnlyList<LauncherTile>> TilesAsync(Guid tenantId, Func<CancellationToken, Task<string?>> token, CancellationToken ct)
    {
        if (!Enabled)
        {
            return [];
        }

        if (kept.TryGetValue(tenantId, out var hit) && hit.Until > DateTimeOffset.UtcNow)
        {
            return hit.Tiles;
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Timeout);
        try
        {
            // The refusal is about this person, not the organisation: nothing is kept.
            var bearer = await token(limit.Token);
            if (bearer is null)
            {
                return [];
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, "/api/launcher/tiles");
            using var res = await SendAsync(req, bearer, limit.Token);
            if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                log.LogWarning("BlueAdmin refused the launcher token ({Status})", (int)res.StatusCode);
                return [];
            }

            res.EnsureSuccessStatusCode();
            await using var body = await res.Content.ReadAsStreamAsync(limit.Token);
            using var doc = await JsonDocument.ParseAsync(body, cancellationToken: limit.Token);
            var tiles = Read(doc.RootElement);
            var keep = res.Headers.CacheControl?.MaxAge is { } age && age < MaxKeep ? age : MaxKeep;
            kept[tenantId] = (tiles, DateTimeOffset.UtcNow + keep);
            return tiles;
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException or BlueIdException
                                    || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            log.LogWarning(e, "No app tiles from BlueAdmin; the switcher shows none for {Retry}", RetryAfterFailure);
            kept[tenantId] = ([], DateTimeOffset.UtcNow + RetryAfterFailure);
            return [];
        }
    }

    /// <summary>Asks BlueAdmin with the person's launcher.read token; the request names only the path.</summary>
    internal async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, string bearer, CancellationToken ct)
    {
        request.RequestUri = new Uri(settings.AdminCenterUrl + request.RequestUri!.OriginalString);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        request.Headers.Accept.ParseAdd("application/json");
        return await (Handler is { } h ? new HttpClient(h, disposeHandler: false) : shared).SendAsync(request, ct);
    }

    /// <summary>BlueAdmin's answer, not trusted further than the page needs: https links only, at most <see cref="MaxTiles"/>.</summary>
    public static IReadOnlyList<LauncherTile> Read(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("BlueAdmin's tiles answer has no items.");
        }

        var tiles = new List<LauncherTile>();
        foreach (var i in items.EnumerateArray())
        {
            if (i.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var id = Text(i, "id");
            var name = Text(i, "name");
            var url = Text(i, "url");
            if (id is null || name is null || !IsHttps(url))
            {
                continue;
            }

            var icon = Text(i, "iconUrl");
            tiles.Add(new LauncherTile(id, name, url!, Text(i, "description"), IsHttps(icon) ? icon : null));
            if (tiles.Count == MaxTiles)
            {
                break;
            }
        }

        return tiles;
    }

    internal static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s.Trim() : null;

    internal static bool IsHttps(string? url) =>
        url is not null && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.Host.Length > 0;
}

/// <summary>The person's launcher.read token of BlueAdmin, exchanged at BlueID for the token BlueMail received from them.</summary>
public sealed class LauncherTiles(BmSettings settings, IBlueIdTokenExchange exchange, LauncherTileSource source, ICurrentUser me, ILogger<LauncherTiles> log)
{
    public Task<IReadOnlyList<LauncherTile>> TilesAsync(string userAccessToken, CancellationToken ct) =>
        source.TilesAsync(me.TenantId, c => TokenAsync(userAccessToken, c), ct);

    /// <summary>Null when BlueID gives none.</summary>
    public async Task<string?> TokenAsync(string userAccessToken, CancellationToken ct)
    {
        if (userAccessToken.Length == 0)
        {
            return null;
        }

        try
        {
            return (await exchange.ExchangeAsync(userAccessToken, settings.AdminCenterResource!, LauncherTileSource.Scope, ct)).AccessToken;
        }
        catch (BlueIdException e)
        {
            // A guest (invalid_grant) or a BlueID without launcher.read yet: nothing from BlueAdmin for this person.
            log.LogInformation(e, "BlueID gave no launcher token");
            return null;
        }
    }
}

public sealed class GetLauncherTilesHandler(LauncherTiles tiles) : IRequestHandler<GetLauncherTilesQuery, LauncherTilesDto>
{
    public async Task<LauncherTilesDto> Handle(GetLauncherTilesQuery q, CancellationToken ct) =>
        new((await tiles.TilesAsync(q.UserAccessToken, ct)).Select(t => new LauncherTileDto(t.Id, t.Name, t.Url, t.Description, t.IconUrl is not null)).ToList());
}

/// <summary>A tile's icon through <see cref="SafeHttpFetcher"/>; 404 when the tile has none or it cannot be fetched (the web shows the initial).</summary>
public sealed class GetLauncherTileIconHandler(LauncherTiles tiles, SafeHttpFetcher fetcher) : IRequestHandler<GetLauncherTileIconQuery, FetchedImage>
{
    public async Task<FetchedImage> Handle(GetLauncherTileIconQuery q, CancellationToken ct)
    {
        var tile = (await tiles.TilesAsync(q.UserAccessToken, ct)).FirstOrDefault(t => t.Id == q.Id);
        if (tile?.IconUrl is not { } url)
        {
            throw AppException.NotFound("icon_not_found");
        }

        try
        {
            return await fetcher.FetchAsync(url, ct);
        }
        catch (FetchException)
        {
            throw AppException.NotFound("icon_not_found");
        }
    }
}
