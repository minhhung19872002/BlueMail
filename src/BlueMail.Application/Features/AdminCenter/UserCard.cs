using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using BlueMail.Application.Common;
using BlueMail.Application.Features.Admin.Policies;
using BlueMail.Application.Features.BlueId;
using BlueMail.Domain.Audit;
using BlueMail.Domain.Compliance;
using BlueMail.Domain.Identity;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Audit;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Persistence;
using BlueMail.Infrastructure.Security;
using BlueMail.Mime;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.AdminCenter;

// BlueAdmin's product admin contract 5 (docs/00 D42): BlueMail's card in BlueAdmin's page of a person, a shared mailbox or a room.

public sealed record CenterStatusDto(string State, string LabelKey, string Label);

public sealed record CenterCardDto(string Product, string Etag, string TitleKey, string Title, CenterStatusDto Status, IReadOnlyList<CenterSectionDto> Groups,
    IReadOnlyList<CenterFieldDto> Fields, IReadOnlyList<CenterLinkDto> Links);

public sealed record CenterProvisioningDto(string State, DateTimeOffset? Since, string? DetailKey, string? Detail);

/// <summary>Who a BlueID <c>sub</c> is in BlueMail's copy of the directory: a person, a shared mailbox or a room of the caller's tenant.</summary>
internal sealed record CardSubject(string Kind, Guid Id, string Sub, User? User, SharedMailbox? Shared, Domain.Calendar.Room? Room);

internal static class CardData
{
    private const long MiB = 1024 * 1024;

    public static async Task<CardSubject?> FindAsync(BlueMailDbContext db, string sub, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sub) || sub.Length > 200)
        {
            return null;
        }

        var id = BlueIdKeys.Of(sub);
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == id, ct); // the tenant filter keeps other organisations out
        if (user is not null)
        {
            return new CardSubject("user", user.Id, sub, user, null, null);
        }

        var shared = await db.SharedMailboxes.FirstOrDefaultAsync(s => s.GroupId == null && (s.BlueIdSub == sub || s.Id == id), ct);
        if (shared is not null)
        {
            return new CardSubject("shared", shared.Id, sub, null, shared, null);
        }

        var room = await db.Rooms.FirstOrDefaultAsync(r => r.BlueIdSub == sub || r.Id == id, ct);
        return room is null ? null : new CardSubject("room", room.Id, sub, null, null, room);
    }

    /// <summary>Contract 5.1 states: from the copy of the person and their mailbox.</summary>
    public static async Task<(string State, DateTimeOffset? Since, string? Detail)> StateAsync(BlueMailDbContext db, CardSubject s, CancellationToken ct)
    {
        if (s.Room is { } room)
        {
            return room.DeletedAt is not null ? ("DELETED", room.DeletedAt, null) : room.Disabled ? ("DISABLED", room.UpdatedAt, null) : ("PROVISIONED", room.CreatedAt, null);
        }

        if (s.User is { Status: UserStatus.Deleted } || s.User?.DeletedAt is not null || s.Shared?.DeletedAt is not null)
        {
            return ("DELETED", s.User?.DeletedAt ?? s.Shared?.DeletedAt, null);
        }

        var box = await db.Mailboxes.AsNoTracking().Where(m => m.OwnerId == s.Id && m.DeletedAt == null)
            .Select(m => new { m.CreatedAt, m.LockedAt, m.LockReason }).FirstOrDefaultAsync(ct);
        if (box is null)
        {
            return (s.Shared is null ? "NOT_LICENSED" : "PENDING", null, s.Shared is null ? null : "mail.card.detail.creating");
        }

        if (box.LockedAt is not null)
        {
            return box.LockReason == BlueIdMailEvents.LicenseRemoved ? ("NOT_LICENSED", box.LockedAt, null) : ("DISABLED", box.LockedAt, null);
        }

        return s.User is { Status: UserStatus.Suspended } ? ("DISABLED", s.User.UpdatedAt, null) : ("PROVISIONED", box.CreatedAt, null);
    }

    public static CenterStatusDto Status(string state, CultureInfo c)
    {
        var key = "mail.card.state." + state.ToLowerInvariant();
        return new CenterStatusDto(state, key, CenterText.Of(key, c));
    }

    public static string Etag(IDictionary<string, object?> values) =>
        "\"" + Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(values)))[..20] + "\"";

    public static string HtmlOf(string text) =>
        string.Join("<br>", text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Select(l => WebUtility.HtmlEncode(l)));

    /// <summary>
    /// An administrator's forward (card, leaver steps): needs no code (Exchange's ForwardingSmtpAddress), only one is active (a database
    /// rule), and it keeps working after the person is turned off at BlueID (docs/00 D43). Null target turns forwarding off.
    /// </summary>
    public static async Task SetForwardingAsync(BlueMailDbContext db, Guid tenant, Guid owner, string? target, bool keep, CancellationToken ct)
    {
        var rows = await db.ForwardingAddresses.Where(f => f.UserId == owner).ToListAsync(ct);
        foreach (var other in rows.Where(r => r.IsActive && r.TargetEmail != target))
        {
            other.IsActive = false;
            other.AdminSetAt = null;
        }

        await db.SaveChangesAsync(ct); // the old one off before the new one on (ux_forwarding_one_active)
        if (target is null)
        {
            return;
        }

        var row = rows.FirstOrDefault(r => r.TargetEmail == target)
                  ?? db.ForwardingAddresses.Add(new ForwardingAddress { TenantId = tenant, UserId = owner, TargetEmail = target }).Entity;
        row.VerifiedAt ??= DateTimeOffset.UtcNow;
        row.IsActive = true;
        row.KeepCopy = keep;
        row.AdminSetAt = DateTimeOffset.UtcNow;
    }

    public static long MinQuota => 100 * MiB;
    public static long MaxQuota => 100_000 * MiB;
}

