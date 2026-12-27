using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BlueMail.Application.Common;
using BlueMail.Application.Features.Admin.Policies;
using BlueMail.Domain.Audit;
using BlueMail.Domain.Tenants;
using BlueMail.Infrastructure.Audit;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Persistence;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.AdminCenter;

// BlueAdmin's product admin contract 9 (docs/00 D42): the organisation's mail settings BlueAdmin shows and changes. Each value is read
// where it acts: the policies by PolicyService's readers, the new-mailbox defaults by NewMailboxes, the branding by the web app's header.

/// <summary>The organisation's look in the web app (<c>Tenant.Branding</c> JSON): logo (https) and accent colour (#rrggbb).</summary>
public static partial class TenantBranding
{
    public const string LogoUrl = "logoUrl";
    public const string AccentColor = "accentColor";

    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    public static partial Regex ColorPattern();

    public static string? Read(string json, string key)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The JSON with one key set (or removed with null); other keys stay as they are.</summary>
    public static string Write(string json, string key, string? value)
    {
        Dictionary<string, JsonElement> map;
        try
        {
            map = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json) ?? [];
        }
        catch (JsonException)
        {
            map = [];
        }

        if (value is null)
        {
            map.Remove(key);
        }
        else
        {
            map[key] = JsonSerializer.SerializeToElement(value);
        }

        return JsonSerializer.Serialize(map);
    }

    public static bool IsLogoUrl(string url) =>
        url.Length <= 2000 && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && u.UserInfo.Length == 0;
}

public sealed record CenterOptionDto(string Value, string LabelKey, string Label);

public sealed record CenterFieldDto(string Key, string Type, string LabelKey, string Label, string? DescriptionKey, string? Description, object? Value,
    bool Editable, bool? Required, string? Group, IReadOnlyDictionary<string, object>? Constraints, IReadOnlyList<string>? Tags, string? DeepLink, bool? Sensitive = null);

public sealed record CenterSectionDto(string Key, string LabelKey, string Label);

public sealed record CenterSettingsDto(string Product, string Etag, IReadOnlyList<CenterSectionDto> Sections, IReadOnlyList<CenterFieldDto> Fields,
    IReadOnlyList<CenterLinkDto> Links);

public static class CenterSettings
{
    private const long MiB = 1024 * 1024;
    public const long MinQuotaBytes = 100 * MiB;
    public const long MaxQuotaBytes = 100_000 * MiB; // the policy's int limit (MB)

    /// <summary>Key, type, section, tags, policy key (null: branding) and constraints of every setting, in display order.</summary>
    internal static readonly IReadOnlyList<(string Key, string Type, string Group, string[]? Tags, string? Policy, Dictionary<string, object>? Constraints)> All =
    [
        ("externalForwarding", "bool", "security", ["security"], PolicyKeys.AllowExternalForwarding, null),
        ("externalSenderBanner", "bool", "security", ["security"], PolicyKeys.ExternalSenderBanner, null),
        // One choice over two policies (P-MAIL-23): publishing at all, and with details. Read by CalendarFeedRules at every fetch of a link.
        (CalendarSharing, "enum", "security", ["security"], PolicyKeys.CalendarPublishing, null),
        ("offlineMail", "bool", "security", ["security"], PolicyKeys.OfflineMail, null),
        ("userFeedback", "bool", "security", null, PolicyKeys.UserFeedback, null),
        ("npsSurvey", "bool", "security", null, PolicyKeys.NpsSurvey, null), // P-MAIL-28
        ("maxMessageSizeMb", "int", "limits", null, PolicyKeys.MaxMessageSizeMb, new() { ["min"] = 1, ["max"] = 1000 }),
        ("defaultQuotaBytes", "bytes", "newMailboxes", null, PolicyKeys.NewMailboxQuotaMb, new() { ["min"] = MinQuotaBytes, ["max"] = MaxQuotaBytes }),
        ("mailProgramsForNewUsers", "bool", "newMailboxes", null, PolicyKeys.NewMailboxMailPrograms, null),
        (TenantBranding.LogoUrl, "url", "branding", ["branding"], null, new() { ["maxLength"] = 2000 }),
        (TenantBranding.AccentColor, "string", "branding", ["branding"], null, new() { ["pattern"] = "^#[0-9a-fA-F]{6}$" }),
    ];

    public const string CalendarSharing = "calendarExternalSharing";
    public const string SharingOff = "OFF", SharingFreeBusy = "FREE_BUSY", SharingFull = "FULL";
    internal static readonly string[] SharingOptions = [SharingOff, SharingFreeBusy, SharingFull];

    internal static readonly string[] Sections = ["security", "limits", "newMailboxes", "branding"];

