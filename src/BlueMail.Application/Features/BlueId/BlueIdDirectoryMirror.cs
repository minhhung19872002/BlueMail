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
public sealed class BlueIdDirectoryMirror(BlueMailDbContext db, KeyService keys, PgMailStore store, IMemoryCache cache, ILogger<BlueIdDirectoryMirror> log)
{
    public static readonly string[] MailLicenses = ["mail.standard", "mail.premium"];
    private static readonly TimeSpan Remember = TimeSpan.FromMinutes(5);

    /// <summary>Makes sure the tenant exists (with its own encryption key) and returns its key.</summary>
    public async Task<Guid> EnsureTenantAsync(string tid, string? name, CancellationToken ct)
    {
        var id = BlueIdKeys.Of(tid);
        if (cache.TryGetValue(("bid-tenant", id), out _))
        {
            return id;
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

        cache.Set(("bid-tenant", id), true, Remember);
        return id;
    }

    /// <summary>Creates or refreshes the person's copy; with a mail licence, makes sure they have a mailbox.</summary>
    public async Task<Guid> EnsureUserAsync(BlueIdPerson p, CancellationToken ct)
    {
        var id = BlueIdKeys.Of(p.Sub);
        var fingerprint = (p.Email, p.DisplayName, p.Locale, p.TimeZone, p.HasMailLicense);
        if (cache.TryGetValue(("bid-user", id), out (string, string, string?, string?, bool) seen) && seen == fingerprint)
        {
            return id;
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

        user.BlueIdSub = p.Sub;
        user.PrimaryEmail = email;
        user.DisplayName = string.IsNullOrWhiteSpace(p.DisplayName) ? email : p.DisplayName.Trim();
        user.Locale = p.Locale;
        user.TimeZone = p.TimeZone;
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
            await store.ProvisionMailboxAsync(tenantId, id, MailboxOwnerKind.User, ct);
        }

        cache.Set(("bid-user", id), fingerprint, Remember);
        return id;
    }

    /// <summary>
    /// A domain BlueID verified for the tenant: mail is accepted for it. Ownership is BlueID's; BlueMail keeps only the mail
    /// records (MX, SPF, DKIM, DMARC) from here on. Returns whether a row was added.
    /// </summary>
    public async Task<bool> EnsureDomainAsync(Guid tenantId, string domain, DateTimeOffset verifiedAt, CancellationToken ct)
    {
        var name = domain.Trim().TrimEnd('.').ToLowerInvariant();
        if (await db.Domains.IgnoreQueryFilters().AnyAsync(d => d.TenantId == tenantId && d.Domain == name && d.DeletedAt == null, ct))
        {
            return false;
        }

        var first = !await db.Domains.IgnoreQueryFilters().AnyAsync(d => d.TenantId == tenantId && d.DeletedAt == null, ct);
        db.Domains.Add(new TenantDomain { TenantId = tenantId, Domain = name, IsPrimary = first, VerificationToken = BlueIdVerified, VerifiedAt = verifiedAt });
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>BlueID no longer has the domain for the tenant: mail for it is refused from now on.</summary>
    public async Task RemoveDomainAsync(Guid tenantId, string domain, CancellationToken ct)
    {
        var name = domain.Trim().TrimEnd('.').ToLowerInvariant();
        await db.Domains.IgnoreQueryFilters().Where(d => d.TenantId == tenantId && d.Domain == name && d.DeletedAt == null)
            .ExecuteUpdateAsync(u => u.SetProperty(d => d.DeletedAt, DateTimeOffset.UtcNow), ct);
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
