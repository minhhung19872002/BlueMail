using System.Data;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using BlueMail.Application.Common;
using BlueMail.Domain.Audit;
using BlueMail.Domain.Identity;
using BlueMail.Infrastructure.Audit;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Persistence;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.AdminCenter;

// P-MAIL-22 (docs/15): what a mail group has at BlueMail and not at BlueID: whether people outside may write to it (GroupPosting reads it
// for every way in), and the organisation's mail contacts (P-MAIL-12) among its members.

public sealed record CenterGroupContactDto(Guid Id, string DisplayName, string Email);

/// <param name="WhoCanPost">Read only. MEMBERS or MANAGERS refuse other people outside even with <paramref name="AllowExternalSenders"/>.</param>
/// <param name="OtherExternalMembers">Read only: outside members typed in as plain addresses in BlueMail's own console.</param>
/// <param name="Collaboration">Read only: BlueID's type COLLABORATION, a group with a shared mailbox here (P-MAIL-27).</param>
/// <param name="CopyToMembers">Mail to the group also goes to the members' own mailboxes; null (and not settable) for other groups, whose mail only goes there.</param>
/// <param name="State">Read only, of a collaboration group's mailbox: PENDING (being made), PROVISIONED, CLOSED (the group was deleted, its mail is kept for a
/// restore). Null for other groups.</param>
/// <param name="Url">Where its members open that mailbox; null when there is nothing to open.</param>
public sealed record CenterGroupDto(string Id, string Name, string Email, bool AllowExternalSenders, string WhoCanPost, bool Moderated,
    IReadOnlyList<CenterGroupContactDto> Contacts, IReadOnlyList<string> OtherExternalMembers, bool Collaboration, bool? CopyToMembers,
    string? State, string? Url, string Etag);

/// <param name="Id">The group's id at BlueID.</param>
public sealed record GetCenterGroupQuery(string Id) : IRequest<CenterGroupDto>;

public sealed record PatchCenterGroupCommand(string Id, string? IfMatch, JsonElement Body) : IRequest<CenterGroupDto>;

internal static class CenterGroups
{
    public const int MaxContacts = 500;

    /// <summary>The shared mailboxes someone was let into. Those of collaboration groups are not among them: they follow the group's members.</summary>
    public static IQueryable<SharedMailboxMember> SharedAccess(BlueMailDbContext db, Guid userId) =>
        db.SharedMailboxMembers.Where(m => m.UserId == userId && !db.SharedMailboxes.Any(s => s.Id == m.SharedMailboxId && s.GroupId != null));

    public static async Task<Group> FindAsync(BlueMailDbContext db, string id, CancellationToken ct) =>
        await db.Groups.FirstOrDefaultAsync(g => g.BlueIdGroupId == id, ct) ?? throw AppException.NotFound("group_not_found");

    /// <summary>To read only: a deleted collaboration group whose mail is still kept is shown too, as CLOSED.</summary>
    public static async Task<Group> FindToReadAsync(BlueMailDbContext db, Guid tenant, string id, CancellationToken ct) =>
        await db.Groups.AsNoTracking().FirstOrDefaultAsync(g => g.BlueIdGroupId == id, ct)
        ?? await db.Groups.IgnoreQueryFilters().AsNoTracking()
            .Where(g => g.TenantId == tenant && g.BlueIdGroupId == id && g.DeletedAt != null
                        && db.SharedMailboxes.IgnoreQueryFilters().Any(s => s.GroupId == g.Id
                            && db.Mailboxes.IgnoreQueryFilters().Any(m => m.OwnerId == s.Id && m.LockReason == BlueId.BlueIdDirectorySync.GroupDeleted)))
            .OrderByDescending(g => g.DeletedAt).FirstOrDefaultAsync(ct)
        ?? throw AppException.NotFound("group_not_found");

