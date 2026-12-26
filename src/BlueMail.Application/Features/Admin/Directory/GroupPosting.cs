using System.Text.Json;
using BlueMail.Domain.Admin;
using BlueMail.Domain.Common;
using BlueMail.Domain.Identity;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.Admin.Directory;

public enum PostingDecision { Allow, Moderate, Refuse }

/// <summary>
/// Who may send to a group (PROMPT 7.3): anyone, the organisation, members, or managers; outsiders only when the group
/// allows external senders; in a moderated group everyone but managers waits for a moderator. The MX, the web's sending
/// and SMTP submission all ask it: mail from inside the organisation follows the same rules (BUG-190).
/// </summary>
public sealed class GroupPosting(BlueMailDbContext db, BlobStore blobs)
{
    /// <summary>The reason a message waiting for a group's moderator has in the quarantine.</summary>
    public const string ModerationReason = "group_moderation";

    /// <summary>
    /// Holds a message for the moderator (the administrators' quarantine; releasing it delivers to <paramref name="mailboxes"/>).
    /// Once per message and set of mailboxes: a retried send does not hold it twice.
    /// </summary>
    /// <param name="logRow">The row of the mail log that says so, stored with it or not at all.</param>
    public async Task HoldAsync(Guid tenant, byte[] raw, string? envelopeFrom, string? fromAddress, string? subject, IReadOnlyCollection<Guid> mailboxes,
        CancellationToken ct, string? authResults = null, string reason = ModerationReason, IReadOnlyCollection<string>? outside = null,
        MailLogEntry? logRow = null)
    {
        var sha = System.Security.Cryptography.SHA256.HashData(raw);
        var recipients = JsonSerializer.Serialize(mailboxes.Order());
        List<string> members = [.. (outside ?? []).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal)];
        var same = await db.Quarantine.IgnoreQueryFilters().Where(q => q.TenantId == tenant && q.BlobSha256 == sha && q.Recipients == recipients)
            .Select(q => q.OutsideRecipients).ToListAsync(ct);
        if (same.Any(s => s.SequenceEqual(members)))
        {
            if (logRow is not null)
            {
                db.MailLog.Add(logRow);
                await db.SaveChangesAsync(ct);
            }

            return;
        }

        await BlobRefs.EnsureAsync(db, blobs, tenant, sha, new MemoryStream(raw, writable: false), ct);
        db.Quarantine.Add(new QuarantinedMessage
        {
            TenantId = tenant, BlobSha256 = sha, Size = raw.LongLength, EnvelopeFrom = envelopeFrom, Recipients = recipients,
            Subject = TextCut.At(subject, 998), FromAddress = fromAddress, Reason = reason, Status = QuarantineStatus.Held,
            AuthResults = authResults, OutsideRecipients = members,
        });
        if (logRow is not null)
        {
            db.MailLog.Add(logRow);
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>How many people outside get a message to these addresses through a group: each counts against the daily limit (BUG-554).</summary>
    public async Task<int> CountOutsideMembersAsync(IEnumerable<string> addresses, CancellationToken ct)
    {
        var wanted = addresses.Select(a => a.Trim().ToLowerInvariant()).Distinct().ToList();
        return await db.GroupMembers.IgnoreQueryFilters().CountAsync(m => m.DeletedAt == null && m.ExternalEmail != null && db.Groups.IgnoreQueryFilters()
            .Any(g => g.Id == m.GroupId && g.DeletedAt == null && (wanted.Contains(g.Email) || g.BlueIdAliases.Any(a => wanted.Contains(a)))), ct);
    }

    public async Task<PostingDecision> CheckAsync(Guid tenant, Guid groupId, string? sender, CancellationToken ct)
    {
        var g = await db.Groups.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(x => x.Id == groupId && x.TenantId == tenant, ct);
        if (g is null)
        {
            return PostingDecision.Refuse;
        }

        var s = sender?.ToLowerInvariant();
        var domain = s is not null && s.Contains('@', StringComparison.Ordinal) ? s[(s.LastIndexOf('@') + 1)..] : null;
        var own = domain is null ? null : await db.Domains.IgnoreQueryFilters().AsNoTracking()
            .Where(d => d.TenantId == tenant && d.Domain == domain && d.DeletedAt == null && d.VerifiedAt != null)
            .Select(d => new { AliasOf = db.Domains.IgnoreQueryFilters().Where(t => t.Id == d.AliasOfDomainId && t.DeletedAt == null).Select(t => t.Domain).FirstOrDefault() })
            .FirstOrDefaultAsync(ct);
        var internalSender = own is not null;
        // local@alias-domain is local@target-domain, as for a recipient.
        var person = own?.AliasOf is { } home ? s![..(s!.LastIndexOf('@') + 1)] + home : s;
        var senderUser = person is null ? null
            : await db.Users.IgnoreQueryFilters().AsNoTracking().Where(u => u.TenantId == tenant && u.PrimaryEmail == person && u.DeletedAt == null).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(ct)
              ?? await db.UserAliases.IgnoreQueryFilters().AsNoTracking().Where(a => a.TenantId == tenant && a.Email == person && a.DeletedAt == null).Select(a => (Guid?)a.UserId).FirstOrDefaultAsync(ct);
        var member = s is null ? null : await db.GroupMembers.IgnoreQueryFilters().AsNoTracking()
            .Where(m => m.GroupId == groupId && m.DeletedAt == null && ((senderUser != null && m.UserId == senderUser) || m.ExternalEmail == s)).FirstOrDefaultAsync(ct);
        var manager = member is { Role: GroupMemberRole.Owner or GroupMemberRole.Manager };

        if (!internalSender && !g.AllowExternal && member is null)
        {
            return PostingDecision.Refuse;
        }

        var allowed = g.WhoCanPost switch
        {
            GroupPostPermission.Anyone => true,
            GroupPostPermission.Domain => internalSender || g.AllowExternal,
            GroupPostPermission.Members => member is not null,
            GroupPostPermission.Managers => manager,
            _ => false,
        };
        if (!allowed)
        {
            return PostingDecision.Refuse;
        }

        return g.Moderated && !manager ? PostingDecision.Moderate : PostingDecision.Allow;
    }
}
