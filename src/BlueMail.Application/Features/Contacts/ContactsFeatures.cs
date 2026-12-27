using System.Text;
using System.Text.Json;
using BlueMail.Application.Common;
using BlueMail.Domain.Common;
using BlueMail.Domain.Contacts;
using BlueMail.Domain.Identity;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.Contacts;

public sealed record ContactDto(Guid Id, string DisplayName, IReadOnlyList<LabeledValue> Emails, IReadOnlyList<LabeledValue> Phones, string? Org, string? Title,
    string? Notes, bool HasPhoto, bool IsAutoSaved, DateTimeOffset? LastContactedAt, IReadOnlyList<Guid> GroupIds,
    string? Department = null, string? Website = null, IReadOnlyList<LabeledValue>? Addresses = null, string? Birthday = null,
    string? Nickname = null, string? Manager = null, string? Anniversary = null, bool IsFavorite = false);

public static class ContactMapping
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IReadOnlyList<LabeledValue> Values(string json) => JsonSerializer.Deserialize<List<LabeledValue>>(json, Json) ?? [];

    public static ContactDto ToDto(Contact c, IReadOnlyList<Guid> groups) => new(c.Id, c.DisplayName, Values(c.Emails), Values(c.Phones), c.Org, c.Title, c.Notes,
        c.PhotoSha256 is not null, c.IsAutoSaved, c.LastContactedAt, groups, c.Department, c.Website, Values(c.Addresses), c.Birthday,
        c.Nickname, c.Manager, c.Anniversary, c.IsFavorite);

    public static ContactCard ToCard(Contact c) => new()
    {
        DisplayName = c.DisplayName, Emails = Values(c.Emails), Phones = Values(c.Phones), Org = c.Org, Title = c.Title, Notes = c.Notes,
        Department = c.Department, Website = c.Website, Addresses = Values(c.Addresses), Birthday = c.Birthday,
        Nickname = c.Nickname, Manager = c.Manager, Anniversary = c.Anniversary, Favorite = c.IsFavorite,
    };

    public const int MaxEmails = 20, MaxPhones = 20, MaxAddresses = 10, MaxNotes = 10_000;

    /// <summary>
    /// The address alone, or null when it is none: "Bob &lt;bob@x&gt;" was kept whole, and no lookup ever found it (BUG-585).
    /// Quoted local parts, which the rest of BlueMail refuses, stay as they came: an address book holds what people have.
    /// </summary>
    public static string? PlainAddress(string? s) => EmailAddress.TryParse(s, out _) ? s!.Trim()
        : System.Net.Mail.MailAddress.TryCreate(s?.Trim(), out var m) ? m.Address : null;

    public const int MaxPhoneLength = 50;

    /// <summary>The web page as it is kept, or null when it is no http(s) address.</summary>
    public static string? WebAddress(string? s) =>
        s?.Trim() is { Length: > 0 and <= 2000 } site && Uri.TryCreate(site.Contains("://", StringComparison.Ordinal) ? site : "https://" + site, UriKind.Absolute, out var u)
        && u.Scheme is "http" or "https" ? u.ToString() : null;

    /// <summary>Writes the card's fields onto the row (and the lower-cased address keys used for lookups).</summary>
    public static void Apply(Contact c, ContactCard card)
    {
        var emails = card.Emails.Select(e => (Address: PlainAddress(e.Value), e.Label)).Where(e => e.Address is not null)
            .Select(e => new LabeledValue(e.Address!, Clip(e.Label, 50))).DistinctBy(e => e.Value.ToLowerInvariant()).Take(MaxEmails).ToList();
        var phones = card.Phones.Where(p => p.Value.Trim().Length is > 0 and <= MaxPhoneLength).Select(p => p with { Value = p.Value.Trim(), Label = Clip(p.Label, 50) })
            .DistinctBy(p => p.Value).Take(MaxPhones).ToList();
        c.DisplayName = Clip(card.DisplayName.Trim(), 300) is { Length: > 0 } n ? n
            : emails.FirstOrDefault()?.Value ?? Clip(card.Org?.Trim(), 300) ?? phones.FirstOrDefault()?.Value ?? "";
        c.Emails = JsonSerializer.Serialize(emails, Json);
        c.Phones = JsonSerializer.Serialize(phones, Json);
        c.EmailKeys = emails.Select(e => e.Value.ToLowerInvariant()).ToList();
        c.Org = Clip(card.Org?.Trim(), 300);
        c.Title = Clip(card.Title?.Trim(), 300);
        c.Notes = Clip(card.Notes, MaxNotes);
        c.Department = Clip(card.Department?.Trim(), 300);
        // Only web addresses are kept as a web page (no javascript: or file: links in the contact card).
        c.Website = WebAddress(card.Website);
        c.Addresses = JsonSerializer.Serialize(card.Addresses.Where(a => a.Value.Trim().Length is > 0 and <= 1000)
            .Select(a => a with { Value = a.Value.Trim(), Label = Clip(a.Label, 50) }).Take(MaxAddresses).ToList(), Json);
        c.Birthday = Birthdays.Normalize(card.Birthday);
        c.Nickname = Clip(card.Nickname?.Trim(), 300);
        c.Manager = Clip(card.Manager?.Trim(), 300);
        c.Anniversary = Birthdays.Normalize(card.Anniversary);
    }

    private static string? Clip(string? s, int max) => string.IsNullOrEmpty(s) ? null : TextCut.At(s, max);
}

// ---------- list / get / save / delete ----------

public sealed record ListContactsQuery(string? Q, Guid? GroupId, bool Other, int Page, int PageSize, Guid? Owner = null, bool Favorites = false) : IRequest<Paged<ContactDto>>;