    public static async Task<CenterGroupDto> DtoAsync(BlueMailDbContext db, Group g, string webUrl, CancellationToken ct)
    {
        string? state = null;
        if (g.Type == GroupType.Collaboration)
        {
            state = g.DeletedAt is not null ? "CLOSED"
                : await db.SharedMailboxes.AnyAsync(s => s.GroupId == g.Id && db.Mailboxes.Any(m => m.OwnerId == s.Id && m.LockedAt == null), ct) ? "PROVISIONED" : "PENDING";
        }


        var outside = await db.GroupMembers.AsNoTracking().Where(m => m.GroupId == g.Id && m.ExternalEmail != null).Select(m => m.ExternalEmail!).ToListAsync(ct);
        var contacts = await db.OrgContacts.AsNoTracking().Where(c => outside.Contains(c.Email)).OrderBy(c => EF.Functions.Collate(c.DisplayName, NameOrder.Collation)).ThenBy(c => c.Id)
            .Select(c => new CenterGroupContactDto(c.Id, c.DisplayName, c.Email)).ToListAsync(ct);
        var others = outside.Except(contacts.Select(c => c.Email), StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var etag = "\"" + Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { g.AllowExternal, g.CopyToMembers, contacts = contacts.Select(c => c.Id).Order(), others })))[..20] + "\"";
        return new CenterGroupDto(g.BlueIdGroupId!, g.Name, g.Email, g.AllowExternal, EnumNames.ToUpperSnake(g.WhoCanPost.ToString()), g.Moderated, contacts, others,
            g.Type == GroupType.Collaboration, g.Type == GroupType.Collaboration ? g.CopyToMembers : null,
            state, state == "PROVISIONED" ? webUrl.TrimEnd('/') + "/mail/inbox?mailbox=" + Uri.EscapeDataString(g.Email) : null, etag);
    }

    /// <summary>
    /// A contact's groups follow it: the new address takes the old one's place (null: the contact is gone and leaves them). Members are kept
    /// by address, and the group went on writing to the old one.
    /// </summary>
    public static async Task<int> FollowAsync(BlueMailDbContext db, Guid tenant, string old, string? now, CancellationToken ct)
    {
        var members = db.GroupMembers.Where(m => m.TenantId == tenant && m.ExternalEmail == old);
        var moved = now is null ? 0 : await members.Where(m => !db.GroupMembers.Any(o => o.GroupId == m.GroupId && o.ExternalEmail == now))
            .ExecuteUpdateAsync(m => m.SetProperty(x => x.ExternalEmail, now), ct);
        return moved + await members.ExecuteUpdateAsync(m => m.SetProperty(x => x.DeletedAt, DateTimeOffset.UtcNow), ct);
    }
}

public sealed class GetCenterGroupHandler(BlueMailDbContext db, ICurrentUser me, BmSettings settings) : IRequestHandler<GetCenterGroupQuery, CenterGroupDto>
{
    public async Task<CenterGroupDto> Handle(GetCenterGroupQuery q, CancellationToken ct) =>
        await CenterGroups.DtoAsync(db, await CenterGroups.FindToReadAsync(db, me.TenantId, q.Id, ct), settings.WebUrl, ct);
}

/// <summary><c>{ allowExternalSenders, copyToMembers, contacts: [contact id] }</c>, all optional; <c>contacts</c> replaces the contacts, never the other members.</summary>
public sealed class PatchCenterGroupHandler(BlueMailDbContext db, ICurrentUser me, AuditWriter audit, BmSettings settings) : IRequestHandler<PatchCenterGroupCommand, CenterGroupDto>
{
    public Task<CenterGroupDto> Handle(PatchCenterGroupCommand c, CancellationToken ct) => EtagRace.GuardAsync(() => SaveAsync(c, ct));

