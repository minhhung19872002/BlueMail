using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueMail.Application.Common;
using BlueMail.Domain.Audit;
using BlueMail.Domain.Common;
using BlueMail.Domain.Identity;
using BlueMail.Infrastructure.Audit;
using BlueMail.Infrastructure.Persistence;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BlueMail.Application.Features.AdminCenter;

// P-MAIL-12 (docs/15): organisation mail contacts, as the Microsoft 365 admin center's "Users › Contacts". Shown in the address
// book (ListDirectoryHandler) unless hidden; every write leaves an audit row contact.create|update|delete (contract 11).

public sealed record CenterContactDto(Guid Id, string DisplayName, string Email, string? GivenName, string? FamilyName, string? Company, string? JobTitle,
    string? Phone, bool HiddenFromDirectory, DateTimeOffset CreatedAt, string Etag);

public sealed record CenterContactPageDto(IReadOnlyList<CenterContactDto> Items, string? NextCursor);

public sealed record ListCenterContactsQuery(string? Search, string? Cursor, int Top) : IRequest<CenterContactPageDto>;

public sealed record GetCenterContactQuery(Guid Id) : IRequest<CenterContactDto>;

public sealed record CreateCenterContactCommand(JsonElement Body) : IRequest<CenterContactDto>;

public sealed record PatchCenterContactCommand(Guid Id, string? IfMatch, JsonElement Body) : IRequest<CenterContactDto>;

public sealed record DeleteCenterContactCommand(Guid Id) : IRequest<Unit>;

internal static class CenterContacts
{
    public const int MaxTop = 500;

