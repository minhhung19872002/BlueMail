using BlueMail.Domain.Common;
using BlueMail.Domain.Identity;
using BlueMail.Domain.Mail;
using BlueMail.Domain.Tenants;
using BlueMail.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.MailStore;

public enum RecipientStatus { Ok, NotOurDomain, Unknown, TenantSuspended, OverQuota, MailboxDisabled, NotYetProvisioned }

/// <summary>An address in the shared directory (BlueID <c>by-address</c>, contract 10): a person (Sub) or a group with mail (GroupId).</summary>
public sealed record DirectoryAddress(string? Sub, string? GroupId, string Tid, string? Status, string Primary, bool IsAlias);

/// <summary>Who owns an address when BlueMail's copy of the directory does not know it (docs/13 3.5). Null: nobody.</summary>
public interface IAddressDirectory
{
    Task<DirectoryAddress?> FindAsync(string address, CancellationToken ct);

    /// <summary>The tenant key BlueMail uses for a directory tenant id (docs/00 D38).</summary>
    Guid TenantKey(string tid);
}

/// <summary>Where mail for one RCPT TO goes: one or more mailboxes of one tenant.</summary>
/// <remarks>For a group: <see cref="GroupId"/> (posting rules) and the external members' addresses (sent on through the queue).</remarks>
public sealed record ResolvedRecipient(RecipientStatus Status, Guid TenantId, string Address, IReadOnlyList<Guid> MailboxIds, string? Kind = null,
    Guid? GroupId = null, IReadOnlyList<string>? ExternalMembers = null);

/// <summary>
/// RCPT validation (PROMPT 2.1 step 3): only verified domains of an active tenant, and only addresses that exist
/// (user, alias, group, shared mailbox, catch-all). Unknown addresses are refused at RCPT - never accepted and
/// bounced later. Sub-addresses ("lan+news@") deliver to the base address. Lookups run before the tenant is known,
/// so each query binds the tenant of the domain explicitly.
/// </summary>
public sealed class RecipientResolver(BlueMailDbContext db, IAddressDirectory? directory = null)
{
    public const int MaxGroupExpansionDepth = 3;

    public Task<ResolvedRecipient> ResolveAsync(string address, long declaredSize, CancellationToken ct) => ResolveAsync(address, declaredSize, catchAll: true, ct);

    private async Task<ResolvedRecipient> ResolveAsync(string address, long declaredSize, bool catchAll, CancellationToken ct)
    {
        if (!EmailAddress.TryParse(address, out var parsed))
        {
            return new ResolvedRecipient(RecipientStatus.Unknown, Guid.Empty, address, []);
        }

        var email = parsed.Value;
        var domain = await db.Domains.IgnoreQueryFilters().AsNoTracking()
            .Where(d => d.Domain == email.Domain && d.DeletedAt == null && d.VerifiedAt != null)
            .Select(d => new
            {
                d.TenantId, d.CatchAllTarget, d.MailRouting, Status = db.Tenants.IgnoreQueryFilters().Where(t => t.Id == d.TenantId).Select(t => t.Status).First(),
                Temporary = db.Tenants.IgnoreQueryFilters().Where(t => t.Id == d.TenantId).Select(t => t.SuspendTemporary).First(),
                AliasOf = db.Domains.IgnoreQueryFilters().Where(t => t.Id == d.AliasOfDomainId && t.DeletedAt == null).Select(t => t.Domain).FirstOrDefault(),
            })
            .FirstOrDefaultAsync(ct);
        if (domain is null)
        {
            return new ResolvedRecipient(RecipientStatus.NotOurDomain, Guid.Empty, email.Value, []);
        }

        if (domain.Status == TenantStatus.Suspended)
        {
            return new ResolvedRecipient(RecipientStatus.TenantSuspended, domain.TenantId, email.Value, [], domain.Temporary ? "temporary" : "permanent");
        }

        var local = email.LocalPart;
        var plus = local.IndexOf('+', StringComparison.Ordinal);
        // Domain alias (PROMPT 7.2): local@alias-domain is local@target-domain.
        var home = domain.AliasOf ?? email.Domain;
        // Internal relay (docs/00 D39): the domain's other mailboxes are elsewhere, so the address goes out by the domain's MX.
        var relay = domain.MailRouting == DomainMailRouting.InternalRelay;
        var candidates = plus > 0 ? new[] { local + "@" + home, local[..plus] + "@" + home } : [local + "@" + home];
        foreach (var candidate in candidates)
        {
            var r = await ResolveExactAsync(domain.TenantId, candidate, 0, ct);
            if (r is not null)
            {
                if (relay && r.Status == RecipientStatus.MailboxDisabled)
                {
                    break; // without the mail licence here the person's mail is at the other system (BUG-740)
                }

                return await WithQuotaAsync(domain.AliasOf is null ? r : r with { Address = email.Value }, declaredSize, ct);
            }
        }

        // Before the catch-all: what BlueID knows is somebody's address, and their mail must not land in another person's mailbox.
        if (directory is not null)
        {
            foreach (var candidate in candidates)
            {
                if (await FromDirectoryAsync(domain.TenantId, candidate, declaredSize, relay, ct) is { } known)
                {
                    return known with { Address = email.Value };
                }
            }
        }

        if (catchAll && domain.CatchAllTarget is { } target)
        {
            // As any recipient (an address of an alias domain, "lan+lost@", an alias only BlueID knows; its quota), but no further catch-all.
            var r = await ResolveAsync(target, declaredSize, catchAll: false, ct);
            if (r.TenantId == domain.TenantId && r.Status is not (RecipientStatus.Unknown or RecipientStatus.NotOurDomain))
            {
                return r with { Address = email.Value, Kind = "catch-all" };
            }
        }

        return relay
            ? new ResolvedRecipient(RecipientStatus.NotOurDomain, Guid.Empty, email.Value, [])
            : new ResolvedRecipient(RecipientStatus.Unknown, domain.TenantId, email.Value, []);
    }