public sealed class ListContactsHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<ListContactsQuery, Paged<ContactDto>>
{
    public async Task<Paged<ContactDto>> Handle(ListContactsQuery q, CancellationToken ct)
    {
        var (page, size) = Paging.Clamp(q.Page, q.PageSize);
        // A colleague's shared contacts: their saved contacts only, without their groups.
        var owner = await ContactShares.ResolveAsync(db, me, q.Owner, ct);
        var shared = owner != me.UserId;
        var query = db.Contacts.AsNoTracking().Where(c => c.UserId == owner && c.IsAutoSaved == (q.Other && !shared));
        if (q.Favorites && !shared)
        {
            query = query.Where(c => c.IsFavorite);
        }

        if (q.GroupId is { } g && !shared)
        {
            query = query.Where(c => db.ContactGroupMembers.Any(m => m.GroupId == g && m.ContactId == c.Id));
        }

        if (!string.IsNullOrWhiteSpace(q.Q))
        {
            var like = Common.LikePattern.Contains(q.Q.Trim());
            query = query.Where(c => EF.Functions.ILike(EF.Functions.Unaccent(c.DisplayName), EF.Functions.Unaccent(like), Common.LikePattern.Escape)
                                     || c.EmailKeys.Any(e => EF.Functions.ILike(e, like, Common.LikePattern.Escape)) || EF.Functions.ILike(EF.Functions.Unaccent(c.Org ?? ""), EF.Functions.Unaccent(like), Common.LikePattern.Escape));
        }

        var total = await query.CountAsync(ct);
        var rows = await query.OrderBy(c => EF.Functions.Collate(c.DisplayName, NameOrder.Collation)).ThenBy(c => c.Id).Skip((page - 1) * size).Take(size).ToListAsync(ct);
        var ids = rows.Select(r => r.Id).ToList();
        var groups = shared ? [] : await db.ContactGroupMembers.AsNoTracking().Where(m => ids.Contains(m.ContactId)).ToListAsync(ct);
        return new Paged<ContactDto>(rows.Select(r => ContactMapping.ToDto(r, groups.Where(x => x.ContactId == r.Id).Select(x => x.GroupId).ToList())).ToList(),
            total, page, size);
    }
}

/// <summary>Outlook People "Add to Favorites" / "Remove from Favorites" (own saved contacts only).</summary>
public sealed record SetContactFavoriteCommand(Guid Id, bool Favorite) : IRequest<Unit>;

public sealed class SetContactFavoriteHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<SetContactFavoriteCommand, Unit>
{
    public async Task<Unit> Handle(SetContactFavoriteCommand c, CancellationToken ct)
    {
        var n = await db.Contacts.Where(x => x.Id == c.Id && x.UserId == me.UserId && !x.IsAutoSaved)
            .ExecuteUpdateAsync(x => x.SetProperty(y => y.IsFavorite, c.Favorite).SetProperty(y => y.UpdatedAt, DateTimeOffset.UtcNow), ct);
        return n == 0 ? throw AppException.NotFound("contact_not_found") : Unit.Value;
    }
}

public sealed record SaveContactCommand(Guid? Id, string DisplayName, IReadOnlyList<LabeledValue> Emails, IReadOnlyList<LabeledValue> Phones, string? Org,
    string? Title, string? Notes, IReadOnlyList<Guid>? GroupIds, string? Department = null, string? Website = null, IReadOnlyList<LabeledValue>? Addresses = null,
    string? Birthday = null, string? Nickname = null, string? Manager = null, string? Anniversary = null) : IRequest<Guid>;

public sealed class SaveContactValidator : AbstractValidator<SaveContactCommand>
{
    public SaveContactValidator()
    {
        RuleFor(x => x).Must(x => !string.IsNullOrWhiteSpace(x.DisplayName) || x.Emails.Count > 0).WithErrorCode("contact_empty");
        RuleFor(x => x.DisplayName).MaximumLength(300).WithErrorCode(ValidationCodes.TooLong);
        RuleForEach(x => x.Emails).Must(e => ContactMapping.PlainAddress(e.Value) is not null).WithErrorCode(ValidationCodes.InvalidFormat);
        RuleFor(x => x.Emails.Count).LessThanOrEqualTo(20);
        RuleFor(x => x.Phones.Count).LessThanOrEqualTo(20);
        RuleFor(x => x.Notes).MaximumLength(10_000).WithErrorCode(ValidationCodes.TooLong);
        RuleFor(x => x.Birthday).Must(b => string.IsNullOrWhiteSpace(b) || Birthdays.Normalize(b) is not null).WithErrorCode("invalid_date");
        RuleFor(x => x.Website).MaximumLength(2000).WithErrorCode(ValidationCodes.TooLong);
        // Dropped without a word before, the contact "saved" (BUG-690).
        RuleFor(x => x.Website).Must(w => string.IsNullOrWhiteSpace(w) || ContactMapping.WebAddress(w) is not null).WithErrorCode(ValidationCodes.InvalidFormat);
        RuleForEach(x => x.Phones).Must(p => p.Value.Trim().Length <= ContactMapping.MaxPhoneLength).WithErrorCode(ValidationCodes.TooLong);
        RuleFor(x => x.Anniversary).Must(b => string.IsNullOrWhiteSpace(b) || Birthdays.Normalize(b) is not null).WithErrorCode("invalid_date");
        RuleFor(x => x.Nickname).MaximumLength(300).WithErrorCode(ValidationCodes.TooLong);
        RuleFor(x => x.Manager).MaximumLength(300).WithErrorCode(ValidationCodes.TooLong);
        RuleFor(x => x.Addresses).Must(a => a is null || a.Count <= 10).WithErrorCode(ValidationCodes.TooMany);
    }
}