    /// <summary>The fields a contact has, with their longest length; displayName and email are required.</summary>
    public static readonly IReadOnlyDictionary<string, int> Fields = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["displayName"] = 256, ["email"] = 320, ["givenName"] = 128, ["familyName"] = 128, ["company"] = 256, ["jobTitle"] = 256, ["phone"] = 64,
        ["hiddenFromDirectory"] = 0,
    };

    private static readonly string[] Required = ["displayName", "email"];

    public static string Etag(OrgContact c)
    {
        var text = string.Join('\u001f', c.DisplayName, c.Email, c.GivenName, c.FamilyName, c.Company, c.JobTitle, c.Phone,
            c.HiddenFromDirectory ? "1" : "0"); // content only: the database keeps times to the microsecond, .NET to 100 ns
        return "\"" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..20] + "\"";
    }

    public static CenterContactDto Dto(OrgContact c) => new(c.Id, c.DisplayName, c.Email, c.GivenName, c.FamilyName, c.Company, c.JobTitle, c.Phone,
        c.HiddenFromDirectory, c.CreatedAt, Etag(c));

    public static Dictionary<string, object?> Values(OrgContact c) => new(StringComparer.Ordinal)
    {
        ["displayName"] = c.DisplayName, ["email"] = c.Email, ["givenName"] = c.GivenName, ["familyName"] = c.FamilyName, ["company"] = c.Company,
        ["jobTitle"] = c.JobTitle, ["phone"] = c.Phone, ["hiddenFromDirectory"] = c.HiddenFromDirectory,
    };

    /// <summary>
    /// Applies the given fields to the contact (all or nothing: errors are collected and thrown together). <paramref name="create"/>:
    /// displayName and email must be there.
    /// </summary>
    public static void Apply(OrgContact contact, JsonElement body, bool create)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            throw new ValidationFailedException([new FieldError("body", "field_required")]);
        }

        var errors = new List<FieldError>();
        var given = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in body.EnumerateObject())
        {
            given.Add(p.Name);
            if (!Fields.TryGetValue(p.Name, out var max))
            {
                errors.Add(new FieldError(p.Name, "field_unknown"));
                continue;
            }

            if (p.Name == "hiddenFromDirectory")
            {
                if (p.Value.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    contact.HiddenFromDirectory = p.Value.GetBoolean();
                }
                else
                {
                    errors.Add(new FieldError(p.Name, "field_invalid"));
                }

                continue;
            }

            if (p.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            {
                errors.Add(new FieldError(p.Name, "field_invalid"));
                continue;
            }

            var text = p.Value.ValueKind == JsonValueKind.Null ? null : p.Value.GetString()!.Trim();
            text = string.IsNullOrEmpty(text) ? null : text.Normalize(NormalizationForm.FormC);
            if (text is { Length: var n } && n > max)
            {
                errors.Add(new FieldError(p.Name, "field_invalid"));
                continue;
            }

            switch (p.Name)
            {
                case "displayName" when text is null:
                case "email" when text is null:
                    errors.Add(new FieldError(p.Name, "field_required"));
                    break;
                case "displayName":
                    contact.DisplayName = text!;
                    break;
                case "email":
                    // The address check has its own code (P-MAIL-12: 400 email_invalid), after the field errors.
                    contact.Email = text!;
                    break;
                case "givenName":
                    contact.GivenName = text;
                    break;
                case "familyName":
                    contact.FamilyName = text;
                    break;
                case "company":
                    contact.Company = text;
                    break;
                case "jobTitle":
                    contact.JobTitle = text;
                    break;
                case "phone":
                    contact.Phone = text;
                    break;
            }
        }

        if (create)
        {
            errors.AddRange(Required.Where(f => !given.Contains(f)).Select(f => new FieldError(f, "field_required")));
        }

        if (errors.Count > 0)
        {
            throw new ValidationFailedException(errors);
        }
    }

    /// <summary>
    /// The address in its stored form, or 400 email_invalid / email_internal_domain, or 409 contact_email_taken when it already is a
    /// person, alias, group, shared mailbox, room or another contact of the organisation.
    /// </summary>
    public static async Task<string> CheckAddressAsync(BlueMailDbContext db, Guid tenant, string input, Guid? self, CancellationToken ct)
    {
        if (!EmailAddress.TryParse(input, out var address))
        {
            throw AppException.BadRequest("email_invalid");
        }

        var email = address.Value.Value;
        var domain = address.Value.Domain;
        if (await db.Domains.IgnoreQueryFilters().AnyAsync(d => d.TenantId == tenant && d.DeletedAt == null && d.Domain == domain, ct))
        {
            throw AppException.BadRequest("email_internal_domain");
        }

        var taken = await db.Users.IgnoreQueryFilters().AnyAsync(u => u.TenantId == tenant && u.DeletedAt == null && u.PrimaryEmail == email, ct)
                    || await db.UserAliases.IgnoreQueryFilters().AnyAsync(a => a.TenantId == tenant && a.DeletedAt == null && a.Email == email, ct)
                    || await db.Groups.IgnoreQueryFilters().AnyAsync(g => g.TenantId == tenant && g.DeletedAt == null && g.Email == email, ct)
                    || await db.SharedMailboxes.IgnoreQueryFilters().AnyAsync(s => s.TenantId == tenant && s.DeletedAt == null && s.Email == email, ct)
                    || await db.Rooms.IgnoreQueryFilters().AnyAsync(r => r.TenantId == tenant && r.DeletedAt == null && r.Email == email, ct)
                    || await db.OrgContacts.IgnoreQueryFilters().AnyAsync(c => c.TenantId == tenant && c.DeletedAt == null && c.Email == email && c.Id != self, ct);
        return taken ? throw AppException.Conflict("contact_email_taken") : email;
    }

    /// <summary>Saves, turning a lost race on the unique (tenant, email) index into 409 contact_email_taken.</summary>
    public static async Task SaveAsync(BlueMailDbContext db, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            throw AppException.Conflict("contact_email_taken");
        }
    }

    public static string WriteCursor(int offset) =>
        Convert.ToBase64String(Encoding.ASCII.GetBytes("c:" + offset.ToString(CultureInfo.InvariantCulture))).TrimEnd('=');

    public static int? ReadCursor(string cursor)
    {
        try
        {
            var text = Encoding.ASCII.GetString(Convert.FromBase64String(cursor + new string('=', (4 - cursor.Length % 4) % 4)));
            return text.StartsWith("c:", StringComparison.Ordinal) && int.TryParse(text[2..], NumberStyles.None, CultureInfo.InvariantCulture, out var o) ? o : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}

public sealed class ListCenterContactsHandler(BlueMailDbContext db) : IRequestHandler<ListCenterContactsQuery, CenterContactPageDto>
{
    public async Task<CenterContactPageDto> Handle(ListCenterContactsQuery q, CancellationToken ct)
    {
        if (q.Top is < 1 or > CenterContacts.MaxTop)
        {
            throw new ValidationFailedException([new FieldError("top", "field_invalid")]);
        }

        var offset = 0;
        if (q.Cursor is { Length: > 0 })
        {
            offset = CenterContacts.ReadCursor(q.Cursor) ?? throw AppException.BadRequest("cursor_invalid");
        }

        var term = q.Search?.Trim() ?? "";
        var like = Common.LikePattern.Contains(term);
        var rows = await db.OrgContacts.AsNoTracking()
            .Where(c => term == "" || EF.Functions.ILike(c.Email, like, Common.LikePattern.Escape) || EF.Functions.ILike(EF.Functions.Unaccent(c.DisplayName), EF.Functions.Unaccent(like), Common.LikePattern.Escape)
                        || (c.Company != null && EF.Functions.ILike(EF.Functions.Unaccent(c.Company), EF.Functions.Unaccent(like), Common.LikePattern.Escape)))
            .OrderBy(c => EF.Functions.Collate(c.DisplayName, NameOrder.Collation)).ThenBy(c => c.Id)
            .Skip(offset).Take(q.Top + 1).ToListAsync(ct);
        var next = rows.Count > q.Top ? CenterContacts.WriteCursor(offset + q.Top) : null;
        return new CenterContactPageDto([.. rows.Take(q.Top).Select(CenterContacts.Dto)], next);
    }
}

public sealed class GetCenterContactHandler(BlueMailDbContext db) : IRequestHandler<GetCenterContactQuery, CenterContactDto>
{
    public async Task<CenterContactDto> Handle(GetCenterContactQuery q, CancellationToken ct) =>
        CenterContacts.Dto(await db.OrgContacts.AsNoTracking().FirstOrDefaultAsync(c => c.Id == q.Id, ct) ?? throw AppException.NotFound("contact_not_found"));
}

public sealed class CreateCenterContactHandler(BlueMailDbContext db, ICurrentUser me, AuditWriter audit) : IRequestHandler<CreateCenterContactCommand, CenterContactDto>
{
    public async Task<CenterContactDto> Handle(CreateCenterContactCommand c, CancellationToken ct)
    {
        var contact = new OrgContact { TenantId = me.TenantId };
        CenterContacts.Apply(contact, c.Body, create: true);
        contact.Email = await CenterContacts.CheckAddressAsync(db, me.TenantId, contact.Email, null, ct);
        db.OrgContacts.Add(contact);
        await CenterContacts.SaveAsync(db, ct);
        await audit.WriteAsync(new AuditEntry("contact.create", AuditResult.Success, me.TenantId, me.UserId == Guid.Empty ? null : me.UserId, me.Email, me.Ip,
            me.UserAgent, "org_contact", contact.Id.ToString(), null, JsonSerializer.Serialize(CenterContacts.Values(contact))), ct);
        return CenterContacts.Dto(contact);
    }
}

public sealed class PatchCenterContactHandler(BlueMailDbContext db, ICurrentUser me, AuditWriter audit) : IRequestHandler<PatchCenterContactCommand, CenterContactDto>
{
    /// <summary>Two administrators with the same ETag: one saves, the other reads again (BUG-757).</summary>
    public Task<CenterContactDto> Handle(PatchCenterContactCommand c, CancellationToken ct) => EtagRace.GuardAsync(() => SaveAsync(c, ct));

    private async Task<CenterContactDto> SaveAsync(PatchCenterContactCommand c, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(c.IfMatch))
        {
            throw new AppException("if_match_required", System.Net.HttpStatusCode.PreconditionFailed);
        }

        // The contact and its groups: both or neither.
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var contact = await db.OrgContacts.FirstOrDefaultAsync(x => x.Id == c.Id, ct) ?? throw AppException.NotFound("contact_not_found");
        if (!string.Equals(c.IfMatch.Trim(), CenterContacts.Etag(contact), StringComparison.Ordinal))
        {
            throw new AppException("etag_mismatch", System.Net.HttpStatusCode.PreconditionFailed);
        }

        var before = CenterContacts.Values(contact);
        CenterContacts.Apply(contact, c.Body, create: false);
        if (!string.Equals(before["email"] as string, contact.Email, StringComparison.Ordinal))
        {
            contact.Email = await CenterContacts.CheckAddressAsync(db, me.TenantId, contact.Email, contact.Id, ct);
        }

        var after = CenterContacts.Values(contact);
        var changed = after.Keys.Where(k => !Equals(before[k], after[k])).ToList();
        if (changed.Count > 0)
        {
            await CenterContacts.SaveAsync(db, ct);
            if (changed.Contains("email"))
            {
                await CenterGroups.FollowAsync(db, me.TenantId, (string)before["email"]!, contact.Email, ct);
            }

            await tx.CommitAsync(ct);
            await audit.WriteAsync(new AuditEntry("contact.update", AuditResult.Success, me.TenantId, me.UserId == Guid.Empty ? null : me.UserId, me.Email, me.Ip,
                me.UserAgent, "org_contact", contact.Id.ToString(), JsonSerializer.Serialize(changed.ToDictionary(k => k, k => before[k])),
                JsonSerializer.Serialize(changed.ToDictionary(k => k, k => after[k]))), ct);
        }

        return CenterContacts.Dto(contact);
    }
}

public sealed class DeleteCenterContactHandler(BlueMailDbContext db, ICurrentUser me, AuditWriter audit) : IRequestHandler<DeleteCenterContactCommand, Unit>
{
    public async Task<Unit> Handle(DeleteCenterContactCommand c, CancellationToken ct)
    {
        var contact = await db.OrgContacts.FirstOrDefaultAsync(x => x.Id == c.Id, ct) ?? throw AppException.NotFound("contact_not_found");
        var before = CenterContacts.Values(contact);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        db.OrgContacts.Remove(contact);
        await db.SaveChangesAsync(ct);
        before["groupsLeft"] = await CenterGroups.FollowAsync(db, me.TenantId, contact.Email, null, ct);
        await tx.CommitAsync(ct);
        await audit.WriteAsync(new AuditEntry("contact.delete", AuditResult.Success, me.TenantId, me.UserId == Guid.Empty ? null : me.UserId, me.Email, me.Ip,
            me.UserAgent, "org_contact", contact.Id.ToString(), JsonSerializer.Serialize(before), null), ct);
        return Unit.Value;
    }
}
