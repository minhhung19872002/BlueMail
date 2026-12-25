using System.Text.Json;
using BlueMail.Domain.Identity;
using BlueMail.Domain.Mail;
using BlueMail.Domain.Tenants;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Persistence;
using BlueMail.Infrastructure.Security;
using BlueMail.MailStore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace BlueMail.Application.Features.BlueId;

/// <summary>What BlueMail learnt about a person from BlueID (a token or an event): enough for the read-only copy.</summary>
public sealed record BlueIdPerson(string Sub, string Tid, string Email, string DisplayName, string? Locale, string? TimeZone, bool HasMailLicense);

/// <summary>
/// The only writer of the read-only copy of BlueID's directory (docs/00 D38, docs/13 3.2): tenants and people keyed by
/// <see cref="BlueIdKeys"/>, no password or second factor, never edited by a BlueMail screen. Until BlueID lets a platform
/// product read each tenant's directory (docs/13 R5), the copy is filled from the signed-in user's token and from events.
/// A person with a mail licence gets a mailbox (keyed by the derived sub). Safe to call concurrently and repeatedly.
/// </summary>
public sealed class BlueIdDirectoryMirror(BlueMailDbContext db, KeyService keys, PgMailStore store, IMemoryCache cache, ISessionValidator sessions,
    Sending.DkimKeyService dkim, ILogger<BlueIdDirectoryMirror> log, BlueMail.Infrastructure.Audit.AuditWriter audit)
{
    public static readonly string[] MailLicenses = ["mail.standard", "mail.premium"];
    private static readonly TimeSpan Remember = TimeSpan.FromMinutes(5);

    /// <summary>Makes sure the tenant exists (with its own encryption key) and returns its key.</summary>
    public async Task<Guid> EnsureTenantAsync(string tid, string? name, CancellationToken ct)
    {
        var id = BlueIdKeys.Of(tid);
        if (cache.TryGetValue(("bid-tenant", id), out string? known) && (name is null || known == name.Trim()))
        {
            return id;
        }

        if (name is { Length: > 0 })
        {
            // The directory sync knows BlueID's name for the tenant; a tenant first seen in a token or an event got its id.
            await db.Tenants.IgnoreQueryFilters().Where(t => t.Id == id && t.Name != name.Trim())
                .ExecuteUpdateAsync(u => u.SetProperty(t => t.Name, name.Trim()), ct);
        }

        if (!await db.Tenants.IgnoreQueryFilters().AnyAsync(t => t.Id == id, ct))
        {
            var tenant = new Tenant
            {
                Id = id,
                // The code is BlueMail's short name for the tenant; BlueID's tid is unique and opaque.
                Code = ("bid-" + tid).Length <= 64 ? "bid-" + tid : "bid-" + id.ToString("N"),
                Name = string.IsNullOrWhiteSpace(name) ? tid : name.Trim(),
                Kind = TenantKind.Customer,
            };
            tenant.EncryptionKeyWrapped = keys.NewWrappedTenantKey(tenant.Id);
            db.Tenants.Add(tenant);
            await SaveIgnoringRaceAsync(ct);
        }

        cache.Set(("bid-tenant", id), name?.Trim() ?? "", Remember);
        return id;
    }

    /// <summary>The language and time zone BlueMail uses for a person: their own choice in BlueMail, else BlueID's profile (BUG-107).</summary>
    public sealed record Regional(Guid UserId, string? Locale, string? TimeZone);

    private sealed record Seen((string, string, string?, string?, bool) Fingerprint, Regional Regional);

    /// <summary>Creates or refreshes the person's copy; with a mail licence, makes sure they have a mailbox.</summary>
    public async Task<Guid> EnsureUserAsync(BlueIdPerson p, CancellationToken ct) => (await EnsureUserRegionalAsync(p, ct)).UserId;

    /// <summary>Forgets what was remembered of the person, so the next request reads their copy again (after a settings change).</summary>
    public void Forget(Guid userId) => cache.Remove(("bid-user", userId));

    /// <summary><see cref="EnsureUserAsync"/>, also returning the language and time zone in effect.</summary>
    public async Task<Regional> EnsureUserRegionalAsync(BlueIdPerson p, CancellationToken ct)
    {
        var id = BlueIdKeys.Of(p.Sub);
        var fingerprint = (p.Email, p.DisplayName, p.Locale, p.TimeZone, p.HasMailLicense);
        if (cache.TryGetValue(("bid-user", id), out Seen? seen) && seen!.Fingerprint == fingerprint)
        {
            return seen.Regional;
        }

        var tenantId = await EnsureTenantAsync(p.Tid, null, ct);
        var email = p.Email.Trim().ToLowerInvariant();
        var user = await db.Users.IgnoreQueryFilters().FirstOrDefaultAsync(u => u.Id == id, ct);
        if (user is null)
        {
            user = new User
            {
                Id = id, TenantId = tenantId, SecurityStamp = Guid.NewGuid().ToString("N"), Status = UserStatus.Active,
            };
            db.Users.Add(user);
        }
        else if (user.TenantId != tenantId)
        {
            // A sub never moves between tenants (contract 5.3): refuse rather than mix two organisations' data.
            throw new InvalidOperationException($"BlueID user {p.Sub} is already known in another tenant.");
        }
        else if (user.BlueIdAbsentSince is not null)
        {
            // Back after a round that did not list them (restored at BlueID, docs/13 R11): the same copy, mailbox and mail again.
            user.BlueIdAbsentSince = null;
            user.DeletedAt = null;
            user.Status = UserStatus.Active;
        }

        user.BlueIdSub = p.Sub;
        user.PrimaryEmail = email;
        user.DisplayName = string.IsNullOrWhiteSpace(p.DisplayName) ? email : p.DisplayName.Trim();
        if (user.RegionalSettingsChosenAt is null)
        {
            // BlueID's profile is the default; a choice made in BlueMail's settings stays (BUG-107).
            user.Locale = p.Locale;
            user.TimeZone = p.TimeZone;
        }
        try
        {
            await SaveIgnoringRaceAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pg)
        {
            // An address still owned by an embedded-identity account (dev data from before the move, docs/13 3.7).
            log.LogError("BlueID user {Sub} ({Email}) clashes with an existing account ({Constraint}); rebuild the dev database (docs/13 3.7)",
                p.Sub, email, pg.ConstraintName);
            db.ChangeTracker.Clear();
            throw;
        }

        if (p.HasMailLicense)
        {
            await Admin.Users.NewMailboxes.ProvisionUserAsync(db, store, tenantId, id, ct);
        }

        var regional = new Regional(id, user.Locale, user.TimeZone);
        cache.Set(("bid-user", id), new Seen(fingerprint, regional), Remember);
        return regional;
    }

    /// <summary>Lock reason of a shared mailbox whose BlueID resource account is disabled or deleted.</summary>
    public const string ResourceDisabled = "resource_disabled";

    /// <summary>
    /// A BlueID resource account (contract 1.19 sections 8.6, 13): SHARED_MAILBOX becomes a shared mailbox, ROOM a room. An
    /// existing one of the same address in the tenant without a BlueID link is linked (the move of BlueMail's own shared mailboxes
    /// and rooms, contract 13 step 2); otherwise one is made, keyed by the sub. A disabled account locks the mailbox / the room.
    /// Returns false for kinds BlueMail has no use for (EQUIPMENT).
    /// </summary>
    public async Task<bool> EnsureResourceAsync(string tid, string sub, string kind, string email, string name, int? capacity, string? location, bool enabled,
        CancellationToken ct, string? ownerSub = null)
    {
        var tenantId = await EnsureTenantAsync(tid, null, ct);
        var address = email.Trim().ToLowerInvariant();
        var display = string.IsNullOrWhiteSpace(name) ? address : name.Trim();
        switch (kind)
        {
            case "SHARED_MAILBOX":
            {
                var box = await db.SharedMailboxes.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.BlueIdSub == sub && x.DeletedAt == null, ct)
                          ?? await db.SharedMailboxes.IgnoreQueryFilters()
                              .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.Email == address && x.BlueIdSub == null && x.DeletedAt == null, ct);
                if (box is null)
                {
                    box = new SharedMailbox { Id = BlueIdKeys.Of(sub), TenantId = tenantId };
                    db.SharedMailboxes.Add(box);
                }

                box.BlueIdSub = sub;
                box.Email = address;
                box.Name = display;
                await db.SaveChangesAsync(ct);
                await ConvertPersonAsync(tenantId, box.Id, ownerSub, ct);
                await store.ProvisionMailboxAsync(tenantId, box.Id, MailboxOwnerKind.Shared, ct);
                await LockSharedAsync(tenantId, box.Id, !enabled, ct);
                return true;
            }

            case "ROOM":
            {
                var room = await db.Rooms.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.BlueIdSub == sub && x.DeletedAt == null, ct)
                           ?? await db.Rooms.IgnoreQueryFilters()
                               .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.Email == address && x.BlueIdSub == null && x.DeletedAt == null, ct);
                if (room is null)
                {
                    room = new BlueMail.Domain.Calendar.Room { Id = BlueIdKeys.Of(sub), TenantId = tenantId };
                    db.Rooms.Add(room);
                }

                room.BlueIdSub = sub;
                room.Email = address;
                room.Name = display;
                room.Capacity = capacity;
                room.Location = location;
                room.Disabled = !enabled;
                await db.SaveChangesAsync(ct);
                return true;
            }

            default:
                return false;
        }
    }

    /// <summary>
    /// BlueID turned a person into a shared mailbox (contract 1.24, <c>user.converted</c>; BlueAdmin's leaver step convertToShared, docs/13
    /// R10): the person's mailbox becomes the shared one with all its mail, labels and UIDs (same owner id, the sub's key), the person no
    /// longer signs in, uses shared mailboxes or appears in the directory copy. Not an erasure (D40): the mail stays. A licence-removal lock
    /// is lifted (shared mailboxes hold no licence). The owner at BlueID (<c>managerId</c>) gets full access, so the mail can be read.
    /// </summary>
    private async Task ConvertPersonAsync(Guid tenantId, Guid id, string? ownerSub, CancellationToken ct)
    {
        var person = await db.Users.IgnoreQueryFilters().FirstOrDefaultAsync(u => u.Id == id && u.TenantId == tenantId && u.DeletedAt == null, ct);
        if (person is null)
        {
            return;
        }

        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await db.Mailboxes.IgnoreQueryFilters().Where(x => x.TenantId == tenantId && x.OwnerId == id && x.OwnerKind == MailboxOwnerKind.User && x.DeletedAt == null)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.OwnerKind, MailboxOwnerKind.Shared), ct);
            await db.Mailboxes.IgnoreQueryFilters().Where(x => x.TenantId == tenantId && x.OwnerId == id && x.LockReason == BlueIdMailEvents.LicenseRemoved)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.LockedAt, (DateTimeOffset?)null).SetProperty(x => x.LockReason, (string?)null), ct);
            await db.SharedMailboxMembers.IgnoreQueryFilters().Where(x => x.TenantId == tenantId && x.UserId == id).ExecuteDeleteAsync(ct);
            // The leaver's rules would keep trashing or filing the shared mailbox's mail, and its rules pages are only the person's own:
            // nobody could see or remove them. Turned off, kept (BUG-413).
            await db.Filters.IgnoreQueryFilters().Where(f => f.TenantId == tenantId && f.UserId == id && f.IsEnabled)
                .ExecuteUpdateAsync(u => u.SetProperty(f => f.IsEnabled, false), ct);
            person.Status = UserStatus.Suspended;
            person.DeletedAt = DateTimeOffset.UtcNow;
            person.SecurityStamp = Guid.NewGuid().ToString("N");
            // Who was let into the person's mailbox goes on with the shared one (P-MAIL-19); the person's own access elsewhere ends.
            var delegates = await db.MailboxDelegates.IgnoreQueryFilters().AsNoTracking().Where(x => x.TenantId == tenantId && x.OwnerUserId == id && x.DeletedAt == null).ToListAsync(ct);
            var newOwner = ownerSub is null ? (Guid?)null : BlueIdKeys.Of(ownerSub);
            foreach (var d in delegates)
            {
                var also = d.UserId == newOwner; // the owner at BlueID gets full access below
                db.SharedMailboxMembers.Add(new SharedMailboxMember
                {
                    TenantId = tenantId, SharedMailboxId = id, UserId = d.UserId, CanRead = d.CanRead || also, CanSendAs = d.CanSendAs || also, CanSendOnBehalf = d.CanSendOnBehalf,
                });
            }

            await db.MailboxDelegates.IgnoreQueryFilters().Where(x => x.TenantId == tenantId && (x.OwnerUserId == id || x.UserId == id)).ExecuteDeleteAsync(ct);
            if (newOwner is { } owner && owner != id && delegates.All(d => d.UserId != owner)
                && await db.Users.IgnoreQueryFilters().AnyAsync(u => u.Id == owner && u.TenantId == tenantId && u.DeletedAt == null, ct)
                && !await db.SharedMailboxMembers.IgnoreQueryFilters().AnyAsync(x => x.SharedMailboxId == id && x.UserId == owner, ct))
            {
                db.SharedMailboxMembers.Add(new SharedMailboxMember { TenantId = tenantId, SharedMailboxId = id, UserId = owner, CanSendAs = true });
            }

            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }

        await sessions.InvalidateUserAsync(id);
        if (ownerSub is not null)
        {
            await sessions.InvalidateUserAsync(BlueIdKeys.Of(ownerSub)); // what a session may open was decided at sign-in
        }

        log.LogInformation("BlueID person {UserId} became a shared mailbox; the mailbox was kept", id);
    }

    /// <summary>The resource account of this sub is disabled or gone: its shared mailbox is locked, its room out of use.</summary>
    public async Task<bool> DisableResourceAsync(string sub, CancellationToken ct)
    {
        var box = await db.SharedMailboxes.IgnoreQueryFilters().Where(x => x.BlueIdSub == sub && x.DeletedAt == null)
            .Select(x => new { x.TenantId, x.Id }).FirstOrDefaultAsync(ct);
        if (box is not null)
        {
            await LockSharedAsync(box.TenantId, box.Id, true, ct);
        }

        var rooms = await db.Rooms.IgnoreQueryFilters().Where(x => x.BlueIdSub == sub && x.DeletedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(r => r.Disabled, true), ct);
        return box is not null || rooms > 0;
    }

    private Task<int> LockSharedAsync(Guid tenantId, Guid ownerId, bool locked, CancellationToken ct)
    {
        var boxes = db.Mailboxes.IgnoreQueryFilters()
            .Where(m => m.TenantId == tenantId && m.OwnerId == ownerId && m.OwnerKind == MailboxOwnerKind.Shared && m.DeletedAt == null);
        return locked
            ? boxes.Where(m => m.LockedAt == null).ExecuteUpdateAsync(u => u.SetProperty(m => m.LockedAt, DateTimeOffset.UtcNow).SetProperty(m => m.LockReason, ResourceDisabled), ct)
            : boxes.Where(m => m.LockReason == ResourceDisabled)
                .ExecuteUpdateAsync(u => u.SetProperty(m => m.LockedAt, (DateTimeOffset?)null).SetProperty(m => m.LockReason, (string?)null), ct);
    }

    /// <summary>
    /// A domain BlueID verified for the tenant: mail is accepted for it. Ownership is BlueID's; BlueMail keeps only the mail
    /// records (MX, SPF, DKIM, DMARC) from here on. Returns whether a row was added.
    /// </summary>
    /// <param name="email">
    /// Contract 1.21 <c>supportedServices</c> (docs/13 R9): false = the domain's mail is elsewhere, so an address nobody here takes is
    /// sent on by its MX (docs/00 D39 <c>INTERNAL_RELAY</c>); true = BlueMail holds its mail; null = BlueID did not say (nothing changes).
    /// It is the routing of a domain when it arrives. Later only <paramref name="changed"/> (<c>tenant.domain_updated</c>, a change made at
    /// BlueID) applies it again; otherwise the tenant administrator's choice of routing stays (D39).
    /// </param>
    public async Task<bool> EnsureDomainAsync(Guid tenantId, string domain, DateTimeOffset verifiedAt, bool? email, bool changed, CancellationToken ct)
    {
        var name = domain.Trim().TrimEnd('.').ToLowerInvariant();
        var row = await db.Domains.IgnoreQueryFilters().FirstOrDefaultAsync(d => d.TenantId == tenantId && d.Domain == name && d.DeletedAt == null, ct);
        if (row is null)
        {
            // BlueID proved the domain for this tenant. A claim of another tenant without proof (an administrator can add any free
            // domain) blocked it for ever: the insert hit the unique index and the whole directory sync failed (BUG-402). It ends;
            // a domain another tenant proved stays theirs, and this one is skipped without stopping the sync.
            var other = await db.Domains.IgnoreQueryFilters().FirstOrDefaultAsync(d => d.TenantId != tenantId && d.Domain == name && d.DeletedAt == null, ct);
            if (other is { VerifiedAt: not null })
            {
                log.LogWarning("Domain {Domain} verified at BlueID for tenant {Tenant} is verified for tenant {Other} here: not taken over", name, tenantId, other.TenantId);
                return false;
            }

            if (other is not null)
            {
                var now = DateTimeOffset.UtcNow;
                other.DeletedAt = now;
                await db.DkimKeys.IgnoreQueryFilters().Where(k => k.DomainId == other.Id && k.DeletedAt == null)
                    .ExecuteUpdateAsync(k => k.SetProperty(x => x.DeletedAt, now), ct);
                await db.SaveChangesAsync(ct);
                // In the trail of the tenant that loses it (BUG-405): its administrators see where their domain went.
                await audit.WriteAsync(new BlueMail.Infrastructure.Audit.AuditEntry("domain.released", BlueMail.Domain.Audit.AuditResult.Success, other.TenantId,
                    Entity: "domain", EntityId: other.Id.ToString(), OldValueJson: System.Text.Json.JsonSerializer.Serialize(new { domain = name, verifiedForTenant = tenantId })), ct);
                log.LogWarning("Domain {Domain} verified at BlueID for tenant {Tenant}: the unproven claim of tenant {Other} is released", name, tenantId, other.TenantId);
            }
        }

        if (row is not null)
        {
            if (row.VerifiedAt is null)
            {
                // Added here before BlueID verified it: BlueID's proof counts (it stayed unverified, its mail refused, BUG-402).
                row.VerifiedAt = verifiedAt;
                await db.SaveChangesAsync(ct);
            }

            var routing = (email, changed) switch
            {
                (false, true) => DomainMailRouting.InternalRelay,
                (true, true) => DomainMailRouting.Authoritative,
                _ => row.MailRouting,
            };
            if (routing != row.MailRouting && row.AliasOfDomainId == null)
            {
                row.MailRouting = routing;
                await db.SaveChangesAsync(ct);
                log.LogInformation("Domain {Domain} of tenant {Tenant}: mail routing {Routing} (BlueID supportedServices)", name, tenantId, routing);
            }

            // Domains mirrored before BUG-123 was fixed get their key at the next sync.
            if (row.AliasOfDomainId == null && !await db.DkimKeys.IgnoreQueryFilters().AnyAsync(k => k.DomainId == row.Id && k.DeletedAt == null, ct))
            {
                (await dkim.GetOrCreateAsync(tenantId, name, ct))?.Rsa.Dispose();
            }

            return false;
        }

        var first = !await db.Domains.IgnoreQueryFilters().AnyAsync(d => d.TenantId == tenantId && d.DeletedAt == null, ct);
        db.Domains.Add(new TenantDomain
        {
            TenantId = tenantId, Domain = name, IsPrimary = first, VerificationToken = BlueIdVerified, VerifiedAt = verifiedAt,
            MailRouting = email == false ? DomainMailRouting.InternalRelay : DomainMailRouting.Authoritative,
        });
        await db.SaveChangesAsync(ct);

        // Its DKIM key at once, as for a domain the administrator adds (BUG-123): the Domains page shows the record to publish, and
        // mail from the domain (notifications included) can pass DMARC before anybody has sent a message from it.
        (await dkim.GetOrCreateAsync(tenantId, name, ct))?.Rsa.Dispose();

        return true;
    }

    /// <summary>Contract 1.21: whether a domain's <c>supportedServices</c> include mail (unknown values are ignored); null when absent.</summary>
    public static bool? MailService(JsonElement domain) =>
        domain.ValueKind == JsonValueKind.Object && domain.TryGetProperty("supportedServices", out var s) && s.ValueKind == JsonValueKind.Array
            ? s.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String && x.GetString() == "email")
            : null;

    /// <summary>BlueID no longer has the domain for the tenant: mail for it is refused from now on.</summary>
    public async Task RemoveDomainAsync(Guid tenantId, string domain, CancellationToken ct)
    {
        var name = domain.Trim().TrimEnd('.').ToLowerInvariant();
        if (await db.Domains.IgnoreQueryFilters().Where(d => d.TenantId == tenantId && d.Domain == name && d.DeletedAt == null)
                .ExecuteUpdateAsync(u => u.SetProperty(d => d.DeletedAt, DateTimeOffset.UtcNow), ct) > 0)
        {
            // No person here did it, but the administrators must find why and since when the domain's mail is refused (BUG-575).
            await audit.WriteAsync(new BlueMail.Infrastructure.Audit.AuditEntry("domain.delete", BlueMail.Domain.Audit.AuditResult.Success, tenantId,
                Entity: "domain", EntityId: name, NewValueJson: """{"by":"BlueID"}"""), ct);
        }
    }

    /// <summary>The verification token of domains BlueID verified (BlueMail did not ask for a TXT record).</summary>
    public const string BlueIdVerified = "blueid";

    private async Task SaveIgnoringRaceAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: var c }
                                           && c is not null && c.StartsWith("pk_", StringComparison.Ordinal))
        {
            // Another request created the same row a moment earlier: that row is the one we wanted.
            db.ChangeTracker.Clear();
        }
    }
}