public sealed class SaveContactHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<SaveContactCommand, Guid>
{
    public const int MaxContacts = 25_000;

    public async Task<Guid> Handle(SaveContactCommand c, CancellationToken ct)
    {
        Contact row;
        // A new contact is counted and added under a lock of the person: the bound holds for requests at once (BUG-307). A changed one
        // too: its groups are removed and added again, both or neither, one save after the other (BUG-547).
        await using var tx = await Common.PersonLock.BeginAsync(db, "contacts", me.UserId, ct);
        if (c.Id is { } id)
        {
            row = await db.Contacts.FirstOrDefaultAsync(x => x.Id == id && x.UserId == me.UserId, ct) ?? throw AppException.NotFound("contact_not_found");
        }
        else
        {
            if (await db.Contacts.CountAsync(x => x.UserId == me.UserId, ct) >= MaxContacts)
            {
                throw AppException.BadRequest("too_many_contacts");
            }

            row = new Contact { TenantId = me.TenantId, UserId = me.UserId };
            db.Contacts.Add(row);
        }

        ContactMapping.Apply(row, new ContactCard
        {
            DisplayName = c.DisplayName, Emails = c.Emails, Phones = c.Phones, Org = c.Org, Title = c.Title, Notes = c.Notes,
            Department = c.Department, Website = c.Website, Addresses = c.Addresses ?? [], Birthday = c.Birthday,
            Nickname = c.Nickname, Manager = c.Manager, Anniversary = c.Anniversary,
        });
        row.IsAutoSaved = false; // editing an "other contact" makes it a real one
        if (c.GroupIds is { } groups)
        {
            var own = await db.ContactGroups.Where(g => g.UserId == me.UserId && groups.Contains(g.Id)).Select(g => g.Id).ToListAsync(ct);
            await db.SaveChangesAsync(ct);
            await db.ContactGroupMembers.Where(m => m.ContactId == row.Id).ExecuteDeleteAsync(ct);
            db.ContactGroupMembers.AddRange(own.Select(g => new ContactGroupMember { TenantId = me.TenantId, GroupId = g, ContactId = row.Id }));
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return row.Id;
    }
}

public sealed record DeleteContactsCommand(IReadOnlyList<Guid> Ids) : IRequest<int>;

public sealed class DeleteContactsValidator : AbstractValidator<DeleteContactsCommand>
{
    public const int MaxIds = 1000;

    public DeleteContactsValidator()
    {
        RuleFor(x => x.Ids).NotNull().WithErrorCode(ValidationCodes.Required);
        RuleFor(x => x.Ids.Count).LessThanOrEqualTo(MaxIds).WithErrorCode(ValidationCodes.TooMany).When(x => x.Ids is not null); // BUG-296
    }
}

public sealed class DeleteContactsHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<DeleteContactsCommand, int>
{
    public async Task<int> Handle(DeleteContactsCommand c, CancellationToken ct)
    {
        await db.ContactGroupMembers.Where(m => c.Ids.Contains(m.ContactId) && db.Contacts.Any(x => x.Id == m.ContactId && x.UserId == me.UserId)).ExecuteDeleteAsync(ct);
        // Removed for good (BUG-222): a soft-deleted contact kept other people's details, and its photo in storage, for ever.
        return await db.Contacts.Where(x => c.Ids.Contains(x.Id) && x.UserId == me.UserId).ExecuteDeleteAsync(ct);
    }
}

// ---------- photo ----------

public sealed record SetContactPhotoCommand(Guid Id, byte[]? Content, string? ContentType) : IRequest<Unit>;

public sealed class SetContactPhotoHandler(BlueMailDbContext db, ICurrentUser me, BlobStore blobs) : IRequestHandler<SetContactPhotoCommand, Unit>
{
    public async Task<Unit> Handle(SetContactPhotoCommand c, CancellationToken ct)
    {
        var row = await db.Contacts.FirstOrDefaultAsync(x => x.Id == c.Id && x.UserId == me.UserId, ct) ?? throw AppException.NotFound("contact_not_found");
        if (c.Content is null)
        {
            row.PhotoSha256 = null;
            row.PhotoContentType = null;
        }
        else
        {
            var type = ImageType(c.Content) ?? throw AppException.BadRequest("photo_not_image");
            if (c.Content.Length > VCard.MaxPhotoBytes)
            {
                throw AppException.BadRequest("photo_too_large");
            }

            var stream = new MemoryStream(c.Content, writable: false);
            var sha = await BlobStore.HashAsync(stream, ct);
            await BlobRefs.EnsureAsync(db, blobs, me.TenantId, sha, stream, ct);

            row.PhotoSha256 = sha;
            row.PhotoContentType = type;
        }

        await db.SaveChangesAsync(ct);
        return Unit.Value;
    }