/// <summary>Builds the card: the values (for the ETag and PATCH) and the field descriptors.</summary>
internal sealed class CardBuilder(BlueMailDbContext db, string web, CultureInfo c)
{
    private sealed record Grantee(Guid Id, string? Sub, string Name, string Email, bool CanRead, bool CanSendAs, bool CanSendOnBehalf);

    public async Task<(CenterCardDto Card, Dictionary<string, object?> Values)> BuildAsync(CardSubject s, bool canEdit, CancellationToken ct)
    {
        var (state, _, _) = await CardData.StateAsync(db, s, ct);
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        var fields = new List<CenterFieldDto>();
        var groups = new List<string>();
        var links = new List<CenterLinkDto>();
        void Field(string key, string type, string group, object? value, bool editable, Dictionary<string, object>? constraints = null, bool? required = null,
            string? deepLink = null, bool? sensitive = null, string? text = null)
        {
            text ??= key;
            values[key] = value;
            if (!groups.Contains(group))
            {
                groups.Add(group);
            }

            fields.Add(new CenterFieldDto(key, type, $"mail.card.{text}", CenterText.Of($"mail.card.{text}", c), $"mail.card.{text}.help",
                CenterText.Of($"mail.card.{text}.help", c), value, editable && canEdit, required, group, constraints, null, deepLink, sensitive));
        }

        var box = await db.Mailboxes.AsNoTracking().Where(m => m.OwnerId == s.Id && m.DeletedAt == null)
            .Select(m => new
            {
                m.QuotaBytes,
                UsedBytes = db.Messages.Where(x => x.MailboxId == m.Id && x.ExpungedAt == null && x.DeletedAt == null).Sum(x => (long?)x.Size) ?? 0,
                m.ImapEnabled,
                m.WebEnabled,
            }).FirstOrDefaultAsync(ct);
        // What an administrator may set for a person's mailbox and a shared one alike. A shared one has nothing else: what the person it
        // once belonged to had set for themselves does not act, so it is not shown.
        async Task ForwardingAndRepliesAsync(bool adminOnly)
        {
            var forward = await db.ForwardingAddresses.AsNoTracking()
                .FirstOrDefaultAsync(f => f.UserId == s.Id && f.IsActive && f.VerifiedAt != null && (!adminOnly || f.AdminSetAt != null), ct);
            // Mail leaving for another address: BlueAdmin asks the administrator to sign in again first (contract 3.3 sensitive).
            Field("forwardingAddress", "email", "forwarding", forward?.TargetEmail, true, new() { ["maxLength"] = 254 }, sensitive: true);
            Field("forwardingKeepCopy", "bool", "forwarding", forward?.KeepCopy ?? true, true, required: true);

            var vacation = await db.Vacations.AsNoTracking().FirstOrDefaultAsync(v => v.UserId == s.Id && (!adminOnly || v.AdminSetAt != null), ct);
            // An absence that is over answers nobody: "on" was shown, and turning it on again changed nothing (BUG-746).
            Field("autoReplyEnabled", "bool", "autoReply", vacation is { Enabled: true } && !(vacation.EndAt <= DateTimeOffset.UtcNow), true, required: true);
            Field("autoReplyMessage", "text", "autoReply", vacation is null || vacation.Html.Length == 0 ? null : HtmlToText.Convert(vacation.Html).Trim() is { Length: > 0 } words ? words : null, true,
                new() { ["maxLength"] = 10_000 });
        }

        // Who else may use the mailbox. Reading a person's own mail is a bigger step than a shared mailbox's: signed in again first.
        void Access(IReadOnlyList<Grantee> members, bool sensitive)
        {
            object People(Func<Grantee, bool> pick) => members.Where(pick)
                .Select(m => new CenterUserRefDto(m.Sub ?? m.Id.ToString(), m.Name.Length > 0 ? m.Name : m.Email, m.Email)).ToList();
            Field("fullAccess", "users", "access", People(m => m.CanRead), true, new() { ["maxItems"] = 500 }, sensitive: sensitive ? true : null);
            Field("sendAs", "users", "access", People(m => m.CanSendAs), true, new() { ["maxItems"] = 500 }, sensitive: sensitive ? true : null);
            Field("sendOnBehalf", "users", "access", People(m => m.CanSendOnBehalf), true, new() { ["maxItems"] = 500 }, sensitive: sensitive ? true : null);
        }

        var quotaLimits = new Dictionary<string, object> { ["min"] = CardData.MinQuota, ["max"] = CardData.MaxQuota };

        if (s.User is { } user)
        {
            var userLink = $"{web}/admin/users?user={user.Id}";
            links.Add(new CenterLinkDto("mailbox_admin", "mail.center.link.user_settings", CenterText.Of("mail.center.link.user_settings", c), userLink, null));
            if (box is not null)
            {
                Field("quotaBytes", "bytes", "mailbox", box.QuotaBytes, true, quotaLimits, true, userLink);
                Field("storageUsed", "bytes", "mailbox", box.UsedBytes, false);
                Field("mailPrograms", "bool", "mailbox", box.ImapEnabled, true, required: true, deepLink: userLink);
                // No mobileAccess: BlueMail has no mobile app a switch could act on (P-MAIL-20).
                Field("webAccess", "bool", "mailbox", box.WebEnabled, true, required: true);
                Field("showInAddressList", "bool", "mailbox",
                    !await db.DirectoryOverrides.AsNoTracking().AnyAsync(o => o.UserId == user.Id && o.HideFromDirectory, ct), true, required: true);
                var aliases = await db.UserAliases.AsNoTracking().Where(a => a.UserId == user.Id).OrderBy(a => a.Email).Select(a => a.Email).ToListAsync(ct);
                Field("aliases", "emails", "mailbox", aliases, false);
                var holds = await db.LegalHolds.AsNoTracking().Where(h => h.ReleasedAt == null && (h.UserId == user.Id
                        || (h.Scope == HoldScope.OrgUnit && h.OrgUnitId != null && h.OrgUnitId == user.OrgUnitId) || h.Scope == HoldScope.Query))
                    .OrderBy(h => EF.Functions.Collate(h.Name, NameOrder.Collation)).Select(h => new { h.Id, h.Name, h.Scope }).ToListAsync(ct);
                Field("legalHolds", "list", "mailbox", holds.Select(h => new Dictionary<string, string>
                {
                    ["id"] = h.Id.ToString(), ["label"] = h.Name, ["detail"] = CenterText.Of("mail.card.hold." + h.Scope.ToString().ToLowerInvariant(), c),
                }).ToList(), false);

                await ForwardingAndRepliesAsync(adminOnly: false);
                Access(await (from m in db.MailboxDelegates.AsNoTracking()
                              join u in db.Users.AsNoTracking() on m.UserId equals u.Id
                              where m.OwnerUserId == user.Id && u.DeletedAt == null
                              orderby EF.Functions.Collate(u.DisplayName, NameOrder.Collation)
                              select new Grantee(u.Id, u.BlueIdSub, u.DisplayName, u.PrimaryEmail, m.CanRead, m.CanSendAs, m.CanSendOnBehalf)).ToListAsync(ct), sensitive: true);
            }
        }
        else if (s.Shared is { } shared)
        {
            links.Add(new CenterLinkDto("mailbox_admin", "mail.center.link.admin_center", CenterText.Of("mail.center.link.admin_center", c), $"{web}/admin/directory", null));
            if (box is not null)
            {
                Field("quotaBytes", "bytes", "mailbox", box.QuotaBytes, true, quotaLimits, true);
                Field("storageUsed", "bytes", "mailbox", box.UsedBytes, false);
                Field("mailPrograms", "bool", "mailbox", box.ImapEnabled, true, required: true, text: "sharedMailPrograms");
                await ForwardingAndRepliesAsync(adminOnly: true);
                Field("saveSentAs", "bool", "sentItems", shared.SaveSentAs, true, required: true);
                Field("saveSentOnBehalf", "bool", "sentItems", shared.SaveSentOnBehalf, true, required: true);
            }

            Access(await (from m in db.SharedMailboxMembers.AsNoTracking()
                          join u in db.Users.AsNoTracking() on m.UserId equals u.Id
                          where m.SharedMailboxId == shared.Id && u.DeletedAt == null
                          orderby EF.Functions.Collate(u.DisplayName, NameOrder.Collation)
                          select new Grantee(u.Id, u.BlueIdSub, u.DisplayName, u.PrimaryEmail, m.CanRead, m.CanSendAs, m.CanSendOnBehalf)).ToListAsync(ct), sensitive: false);
        }
        else if (s.Room is { } room)
        {
            links.Add(new CenterLinkDto("mailbox_admin", "mail.center.link.admin_center", CenterText.Of("mail.center.link.admin_center", c), $"{web}/admin/directory", null));
            Field("roomEmail", "email", "room", room.Email, false);
            Field("roomCapacity", "int", "room", room.Capacity, false);
            Field("roomLocation", "string", "room", room.Location, false);
            Field("roomBooking", "info", "room", CenterText.Of("mail.card.roomBooking.everyone", c), false);
        }

        var card = new CenterCardDto("MAIL", CardData.Etag(values), "mail.card.title", CenterText.Of("mail.card.title", c), CardData.Status(state, c),
            [.. groups.Select(g => new CenterSectionDto(g, $"mail.card.group.{g}", CenterText.Of($"mail.card.group.{g}", c)))], fields, links);
        return (card, values);
    }
}

