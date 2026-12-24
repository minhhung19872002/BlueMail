using System.Globalization;
using System.Text.Json;
using BlueMail.Application.Common;
using BlueMail.Application.Features.Admin.Domains;
using BlueMail.Domain.Mail;
using BlueMail.Domain.Tenants;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Persistence;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.AdminCenter;

// BlueAdmin's product admin contract (docs/00 D42): DNS records of a domain (contract 7) and the home page card (contract 4).

public sealed record CenterDnsCheckDto(string Status, IReadOnlyList<string> Found, DateTimeOffset CheckedAt);

public sealed record CenterDnsRecordDto(string Id, string Type, string Name, string Value, int? Priority, int? Weight, int? Port, int Ttl, bool Required,
    string? Match, string PurposeKey, string Purpose, CenterDnsCheckDto? Check);

public sealed record CenterDnsRecordsDto(IReadOnlyList<CenterDnsRecordDto> Items);

/// <summary>Contract 7: the records BlueMail needs for one of the tenant's domains, the same plan as BlueMail's own domain page.</summary>
public sealed record GetCenterDomainRecordsQuery(string Domain, bool Check, CultureInfo Culture) : IRequest<CenterDnsRecordsDto>;

public sealed class GetCenterDomainRecordsHandler(BlueMailDbContext db, DomainService domains, DomainRecordPlanner planner)
    : IRequestHandler<GetCenterDomainRecordsQuery, CenterDnsRecordsDto>
{
    /// <summary>Contract 7: "ask DNS at that moment (no cache over 60 seconds)".</summary>
    public static readonly TimeSpan CheckReuse = TimeSpan.FromSeconds(60);

    /// <summary>What a domain whose mail is elsewhere (D39 internal relay, BlueID supportedServices without email) still uses: sending.</summary>
    private static readonly RecordKind[] SendingOnly = [RecordKind.Spf, RecordKind.Dkim, RecordKind.Dmarc];

    public async Task<CenterDnsRecordsDto> Handle(GetCenterDomainRecordsQuery q, CancellationToken ct)
    {
        var name = q.Domain.Trim().TrimEnd('.').ToLowerInvariant();
        var d = await db.Domains.FirstOrDefaultAsync(x => x.Domain == name && x.DeletedAt == null, ct) ?? throw AppException.NotFound("domain_not_found");

        IReadOnlyList<DnsRecordCheck> records;
        DateTimeOffset checkedAt;
        if (q.Check && d.LastCheck is { } last && d.LastCheckedAt is { } at && DateTimeOffset.UtcNow - at < CheckReuse)
        {
            records = JsonSerializer.Deserialize<List<DnsRecordCheck>>(last, ApiJson.Options) ?? [];
            checkedAt = at;
        }
        else if (q.Check)
        {
            records = await domains.CheckAsync(d, ct);
            checkedAt = d.LastCheckedAt ?? DateTimeOffset.UtcNow;
        }
        else
        {
            records = planner.Plan(d.Domain, d.VerificationToken, await domains.DkimPlansAsync(d.Id, ct), d.VerifiedAt ?? d.CreatedAt, d.VerifiedAt != null)
                .Select(p => new DnsRecordCheck(p.Kind, p.Type, p.Name, p.Expected, p.Required, RecordState.Unknown, [])).ToList();
            checkedAt = default;
        }

        var relay = d.MailRouting == DomainMailRouting.InternalRelay;
        var items = records.Where(r => !relay || SendingOnly.Contains(r.Kind))
            .Select(r => ToItem(r, required: r.Required && !relay, q.Check ? checkedAt : null, q.Culture)).ToList();
        return new CenterDnsRecordsDto(items);
    }

    private static CenterDnsRecordDto ToItem(DnsRecordCheck r, bool required, DateTimeOffset? checkedAt, CultureInfo culture)
    {
        var kind = JsonNamingPolicy.CamelCase.ConvertName(r.Kind.ToString());
        var id = r.Kind == RecordKind.Dkim ? "dkim." + r.Name[..r.Name.IndexOf("._domainkey.", StringComparison.Ordinal)] : kind;
        int? priority = null, weight = null, port = null;
        var value = r.Expected;
        var parts = r.Expected.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (r.Type == "MX" && parts.Length == 2)
        {
            priority = int.Parse(parts[0], CultureInfo.InvariantCulture);
            value = parts[1];
        }
        else if (r.Type == "SRV" && parts.Length == 4)
        {
            (priority, weight, port, value) = (int.Parse(parts[0], CultureInfo.InvariantCulture), int.Parse(parts[1], CultureInfo.InvariantCulture),
                int.Parse(parts[2], CultureInfo.InvariantCulture), parts[3]);
        }

        var check = checkedAt is { } at
            ? new CenterDnsCheckDto(r.State switch
            {
                RecordState.Ok => "OK",
                RecordState.Missing => "MISSING",
                RecordState.Wrong => "MISMATCH",
                _ => "UNKNOWN",
            }, r.Found, at)
            : null;
        var purposeKey = "mail.center.dns." + kind;
        return new CenterDnsRecordDto(id, r.Type, r.Name.TrimEnd('.'), value, priority, weight, port, 3600, required,
            r.Kind == RecordKind.Spf ? "SPF_INCLUDE" : null, purposeKey, CenterText.Of(purposeKey, culture), check);
    }
}