    /// <summary>JPEG or PNG by magic bytes, whatever the client claims.</summary>
    public static string? ImageType(byte[] b) =>
        b is [0xFF, 0xD8, 0xFF, ..] ? "image/jpeg" : b is [0x89, 0x50, 0x4E, 0x47, ..] ? "image/png" : null;
}

public sealed record GetContactPhotoQuery(Guid Id) : IRequest<(byte[] Content, string ContentType)?>;

public sealed class GetContactPhotoHandler(BlueMailDbContext db, ICurrentUser me, BlobStore blobs) : IRequestHandler<GetContactPhotoQuery, (byte[] Content, string ContentType)?>
{
    public async Task<(byte[] Content, string ContentType)?> Handle(GetContactPhotoQuery q, CancellationToken ct)
    {
        var row = await db.Contacts.AsNoTracking().FirstOrDefaultAsync(x => x.Id == q.Id && x.UserId == me.UserId, ct);
        if (row?.PhotoSha256 is null || row.PhotoContentType is null)
        {
            return null;
        }

        var ms = new MemoryStream();
        await blobs.ReadAsync(me.TenantId, row.PhotoSha256, ms, ct: ct);
        return (ms.ToArray(), row.PhotoContentType);
    }
}

// ---------- groups ----------

public sealed record ContactGroupDto(Guid Id, string Name, int Members);

public sealed record ListContactGroupsQuery : IRequest<IReadOnlyList<ContactGroupDto>>;

public sealed class ListContactGroupsHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<ListContactGroupsQuery, IReadOnlyList<ContactGroupDto>>
{
    public async Task<IReadOnlyList<ContactGroupDto>> Handle(ListContactGroupsQuery q, CancellationToken ct) =>
        await db.ContactGroups.AsNoTracking().Where(g => g.UserId == me.UserId).OrderBy(g => EF.Functions.Collate(g.Name, NameOrder.Collation))
            .Select(g => new ContactGroupDto(g.Id, g.Name,
                db.ContactGroupMembers.Count(m => m.GroupId == g.Id && db.Contacts.Any(c => c.Id == m.ContactId && c.DeletedAt == null))))
            .ToListAsync(ct);
}

public sealed record SaveContactGroupCommand(Guid? Id, string Name) : IRequest<Guid>;

public sealed class SaveContactGroupValidator : AbstractValidator<SaveContactGroupCommand>
{
    public SaveContactGroupValidator() => RuleFor(x => x.Name).NotEmpty().MaximumLength(200).WithErrorCode(ValidationCodes.TooLong);
}

public sealed class SaveContactGroupHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<SaveContactGroupCommand, Guid>
{
    /// <summary>Groups per person, by any way they are made (by hand, a file's categories, a migration; BUG-237).</summary>
    public const int MaxGroups = 500;

    public async Task<Guid> Handle(SaveContactGroupCommand c, CancellationToken ct)
    {
        var name = c.Name.Trim();
        await using var tx = c.Id is null ? await Common.PersonLock.BeginAsync(db, "contact-groups", me.UserId, ct) : null; // BUG-307
        if (c.Id is null && await db.ContactGroups.CountAsync(g => g.UserId == me.UserId, ct) >= MaxGroups)
        {
            throw AppException.BadRequest("too_many_groups");
        }

        if (await db.ContactGroups.AnyAsync(g => g.UserId == me.UserId && g.Name == name && g.Id != (c.Id ?? Guid.Empty), ct))
        {
            throw AppException.Conflict("group_exists");
        }

        var row = c.Id is { } id
            ? await db.ContactGroups.FirstOrDefaultAsync(g => g.Id == id && g.UserId == me.UserId, ct) ?? throw AppException.NotFound("group_not_found")
            : db.ContactGroups.Add(new ContactGroup { TenantId = me.TenantId, UserId = me.UserId }).Entity;
        row.Name = name;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            throw AppException.Conflict("group_exists"); // parallel create with the same name (unique index)
        }

        if (tx is not null)
        {
            await tx.CommitAsync(ct);
        }

        return row.Id;
    }
}

public sealed record DeleteContactGroupCommand(Guid Id) : IRequest<Unit>;

public sealed class DeleteContactGroupHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<DeleteContactGroupCommand, Unit>
{
    public async Task<Unit> Handle(DeleteContactGroupCommand c, CancellationToken ct)
    {
        var n = await db.ContactGroups.Where(g => g.Id == c.Id && g.UserId == me.UserId).ExecuteUpdateAsync(g => g.SetProperty(x => x.DeletedAt, DateTimeOffset.UtcNow), ct);
        if (n == 0)
        {
            throw AppException.NotFound("group_not_found");
        }

        await db.ContactGroupMembers.Where(m => m.GroupId == c.Id).ExecuteDeleteAsync(ct);
        return Unit.Value;
    }
}

// ---------- import / export / merge ----------

public sealed record ImportContactsCommand(string FileName, string Text, Guid? GroupId) : IRequest<ImportContactsResult>;

public sealed record ImportContactsResult(int Created, int Merged, int Skipped);

