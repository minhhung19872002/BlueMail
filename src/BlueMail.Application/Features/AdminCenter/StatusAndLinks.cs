using System.Globalization;
using BlueMail.Application.Common;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Health;
using BlueMail.Infrastructure.Localization;
using MediatR;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace BlueMail.Application.Features.AdminCenter;

// BlueAdmin's product admin contract (BlueAdmin docs/05, docs/00 D42): service status (contract 13) and deep links (contract 12).

/// <summary>A text BlueAdmin shows: the stable key and the text in the caller's language (contract 3.2).</summary>
public static class CenterText
{
    public static string Of(string key, CultureInfo culture, IReadOnlyDictionary<string, object?>? args = null) =>
        JsonStringLocalizerFactory.Format(JsonStringLocalizerFactory.Get(key, culture), culture, args);
}

public static class ComponentStatus
{
    public const string Operational = "OPERATIONAL";
    public const string Degraded = "DEGRADED";
    public const string Interrupted = "INTERRUPTED";

    public static int Rank(string s) => s switch { Operational => 0, Degraded => 1, _ => 2 };
}

public sealed record HealthComponentDto(string Key, string LabelKey, string Label, string Status, string? MessageKey, string? Message, DateTimeOffset CheckedAt);

public sealed record HealthDto(string Status, IReadOnlyList<HealthComponentDto> Components, DateTimeOffset CheckedAt);

/// <summary>Contract 13: the state of the service (not of a tenant), without host names or addresses.</summary>
public sealed record GetCenterHealthQuery(CultureInfo Culture) : IRequest<HealthDto>;

public sealed class GetCenterHealthHandler(ServiceHeartbeats heartbeats, HealthCheckService checks) : IRequestHandler<GetCenterHealthQuery, HealthDto>
{
    public async Task<HealthDto> Handle(GetCenterHealthQuery q, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var components = new List<HealthComponentDto>();
        HealthComponentDto Component(string key, string status, string? messageKey) =>
            new(key, "mail.center.health." + key, CenterText.Of("mail.center.health." + key, q.Culture), status, messageKey,
                messageKey is null ? null : CenterText.Of(messageKey, q.Culture), now);

        // The web app and its API: this answer comes from it; its stores decide whether it works fully.
        var ready = await checks.CheckHealthAsync(c => c.Tags.Contains("ready"), ct);
        components.Add(ready.Status == HealthStatus.Healthy
            ? Component("web", ComponentStatus.Operational, null)
            : Component("web", ComponentStatus.Degraded, "mail.center.health.storageUnreachable"));

        foreach (var key in MailComponents.Heartbeating)
        {
            int alive;
            try
            {
                alive = await heartbeats.AliveAsync(key);
            }
            catch (Exception e) when (e is StackExchange.Redis.RedisException or TimeoutException) // a slow Valkey is a TimeoutException (BUG-595)
            {
                components.Add(Component(key, ComponentStatus.Degraded, "mail.center.health.unknown"));
                continue;
            }

            components.Add(alive > 0
                ? Component(key, ComponentStatus.Operational, null)
                : Component(key, ComponentStatus.Interrupted, "mail.center.health.notAnswering"));
        }

        var worst = components.MaxBy(c => ComponentStatus.Rank(c.Status))!.Status;
        return new HealthDto(worst, components, now);
    }
}

public sealed record CenterLinkDto(string Key, string LabelKey, string Label, string? Url, string? UrlTemplate);

public sealed record CenterLinksDto(IReadOnlyList<CenterLinkDto> Items);

/// <summary>Contract 12: pages of BlueMail's own console, only those the caller may open there.</summary>
public sealed record GetCenterLinksQuery(CultureInfo Culture) : IRequest<CenterLinksDto>;

public sealed class GetCenterLinksHandler(ICurrentUser me, BmSettings settings) : IRequestHandler<GetCenterLinksQuery, CenterLinksDto>
{
    public Task<CenterLinksDto> Handle(GetCenterLinksQuery q, CancellationToken ct)
    {
        var p = me.Permissions;
        var web = settings.WebUrl;
        var items = new List<CenterLinkDto>();
        void Add(string key, string? url, string? template = null) =>
            items.Add(new CenterLinkDto(key, "mail.center.link." + key, CenterText.Of("mail.center.link." + key, q.Culture), url, template));

        // The console opens for anyone with one of its sections (web adminSections.ts).
        if (Permissions.TenantAdmin.Any(p.Contains))
        {
            Add("admin_center", web + "/admin");
        }

        if (p.Contains(Permissions.AdminUsersView))
        {
            Add("user_settings", null, web + "/admin/users?sub={sub}");
        }

        if (p.Contains(Permissions.AdminMigrationEdit))
        {
            Add("import", web + "/admin/migration");
        }

        if (p.Contains(Permissions.AdminSpamEdit) || p.Contains(Permissions.AdminQuarantineView))
        {
            Add("security", web + "/admin/security");
        }

        if (p.Contains(Permissions.AdminReportsView))
        {
            Add("reports", web + "/admin/reports");
        }

        return Task.FromResult(new CenterLinksDto(items));
    }
}
