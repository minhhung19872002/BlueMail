using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using BlueID.AspNetCore;
using BlueMail.Domain.Identity;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Persistence;
using BlueMail.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BlueMail.Application.Features.BlueId;

/// <summary>What one sync of a tenant did (logs and tests).</summary>
public sealed record DirectorySyncResult(string Tid, int People, int Removed, int Skipped, bool FullResync);

/// <summary>
/// BlueMail's copy of each tenant's directory, kept up to date from BlueID (docs/13 B1, contract 1.19 sections 3.4 and 8.5):
/// the tenants BlueMail serves (<c>GET /internal/v1/tenants</c>), then per tenant a client-credentials token with
/// <c>tenant=&lt;tid&gt;</c>, its verified domains and the users delta since the last round. Each person becomes or stays a
/// user of the copy; a mail licence gives a mailbox (and unlocks it), losing it locks the mailbox; a disabled or deleted person
/// gets a new security stamp so open IMAP/SMTP connections end. Events (B2) do the same at once; this sync catches what an
/// event did not say (a new tenant, a missed event, aliases, names). Idempotent: running it twice changes nothing.
/// </summary>
public sealed class BlueIdDirectorySync(BlueMailDbContext db, BlueIdDirectoryMirror mirror, ISessionValidator sessions, IHttpClientFactory http,
    BlueIdTokenClient tokens, IOptions<BlueIdOptions> options, BlueIdSettings settings, IMemoryCache cache, ILogger<BlueIdDirectorySync> log)
{
    private const string Directory = "/directory";

    private string Base => settings.Issuer.TrimEnd('/');

    /// <summary>Every tenant BlueMail serves; failures of one tenant are recorded and do not stop the others.</summary>
    public async Task<IReadOnlyList<DirectorySyncResult>> SyncAllAsync(CancellationToken ct)
    {
        var results = new List<DirectorySyncResult>();
        foreach (var (tid, name) in await ListTenantsAsync(ct))
        {
            try
            {
                results.Add(await SyncTenantAsync(tid, name, ct));
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogWarning(e, "Directory sync of BlueID tenant {Tid} failed; the next run retries", tid);
                await RecordErrorAsync(tid, e.Message, ct);
            }
        }

        return results;
    }

    /// <summary>The tenants BlueID says BlueMail serves (active, with a live subscription to a mail SKU).</summary>
    public async Task<IReadOnlyList<(string Tid, string Name)>> ListTenantsAsync(CancellationToken ct)
    {
        var token = await tokens.GetAsync(Base + Directory, "internal.tenants.read", ct);
        var list = new List<(string, string)>();
        string? cursor = null;
        do
        {
            using var page = await GetAsync(token, "/internal/v1/tenants?top=200" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)), ct);
            var data = Data(page.RootElement);
            foreach (var t in Items(data))
            {
                list.Add((t.GetProperty("id").GetString()!, Str(t, "name") ?? ""));
            }

            cursor = Str(data, "nextCursor");
        }
        while (cursor is not null);

        return list;
    }

    public async Task<DirectorySyncResult> SyncTenantAsync(string tid, string? name, CancellationToken ct)
    {
        var tenantId = await mirror.EnsureTenantAsync(tid, name, ct);
        await SyncDomainsAsync(tenantId, await TenantTokenAsync(tid, ct), ct);

        var state = await db.BlueIdSyncStates.IgnoreQueryFilters().FirstOrDefaultAsync(s => s.TenantId == tenantId, ct);
        if (state is null)
        {
            state = new BlueIdSyncState { TenantId = tenantId, Tid = tid };
            db.BlueIdSyncStates.Add(state);
        }

        var (people, removed, skipped, full) = (0, 0, 0, state.UsersDeltaToken is null);
        var path = "/directory/v1/users/delta" + (state.UsersDeltaToken is null ? "" : "?deltaToken=" + Uri.EscapeDataString(state.UsersDeltaToken));
        while (true)
        {
            JsonDocument page;
            try
            {
                // A large tenant takes longer than one token lives: a fresh one per page (cached until near expiry), and once more
                // after a 401 (BlueID ends a token early when the tenant's subscription changes, contract 3.4).
                try
                {
                    page = await GetAsync(await TenantTokenAsync(tid, ct), path, ct);
                }
                catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Unauthorized)
                {
                    cache.Remove(("bid-dir-token", tid));
                    page = await GetAsync(await TenantTokenAsync(tid, ct), path, ct);
                }
            }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Gone && state.UsersDeltaToken is not null)
            {
                // delta_token_expired (30 days unused): read everything again (contract 8.5).
                log.LogInformation("Users delta token of BlueID tenant {Tid} expired; full resync", tid);
                state.UsersDeltaToken = null;
                full = true;
                path = "/directory/v1/users/delta";
                continue;
            }

            using (page)
            {
                var data = Data(page.RootElement);
                foreach (var item in Items(data))
                {
                    switch (await ApplyAsync(tid, tenantId, item, ct))
                    {
                        case Applied.Person: people++; break;
                        case Applied.Removed: removed++; break;
                        default: skipped++; break;
                    }
                }

                if (Str(data, "nextCursor") is { } next)
                {
                    path = "/directory/v1/users/delta?cursor=" + Uri.EscapeDataString(next);
                    continue;
                }

                state.UsersDeltaToken = Str(data, "deltaToken") ?? state.UsersDeltaToken;
                break;
            }
        }

        state.Tid = tid;
        state.LastSyncAt = DateTimeOffset.UtcNow;
        state.LastError = null;
        await db.SaveChangesAsync(ct);
        log.LogInformation("Directory of BlueID tenant {Tid}: {People} people, {Removed} removed, {Skipped} skipped{Full}", tid, people, removed, skipped,
            full ? " (full)" : "");
        return new DirectorySyncResult(tid, people, removed, skipped, full);
    }

    private enum Applied { Person, Removed, Skipped }

    private async Task<Applied> ApplyAsync(string tid, Guid tenantId, JsonElement u, CancellationToken ct)
    {
        var sub = u.GetProperty("id").GetString()!;
        var userId = BlueIdKeys.Of(sub);
        if (u.TryGetProperty("@removed", out var removed))
        {
            var hard = Str(removed, "reason") == "hardDeleted";
            var changed = await db.Users.IgnoreQueryFilters().Where(x => x.Id == userId && x.TenantId == tenantId && x.DeletedAt == null)
                .ExecuteUpdateAsync(x => x.SetProperty(v => v.Status, UserStatus.Suspended)
                    .SetProperty(v => v.SecurityStamp, Guid.NewGuid().ToString("N"))
                    .SetProperty(v => v.DeletedAt, v => hard ? DateTimeOffset.UtcNow : v.DeletedAt), ct);
            if (changed > 0)
            {
                await sessions.InvalidateUserAsync(userId);
            }

            await mirror.DisableResourceAsync(sub, ct); // a shared mailbox or room that went at BlueID
            return Applied.Removed;
        }

        var email = Str(u, "mail") ?? Str(u, "userPrincipalName");
        if (email is null)
        {
            return Applied.Skipped;
        }

        var enabled = Str(u, "status") is null or "ACTIVE" && (!u.TryGetProperty("accountEnabled", out var on) || on.ValueKind != JsonValueKind.False);
        if (Str(u, "accountType") is "RESOURCE")
        {
            // Shared mailboxes and rooms (contract 1.19 sections 8.6, 13).
            var hasResource = u.TryGetProperty("resource", out var r) && r.ValueKind == JsonValueKind.Object;
            var kind = hasResource ? Str(r, "kind") : null;
            int? capacity = hasResource && r.TryGetProperty("capacity", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var n) ? n : null;
            var location = hasResource ? Str(r, "location") : null;
            return kind is not null && await mirror.EnsureResourceAsync(tid, sub, kind, email, Str(u, "displayName") ?? email, capacity, location, enabled, ct)
                ? Applied.Person
                : Applied.Skipped;
        }

        var licensed = u.TryGetProperty("licenses", out var lic) && lic.ValueKind == JsonValueKind.Array
            && lic.EnumerateArray().Any(l => l.ValueKind == JsonValueKind.String && BlueIdDirectoryMirror.MailLicenses.Contains(l.GetString()));
        await mirror.EnsureUserAsync(new BlueIdPerson(sub, tid, email, Str(u, "displayName") ?? email, Str(u, "locale"), Str(u, "timeZone"), licensed), ct);

        var user = await db.Users.IgnoreQueryFilters().FirstAsync(x => x.Id == userId, ct);
        var active = enabled;
        var revoke = false;
        if (active && user.Status != UserStatus.Active)
        {
            user.Status = UserStatus.Active;
        }
        else if (!active && user.Status == UserStatus.Active)
        {
            user.Status = UserStatus.Suspended;
            user.SecurityStamp = Guid.NewGuid().ToString("N");
            revoke = true;
        }

        await SyncAliasesAsync(tenantId, userId, email, u, ct);
        await db.SaveChangesAsync(ct);

        // The licence decides whether the mailbox may be used (docs/13 3.4); the mail stays either way.
        var mailbox = db.Mailboxes.IgnoreQueryFilters().Where(m => m.TenantId == tenantId && m.OwnerId == userId && m.OwnerKind == MailboxOwnerKind.User && m.DeletedAt == null);
        if (licensed)
        {
            await mailbox.Where(m => m.LockedAt != null && m.LockReason == BlueIdMailEvents.LicenseRemoved)
                .ExecuteUpdateAsync(x => x.SetProperty(m => m.LockedAt, (DateTimeOffset?)null).SetProperty(m => m.LockReason, (string?)null), ct);
        }
        else if (await mailbox.Where(m => m.LockedAt == null)
                     .ExecuteUpdateAsync(x => x.SetProperty(m => m.LockedAt, DateTimeOffset.UtcNow).SetProperty(m => m.LockReason, BlueIdMailEvents.LicenseRemoved), ct) > 0)
        {
            revoke = true;
        }

        if (revoke)
        {
            await sessions.InvalidateUserAsync(userId);
        }

        return Applied.Person;
    }

    /// <summary>BlueID's alias addresses of the person (contract 8.3 <c>addresses</c>) become the copy's aliases; others go.</summary>
    private async Task SyncAliasesAsync(Guid tenantId, Guid userId, string primary, JsonElement u, CancellationToken ct)
    {
        if (!u.TryGetProperty("addresses", out var addrs) || addrs.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var wanted = addrs.EnumerateArray().Where(a => Str(a, "type") == "ALIAS").Select(a => Str(a, "address")?.Trim().ToLowerInvariant())
            .OfType<string>().Where(a => a != primary.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        var current = await db.UserAliases.IgnoreQueryFilters().Where(a => a.UserId == userId && a.DeletedAt == null).ToListAsync(ct);
        foreach (var gone in current.Where(a => !wanted.Contains(a.Email)))
        {
            gone.DeletedAt = DateTimeOffset.UtcNow;
        }

        foreach (var add in wanted.Where(w => current.All(a => a.Email != w)))
        {
            db.UserAliases.Add(new UserAlias { TenantId = tenantId, UserId = userId, Email = add, CanSendAs = true });
        }
    }

    private async Task SyncDomainsAsync(Guid tenantId, string token, CancellationToken ct)
    {
        using var doc = await GetAsync(token, "/directory/v1/domains", ct);
        var data = Data(doc.RootElement);
        var verified = Items(data).Where(d => !d.TryGetProperty("verified", out var v) || v.ValueKind != JsonValueKind.False)
            .Select(d => Str(d, "name")!.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        foreach (var name in verified)
        {
            await mirror.EnsureDomainAsync(tenantId, name, DateTimeOffset.UtcNow, ct);
        }

        // Only domains that came from BlueID go when BlueID no longer lists them.
        var ours = await db.Domains.IgnoreQueryFilters()
            .Where(d => d.TenantId == tenantId && d.DeletedAt == null && d.VerificationToken == BlueIdDirectoryMirror.BlueIdVerified && d.AliasOfDomainId == null)
            .Select(d => d.Domain).ToListAsync(ct);
        foreach (var gone in ours.Where(d => !verified.Contains(d)))
        {
            await mirror.RemoveDomainAsync(tenantId, gone, ct);
        }
    }

    /// <summary>Contract 3.4: client credentials for <c>{issuer}/directory</c> with <c>tenant=&lt;tid&gt;</c>, cached until shortly before expiry.</summary>
    private async Task<string> TenantTokenAsync(string tid, CancellationToken ct)
    {
        if (cache.TryGetValue(("bid-dir-token", tid), out string? cached) && cached is not null)
        {
            return cached;
        }

        var endpoint = await TokenEndpointAsync(ct);
        using var client = http.CreateClient(BlueIdDefaults.HttpClient);
        using var body = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "client_credentials",
            ["client_id"] = options.Value.ClientId ?? settings.ClientId,
            ["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
            ["client_assertion"] = BlueIdTokenClient.CreateAssertion(options.Value, settings.Issuer),
            ["resource"] = Base + Directory,
            ["scope"] = "directory.read.all directory.delta",
            ["tenant"] = tid,
        });
        using var response = await client.PostAsync(endpoint, body, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"BlueID token for tenant {tid}: {(int)response.StatusCode} {Trim(text)}", null, response.StatusCode);
        }

        using var json = JsonDocument.Parse(text);
        var token = json.RootElement.GetProperty("access_token").GetString()!;
        var seconds = json.RootElement.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var s) ? s : 300;
        cache.Set(("bid-dir-token", tid), token, TimeSpan.FromSeconds(Math.Max(30, seconds - 60)));
        return token;
    }

    private async Task<string> TokenEndpointAsync(CancellationToken ct)
    {
        if (cache.TryGetValue("bid-token-endpoint", out string? endpoint) && endpoint is not null)
        {
            return endpoint;
        }

        using var doc = await GetAsync(null, "/.well-known/openid-configuration", ct);
        endpoint = doc.RootElement.GetProperty("token_endpoint").GetString()!;
        cache.Set("bid-token-endpoint", endpoint, TimeSpan.FromHours(1));
        return endpoint;
    }

    private async Task<JsonDocument> GetAsync(string? token, string path, CancellationToken ct)
    {
        using var client = http.CreateClient(BlueIdDefaults.HttpClient);
        using var request = new HttpRequestMessage(HttpMethod.Get, Base + path);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        using var response = await client.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"BlueID {path}: {(int)response.StatusCode} {Trim(text)}", null, response.StatusCode);
        }

        return JsonDocument.Parse(text);
    }

    private async Task RecordErrorAsync(string tid, string error, CancellationToken ct)
    {
        var tenantId = BlueIdKeys.Of(tid);
        db.ChangeTracker.Clear();
        await db.BlueIdSyncStates.IgnoreQueryFilters().Where(s => s.TenantId == tenantId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.LastError, Trim(error)), ct);
    }

    /// <summary>The rows of a list answer: <c>data</c> itself when it is an array, otherwise its <c>items</c> (contract 8.2).</summary>
    private static IEnumerable<JsonElement> Items(JsonElement data) =>
        data.ValueKind == JsonValueKind.Array ? data.EnumerateArray()
        : data.ValueKind == JsonValueKind.Object && data.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array ? items.EnumerateArray()
        : throw new JsonException("Unexpected BlueID list answer: " + Trim(data.GetRawText()));

    /// <summary>BlueID's own APIs answer { success, data } (contract 8.1); discovery and lists may be bare.</summary>
    private static JsonElement Data(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var d) && d.ValueKind is JsonValueKind.Object or JsonValueKind.Array ? d : root;

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    private static string Trim(string s) => s.Length <= 300 ? s : s[..300];
}