/// <summary>vCard or CSV (Google, Outlook). A card whose address is already known is merged into that contact.</summary>
public sealed class ImportContactsHandler(BlueMailDbContext db, ICurrentUser me, BlobStore blobs) : IRequestHandler<ImportContactsCommand, ImportContactsResult>
{
    public async Task<ImportContactsResult> Handle(ImportContactsCommand c, CancellationToken ct)
    {
        var isVcf = c.FileName.EndsWith(".vcf", StringComparison.OrdinalIgnoreCase) || c.Text.TrimStart('﻿').StartsWith("BEGIN:VCARD", StringComparison.OrdinalIgnoreCase);
        var cards = isVcf ? VCard.Read(c.Text) : ContactCsv.Read(c.Text);
        if (cards.Count == 0)
        {
            throw AppException.BadRequest("no_contacts_in_file");
        }

        var (created, merged, skipped) = (0, 0, 0);
        var groupIds = new Dictionary<string, Guid?>(StringComparer.Ordinal);
        // The bound is for all of a person's contacts, not each file (BUG-224): new ones stop at MaxContacts, merges go on. Imports
        // at once each counted the same room (BUG-307): under the same lock as adding one contact.
        await using var tx = await Common.PersonLock.BeginAsync(db, "contacts", me.UserId, ct);
        var room = SaveContactHandler.MaxContacts - await db.Contacts.CountAsync(x => x.UserId == me.UserId, ct);
        skipped += Math.Max(0, cards.Count - SaveContactHandler.MaxContacts);
        foreach (var card in cards.Take(SaveContactHandler.MaxContacts))
        {
            if (string.IsNullOrWhiteSpace(card.DisplayName) && card.Emails.Count == 0 && card.Phones.Count == 0 && string.IsNullOrWhiteSpace(card.Org))
            {
                skipped++;
                continue;
            }

            var keys = card.Emails.Select(e => e.Value.Trim().ToLowerInvariant()).ToList();
            // Into one that can hold both; what did not fit was cut without a word (BUG-702).
            var (existing, both) = keys.Count == 0 ? default
                : (await db.Contacts.Where(x => x.UserId == me.UserId && x.EmailKeys.Any(k => keys.Contains(k))).OrderBy(x => x.IsAutoSaved).ThenBy(x => x.CreatedAt).ThenBy(x => x.Id)
                    .Take(20).ToListAsync(ct)).Select(x => (Contact: x, Both: ContactMerge.Combine(ContactMapping.ToCard(x), card))).FirstOrDefault(x => ContactMerge.Fits(x.Both));
            if (existing is not null)
            {
                ContactMapping.Apply(existing, both);
                existing.IsFavorite |= card.Favorite;
                existing.IsAutoSaved = false;
                merged++;
            }
            else if (room <= 0)
            {
                skipped++;
                continue;
            }
            else
            {
                room--;
                existing = new Contact { TenantId = me.TenantId, UserId = me.UserId, IsFavorite = card.Favorite };
                ContactMapping.Apply(existing, card);
                db.Contacts.Add(existing);
                created++;
            }

            if (card.Photo is not null && existing.PhotoSha256 is null)
            {
                var stream = new MemoryStream(card.Photo, writable: false);
                var sha = await BlobStore.HashAsync(stream, ct);
                await BlobRefs.EnsureAsync(db, blobs, me.TenantId, sha, stream, ct);

                existing.PhotoSha256 = sha;
                existing.PhotoContentType = card.PhotoType;
            }

            await db.SaveChangesAsync(ct);
            if (c.GroupId is { } g && await db.ContactGroups.AnyAsync(x => x.Id == g && x.UserId == me.UserId, ct)
                                   && !await db.ContactGroupMembers.AnyAsync(m => m.GroupId == g && m.ContactId == existing.Id, ct))
            {
                db.ContactGroupMembers.Add(new ContactGroupMember { TenantId = me.TenantId, GroupId = g, ContactId = existing.Id });
                await db.SaveChangesAsync(ct);
            }

            // CATEGORIES: the groups of those names, made when missing (as Outlook and Google export their groups).
            foreach (var name in card.Categories)
            {
                if (!groupIds.TryGetValue(name, out var found))
                {
                    found = await GroupAsync(name, ct);
                    groupIds[name] = found;
                }

                if (found is not { } groupId)
                {
                    continue; // at the most groups: the contact comes without this one
                }

                if (!await db.ContactGroupMembers.AnyAsync(m => m.GroupId == groupId && m.ContactId == existing.Id, ct))
                {
                    db.ContactGroupMembers.Add(new ContactGroupMember { TenantId = me.TenantId, GroupId = groupId, ContactId = existing.Id });
                    await db.SaveChangesAsync(ct);
                }
            }
        }

        await tx.CommitAsync(ct);
        return new ImportContactsResult(created, merged, skipped);
    }

    private async Task<Guid?> GroupAsync(string name, CancellationToken ct)
    {
        if (await db.ContactGroups.Where(g => g.UserId == me.UserId && g.Name == name).Select(g => (Guid?)g.Id).FirstOrDefaultAsync(ct) is { } id)
        {
            return id;
        }

        if (await db.ContactGroups.CountAsync(g => g.UserId == me.UserId, ct) >= SaveContactGroupHandler.MaxGroups)
        {
            return null;
        }

        var row = db.ContactGroups.Add(new ContactGroup { TenantId = me.TenantId, UserId = me.UserId, Name = name }).Entity;
        try
        {
            await db.SaveChangesAsync(ct);
            return row.Id;
        }
        catch (DbUpdateException)
        {
            // Made at the same moment by another request (unique name): use that one.
            db.Entry(row).State = EntityState.Detached;
            return await db.ContactGroups.Where(g => g.UserId == me.UserId && g.Name == name).Select(g => g.Id).FirstAsync(ct);
        }
    }
}

public static class ContactMerge
{
    /// <summary>Whether one contact can hold it all; what does not fit would be lost with the merged copy (BUG-584).</summary>
    public static bool Fits(ContactCard c) => c.Emails.Count <= ContactMapping.MaxEmails && c.Phones.Count <= ContactMapping.MaxPhones
        && c.Addresses.Count <= ContactMapping.MaxAddresses && (c.Notes?.Length ?? 0) <= ContactMapping.MaxNotes;