    /// <summary>The current values, in the contract's units.</summary>
    internal static async Task<Dictionary<string, object?>> ValuesAsync(BlueMailDbContext db, Guid tenant, CancellationToken ct)
    {
        var policies = new PolicyService(db);
        var branding = await db.Tenants.Where(t => t.Id == tenant).Select(t => t.Branding).FirstAsync(ct);
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var s in All)
        {
            values[s.Key] = s.Key switch
            {
                "defaultQuotaBytes" => await policies.IntAsync(tenant, null, s.Policy!, ct) * MiB,
                CalendarSharing => !await policies.BoolAsync(tenant, null, PolicyKeys.CalendarPublishing, ct) ? SharingOff
                    : await policies.BoolAsync(tenant, null, PolicyKeys.CalendarPublishingDetails, ct) ? SharingFull : SharingFreeBusy,
                _ when s.Policy is not null && s.Type == "bool" => await policies.BoolAsync(tenant, null, s.Policy, ct),
                _ when s.Policy is not null => await policies.IntAsync(tenant, null, s.Policy, ct),
                _ => TenantBranding.Read(branding, s.Key),
            };
        }

        return values;
    }

    private static List<CenterOptionDto> Options(CultureInfo c) =>
        [.. SharingOptions.Select(o => new CenterOptionDto(o, $"mail.center.set.{CalendarSharing}.{o}", CenterText.Of($"mail.center.set.{CalendarSharing}.{o}", c)))];

    internal static string Etag(Dictionary<string, object?> values) =>
        "\"" + Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(values)))[..20] + "\"";

    internal static CenterSettingsDto Document(Dictionary<string, object?> values, bool canEdit, string web, CultureInfo c) =>
        new("MAIL", Etag(values),
            [.. Sections.Select(s => new CenterSectionDto(s, $"mail.center.set.{s}", CenterText.Of($"mail.center.set.{s}", c)))],
            [.. All.Select(s => new CenterFieldDto(s.Key, s.Type, $"mail.center.set.{s.Key}", CenterText.Of($"mail.center.set.{s.Key}", c),
                $"mail.center.set.{s.Key}.help", CenterText.Of($"mail.center.set.{s.Key}.help", c), values[s.Key], canEdit,
                s.Policy is not null ? true : null, s.Group, s.Key == CalendarSharing ? new Dictionary<string, object> { ["options"] = Options(c) } : s.Constraints, s.Tags, web + "/admin/" + (s.Policy is null ? "tenants" : "policies")))],
            [new CenterLinkDto("admin_center", "mail.center.link.admin_center", CenterText.Of("mail.center.link.admin_center", c), web + "/admin/policies", null)]);
}

/// <summary>
/// Changes against an ETag run in a serializable transaction: of two at the same moment the database ends one. For its caller that is
/// a stale ETag (412, read again), not a server error (BUG-578).
/// </summary>
internal static class EtagRace
{
    public static async Task<T> GuardAsync<T>(Func<Task<T>> change)
    {
        try
        {
            return await change();
        }
        catch (Exception ex) when (Lost(ex))
        {
            throw new AppException("etag_mismatch", System.Net.HttpStatusCode.PreconditionFailed);
        }
    }

    private static bool Lost(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
        {
            if (ex is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.SerializationFailure or Npgsql.PostgresErrorCodes.DeadlockDetected
                    or Npgsql.PostgresErrorCodes.UniqueViolation })
            {
                return true;
            }
        }

        return false;
    }
}

public sealed record GetCenterSettingsQuery(bool CanEdit, CultureInfo Culture) : IRequest<CenterSettingsDto>;

public sealed class GetCenterSettingsHandler(BlueMailDbContext db, ICurrentUser me, BmSettings settings) : IRequestHandler<GetCenterSettingsQuery, CenterSettingsDto>
{
    public async Task<CenterSettingsDto> Handle(GetCenterSettingsQuery q, CancellationToken ct) =>
        CenterSettings.Document(await CenterSettings.ValuesAsync(db, me.TenantId, ct), q.CanEdit, settings.WebUrl.TrimEnd('/'), q.Culture);
}

/// <param name="IfMatch">The ETag the caller read; null when the header is missing.</param>
public sealed record PatchCenterSettingsCommand(string? IfMatch, JsonElement Body, CultureInfo Culture) : IRequest<CenterSettingsDto>;