public sealed record CenterMetricDto(string Key, string LabelKey, string Label, long Value, string Unit, long? Limit);

public sealed record CenterTargetDto(string Type, string Id);

public sealed record CenterActionDto(string Code, string Severity, string TitleKey, string Title, string? DescriptionKey, string? Description, int Count,
    string? DeepLink, CenterTargetDto? Target);

public sealed record CenterSummaryDto(string Product, IReadOnlyList<CenterMetricDto> Metrics, IReadOnlyList<CenterActionDto> Actions, DateTimeOffset GeneratedAt);

/// <summary>Contract 4: BlueMail's card on BlueAdmin's home page — counts, storage, and what an administrator should look at.</summary>
public sealed record GetCenterSummaryQuery(CultureInfo Culture) : IRequest<CenterSummaryDto>;

public sealed class GetCenterSummaryHandler(BlueMailDbContext db, ICurrentUser me, BmSettings settings) : IRequestHandler<GetCenterSummaryQuery, CenterSummaryDto>
{
    /// <summary>A recipient still waiting this long after its message was queued counts as stuck.</summary>
    public static readonly TimeSpan StuckAfter = TimeSpan.FromHours(1);

    public async Task<CenterSummaryDto> Handle(GetCenterSummaryQuery q, CancellationToken ct)
    {
        var c = q.Culture;
        var web = settings.WebUrl;
        CenterMetricDto Metric(string key, long value, string unit, long? limit = null) =>
            new(key, "mail.center.summary." + key, CenterText.Of("mail.center.summary." + key, c), value, unit, limit);

        var mailboxes = await db.Mailboxes.AsNoTracking().Where(m => m.DeletedAt == null)
            .GroupBy(m => m.OwnerKind).Select(g => new { Kind = g.Key, Count = g.Count() }).ToListAsync(ct);
        // Usage is recomputed from message sizes (PROMPT 2.5); mailboxes.used_bytes was never written (BUG-221).
        var storageUsed = await db.Messages.AsNoTracking().Where(x => x.ExpungedAt == null && x.DeletedAt == null)
            .Where(x => db.Mailboxes.Any(m => m.Id == x.MailboxId && m.DeletedAt == null)).SumAsync(x => (long?)x.Size, ct) ?? 0;
        var rooms = await db.Rooms.AsNoTracking().CountAsync(r => r.DeletedAt == null && !r.Disabled, ct);
        var tenantQuota = await db.Tenants.AsNoTracking().Where(t => t.Id == me.TenantId).Select(t => t.StorageQuotaBytes).FirstOrDefaultAsync(ct);
        var metrics = new List<CenterMetricDto>
        {
            Metric("mailboxes", mailboxes.Where(m => m.Kind == MailboxOwnerKind.User).Sum(m => m.Count), "count"),
            Metric("sharedMailboxes", mailboxes.Where(m => m.Kind == MailboxOwnerKind.Shared).Sum(m => m.Count), "count"),
            Metric("rooms", rooms, "count"),
            Metric("storageUsed", storageUsed, "bytes", tenantQuota > 0 ? tenantQuota : null),
        };

        var actions = new List<CenterActionDto>();
        void Act(string code, string severity, string text, int count, string? deepLink, CenterTargetDto? target, IReadOnlyDictionary<string, object?> args)
        {
            var titleKey = "mail.center.action." + text;
            var helpKey = titleKey + ".help";
            actions.Add(new CenterActionDto(code, severity, titleKey, CenterText.Of(titleKey, c, args), helpKey, CenterText.Of(helpKey, c, args), count, deepLink, target));
        }

        // Domains whose last check found a record missing. Mail elsewhere (D39 internal relay): BlueMail needs no MX for it.
        var domains = await db.Domains.AsNoTracking().Where(d => d.DeletedAt == null && d.LastCheckedAt != null).OrderBy(d => d.Domain).ToListAsync(ct);
        foreach (var d in domains.Where(d => d.MailRouting == DomainMailRouting.Authoritative))
        {
            var args = new Dictionary<string, object?> { ["domain"] = d.Domain };
            var target = new CenterTargetDto("domain", d.Domain);
            var link = web + "/admin/domains";
            if (!d.MxOk)
            {
                Act("MAIL_DOMAIN_MX_MISSING", "CRITICAL", "mx", 1, link, target, args);
            }

            if (d.AliasOfDomainId is not null)
            {
                continue; // an alias receives only: mail is sent from the domain it stands for
            }

            if (!d.SpfOk)
            {
                Act("MAIL_DOMAIN_SPF_MISSING", "WARNING", "spf", 1, link, target, args);
            }

            if (!d.DkimOk)
            {
                Act("MAIL_DOMAIN_DKIM_MISSING", "WARNING", "dkim", 1, link, target, args);
            }

            if (!d.DmarcOk)
            {
                Act("MAIL_DOMAIN_DMARC_MISSING", "INFO", "dmarc", 1, link, target, args);
            }
        }

        var nearlyFull = await db.Mailboxes.AsNoTracking().CountAsync(m => m.DeletedAt == null && m.QuotaBytes > 0
            && (db.Messages.Where(x => x.MailboxId == m.Id && x.ExpungedAt == null && x.DeletedAt == null).Sum(x => (long?)x.Size) ?? 0) * 10 > m.QuotaBytes * 9, ct);
        if (nearlyFull > 0)
        {
            Act("MAIL_MAILBOX_NEARLY_FULL", "WARNING", "nearlyFull", nearlyFull, web + "/admin/users", new CenterTargetDto("tenant", me.TenantId.ToString()),
                new Dictionary<string, object?> { ["count"] = nearlyFull });
        }

        var stuckSince = DateTimeOffset.UtcNow - StuckAfter;
        var stuck = await (from r in db.OutboundRecipients.AsNoTracking()
                           join m in db.OutboundMessages.AsNoTracking() on r.OutboundMessageId equals m.Id
                           where (r.Status == RecipientDeliveryStatus.Queued || r.Status == RecipientDeliveryStatus.Deferred) && m.CreatedAt < stuckSince
                           select r.Id).CountAsync(ct);
        if (stuck > 0)
        {
            Act("MAIL_OUTBOUND_QUEUE_STUCK", "WARNING", "queueStuck", stuck, web + "/admin/operations", new CenterTargetDto("tenant", me.TenantId.ToString()),
                new Dictionary<string, object?> { ["count"] = stuck });
        }

        // Automatic forwarding to addresses outside the organisation's domains. A domain that is only claimed is outside (BUG-401, BUG-576).
        var own = (await db.Domains.AsNoTracking().Where(d => d.DeletedAt == null && d.VerifiedAt != null).Select(d => d.Domain).ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var forwards = await db.ForwardingAddresses.AsNoTracking().Where(f => f.IsActive && f.VerifiedAt != null && f.DeletedAt == null).Select(f => f.TargetEmail).ToListAsync(ct);
        var external = forwards.Count(t => t.LastIndexOf('@') is var at && at > 0 && !own.Contains(t[(at + 1)..]));
        if (external > 0)
        {
            Act("MAIL_EXTERNAL_FORWARDING_ON", "INFO", "externalForwarding", external, web + "/admin/users",
                new CenterTargetDto("setting", "externalForwarding"), new Dictionary<string, object?> { ["count"] = external });
        }

        return new CenterSummaryDto("MAIL", metrics, actions, DateTimeOffset.UtcNow);
    }
}
