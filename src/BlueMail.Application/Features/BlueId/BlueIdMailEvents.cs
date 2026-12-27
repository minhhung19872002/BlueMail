using System.Text.Json;
using BlueID.AspNetCore;
using Hangfire;
using BlueMail.Domain.Mail;
using BlueMail.Domain.Tenants;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Persistence;
using BlueMail.Infrastructure.Security;
using BlueMail.MailStore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BlueMail.Application.Features.BlueId;

/// <summary>
/// What BlueMail does with BlueID's security events (contract 1.18 section 7, docs/13 3.4). The package has already checked
/// the SET, dropped duplicates (jti) and stale ones (bid_seq), and recorded revocations for the API; this handler keeps the
/// mail side in step. Every branch is idempotent: an event delivered twice leaves the same state.
/// </summary>
public sealed class BlueIdMailEvents(BlueMailDbContext db, BlueIdDirectoryMirror mirror, PgMailStore store, ISessionValidator sessions,
    BlueIdMailRevocations marks, IBackgroundJobClient jobs, ILogger<BlueIdMailEvents> log) : IBlueIdEventHandler
{
    public const string LicenseRemoved = "license_removed";

    /// <summary>
    /// Events whose payload says only what changed (contract 7.2): the tenant's directory delta brings the new state. (1.25) a
    /// deleted group is kept 30 days and may come back with group.restored.
    /// </summary>
    public static readonly IReadOnlySet<string> DirectoryEvents = new HashSet<string>(StringComparer.Ordinal)
    {
        "user.updated", "user.enabled", "user.restored", "user.converted", "group.created", "group.updated", "group.deleted",
        "group.restored", "group.membership_changed", "org_unit.created", "org_unit.updated", "org_unit.deleted",
    };

    /// <summary>"urn:blueid:event:user.disabled:v1" or "user.disabled" → "user.disabled".</summary>
    public static string Kind(string type)
    {
        var t = type.StartsWith("urn:blueid:event:", StringComparison.Ordinal) ? type["urn:blueid:event:".Length..] : type;
        var colon = t.LastIndexOf(':');
        return colon > 0 && t[(colon + 1)..].StartsWith('v') ? t[..colon] : t;
    }

    public async Task HandleAsync(BlueIdEvent e, CancellationToken ct)
    {
        switch (Kind(e.Type))
        {
            case "user.created":
                await UserCreatedAsync(e, ct);
                break;
            case "user.license_changed":
                await LicenseChangedAsync(e, ct);
                // The event carries only the change: the directory delta gives the licences the person holds now (a second
                // mail licence kept, a person not in the copy yet), and the sync settles the mailbox from that.
                jobs.Enqueue<Jobs.PeriodicJobs>(j => j.SyncBlueIdTenantAsync(e.TenantId, CancellationToken.None));
                break;
            case "user.disabled" or "user.deleted" or "user.sessions_revoked" or "user.credentials_changed":
                await RevokedAsync(e, ct);
                break;
            case "tenant.suspended":
                await TenantStatusAsync(e.TenantId, TenantStatus.Suspended, ct);
                break;
            case "tenant.resumed":
                await TenantStatusAsync(e.TenantId, TenantStatus.Active, ct);
                break;
            case "tenant.deleted":
                // Contract 7.5: never again, and its data goes (a job; legal holds keep what they hold).
                await TenantStatusAsync(e.TenantId, TenantStatus.Suspended, ct);
                await db.Tenants.IgnoreQueryFilters().Where(t => t.Id == BlueIdKeys.Of(e.TenantId) && t.DeletedAt == null)
                    .ExecuteUpdateAsync(t => t.SetProperty(x => x.DeletedAt, DateTimeOffset.UtcNow), ct);
                jobs.Enqueue<Jobs.PeriodicJobs>(j => j.EraseBlueIdTenantAsync(e.TenantId, CancellationToken.None));
                break;
            case "tenant.domain_verified":
                await DomainAsync(e, verified: true, changed: false, ct);
                break;
            case "tenant.domain_removed":
                await DomainAsync(e, verified: false, changed: false, ct);
                break;
            case "tenant.domain_updated":
                // Contract 1.21: the services using a verified domain changed (docs/13 R9).
                await DomainAsync(e, verified: true, changed: true, ct);
                break;
            case "tenant.subscription_changed":
                await SubscriptionAsync(e, ct);
                break;
            case "group.deleted" when e.Payload.ValueKind == JsonValueKind.Object && e.Payload.TryGetProperty("permanent", out var p) && p.ValueKind == JsonValueKind.True:
                // No restore any more (contract 8.7): a collaboration group's mailbox is emptied; legal holds keep what they hold.
                jobs.Enqueue<Jobs.PeriodicJobs>(j => j.EraseBlueIdGroupAsync(e.TenantId, e.SubjectId, CancellationToken.None));
                jobs.Enqueue<Jobs.PeriodicJobs>(j => j.SyncBlueIdTenantAsync(e.TenantId, CancellationToken.None));
                break;
            case var kind when DirectoryEvents.Contains(kind):
                jobs.Enqueue<Jobs.PeriodicJobs>(j => j.SyncBlueIdTenantAsync(e.TenantId, CancellationToken.None));
                break;
            default:
                // Contract 1: unknown event types are ignored.
                break;
        }
    }

    private async Task UserCreatedAsync(BlueIdEvent e, CancellationToken ct)
    {
        var mail = Str(e.Payload, "mail") ?? Str(e.Payload, "upn");
        if (mail is null)
        {
            return; // a permanently deleted person's old event has no personal fields (contract 7.5a)
        }

        if (string.Equals(Str(e.Payload, "accountType"), "guest", StringComparison.OrdinalIgnoreCase))
        {
            return; // guests are served by their home organisation (D52)
        }

        if (string.Equals(Str(e.Payload, "accountType"), "resource", StringComparison.OrdinalIgnoreCase))
        {
            // A shared mailbox, room or equipment is not a person (BUG-1045). The event leaves out what a room has (capacity, place), so the
            // directory delta makes it, now rather than at the next periodic round.
            jobs.Enqueue<Jobs.PeriodicJobs>(j => j.SyncBlueIdTenantAsync(e.TenantId, CancellationToken.None));
            return;
        }

        await mirror.EnsureUserAsync(new BlueIdPerson(e.SubjectId, e.TenantId, mail, Str(e.Payload, "displayName") ?? mail, null, null, HasMailLicense: false), ct);
    }

    private async Task LicenseChangedAsync(BlueIdEvent e, CancellationToken ct)
    {
        var added = Strings(e.Payload, "added").Intersect(BlueIdDirectoryMirror.MailLicenses).Any();
        var removed = Strings(e.Payload, "removed").Intersect(BlueIdDirectoryMirror.MailLicenses).Any();
        var userId = BlueIdKeys.Of(e.SubjectId);
        var tenantId = BlueIdKeys.Of(e.TenantId);
        if (!await db.Users.IgnoreQueryFilters().AnyAsync(u => u.Id == userId && u.TenantId == tenantId, ct))
        {
            // Not in the copy yet: the directory sync queued after this brings the person and the mailbox.
            log.LogInformation("Licence change for BlueID user {Sub} not in the directory copy yet", e.SubjectId);
            return;
        }

        if (added)
        {
            await Admin.Users.NewMailboxes.ProvisionUserAsync(db, store, tenantId, userId, ct);
            await db.Mailboxes.IgnoreQueryFilters().Where(m => m.TenantId == tenantId && m.OwnerId == userId && m.OwnerKind == MailboxOwnerKind.User && m.LockReason == LicenseRemoved)
                .ExecuteUpdateAsync(u => u.SetProperty(m => m.LockedAt, (DateTimeOffset?)null).SetProperty(m => m.LockReason, (string?)null), ct);
        }
        else if (removed)
        {
            // Locked at once; a second mail licence the person still holds is seen by the directory sync queued after this, which opens it again.
            await db.Mailboxes.IgnoreQueryFilters().Where(m => m.TenantId == tenantId && m.OwnerId == userId && m.OwnerKind == MailboxOwnerKind.User && m.LockedAt == null)
                .ExecuteUpdateAsync(u => u.SetProperty(m => m.LockedAt, e.Toe).SetProperty(m => m.LockReason, LicenseRemoved), ct);
            await sessions.InvalidateUserAsync(userId); // open IMAP/SMTP connections close now
        }
    }

    private async Task RevokedAsync(BlueIdEvent e, CancellationToken ct)
    {
        // The web API already refuses the tokens (the package's revocation list). For IMAP and SMTP submission (contract 7.5):
        // everything of the person ends with a new security stamp; one app password or some sessions end with a mark in Valkey.
        // Open connections re-check when the invalidation channel tells them to.
        var userId = BlueIdKeys.Of(e.SubjectId);
        var kind = Kind(e.Type);
        if (kind is "user.disabled" or "user.deleted" && await mirror.DisableResourceAsync(e.SubjectId, ct))
        {
            return; // a shared mailbox or room (contract 13): locked / out of use; nobody signs in as it
        }

        var credential = kind == "user.credentials_changed" ? Str(e.Payload, "kind") : null;
        var sessionIds = kind == "user.sessions_revoked" ? Strings(e.Payload, "sessionIds").ToList() : [];
        if (credential == "app_password_revoked")
        {
            if (Str(e.Payload, "appPasswordId") is { } app)
            {
                await marks.RevokeAppPasswordAsync(BlueIdKeys.Of(app));
            }
        }
        else if (sessionIds.Count > 0)
        {
            await marks.RevokeSessionsAsync(sessionIds.Select(BlueIdKeys.Of));
        }
        else if (credential is null or "password")
        {
            // A password change also revokes every app password (contract 1.4); adding or removing MFA ends nothing.
            await db.Users.IgnoreQueryFilters().Where(u => u.Id == userId)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.SecurityStamp, Guid.NewGuid().ToString("N")), ct);
        }

        await sessions.InvalidateUserAsync(userId);
        if (Kind(e.Type) == "user.deleted" && e.Payload.ValueKind == JsonValueKind.Object && e.Payload.TryGetProperty("permanent", out var p)
            && p.ValueKind == JsonValueKind.True)
        {
            await db.Users.IgnoreQueryFilters().Where(u => u.Id == userId && u.DeletedAt == null)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.DeletedAt, DateTimeOffset.UtcNow), ct);
            // The data goes in a job (a large mailbox takes longer than this answer may); legal holds keep what they hold.
            jobs.Enqueue<Jobs.PeriodicJobs>(j => j.EraseBlueIdUserAsync(e.TenantId, e.SubjectId, CancellationToken.None));
        }
    }

    /// <summary>
    /// Contract 7.2 (1.19): a mail subscription of the tenant started or changed. Live: the tenant and its directory come over now
    /// (a background job; this answer must stay quick), without waiting for the first person to sign in.
    /// </summary>
    private async Task SubscriptionAsync(BlueIdEvent e, CancellationToken ct)
    {
        if (e.Payload.ValueKind != JsonValueKind.Object || !e.Payload.TryGetProperty("live", out var live) || live.ValueKind != JsonValueKind.True)
        {
            return; // an ended subscription: BlueID stops the tenant's tokens and licences itself (licence events follow)
        }

        await mirror.EnsureTenantAsync(e.TenantId, null, ct);
        jobs.Enqueue<Jobs.PeriodicJobs>(j => j.SyncBlueIdTenantAsync(e.TenantId, CancellationToken.None));
    }

    private async Task TenantStatusAsync(string tid, TenantStatus status, CancellationToken ct)
    {
        var tenantId = BlueIdKeys.Of(tid);
        // A deleted tenant stays out (tenant.deleted is final, contract 7.5).
        var changed = await db.Tenants.IgnoreQueryFilters().Where(t => t.Id == tenantId && t.Status != status && t.DeletedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.Status, status), ct);
        if (changed > 0 && status != TenantStatus.Active)
        {
            foreach (var userId in await db.Users.IgnoreQueryFilters().Where(u => u.TenantId == tenantId).Select(u => u.Id).ToListAsync(ct))
            {
                await sessions.InvalidateUserAsync(userId);
            }
        }
    }

    private async Task DomainAsync(BlueIdEvent e, bool verified, bool changed, CancellationToken ct)
    {
        if (Str(e.Payload, "domain") is not { } raw)
        {
            return;
        }

        var tenantId = await mirror.EnsureTenantAsync(e.TenantId, null, ct);
        if (verified)
        {
            await mirror.EnsureDomainAsync(tenantId, raw, e.Toe, BlueIdDirectoryMirror.MailService(e.Payload), changed, ct);
        }
        else
        {
            await mirror.RemoveDomainAsync(tenantId, raw, ct);
        }
    }

    private static string? Str(JsonElement payload, string name) =>
        payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s
            ? s
            : null;

    private static IEnumerable<string> Strings(JsonElement payload, string name) =>
        payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)
            : [];
}

/// <summary>Contract 7.7: whether BlueMail has started the tenant, its people with a usable mailbox, the mail they store.</summary>
public sealed class BlueIdMailTenantStatus(BlueMailDbContext db) : IBlueIdTenantStatusProvider
{
    public async Task<BlueIdTenantStatus> GetAsync(string tenantId, CancellationToken ct)
    {
        var id = BlueIdKeys.Of(tenantId);
        if (!await db.Tenants.IgnoreQueryFilters().AnyAsync(t => t.Id == id, ct))
        {
            return new BlueIdTenantStatus(false, null, null);
        }

        var mailboxes = db.Mailboxes.IgnoreQueryFilters().Where(m => m.TenantId == id && m.DeletedAt == null);
        var active = await mailboxes.CountAsync(m => m.OwnerKind == MailboxOwnerKind.User && m.LockedAt == null, ct);
        var bytes = await db.Messages.IgnoreQueryFilters().Where(x => x.TenantId == id && x.ExpungedAt == null && x.DeletedAt == null
            && mailboxes.Any(m => m.Id == x.MailboxId)).SumAsync(x => (long?)x.Size, ct) ?? 0; // BUG-221
        return new BlueIdTenantStatus(true, active, bytes);
    }
}
