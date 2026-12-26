using System.Data;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using BlueMail.Application.Common;
using BlueMail.Domain.Audit;
using BlueMail.Domain.Identity;
using BlueMail.Infrastructure.Audit;
using BlueMail.Infrastructure.Persistence;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.AdminCenter;

// P-MAIL-22 (docs/15): what a mail group has at BlueMail and not at BlueID: whether people outside may write to it (GroupPosting reads it
// for every way in), and the organisation's mail contacts (P-MAIL-12) among its members.

public sealed record CenterGroupContactDto(Guid Id, string DisplayName, string Email);

/// <param name="WhoCanPost">Read only. MEMBERS or MANAGERS refuse other people outside even with <paramref name="AllowExternalSenders"/>.</param>
/// <param name="OtherExternalMembers">Read only: outside members typed in as plain addresses in BlueMail's own console.</param>
public sealed record CenterGroupDto(string Id, string Name, string Email, bool AllowExternalSenders, string WhoCanPost, bool Moderated,
    IReadOnlyList<CenterGroupContactDto> Contacts, IReadOnlyList<string> OtherExternalMembers, string Etag);

/// <param name="Id">The group's id at BlueID.</param>
public sealed record GetCenterGroupQuery(string Id) : IRequest<CenterGroupDto>;

public sealed record PatchCenterGroupCommand(string Id, string? IfMatch, JsonElement Body) : IRequest<CenterGroupDto>;

internal static class CenterGroups
{
    public const int MaxContacts = 500;

    public static async Task<Group> FindAsync(BlueMailDbContext db, string id, CancellationToken ct) =>
        await db.Groups.FirstOrDefaultAsync(g => g.BlueIdGroupId == id, ct) ?? throw AppException.NotFound("group_not_found");

    public static async Task<CenterGroupDto> DtoAsync(BlueMailDbContext db, Group g, CancellationToken ct)
    {
        var outside = await db.GroupMembers.AsNoTracking().Where(m => m.GroupId == g.Id && m.ExternalEmail != null).Select(m => m.ExternalEmail!).ToListAsync(ct);
        var contacts = await db.OrgContacts.AsNoTracking().Where(c => outside.Contains(c.Email)).OrderBy(c => EF.Functions.Collate(c.DisplayName, NameOrder.Collation)).ThenBy(c => c.Id)
            .Select(c => new CenterGroupContactDto(c.Id, c.DisplayName, c.Email)).ToListAsync(ct);
        var others = outside.Except(contacts.Select(c => c.Email), StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var etag = "\"" + Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { g.AllowExternal, contacts = contacts.Select(c => c.Id).Order(), others })))[..20] + "\"";
        return new CenterGroupDto(g.BlueIdGroupId!, g.Name, g.Email, g.AllowExternal, EnumNames.ToUpperSnake(g.WhoCanPost.ToString()), g.Moderated, contacts, others, etag);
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

public sealed class GetCenterGroupHandler(BlueMailDbContext db) : IRequestHandler<GetCenterGroupQuery, CenterGroupDto>
{
    public async Task<CenterGroupDto> Handle(GetCenterGroupQuery q, CancellationToken ct) =>
        await CenterGroups.DtoAsync(db, await CenterGroups.FindAsync(db, q.Id, ct), ct);
}

/// <summary><c>{ allowExternalSenders, contacts: [contact id] }</c>, both optional; <c>contacts</c> replaces the contacts, never the other members.</summary>
public sealed class PatchCenterGroupHandler(BlueMailDbContext db, ICurrentUser me, AuditWriter audit) : IRequestHandler<PatchCenterGroupCommand, CenterGroupDto>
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

        var before = await CenterGroups.DtoAsync(db, group, ct);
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
        List<OrgContact>? wanted = null;
        foreach (var p in c.Body.EnumerateObject())
        {
            switch (p.Name)
            {
                case "allowExternalSenders" when p.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    external = p.Value.GetBoolean();
                    break;
                case "contacts" when await ContactsAsync(p.Value, ct) is { } found:
                    wanted = found;
                    break;
                case "allowExternalSenders" or "contacts":
                    errors.Add(new FieldError(p.Name, "field_invalid"));
                    break;
                case "id" or "name" or "email" or "whoCanPost" or "moderated" or "otherExternalMembers" or "etag":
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
        if (wanted is not null)
        {
            var there = before.Contacts.Select(x => x.Email).ToHashSet(StringComparer.Ordinal);
            var gone = there.Except(wanted.Select(x => x.Email)).ToList();
            db.GroupMembers.RemoveRange(await db.GroupMembers.Where(m => m.GroupId == group.Id && m.ExternalEmail != null && gone.Contains(m.ExternalEmail)).ToListAsync(ct));
            db.GroupMembers.AddRange(wanted.Where(x => !there.Contains(x.Email))
                .Select(x => new GroupMember { TenantId = me.TenantId, GroupId = group.Id, ExternalEmail = x.Email }));
        }

        await db.SaveChangesAsync(ct);
        var after = await CenterGroups.DtoAsync(db, group, ct);
        if (after.Etag != before.Etag)
        {
            await audit.WriteAsync(new AuditEntry("group.save", AuditResult.Success, me.TenantId, me.UserId == Guid.Empty ? null : me.UserId, me.Email, me.Ip, me.UserAgent,
                "group", group.Id.ToString(), Values(before), Values(after)), ct);
        }

        await tx.CommitAsync(ct);
        return after;
    }

    private static string Values(CenterGroupDto g) => JsonSerializer.Serialize(new { allowExternalSenders = g.AllowExternalSenders, contacts = g.Contacts.Select(x => x.Email) });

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
