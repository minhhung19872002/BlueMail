using System.Text.Json;
using BlueMail.Domain.Tenants;
using BlueMail.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.Admin.Policies;

/// <summary>
/// Policy keys (PROMPT 7.4) with their type and default. Every key is read somewhere in the code; the convention test
/// <c>Every_policy_key_has_a_reader</c> fails when one is not.
/// </summary>
public static class PolicyKeys
{
    public sealed record Definition(string Key, string Type, object Default);

    public const string MaxMessageSizeMb = "max_message_size_mb";
    public const string BlockedExtensions = "blocked_extensions";
    public const string AllowExternalForwarding = "allow_external_forwarding";
    public const string ExternalSenderBanner = "external_sender_banner";
    public const string OrgAllowList = "org_allow_list";
    public const string OrgBlockList = "org_block_list";
    public const string OutboundFooter = "outbound_footer";
    public const string OfflineMail = "offline_mail";
    public const string NewMailboxQuotaMb = "new_mailbox_quota_mb";
    public const string NewMailboxMailPrograms = "new_mailbox_imap";
    public const string Smime = "smime";
    public const string SmimeTrustedRoots = "smime_trusted_roots";
    public const string UserFeedback = "user_feedback";
    public const string NpsSurvey = "nps_survey";
    public const string CalendarPublishing = "calendar_publishing";
    public const string CalendarPublishingDetails = "calendar_publishing_details";

    public static readonly IReadOnlyList<Definition> All =
    [
        new(MaxMessageSizeMb, "int", 50),
        new(BlockedExtensions, "list", Array.Empty<string>()),
        new(AllowExternalForwarding, "bool", true),
        new(ExternalSenderBanner, "bool", true),
        new(OrgAllowList, "list", Array.Empty<string>()),
        new(OrgBlockList, "list", Array.Empty<string>()),
        new(OutboundFooter, "text", ""),
        new(OfflineMail, "bool", true),
        new(NewMailboxQuotaMb, "int", (int)(BlueMail.Domain.Mail.Mailbox.DefaultQuotaBytes / (1024 * 1024))),
        new(NewMailboxMailPrograms, "bool", true),
        new(Smime, "bool", true),
        new(SmimeTrustedRoots, "text", ""),
        new(UserFeedback, "bool", true),
        new(NpsSurvey, "bool", true),
        // Publishing a calendar to anyone with the link: free/busy only unless the organisation allows details (as Microsoft 365, BUG-345).
        new(CalendarPublishing, "bool", true),
        new(CalendarPublishingDetails, "bool", false),
    ];

    public static Definition? Find(string key) => All.FirstOrDefault(d => d.Key == key);
}

/// <summary>Reads policies: the user's organisational unit first, then the tenant, then the default.</summary>
public sealed class PolicyService(BlueMailDbContext db)
{
    private readonly Dictionary<(Guid, Guid?, string), JsonElement?> _cache = [];

    public async Task<JsonElement?> RawAsync(Guid tenant, Guid? orgUnit, string key, CancellationToken ct)
    {
        if (_cache.TryGetValue((tenant, orgUnit, key), out var hit))
        {
            return hit;
        }

        var rows = await db.Policies.IgnoreQueryFilters().AsNoTracking()
            .Where(p => p.TenantId == tenant && p.Key == key && p.DeletedAt == null && (p.OrgUnitId == null || p.OrgUnitId == orgUnit)).ToListAsync(ct);
        var row = rows.FirstOrDefault(r => r.OrgUnitId != null && r.OrgUnitId == orgUnit) ?? rows.FirstOrDefault(r => r.OrgUnitId == null);
        JsonElement? value = row is null ? null : JsonDocument.Parse(row.Value).RootElement.Clone();
        _cache[(tenant, orgUnit, key)] = value;
        return value;
    }

    public async Task<int> IntAsync(Guid tenant, Guid? orgUnit, string key, CancellationToken ct) =>
        await RawAsync(tenant, orgUnit, key, ct) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt32(out var i) ? i : (int)PolicyKeys.Find(key)!.Default;

    public async Task<bool> BoolAsync(Guid tenant, Guid? orgUnit, string key, CancellationToken ct) =>
        await RawAsync(tenant, orgUnit, key, ct) is { ValueKind: JsonValueKind.True or JsonValueKind.False } v ? v.GetBoolean() : (bool)PolicyKeys.Find(key)!.Default;

    public async Task<IReadOnlyList<string>> ListAsync(Guid tenant, Guid? orgUnit, string key, CancellationToken ct) =>
        await RawAsync(tenant, orgUnit, key, ct) is { ValueKind: JsonValueKind.Array } v
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
            : [];

    public async Task<string> TextAsync(Guid tenant, Guid? orgUnit, string key, CancellationToken ct) =>
        await RawAsync(tenant, orgUnit, key, ct) is { ValueKind: JsonValueKind.String } v ? v.GetString()! : (string)PolicyKeys.Find(key)!.Default;

    /// <summary>The organisational unit of a user (policies by unit).</summary>
    public Task<Guid?> OrgUnitOfAsync(Guid userId, CancellationToken ct) =>
        db.Users.IgnoreQueryFilters().AsNoTracking().Where(u => u.Id == userId).Select(u => u.OrgUnitId).FirstOrDefaultAsync(ct);

    /// <summary>
    /// Whether a file name has an extension of the blocked_extensions policy. Trailing dots, spaces and control characters do
    /// not hide it: Windows drops them when the file is saved, so "setup.exe." runs as setup.exe (BUG-193).
    /// </summary>
    public static bool ExtensionBlocked(IReadOnlyList<string> blocked, string? fileName)
    {
        if (fileName is null || blocked.Count == 0)
        {
            return false;
        }

        var end = fileName.Length;
        while (end > 0 && (char.IsControl(fileName[end - 1]) || char.IsWhiteSpace(fileName[end - 1]) || fileName[end - 1] == '.'
                           || char.GetUnicodeCategory(fileName[end - 1]) == System.Globalization.UnicodeCategory.Format))
        {
            end--;
        }

        var name = fileName[..end];

        return blocked.Select(b => b.Trim().TrimStart('.')).Where(b => b.Length > 0).Any(b => name.EndsWith("." + b, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>"address or domain" lists (org allow/block): exact address, the domain, or "@domain".</summary>
    public static bool ListMatches(IReadOnlyList<string> list, string? address)
    {
        if (address is null || list.Count == 0)
        {
            return false;
        }

        var a = Rules.MailboxRules.ListForm(address); // both sides with the domain in xn-- form (BUG-379)
        var domain = a.Contains('@', StringComparison.Ordinal) ? a[(a.LastIndexOf('@') + 1)..] : a;
        return list.Select(Rules.MailboxRules.ListForm).Any(x => x == a || x == domain || x == "@" + domain || (x.StartsWith("*.", StringComparison.Ordinal) && domain.EndsWith(x[1..], StringComparison.Ordinal)));
    }
}