    private async Task<CenterGroupDto> SaveAsync(PatchCenterGroupCommand c, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var group = await CenterGroups.FindAsync(db, c.Id, ct);
        if (string.IsNullOrWhiteSpace(c.IfMatch))
        {
            throw new AppException("if_match_required", HttpStatusCode.PreconditionFailed);
        }

        var before = await CenterGroups.DtoAsync(db, group, settings.WebUrl, ct);
        if (!string.Equals(c.IfMatch.Trim(), before.Etag, StringComparison.Ordinal))
        {
            throw new AppException("etag_mismatch", HttpStatusCode.PreconditionFailed);
        }

        if (c.Body.ValueKind != JsonValueKind.Object)
        {
            throw new ValidationFailedException([new FieldError("body", "field_required")]);
        }

        var errors = new List<FieldError>();
        var external = group.AllowExternal;
        var copies = group.CopyToMembers;
        List<OrgContact>? wanted = null;
        foreach (var p in c.Body.EnumerateObject())
        {
            switch (p.Name)
            {
                case "allowExternalSenders" when p.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    external = p.Value.GetBoolean();
                    break;
                case "copyToMembers" when group.Type == GroupType.Collaboration && p.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    copies = p.Value.GetBoolean();
                    break;
                case "contacts" when await ContactsAsync(p.Value, ct) is { } found:
                    wanted = found;
                    break;
                case "allowExternalSenders" or "contacts" or "copyToMembers":
                    errors.Add(new FieldError(p.Name, "field_invalid"));
                    break;
                case "id" or "name" or "email" or "whoCanPost" or "moderated" or "otherExternalMembers" or "collaboration" or "state" or "url" or "etag":
                    errors.Add(new FieldError(p.Name, "field_read_only"));
                    break;
                default:
                    errors.Add(new FieldError(p.Name, "field_unknown"));
                    break;
            }
        }

        if (errors.Count > 0)
        {
            throw new ValidationFailedException(errors);
        }

        group.AllowExternal = external;
        group.CopyToMembers = copies;
        if (wanted is not null)
        {
            var there = before.Contacts.Select(x => x.Email).ToHashSet(StringComparer.Ordinal);
            var gone = there.Except(wanted.Select(x => x.Email)).ToList();
            db.GroupMembers.RemoveRange(await db.GroupMembers.Where(m => m.GroupId == group.Id && m.ExternalEmail != null && gone.Contains(m.ExternalEmail)).ToListAsync(ct));
            db.GroupMembers.AddRange(wanted.Where(x => !there.Contains(x.Email))
                .Select(x => new GroupMember { TenantId = me.TenantId, GroupId = group.Id, ExternalEmail = x.Email }));
        }

        await db.SaveChangesAsync(ct);
        var after = await CenterGroups.DtoAsync(db, group, settings.WebUrl, ct);
        if (after.Etag != before.Etag)
        {
            await audit.WriteAsync(new AuditEntry("group.save", AuditResult.Success, me.TenantId, me.UserId == Guid.Empty ? null : me.UserId, me.Email, me.Ip, me.UserAgent,
                "group", group.Id.ToString(), Values(before), Values(after)), ct);
        }

        await tx.CommitAsync(ct);
        return after;
    }

    private static string Values(CenterGroupDto g) => JsonSerializer.Serialize(new { allowExternalSenders = g.AllowExternalSenders, copyToMembers = g.CopyToMembers, contacts = g.Contacts.Select(x => x.Email) });

    private async Task<List<OrgContact>?> ContactsAsync(JsonElement value, CancellationToken ct)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > CenterGroups.MaxContacts)
        {
            return null;
        }

        var ids = new HashSet<Guid>();
        foreach (var i in value.EnumerateArray())
        {
            // As it was read, too: { id, displayName, email }.
            var id = i.ValueKind == JsonValueKind.Object && i.TryGetProperty("id", out var inner) ? inner : i;
            if (id.ValueKind != JsonValueKind.String || !id.TryGetGuid(out var contact))
            {
                return null;
            }

            ids.Add(contact);
        }

        var found = await db.OrgContacts.AsNoTracking().Where(x => ids.Contains(x.Id)).ToListAsync(ct);
        return found.Count == ids.Count ? found : null;
    }
}