public sealed record GetCenterCardQuery(string Sub, bool CanEdit, CultureInfo Culture) : IRequest<CenterCardDto>;

public sealed class GetCenterCardHandler(BlueMailDbContext db, BmSettings settings) : IRequestHandler<GetCenterCardQuery, CenterCardDto>
{
    public async Task<CenterCardDto> Handle(GetCenterCardQuery q, CancellationToken ct)
    {
        var subject = await CardData.FindAsync(db, q.Sub, ct) ?? throw AppException.NotFound("user_not_found");
        return (await new CardBuilder(db, settings.WebUrl.TrimEnd('/'), q.Culture).BuildAsync(subject, q.CanEdit, ct)).Card;
    }
}

public sealed record GetCenterProvisioningQuery(string Sub, CultureInfo Culture) : IRequest<CenterProvisioningDto>;

/// <summary>Contract 5.3. A sub not in the copy yet answers PENDING: BlueAdmin asks right after a licence change, before BlueID's event may have arrived.</summary>
public sealed class GetCenterProvisioningHandler(BlueMailDbContext db) : IRequestHandler<GetCenterProvisioningQuery, CenterProvisioningDto>
{
    public async Task<CenterProvisioningDto> Handle(GetCenterProvisioningQuery q, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(q.Sub) || q.Sub.Length > 200)
        {
            throw AppException.NotFound("user_not_found");
        }

