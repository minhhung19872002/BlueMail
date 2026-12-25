using BlueMail.Application.Features.Rules;
using BlueMail.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.Mail;

/// <summary>
/// Whether the From address of a stored or arriving message is its sender's, for what acts on that address (calendar
/// changes, trusted images): never when DMARC failed; an address of the tenant's own domains only when the message came from
/// inside (no MX results) or passed DMARC at the MX, since mail of our own domains never needs the MX (BUG-191, BUG-192,
/// BUG-201). A valid ARC chain is no proof: anyone can seal one with their own domain (BUG-202). Other domains without DMARC
/// count, as everywhere else. A domain shared with another mail system (docs/00 D39) may have no DMARC record: SPF or DKIM of
/// exactly that domain proves a colleague writing from there (BUG-748).
/// </summary>
public static class SenderProof
{
    /// <summary>
    /// The DMARC result of the From address ("pass", "fail", "none"…, null without checks: from inside); "pass" also when its domain has no
    /// DMARC record and SPF or a DKIM signature passed for exactly that domain (BUG-743, BUG-748).
    /// </summary>
    public static string? Result(string? authResults, string? from)
    {
        var dmarc = MailboxRules.Dmarc(authResults);
        if (dmarc != "none" || from?.LastIndexOf('@') is not (int at and > 0))
        {
            return dmarc;
        }

        var domain = BlueMail.Domain.Common.EmailAddress.NormalizeDomainOrSelf(from[(at + 1)..]);
        return UnsubscribeHandler.Vouching(MailboxRules.AuthJson(authResults!)).Domains
            .Any(d => BlueMail.Domain.Common.EmailAddress.NormalizeDomainOrSelf(d).Equals(domain, StringComparison.OrdinalIgnoreCase))
            ? "pass" : dmarc;
    }

    public static async Task<bool> FromProvenAsync(BlueMailDbContext db, Guid tenant, string? from, string? authResults, CancellationToken ct)
    {
        var dmarc = Result(authResults, from);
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