    /// <summary>The same number however it is spaced; letters count, some numbers are written with them ("1800-FLOWERS").</summary>
    private static string PhoneKey(string value) => new string(value.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant() is { Length: > 0 } key ? key : value;

    /// <summary>Union of addresses and numbers; blank fields filled from the other card; notes kept from both.</summary>
    public static ContactCard Combine(ContactCard a, ContactCard b) => new()
    {
        DisplayName = string.IsNullOrWhiteSpace(a.DisplayName) || a.Emails.Any(e => e.Value == a.DisplayName) ? b.DisplayName : a.DisplayName,
        Emails = a.Emails.Concat(b.Emails).DistinctBy(e => e.Value.Trim().ToLowerInvariant()).ToList(),
        Phones = a.Phones.Concat(b.Phones).DistinctBy(p => PhoneKey(p.Value)).ToList(),
        Org = a.Org ?? b.Org,
        Title = a.Title ?? b.Title,
        Department = a.Department ?? b.Department,
        Website = a.Website ?? b.Website,
        Birthday = a.Birthday ?? b.Birthday,
        Nickname = a.Nickname ?? b.Nickname,
        Manager = a.Manager ?? b.Manager,
        Anniversary = a.Anniversary ?? b.Anniversary,
        Addresses = a.Addresses.Concat(b.Addresses).DistinctBy(x => x.Value.Trim().ToLowerInvariant()).ToList(),
        Notes = a.Notes is null ? b.Notes : b.Notes is null || a.Notes.Contains(b.Notes, StringComparison.Ordinal) ? a.Notes : a.Notes + "\n\n" + b.Notes,
    };
}

/// <summary>The export as a stream the caller disposes (a temporary file for vCard, whose cards carry photos).</summary>
public sealed record ExportContactsQuery(string Format, Guid? GroupId) : IRequest<(Stream Content, string ContentType, string FileName)>;

public sealed class ExportContactsHandler(BlueMailDbContext db, ICurrentUser me, BlobStore blobs) : IRequestHandler<ExportContactsQuery, (Stream Content, string ContentType, string FileName)>
{
    public async Task<(Stream Content, string ContentType, string FileName)> Handle(ExportContactsQuery q, CancellationToken ct)
    {
        var query = db.Contacts.AsNoTracking().Where(c => c.UserId == me.UserId && !c.IsAutoSaved);
        if (q.GroupId is { } g)
        {
            query = query.Where(c => db.ContactGroupMembers.Any(m => m.GroupId == g && m.ContactId == c.Id));
        }

        // The person's group names first (bounded by their groups' members), then the contacts streamed into a temporary file:
        // all 50 000 rows and the file in memory at once could take the API past its memory (BUG-395).
        var groupNames = (await db.ContactGroupMembers.AsNoTracking()
                .Join(db.ContactGroups.Where(g => g.UserId == me.UserId), m => m.GroupId, g => g.Id, (m, g) => new { m.ContactId, g.Name })
                .ToListAsync(ct))
            .ToLookup(x => x.ContactId, x => x.Name);
        var rows = query.OrderBy(c => EF.Functions.Collate(c.DisplayName, NameOrder.Collation)).ThenBy(c => c.Id).AsAsyncEnumerable();
        var csv = q.Format == "csv";
        var file = BlobStore.TempFile();
        try
        {
            await using (var writer = new StreamWriter(file, new UTF8Encoding(csv), 65536, leaveOpen: true))
            {
                if (csv)
                {
                    await ContactCsv.WriteAsync(writer, ContactExport.CardsAsync(rows, groupNames, null, me.TenantId, ct), ct);
                }
                else
                {
                    await VCard.WriteAsync(writer, ContactExport.CardsAsync(rows, groupNames, blobs, me.TenantId, ct), ct);
                }
            }

            file.Position = 0;
            return csv ? (file, "text/csv", "contacts.csv") : (file, "text/vcard", "contacts.vcf");
        }
        catch
        {
            await file.DisposeAsync();
            throw;
        }
    }
}

/// <summary>Contacts as cards, each with its photo read when the card is reached (one photo in memory at a time, BUG-298).</summary>
public static class ContactExport
{
    public static IAsyncEnumerable<ContactCard> CardsAsync(IEnumerable<Contact> rows, ILookup<Guid, string> groupNames, BlobStore blobs, Guid tenantId,
        CancellationToken ct) => CardsAsync(rows.ToAsyncEnumerable(), groupNames, blobs, tenantId, ct);

    /// <summary>Without <paramref name="blobs"/> no photos are read (CSV has no column for them).</summary>
    public static async IAsyncEnumerable<ContactCard> CardsAsync(IAsyncEnumerable<Contact> rows, ILookup<Guid, string> groupNames, BlobStore? blobs, Guid tenantId,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var r in rows.WithCancellation(ct))
        {
            var card = ContactMapping.ToCard(r) with { Categories = groupNames[r.Id].Order(StringComparer.Ordinal).ToList() };
            if (r.PhotoSha256 is not null && blobs is not null)
            {
                using var ms = new MemoryStream();
                var read = true;
                try
                {
                    await blobs.ReadAsync(tenantId, r.PhotoSha256, ms, ct: ct);
                }
                catch (Exception e) when (BlobStore.IsReadFailure(e))
                {
                    read = false; // the contact without its photo, not no contacts at all (BUG-520)
                }

                if (read)
                {
                    card = card with { Photo = ms.ToArray(), PhotoType = r.PhotoContentType };
                }
            }

            yield return card;
        }
    }
}

public sealed record MergeDuplicatesCommand : IRequest<int>;

/// <summary>
/// Contacts sharing an address become one: the oldest the person made keeps its id and name, before any saved by itself (BUG-584);
/// groups are carried over.
/// </summary>
public sealed class MergeDuplicatesHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<MergeDuplicatesCommand, int>
{
    /// <summary>Contacts loaded at once: all of a person's 50 000 were tracked in memory together (BUG-397).</summary>
    public const int BatchSize = 1000;

    public async Task<int> Handle(MergeDuplicatesCommand c, CancellationToken ct)
    {
        // Only the addresses first, to find the contacts that share one (a set merges only within itself), then those sets in batches.
        var light = await db.Contacts.AsNoTracking().Where(x => x.UserId == me.UserId).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
            .Select(x => new { x.Id, x.EmailKeys }).ToListAsync(ct);
        var parent = Enumerable.Range(0, light.Count).ToArray();
        int Find(int i)
        {
            while (parent[i] != i)
            {
                i = parent[i] = parent[parent[i]];
            }

            return i;
        }

        var firstWithKey = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < light.Count; i++)
        {
            foreach (var k in light[i].EmailKeys)
            {
                if (firstWithKey.TryGetValue(k, out var j))
                {
                    parent[Find(i)] = Find(j);
                }
                else
                {
                    firstWithKey[k] = i;
                }
            }
        }