        var subject = await CardData.FindAsync(db, q.Sub, ct);
        if (subject is null)
        {
            const string waiting = "mail.card.detail.waitingForBlueId";
            return new CenterProvisioningDto("PENDING", null, waiting, CenterText.Of(waiting, q.Culture));
        }

        var (state, since, detail) = await CardData.StateAsync(db, subject, ct);
        return new CenterProvisioningDto(state, since, detail, detail is null ? null : CenterText.Of(detail, q.Culture));
    }
}

public sealed record PatchCenterCardCommand(string Sub, string? IfMatch, JsonElement Body, CultureInfo Culture) : IRequest<CenterCardDto>;

/// <summary>Contract 5.2 / 3.4: the editable values of the card, all or none, one audit row. Each value is read where it acts (mailbox quota
/// and IMAP switch, MailboxRules for forwarding and automatic replies, shared mailbox access at sign-in and sending).</summary>
public sealed class PatchCenterCardHandler(BlueMailDbContext db, ICurrentUser me, AuditWriter audit, ISessionValidator sessions, BmSettings settings)
    : IRequestHandler<PatchCenterCardCommand, CenterCardDto>
{
    /// <summary>People whose sessions check again, told after the commit: before it, a check still read the old rows (BUG-382).</summary>
    private readonly HashSet<Guid> _invalidate = [];

    public Task<CenterCardDto> Handle(PatchCenterCardCommand c, CancellationToken ct) => EtagRace.GuardAsync(() => SaveAsync(c, ct)); // BUG-578

    private async Task<CenterCardDto> SaveAsync(PatchCenterCardCommand c, CancellationToken ct)
    {
        var subject = await CardData.FindAsync(db, c.Sub, ct) ?? throw AppException.NotFound("user_not_found");
        if (string.IsNullOrWhiteSpace(c.IfMatch))
        {
            throw new AppException("if_match_required", HttpStatusCode.PreconditionFailed);
        }

        if (c.Body.ValueKind != JsonValueKind.Object || !c.Body.TryGetProperty("values", out var given) || given.ValueKind != JsonValueKind.Object)
        {
            throw new ValidationFailedException([new FieldError("values", "field_required")]);
        }

        var builder = new CardBuilder(db, settings.WebUrl.TrimEnd('/'), c.Culture);
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var (card, current) = await builder.BuildAsync(subject, true, ct);
        if (!string.Equals(c.IfMatch.Trim(), card.Etag, StringComparison.Ordinal))
        {
            throw new AppException("etag_mismatch", HttpStatusCode.PreconditionFailed);
        }

        var editable = card.Fields.Where(f => f.Editable).ToDictionary(f => f.Key, StringComparer.Ordinal);
        var errors = new List<FieldError>();
        var changes = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var p in given.EnumerateObject())
        {
            if (!current.ContainsKey(p.Name))
            {
                errors.Add(new FieldError(p.Name, "field_unknown"));
            }
            else if (!editable.TryGetValue(p.Name, out var field))
            {
                errors.Add(new FieldError(p.Name, "field_read_only"));
            }
            else if (await ParseAsync(subject, field, p.Value, ct) is { } value)
            {
                changes[p.Name] = value.Value;
            }
            else
            {
                errors.Add(new FieldError(p.Name, "field_invalid"));
            }
        }

        if (errors.Count > 0)
        {
            throw new ValidationFailedException(errors);
        }

        changes = changes.Where(kv => JsonSerializer.Serialize(kv.Value) != JsonSerializer.Serialize(Comparable(current[kv.Key]))).ToDictionary(StringComparer.Ordinal);
        if ((changes.ContainsKey("autoReplyEnabled") || changes.ContainsKey("autoReplyMessage"))
            && (bool)changes.GetValueOrDefault("autoReplyEnabled", current["autoReplyEnabled"])! && changes.GetValueOrDefault("autoReplyMessage", current["autoReplyMessage"]) is null)
        {
            throw new ValidationFailedException([new FieldError("autoReplyMessage", "field_required")]); // people got an empty answer (BUG-746)
        }

        if (changes.ContainsKey("forwardingKeepCopy") && changes.GetValueOrDefault("forwardingAddress", current["forwardingAddress"]) is null)
        {
            // Kept with the address: without one nothing was stored, though the answer and the audit row said so.
            if (!changes.ContainsKey("forwardingAddress"))
            {
                throw new ValidationFailedException([new FieldError("forwardingAddress", "field_required")]);
            }

            changes.Remove("forwardingKeepCopy"); // the forward is being ended
        }

        if (changes.Count > 0)
        {
            await ApplyAsync(subject, changes, current, ct);
            await audit.WriteAsync(new AuditEntry("card.update", AuditResult.Success, me.TenantId, me.UserId == Guid.Empty ? null : me.UserId, me.Email, me.Ip,
                me.UserAgent, subject.Kind == "user" ? "user" : subject.Kind == "shared" ? "shared_mailbox" : "room", subject.Id.ToString(),
                JsonSerializer.Serialize(changes.Keys.ToDictionary(k => k, k => Comparable(current[k]))), JsonSerializer.Serialize(changes)), ct);
        }

        await tx.CommitAsync(ct);
        foreach (var person in _invalidate)
        {
            await sessions.InvalidateUserAsync(person);
        }

        db.ChangeTracker.Clear();
        subject = await CardData.FindAsync(db, c.Sub, ct) ?? throw AppException.NotFound("user_not_found");
        return (await builder.BuildAsync(subject, true, ct)).Card;
    }

    /// <summary>The stored form of a current value, as PATCH gives it: people as their ids.</summary>
    private static object? Comparable(object? value) =>
        value is IEnumerable<CenterUserRefDto> people ? people.Select(p => p.Id).Order(StringComparer.Ordinal).ToList() : value;

    private sealed record Box(object? Value);

    private async Task<Box?> ParseAsync(CardSubject s, CenterFieldDto f, JsonElement v, CancellationToken ct)
    {
        if (v.ValueKind == JsonValueKind.Null)
        {
            return f.Required == true ? null : new Box(null);
        }

        switch (f.Type)
        {
            case "bool":
                return v.ValueKind is JsonValueKind.True or JsonValueKind.False ? new Box(v.GetBoolean()) : null;
            case "bytes":
                return v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var b) && b >= CardData.MinQuota && b <= CardData.MaxQuota ? new Box(b) : null;
            case "text":
                return v.ValueKind == JsonValueKind.String && v.GetString()!.Length <= 10_000 ? new Box(v.GetString()!.Trim() is { Length: > 0 } t ? t : null) : null;
            case "email":
            {
                if (v.ValueKind != JsonValueKind.String)
                {
                    return null;
                }

                var text = v.GetString()!.Trim();
                if (text.Length == 0)
                {
                    return new Box(null);
                }

                var address = text.ToLowerInvariant();
                if (!new System.ComponentModel.DataAnnotations.EmailAddressAttribute().IsValid(address) || address.Length > 254 || address.Count(ch => ch == '@') != 1
                    || address == (s.User?.PrimaryEmail ?? s.Shared?.Email)?.ToLowerInvariant())
                {
                    return null;
                }

                // An address outside the organisation only when its policy allows forwarding out (as the user's own settings).
                var domain = address[(address.IndexOf('@') + 1)..];
                var own = await db.Domains.AnyAsync(d => d.Domain == domain && d.VerifiedAt != null, ct); // BUG-401
                if (!own && !await new PolicyService(db).BoolAsync(me.TenantId, s.User?.OrgUnitId, PolicyKeys.AllowExternalForwarding, ct))
                {
                    return null;
                }

                return new Box(address);
            }

            case "users":
            {
                if (v.ValueKind != JsonValueKind.Array || v.GetArrayLength() > 500)
                {
                    return null;
                }

                var ids = new List<string>();
                foreach (var item in v.EnumerateArray())
                {
                    var id = item.ValueKind == JsonValueKind.String ? item.GetString()
                        : item.ValueKind == JsonValueKind.Object && item.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() : null;
                    if (string.IsNullOrWhiteSpace(id) || id.Length > 200)
                    {
                        return null;
                    }

                    ids.Add(id);
                }

                var keys = ids.Select(BlueIdKeys.Of).ToList();
                if (keys.Contains(s.Id))
                {
                    return null; // the owner has every right already
                }

                var found = await db.Users.Where(u => keys.Contains(u.Id) && u.DeletedAt == null).CountAsync(ct);
                return found == keys.Distinct().Count() ? new Box(ids.Distinct().Order(StringComparer.Ordinal).ToList()) : null;
            }

            default:
                return null;
        }
    }

    private async Task ApplyAsync(CardSubject s, Dictionary<string, object?> changes, Dictionary<string, object?> current, CancellationToken ct)
    {
        var box = await db.Mailboxes.FirstOrDefaultAsync(m => m.OwnerId == s.Id && m.DeletedAt == null, ct);
        if (box is not null && changes.TryGetValue("quotaBytes", out var quota))
        {
            box.QuotaBytes = (long)quota!;
        }

        if (box is not null && changes.TryGetValue("mailPrograms", out var programs))
        {
            box.ImapEnabled = (bool)programs!;
            if (s.User is not null)
            {
                _invalidate.Add(s.Id); // open IMAP sessions of the person stop (BUG-382)
            }
        }

        if (box is not null && changes.TryGetValue("webAccess", out var onWeb))
        {
            box.WebEnabled = (bool)onWeb!;
            _invalidate.Add(s.Id); // pages open now stop getting news of the mailbox
        }

        if (changes.TryGetValue("showInAddressList", out var listed))
        {
            var row = await db.DirectoryOverrides.FirstOrDefaultAsync(o => o.UserId == s.Id, ct)
                      ?? db.DirectoryOverrides.Add(new Domain.Contacts.DirectoryOverride { TenantId = me.TenantId, UserId = s.Id }).Entity;
            row.HideFromDirectory = !(bool)listed!;
        }

        if (s.User is not null || s.Shared is not null)
        {
            await ForwardingAsync(s.Id, changes, current, ct);
            if (changes.ContainsKey("autoReplyEnabled") || changes.ContainsKey("autoReplyMessage"))
            {
                var vacation = await db.Vacations.FirstOrDefaultAsync(v => v.UserId == s.Id, ct);
                if (vacation is not null && s.Shared is not null && vacation.AdminSetAt is null)
                {
                    db.Vacations.Remove(vacation); // the answer of the person the mailbox belonged to; the card did not show it
                    await db.SaveChangesAsync(ct);
                    vacation = null;
                }

                vacation ??= db.Vacations.Add(new Vacation { UserId = s.Id, TenantId = me.TenantId }).Entity;
                if (changes.TryGetValue("autoReplyEnabled", out var on))
                {
                    vacation.Enabled = (bool)on!;
                    if (vacation.Enabled)
                    {
                        // As the leaver step: everybody, from now until it is turned off. The person's old dates or "only colleagues"
                        // stayed, and the answer the administrator had turned on went to nobody (BUG-746).
                        (vacation.StartAt, vacation.EndAt, vacation.OnlyContacts, vacation.OnlyOrganization) = (null, null, false, false);
                    }
                }

                if (changes.TryGetValue("autoReplyMessage", out var message))
                {
                    vacation.Html = message is string text ? CardData.HtmlOf(text) : "";
                    vacation.ExternalHtml = null; // people outside got the person's older text instead (BUG-746)
                }

                await db.VacationReplies.Where(r => r.UserId == s.Id).ExecuteDeleteAsync(ct); // a changed answer answers everyone again, as the person's own does

                vacation.UpdatedAt = DateTimeOffset.UtcNow;
                vacation.AdminSetAt = vacation.UpdatedAt;
            }
        }

        if (s.Shared is { } sent)
        {
            sent.SaveSentAs = changes.TryGetValue("saveSentAs", out var asIt) ? (bool)asIt! : sent.SaveSentAs;
            sent.SaveSentOnBehalf = changes.TryGetValue("saveSentOnBehalf", out var onBehalfOfIt) ? (bool)onBehalfOfIt! : sent.SaveSentOnBehalf;
        }

        var touched = new HashSet<Guid>();
        void Grant<T>(DbSet<T> set, List<T> rows, Func<Guid, T> create) where T : class, IMailboxGrant
        {
            HashSet<Guid> Set(string key) =>
                [.. ((IEnumerable<string>)(changes.TryGetValue(key, out var v) ? v! : Comparable(current[key])!)).Select(BlueIdKeys.Of)];
            var (read, sendAs, onBehalf) = (Set("fullAccess"), Set("sendAs"), Set("sendOnBehalf"));
            foreach (var person in read.Union(sendAs).Union(onBehalf).Union(rows.Select(r => r.UserId)))
            {
                var row = rows.FirstOrDefault(r => r.UserId == person);
                var want = (read.Contains(person), sendAs.Contains(person), onBehalf.Contains(person));
                if (row is not null && (row.CanRead, row.CanSendAs, row.CanSendOnBehalf) == want)
                {
                    continue;
                }

                touched.Add(person);
                if (want is (false, false, false))
                {
                    set.Remove(row!);
                    continue;
                }

                row ??= set.Add(create(person)).Entity;
                (row.CanRead, row.CanSendAs, row.CanSendOnBehalf) = want;
            }
        }

        if (changes.ContainsKey("fullAccess") || changes.ContainsKey("sendAs") || changes.ContainsKey("sendOnBehalf"))
        {
            if (s.Shared is { } shared)
            {
                Grant(db.SharedMailboxMembers, await db.SharedMailboxMembers.Where(m => m.SharedMailboxId == shared.Id).ToListAsync(ct),
                    person => new SharedMailboxMember { TenantId = shared.TenantId, SharedMailboxId = shared.Id, UserId = person });
            }
            else
            {
                Grant(db.MailboxDelegates, await db.MailboxDelegates.Where(m => m.OwnerUserId == s.Id).ToListAsync(ct),
                    person => new MailboxDelegate { TenantId = me.TenantId, OwnerUserId = s.Id, UserId = person });
            }
        }

        await db.SaveChangesAsync(ct);
        _invalidate.UnionWith(touched); // what a session may open was decided at sign-in (as SetSharedMemberHandler)
    }

    /// <summary>An administrator's forward needs no code (Exchange's ForwardingSmtpAddress); only one is active (a database rule).</summary>
    private async Task ForwardingAsync(Guid owner, Dictionary<string, object?> changes, Dictionary<string, object?> current, CancellationToken ct)
    {
        if (!changes.ContainsKey("forwardingAddress") && !changes.ContainsKey("forwardingKeepCopy"))
        {
            return;
        }

        var target = changes.TryGetValue("forwardingAddress", out var t) ? (string?)t : (string?)current["forwardingAddress"];
        var keep = changes.TryGetValue("forwardingKeepCopy", out var k) ? (bool)k! : (bool)current["forwardingKeepCopy"]!;
        await CardData.SetForwardingAsync(db, me.TenantId, owner, target, keep, ct);
    }
}
