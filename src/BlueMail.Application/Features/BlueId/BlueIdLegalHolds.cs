using System.Net;
using System.Net.Http.Json;
using BlueID.AspNetCore;
using BlueMail.Domain.Compliance;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BlueMail.Application.Features.BlueId;

/// <summary>Somewhere outside BlueMail that must know who is under a legal hold (docs/13 B5). None in embedded mode.</summary>
public interface IExternalLegalHold
{
    /// <summary>Brings the outside record in line with the tenant's holds. Never throws: a failure is retried by the next run.</summary>
    Task SyncTenantAsync(Guid tenantId, CancellationToken ct);

    /// <summary>Every tenant with a hold or an earlier report; renews reports that are getting old.</summary>
    Task SyncAllAsync(CancellationToken ct);
}

/// <summary>
/// Contract 10 <c>PUT /internal/v1/users/{sub}/legal-hold</c>: while a BlueMail hold covers a person, BlueID keeps a minimal record
/// of them even after a permanent delete. BlueMail holds have no end date and the contract takes a date, so BlueMail reports
/// <see cref="Window"/> from now and renews well before it runs out; a released hold is reported as <c>until: null</c>.
/// </summary>
public sealed class BlueIdLegalHolds(BlueMailDbContext db, IHttpClientFactory http, BlueIdTokenClient tokens, BlueIdSettings settings,
    ILogger<BlueIdLegalHolds> log) : IExternalLegalHold
{
    public static readonly TimeSpan Window = TimeSpan.FromDays(365);
    public static readonly TimeSpan RenewWhenLeft = TimeSpan.FromDays(335);
    public const string Scope = "internal.users.legal_hold";

    public async Task SyncAllAsync(CancellationToken ct)
    {
        var tenants = await db.LegalHolds.IgnoreQueryFilters().Where(h => h.ReleasedAt == null && h.DeletedAt == null).Select(h => h.TenantId)
            .Union(db.BlueIdHoldReports.IgnoreQueryFilters().Select(r => r.TenantId)).Distinct().ToListAsync(ct);
        foreach (var t in tenants)
        {
            await SyncTenantAsync(t, ct);
        }
    }

    public async Task SyncTenantAsync(Guid tenantId, CancellationToken ct)
    {
        try
        {
            var held = await HeldUsersAsync(tenantId, ct);
            var reports = await db.BlueIdHoldReports.IgnoreQueryFilters().Where(r => r.TenantId == tenantId).ToDictionaryAsync(r => r.UserId, ct);
            var subs = await db.Users.IgnoreQueryFilters().Where(u => u.TenantId == tenantId && u.BlueIdSub != null && (held.Contains(u.Id) || reports.Keys.Contains(u.Id)))
                .Select(u => new { u.Id, u.BlueIdSub }).ToDictionaryAsync(u => u.Id, u => u.BlueIdSub!, ct);
            var now = DateTimeOffset.UtcNow;
            foreach (var userId in held)
            {
                if (!subs.TryGetValue(userId, out var sub) || (reports.TryGetValue(userId, out var r) && r.Until - now > RenewWhenLeft))
                {
                    continue; // not a BlueID person, or reported recently enough
                }

                var until = now + Window;
                if (await PutAsync(sub, until, ct))
                {
                    if (reports.TryGetValue(userId, out var existing))
                    {
                        existing.Until = until;
                        existing.ReportedAt = now;
                    }
                    else
                    {
                        db.BlueIdHoldReports.Add(new BlueIdHoldReport { UserId = userId, TenantId = tenantId, Until = until, ReportedAt = now });
                    }
                }
            }

            foreach (var gone in reports.Values.Where(r => !held.Contains(r.UserId)))
            {
                if (!subs.TryGetValue(gone.UserId, out var sub) || await PutAsync(sub, null, ct))
                {
                    db.BlueIdHoldReports.Remove(gone);
                }
            }

            await db.SaveChangesAsync(ct);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or DbUpdateException or System.Data.Common.DbException or IOException
                                      // BlueID down: its token client cannot read the discovery document (IDX20803, BUG-115)
                                      or InvalidOperationException or BlueID.AspNetCore.BlueIdException && !ct.IsCancellationRequested)
        {
            log.LogWarning(e, "Could not bring BlueID's legal holds in line for tenant {Tenant}; the next run retries", tenantId);
        }
    }

    /// <summary>People with a mailbox under any active hold, or named by a user / org-unit hold.</summary>
    public async Task<HashSet<Guid>> HeldUsersAsync(Guid tenantId, CancellationToken ct)
    {
        var active = db.LegalHolds.IgnoreQueryFilters().Where(h => h.TenantId == tenantId && h.ReleasedAt == null && h.DeletedAt == null);
        var named = await active.Where(h => h.Scope == HoldScope.User && h.UserId != null).Select(h => h.UserId!.Value).ToListAsync(ct);
        var units = await active.Where(h => h.Scope == HoldScope.OrgUnit && h.OrgUnitId != null).Select(h => h.OrgUnitId!.Value).ToListAsync(ct);
        var inUnits = units.Count == 0 ? [] : await db.Users.IgnoreQueryFilters()
            .Where(u => u.TenantId == tenantId && u.OrgUnitId != null && units.Contains(u.OrgUnitId.Value)).Select(u => u.Id).ToListAsync(ct);
        var byQuery = await (from hm in db.HoldMessages.IgnoreQueryFilters()
                             join h in active on hm.HoldId equals h.Id
                             join m in db.Messages.IgnoreQueryFilters() on hm.MessageId equals m.Id
                             join b in db.Mailboxes.IgnoreQueryFilters() on m.MailboxId equals b.Id
                             where h.Scope == HoldScope.Query && b.OwnerKind == MailboxOwnerKind.User
                             select b.OwnerId).Distinct().ToListAsync(ct);
        return [.. named, .. inUnits, .. byQuery];
    }

    private async Task<bool> PutAsync(string sub, DateTimeOffset? until, CancellationToken ct)
    {
        var token = await tokens.GetAsync(settings.Issuer.TrimEnd('/') + "/directory", Scope, ct);
        using var client = http.CreateClient(BlueIdDefaults.HttpClient);
        using var request = new HttpRequestMessage(HttpMethod.Put, settings.Issuer + "internal/v1/users/" + Uri.EscapeDataString(sub) + "/legal-hold")
        {
            Content = JsonContent.Create(new { until }),
        };
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        using var response = await client.SendAsync(request, ct);
        if (response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.OK)
        {
            return true;
        }

        log.LogWarning("BlueID legal-hold for {Sub} answered {Status}", sub, (int)response.StatusCode);
        return false;
    }
}