        var sets = Enumerable.Range(0, light.Count).GroupBy(Find).Where(g => g.Count() > 1).Select(g => g.Select(i => light[i].Id).ToList()).ToList();
        var removed = 0;
        var batch = new List<Guid>();
        foreach (var set in sets)
        {
            batch.AddRange(set);
            if (batch.Count >= BatchSize)
            {
                removed += await MergeAsync(batch, ct);
                batch.Clear();
            }
        }

        if (batch.Count > 0)
        {
            removed += await MergeAsync(batch, ct);
        }

        return removed;
    }

    private async Task<int> MergeAsync(List<Guid> ids, CancellationToken ct)
    {
        await using var tx = await Common.PersonLock.BeginAsync(db, "contacts", me.UserId, ct); // as a save (BUG-547)
        var all = await db.Contacts.Where(x => x.UserId == me.UserId && ids.Contains(x.Id)).OrderBy(x => x.IsAutoSaved).ThenBy(x => x.CreatedAt).ThenBy(x => x.Id).ToListAsync(ct);
        var removed = 0;
        // The groups of all of them at once: three queries for each merged contact took minutes in a large address book.
        var groupsOf = (await db.ContactGroupMembers.AsNoTracking().Where(m => ids.Contains(m.ContactId)).Select(m => new { m.ContactId, m.GroupId }).ToListAsync(ct))
            .GroupBy(m => m.ContactId).ToDictionary(g => g.Key, g => g.Select(m => m.GroupId).ToHashSet());
        var gone = new HashSet<Guid>();
        var joined = new List<(Guid Group, Guid Contact)>();
        // Again until nothing merges: one that took over an address may now share it with another before or after it.
        for (var before = -1; before != removed;)
        {
            before = removed;
            var owner = new Dictionary<string, Contact>(StringComparer.Ordinal);
            foreach (var contact in all.Where(x => !gone.Contains(x.Id)))
            {
                var keep = contact.EmailKeys.Select(k => owner.GetValueOrDefault(k)).FirstOrDefault(k => k is not null && k.DeletedAt == null);
                if (keep is null)
                {
                    foreach (var k in contact.EmailKeys)
                    {
                        owner[k] = contact;
                    }

                    continue;
                }

                var both = ContactMerge.Combine(ContactMapping.ToCard(keep), ContactMapping.ToCard(contact));
                if (!ContactMerge.Fits(both))
                {
                    continue; // stays as it is
                }

                ContactMapping.Apply(keep, both);
                keep.IsFavorite |= contact.IsFavorite;
                keep.IsAutoSaved &= contact.IsAutoSaved;
                keep.ContactCount += contact.ContactCount;
                keep.LastContactedAt = new[] { keep.LastContactedAt, contact.LastContactedAt }.Max();
                keep.PhotoSha256 ??= contact.PhotoSha256;
                keep.PhotoContentType ??= contact.PhotoContentType;
                foreach (var k in keep.EmailKeys)
                {
                    owner.TryAdd(k, keep);
                }

                if (groupsOf.GetValueOrDefault(contact.Id) is { } groups)
                {
                    if (!groupsOf.TryGetValue(keep.Id, out var already))
                    {
                        groupsOf[keep.Id] = already = [];
                    }

                    joined.AddRange(groups.Where(already.Add).Select(g => (g, keep.Id)));
                }

                gone.Add(contact.Id);
                // Gone for good, as a deleted contact (BUG-222): a merged copy kept its details, hidden, for ever (BUG-328).
                db.Contacts.Remove(contact);
                removed++;
            }
        }

        db.ContactGroupMembers.AddRange(joined.Where(x => !gone.Contains(x.Contact)).Select(x => new ContactGroupMember { TenantId = me.TenantId, GroupId = x.Group, ContactId = x.Contact }));
        await db.ContactGroupMembers.Where(m => gone.Contains(m.ContactId)).ExecuteDeleteAsync(ct);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        db.ChangeTracker.Clear();
        return removed;
    }
}

// ---------- organisation directory ----------

public sealed record DirectoryEntryDto(string Kind, Guid Id, string Name, string Email, string? OrgUnit);

public sealed record ListDirectoryQuery(string? Q) : IRequest<IReadOnlyList<DirectoryEntryDto>>;