    private async Task<ResolvedRecipient?> ResolveExactAsync(Guid tenant, string email, int depth, CancellationToken ct)
    {
        var userId = await db.Users.IgnoreQueryFilters().AsNoTracking()
            .Where(u => u.TenantId == tenant && u.PrimaryEmail == email && u.DeletedAt == null && u.Status != UserStatus.Deleted)
            .Select(u => (Guid?)u.Id).FirstOrDefaultAsync(ct)
            ?? await db.UserAliases.IgnoreQueryFilters().AsNoTracking()
                .Where(a => a.TenantId == tenant && a.Email == email && a.DeletedAt == null)
                .Select(a => (Guid?)a.UserId).FirstOrDefaultAsync(ct);
        if (userId is { } uid)
        {
            var mailbox = await MailboxOfAsync(tenant, uid, ct);
            if (mailbox is null && await LockedAsync(tenant, uid, ct))
            {
                return new ResolvedRecipient(RecipientStatus.MailboxDisabled, tenant, email, [], "user"); // mail licence taken away (docs/13 3.4)
            }

            return mailbox is null ? null : new ResolvedRecipient(RecipientStatus.Ok, tenant, email, [mailbox.Value], "user");
        }

        var sharedId = await db.SharedMailboxes.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.TenantId == tenant && s.Email == email && s.DeletedAt == null && s.GroupId == null) // a group's own is below, with its posting rules
            .Select(s => (Guid?)s.Id).FirstOrDefaultAsync(ct);
        if (sharedId is { } sid)
        {
            var mailbox = await MailboxOfAsync(tenant, sid, ct);
            return mailbox is null ? null : new ResolvedRecipient(RecipientStatus.Ok, tenant, email, [mailbox.Value], "shared");
        }

        var group = await db.Groups.IgnoreQueryFilters().AsNoTracking()
            .Where(g => g.TenantId == tenant && (g.Email == email || g.BlueIdAliases.Contains(email)) && g.DeletedAt == null)
            .OrderBy(g => g.Email != email).Select(g => new { g.Id, g.Type, g.CopyToMembers }).FirstOrDefaultAsync(ct);
        if (group is not null && depth < MaxGroupExpansionDepth)
        {
            var gid = group.Id;
            // Group expansion at delivery (PROMPT 7.3): internal members' mailboxes. External members go through the
            // outbound queue (Phase 5); a group with only external members is still a valid recipient.
            var memberUsers = await db.GroupMembers.IgnoreQueryFilters().AsNoTracking()
                .Where(m => m.TenantId == tenant && m.GroupId == gid && m.DeletedAt == null && m.UserId != null)
                .Select(m => m.UserId!.Value).ToListAsync(ct);
            var mailboxes = await db.Mailboxes.IgnoreQueryFilters().AsNoTracking()
                .Where(m => m.TenantId == tenant && memberUsers.Contains(m.OwnerId) && m.DeletedAt == null && m.LockedAt == null) // docs/13 3.4 (BUG-110)
                .Select(m => m.Id).ToListAsync(ct);
            if (group.Type == GroupType.Collaboration)
            {
                // Its shared mailbox (P-MAIL-27), and the members' own only when the group sends them copies. People outside, and members
                // whose mail is elsewhere, cannot open that mailbox: they always get theirs.
                var own = await db.Mailboxes.IgnoreQueryFilters().AsNoTracking()
                    .Where(m => m.TenantId == tenant && m.DeletedAt == null && m.LockedAt == null
                                && db.SharedMailboxes.IgnoreQueryFilters().Any(s => s.Id == m.OwnerId && s.TenantId == tenant && s.GroupId == gid && s.DeletedAt == null))
                    .Select(m => m.Id).ToListAsync(ct);
                mailboxes = group.CopyToMembers || own.Count == 0 ? [.. own, .. mailboxes] : own; // never to nobody while the mailbox is being made
            }

            var external = await db.GroupMembers.IgnoreQueryFilters().AsNoTracking()
                .Where(m => m.TenantId == tenant && m.GroupId == gid && m.DeletedAt == null && m.ExternalEmail != null).Select(m => m.ExternalEmail!).ToListAsync(ct);
            // Members whose mailbox is at the other mail system of a shared domain: they were left out without a word (BUG-740).
            var elsewhere = await db.Users.IgnoreQueryFilters().AsNoTracking()
                .Where(u => u.TenantId == tenant && memberUsers.Contains(u.Id) && u.DeletedAt == null && u.Status != UserStatus.Deleted
                            && !db.Mailboxes.IgnoreQueryFilters().Any(m => m.TenantId == tenant && m.OwnerId == u.Id && m.DeletedAt == null && m.LockedAt == null)
                            && db.Domains.IgnoreQueryFilters().Any(d => d.TenantId == tenant && d.DeletedAt == null && d.VerifiedAt != null
                                && d.MailRouting == DomainMailRouting.InternalRelay && u.PrimaryEmail.EndsWith("@" + d.Domain)))
                .Select(u => u.PrimaryEmail).ToListAsync(ct);
            return new ResolvedRecipient(RecipientStatus.Ok, tenant, email, mailboxes, "group", gid,
                external.Union(elsewhere, StringComparer.OrdinalIgnoreCase).ToList());
        }