/// <summary>Contract 3.4: all values or none, against the ETag read; one audit row with what changed.</summary>
public sealed class PatchCenterSettingsHandler(BlueMailDbContext db, ICurrentUser me, AuditWriter audit, BmSettings settings)
    : IRequestHandler<PatchCenterSettingsCommand, CenterSettingsDto>
{
    public Task<CenterSettingsDto> Handle(PatchCenterSettingsCommand c, CancellationToken ct) => EtagRace.GuardAsync(() => ApplyAsync(c, ct));

    private async Task<CenterSettingsDto> ApplyAsync(PatchCenterSettingsCommand c, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(c.IfMatch))
        {
            throw new AppException("if_match_required", System.Net.HttpStatusCode.PreconditionFailed);
        }

        if (c.Body.ValueKind != JsonValueKind.Object || !c.Body.TryGetProperty("values", out var given) || given.ValueKind != JsonValueKind.Object)
        {
            throw new ValidationFailedException([new FieldError("values", "field_required")]);
        }

        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var tenant = await db.Tenants.FirstAsync(t => t.Id == me.TenantId, ct);
        var current = await CenterSettings.ValuesAsync(db, tenant.Id, ct);
        if (!string.Equals(c.IfMatch.Trim(), CenterSettings.Etag(current), StringComparison.Ordinal))
        {
            throw new AppException("etag_mismatch", System.Net.HttpStatusCode.PreconditionFailed);
        }

        var errors = new List<FieldError>();
        var changes = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var p in given.EnumerateObject())
        {
            var def = CenterSettings.All.FirstOrDefault(s => s.Key == p.Name);
            if (def.Key is null)
            {
                errors.Add(new FieldError(p.Name, "field_unknown"));
                continue;
            }

            if (Parse(def.Key, def.Type, def.Policy is not null, p.Value) is { } value)
            {
                changes[def.Key] = value.Value;
            }
            else
            {
                errors.Add(new FieldError(p.Name, "field_invalid"));
            }
        }

        if (errors.Count > 0)
        {
            throw new ValidationFailedException(errors); // nothing changed (contract 3.4: all or none)
        }

        changes = changes.Where(kv => !Equals(kv.Value, current[kv.Key])).ToDictionary(StringComparer.Ordinal);
        if (changes.Count > 0)
        {
            foreach (var (key, value) in changes)
            {
                var def = CenterSettings.All.First(s => s.Key == key);
                if (def.Policy is null)
                {
                    tenant.Branding = TenantBranding.Write(tenant.Branding, key, (string?)value);
                    continue;
                }

                if (key == CenterSettings.CalendarSharing)
                {
                    await StoreAsync(PolicyKeys.CalendarPublishing, (string)value! != CenterSettings.SharingOff);
                    await StoreAsync(PolicyKeys.CalendarPublishingDetails, (string)value! == CenterSettings.SharingFull);
                    continue;
                }

                await StoreAsync(def.Policy, key == "defaultQuotaBytes" ? (int)((long)value! / (1024 * 1024)) : value!);
            }

            await db.SaveChangesAsync(ct);
            await audit.WriteAsync(new AuditEntry("settings.update", AuditResult.Success, tenant.Id, me.UserId == Guid.Empty ? null : me.UserId, me.Email, me.Ip,
                me.UserAgent, "tenant", tenant.Id.ToString(),
                JsonSerializer.Serialize(changes.Keys.ToDictionary(k => k, k => current[k])), JsonSerializer.Serialize(changes)), ct);
        }

        async Task StoreAsync(string policy, object value)
        {
            var row = await db.Policies.FirstOrDefaultAsync(x => x.Key == policy && x.OrgUnitId == null, ct);
            row ??= db.Policies.Add(new Policy { TenantId = tenant.Id, Key = policy }).Entity;
            row.Value = JsonSerializer.Serialize(value);
        }

        await tx.CommitAsync(ct);
        return CenterSettings.Document(await CenterSettings.ValuesAsync(db, tenant.Id, ct), true, settings.WebUrl.TrimEnd('/'), c.Culture);
    }

    /// <summary>The value in the setting's type and range; null when it is not valid. A branding value may be null (removed).</summary>
    private static Box? Parse(string key, string type, bool required, JsonElement v)
    {
        if (v.ValueKind == JsonValueKind.Null)
        {
            return required ? null : new Box(null);
        }

        switch (type)
        {
            case "bool":
                return v.ValueKind is JsonValueKind.True or JsonValueKind.False ? new Box(v.GetBoolean()) : null;
            case "int":
                return v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) && i is >= 1 and <= 1000 ? new Box(i) : null;
            case "enum":
                return v.ValueKind == JsonValueKind.String && CenterSettings.SharingOptions.Contains(v.GetString()) ? new Box(v.GetString()) : null;
            case "bytes":
                // Stored in whole MB (the policy's unit): a value that is not one is refused, not rounded.
                return v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var b) && b is >= CenterSettings.MinQuotaBytes and <= CenterSettings.MaxQuotaBytes
                       && b % (1024 * 1024) == 0
                    ? new Box(b)
                    : null;
            default:
                if (v.ValueKind != JsonValueKind.String)
                {
                    return null;
                }

                var s = v.GetString()!.Trim();
                if (s.Length == 0)
                {
                    return new Box(null);
                }

                return key == TenantBranding.LogoUrl ? (TenantBranding.IsLogoUrl(s) ? new Box(s) : null)
                    : TenantBranding.ColorPattern().IsMatch(s) ? new Box(s.ToLowerInvariant()) : null;
        }
    }

    private sealed record Box(object? Value);
}