/// <summary>People, groups, shared mailboxes and mail contacts of the organisation; administrators can hide people and contacts (PROMPT 6.10).</summary>
public sealed class ListDirectoryHandler(BlueMailDbContext db) : IRequestHandler<ListDirectoryQuery, IReadOnlyList<DirectoryEntryDto>>
{
    public async Task<IReadOnlyList<DirectoryEntryDto>> Handle(ListDirectoryQuery q, CancellationToken ct)
    {
        var hidden = db.DirectoryOverrides.Where(o => o.HideFromDirectory).Select(o => o.UserId);
        var term = q.Q?.Trim() ?? "";
        var like = Common.LikePattern.Contains(term);
        var users = await db.Users.AsNoTracking().Where(u => u.DeletedAt == null && u.Status == UserStatus.Active && !hidden.Contains(u.Id)
                                                             && (term == "" || EF.Functions.ILike(u.PrimaryEmail, like, Common.LikePattern.Escape) ||
                                                                 EF.Functions.ILike(EF.Functions.Unaccent(u.DisplayName), EF.Functions.Unaccent(like), Common.LikePattern.Escape)))
            .OrderBy(u => EF.Functions.Collate(u.DisplayName, NameOrder.Collation)).Take(500)
            .Select(u => new DirectoryEntryDto("USER", u.Id, u.DisplayName, u.PrimaryEmail,
                db.OrgUnits.Where(o => o.Id == u.OrgUnitId).Select(o => o.Name).FirstOrDefault()))
            .ToListAsync(ct);
        var groups = await db.Groups.AsNoTracking().Where(g => g.DeletedAt == null && (term == "" || EF.Functions.ILike(EF.Functions.Unaccent(g.Name), EF.Functions.Unaccent(like), Common.LikePattern.Escape) || EF.Functions.ILike(g.Email, like, Common.LikePattern.Escape)))
            .OrderBy(g => EF.Functions.Collate(g.Name, NameOrder.Collation)).Take(200).Select(g => new DirectoryEntryDto("GROUP", g.Id, g.Name, g.Email, null)).ToListAsync(ct);
        var shared = await db.SharedMailboxes.AsNoTracking().Where(s => s.DeletedAt == null && s.GroupId == null && (term == "" || EF.Functions.ILike(EF.Functions.Unaccent(s.Name), EF.Functions.Unaccent(like), Common.LikePattern.Escape) || EF.Functions.ILike(s.Email, like, Common.LikePattern.Escape)))
            .OrderBy(s => EF.Functions.Collate(s.Name, NameOrder.Collation)).Take(200).Select(s => new DirectoryEntryDto("SHARED", s.Id, s.Name, s.Email, null)).ToListAsync(ct);
        // Organisation mail contacts (outside people the administrators added, P-MAIL-12), unless hidden.
        var contacts = await db.OrgContacts.AsNoTracking().Where(c => !c.HiddenFromDirectory && (term == "" || EF.Functions.ILike(c.Email, like, Common.LikePattern.Escape)
                                                                      || EF.Functions.ILike(EF.Functions.Unaccent(c.DisplayName), EF.Functions.Unaccent(like), Common.LikePattern.Escape)))
            .OrderBy(c => EF.Functions.Collate(c.DisplayName, NameOrder.Collation)).Take(200).Select(c => new DirectoryEntryDto("CONTACT", c.Id, c.DisplayName, c.Email, c.Company)).ToListAsync(ct);
        return [.. users, .. groups, .. shared, .. contacts];
    }
}

public sealed record SetDirectoryVisibilityCommand(Guid UserId, bool Hidden) : IRequest<Unit>;

public sealed class SetDirectoryVisibilityHandler(BlueMailDbContext db, ICurrentUser me, Infrastructure.Audit.AuditWriter audit) : IRequestHandler<SetDirectoryVisibilityCommand, Unit>
{
    public async Task<Unit> Handle(SetDirectoryVisibilityCommand c, CancellationToken ct)
    {
        _ = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == c.UserId, ct) ?? throw AppException.NotFound("user_not_found");
        var row = await db.DirectoryOverrides.FirstOrDefaultAsync(o => o.UserId == c.UserId, ct);
        if (row is null)
        {
            db.DirectoryOverrides.Add(new DirectoryOverride { TenantId = me.TenantId, UserId = c.UserId, HideFromDirectory = c.Hidden });
        }
        else
        {
            row.HideFromDirectory = c.Hidden;
        }

        await db.SaveChangesAsync(ct);
        await audit.WriteAsync(new Infrastructure.Audit.AuditEntry("directory.visibility", Domain.Audit.AuditResult.Success, me.TenantId, me.UserId, me.Email, me.Ip, me.UserAgent, "user",
            c.UserId.ToString(), NewValueJson: JsonSerializer.Serialize(new { hidden = c.Hidden })), ct);
        return Unit.Value;
    }
}

// ---------- auto-save ----------

/// <summary>People a user writes to are saved to "Other contacts" and counted (PROMPT 6.10): the count drives "important".</summary>
public sealed class ContactRecorder(BlueMailDbContext db)
{
    public async Task RecordSentAsync(Guid tenant, Guid userId, IEnumerable<BlueMail.Mime.MailboxAddress> recipients, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var r in recipients.DistinctBy(x => x.Address.ToLowerInvariant()).Take(100))
        {
            if (ContactMapping.PlainAddress(r.Address) is not { } address)
            {
                continue; // kept without its address, it was not found the next time: an empty contact for every message (BUG-585)
            }

            var key = address.ToLowerInvariant();
            var updated = await db.Contacts.IgnoreQueryFilters()
                .Where(c => c.TenantId == tenant && c.UserId == userId && c.DeletedAt == null && c.EmailKeys.Contains(key))
                .ExecuteUpdateAsync(c => c.SetProperty(x => x.ContactCount, x => x.ContactCount + 1).SetProperty(x => x.LastContactedAt, now), ct);
            if (updated == 0)
            {
                if (await db.Contacts.IgnoreQueryFilters().CountAsync(c => c.TenantId == tenant && c.UserId == userId && c.DeletedAt == null, ct)
                    >= SaveContactHandler.MaxContacts)
                {
                    continue; // BUG-224: auto-saved addresses stop at the bound too
                }

                var c = new Contact { TenantId = tenant, UserId = userId, IsAutoSaved = true, ContactCount = 1, LastContactedAt = now };
                ContactMapping.Apply(c, new ContactCard { DisplayName = string.IsNullOrWhiteSpace(r.Name) ? r.Address : r.Name!, Emails = [new LabeledValue(r.Address, null)] });
                db.Contacts.Add(c);
                await db.SaveChangesAsync(ct);
                db.ChangeTracker.Clear();
            }
        }
    }
}
