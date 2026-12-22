using BlueMail.Application.Features.Rules;
using BlueMail.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.Mail;

/// <summary>
/// Whether the From address of a stored or arriving message is its sender's, for what acts on that address (calendar
/// changes, trusted images): never when DMARC failed; an address of the tenant's own domains only when the message came from
/// inside (no MX results) or passed DMARC at the MX, since mail of our own domains never needs the MX (BUG-191, BUG-192,
/// BUG-201). A valid ARC chain is no proof: anyone can seal one with their own domain (BUG-202). Other domains without DMARC
/// count, as everywhere else.
/// </summary>
public static class SenderProof
{
    public static async Task<bool> FromProvenAsync(BlueMailDbContext db, Guid tenant, string? from, string? authResults, CancellationToken ct)
    {
        var dmarc = MailboxRules.Dmarc(authResults);
        if (from is null || dmarc == "fail")
        {
            return false;
        }

        if (authResults is null || dmarc == "pass")
        {
            return true;
        }

        // In its stored (xn--) form: an own IDN domain written in Unicode was not recognised as ours (BUG-379).
        var domain = BlueMail.Domain.Common.EmailAddress.NormalizeDomainOrSelf(from[(from.LastIndexOf('@') + 1)..]);
        return !await IsOwnAsync(db, tenant, domain, ct);
    }

    /// <summary>
    /// One of the tenant's domains or a subdomain of one (stored form): mail of hr.ourdomain from outside without DMARC is as much
    /// "the director writes" as mail of ourdomain, though only the exact domain was recognised (BUG-419).
    /// </summary>
    public static async Task<bool> IsOwnAsync(BlueMailDbContext db, Guid tenant, string domain, CancellationToken ct)
    {
        var lower = domain.ToLowerInvariant();
        var ours = await db.Domains.IgnoreQueryFilters().AsNoTracking().Where(d => d.TenantId == tenant && d.DeletedAt == null).Select(d => d.Domain).ToListAsync(ct);
        return ours.Any(d => lower == d.ToLowerInvariant() || lower.EndsWith("." + d.ToLowerInvariant(), StringComparison.Ordinal));
    }
}