        return null;
    }

    /// <summary>A usable mailbox of the owner: not deleted, not locked (docs/13 3.4: a locked mailbox receives nothing).</summary>
    private Task<Guid?> MailboxOfAsync(Guid tenant, Guid owner, CancellationToken ct) =>
        db.Mailboxes.IgnoreQueryFilters().AsNoTracking()
            .Where(m => m.TenantId == tenant && m.OwnerId == owner && m.DeletedAt == null && m.LockedAt == null).Select(m => (Guid?)m.Id).FirstOrDefaultAsync(ct);

    private Task<bool> LockedAsync(Guid tenant, Guid owner, CancellationToken ct) =>
        db.Mailboxes.IgnoreQueryFilters().AsNoTracking().AnyAsync(m => m.TenantId == tenant && m.OwnerId == owner && m.DeletedAt == null && m.LockedAt != null, ct);

    /// <summary>
    /// The address is not in the copy: BlueID may know it (an alias added there, or a person who has not used BlueMail yet).
    /// An alias goes to its primary address; a person without a mailbox here gets a temporary failure, so the sender retries
    /// until the mailbox exists (first sign-in or licence event); a person turned off receives only in a mailbox already here (docs/00 D41). On an internal relay domain only
    /// an alias of a mailbox here counts: anyone else's mail is at the other mail system.
    /// </summary>
    private async Task<ResolvedRecipient?> FromDirectoryAsync(Guid tenant, string email, long declaredSize, bool relay, CancellationToken ct)
    {
        DirectoryAddress? found;
        try
        {
            found = await directory!.FindAsync(email, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // BlueID cannot answer now (down, restarting, its discovery document or token unavailable, a timeout): a temporary
            // failure, never "no such user" for someone who may exist, and never a dropped SMTP connection (BUG-115).
            return new ResolvedRecipient(RecipientStatus.NotYetProvisioned, tenant, email, []);
        }

        if (found is null || directory.TenantKey(found.Tid) != tenant)
        {
            return null;
        }

        if (relay)
        {
            return !found.Primary.Equals(email, StringComparison.OrdinalIgnoreCase) && await ResolveExactAsync(tenant, found.Primary.ToLowerInvariant(), 0, ct) is { Status: RecipientStatus.Ok } own
                ? await WithQuotaAsync(own with { Address = email }, declaredSize, ct)
                : null;
        }

        if (!found.Primary.Equals(email, StringComparison.OrdinalIgnoreCase) && await ResolveExactAsync(tenant, found.Primary.ToLowerInvariant(), 0, ct) is { } primary)
        {
            return await WithQuotaAsync(primary with { Address = email }, declaredSize, ct);
        }

        if (found.Status is { } st && !st.Equals("active", StringComparison.OrdinalIgnoreCase))
        {
            // Turned off and no mailbox here to keep their mail: nothing will come to receive it (a mailbox here receives, docs/00 D41).
            return new ResolvedRecipient(RecipientStatus.MailboxDisabled, tenant, email, []);
        }

        return found.Sub is null ? null : new ResolvedRecipient(RecipientStatus.NotYetProvisioned, tenant, email, []);
    }

    /// <summary>Quota (PROMPT 2.5): usage recomputed from message sizes, compared with the owner's quota.</summary>
    private async Task<ResolvedRecipient> WithQuotaAsync(ResolvedRecipient r, long declaredSize, CancellationToken ct)
    {
        if (r.Kind != "user" || r.MailboxIds.Count != 1)
        {
            return r;
        }

        return await MailboxQuota.WouldExceedAsync(db, r.TenantId, r.MailboxIds[0], declaredSize, ct) ? r with { Status = RecipientStatus.OverQuota } : r;
    }
}
