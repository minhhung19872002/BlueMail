using System.Net;
using System.Text.Json;
using BlueMail.Application.Common;
using BlueMail.Application.Features.Rules;
using BlueMail.Domain.Audit;
using BlueMail.Domain.Common;
using BlueMail.Domain.Tenants;
using BlueMail.Infrastructure.Audit;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Persistence;
using BlueMail.Mime;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace BlueMail.Application.Features.AdminCenter;

// BlueAdmin's product admin contract 9.1 (P-MAIL-16): notification mail from the organisation's own domain. BlueAdmin calls it with its
// application token for the tenant (no person); BlueMail builds a plain-text message, signs it with the domain's DKIM key and sends it
// like its other system mail (internal recipients delivered at once, others through the outbound queue, which retries).

public sealed record CenterMailFrom(string? Address, string? Name);

public sealed record SendCenterNotificationCommand(CenterMailFrom? From, IReadOnlyList<string>? To, string? Subject, string? Text) : IRequest<Guid>;

public sealed record CenterNotificationDto(Guid Id);

public static class CenterNotifications
{
    public const int MaxRecipients = 100;
    public const int MaxNameLength = 64;
    public const int MaxSubjectLength = 200;
    public const int MaxTextLength = 100_000;

    /// <summary>Recipients a tenant may reach this way per UTC day when the platform set no outbound daily limit for it.</summary>
    public const int DefaultDailyRecipients = 10_000;

    /// <summary>The actor of the audit rows: the admin center's application (contract 11, actor type "app").</summary>
    public const string AppActor = "app:blueadmin";
}

public sealed class SendCenterNotificationHandler(BlueMailDbContext db, ICurrentUser me, SystemMail mail, AuditWriter audit, BmSettings settings,
    IConnectionMultiplexer valkey, ILogger<SendCenterNotificationHandler> log) : IRequestHandler<SendCenterNotificationCommand, Guid>
{
    public async Task<Guid> Handle(SendCenterNotificationCommand c, CancellationToken ct)
    {
        var tenant = me.TenantId;
        var errors = new List<FieldError>();
        EmailAddress? from = EmailAddress.TryParse(c.From?.Address, out var parsed) ? parsed : null;
        if (from is null)
        {
            errors.Add(new FieldError("from.address", "field_invalid"));
        }

        var name = c.From?.Name?.Trim();
        if (name is { Length: > CenterNotifications.MaxNameLength } || (name is not null && name.IndexOfAny(['\r', '\n']) >= 0))
        {
            errors.Add(new FieldError("from.name", "field_invalid"));
        }

        var to = new List<string>();
        if (c.To is not { Count: > 0 and <= CenterNotifications.MaxRecipients })
        {
            errors.Add(new FieldError("to", "field_invalid"));
        }
        else
        {
            for (var i = 0; i < c.To.Count; i++)
            {
                if (EmailAddress.TryParse(c.To[i], out var a))
                {
                    to.Add(a.Value.Value);
                }
                else
                {
                    errors.Add(new FieldError($"to[{i}]", "field_invalid"));
                }
            }
        }

        var subject = c.Subject?.Trim() ?? "";
        if (subject.Length is 0 or > CenterNotifications.MaxSubjectLength || subject.IndexOfAny(['\r', '\n']) >= 0)
        {
            errors.Add(new FieldError("subject", "field_invalid"));
        }

        if (string.IsNullOrWhiteSpace(c.Text) || c.Text.Length > CenterNotifications.MaxTextLength)
        {
            errors.Add(new FieldError("text", "field_invalid"));
        }

        if (errors.Count > 0)
        {
            throw new ValidationFailedException(errors);
        }

        // The domain is the tenant's (verified at BlueID, not an alias) and its DKIM key is published: the mail passes DMARC.
        var domain = from!.Value.Domain;
        var allowed = await db.Domains.AsNoTracking()
            .Where(d => d.TenantId == tenant && d.Domain == domain && d.VerifiedAt != null && d.AliasOfDomainId == null && d.DkimOk)
            .AnyAsync(d => db.DkimKeys.Any(k => k.DomainId == d.Id && k.Status == DkimKeyStatus.Active && k.DeletedAt == null), ct);
        if (!allowed)
        {
            throw new ValidationFailedException([new FieldError("from.address", "sender_domain_not_allowed")], "sender_domain_not_allowed",
                HttpStatusCode.UnprocessableEntity);
        }

        await CountAsync(tenant, to.Count, ct);

        var id = Guid.NewGuid();
        var message = new MessageBuilder
        {
            From = new MailboxAddress(string.IsNullOrEmpty(name) ? null : name, from.Value.Value),
            Subject = subject,
            Date = DateTimeOffset.UtcNow,
            MessageId = MessageBuilder.NewMessageId(settings.MailHostname),
            TextBody = c.Text,
            // Nobody reads replies (the address need not be a mailbox): automatic, and no auto replies back (RFC 3834).
            ExtraHeaders = [("Auto-Submitted", "auto-generated"), ("X-Auto-Response-Suppress", "All")],
        }.ToBytes();
        var signed = await mail.SignAsync(tenant, domain, message, ct);

        var sent = 0;
        foreach (var rcpt in to.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            // Null envelope sender: a bounce of an automatic message has nowhere useful to go.
            if (await mail.SendAsync(tenant, null, "", rcpt, signed, notification: true, locale: null, rfcMessageId: null, ct))
            {
                sent++;
            }
        }

        await audit.WriteAsync(new AuditEntry("notification.mail.send", AuditResult.Success, tenant, null, CenterNotifications.AppActor, me.Ip, me.UserAgent,
            "notification", id.ToString(), null, JsonSerializer.Serialize(new { from = from.Value.Value, recipients = to.Count, accepted = sent })), ct);
        log.LogInformation("Notification {Id} of tenant {Tenant} from {Domain}: {Accepted}/{Count} recipients accepted", id, tenant, domain, sent, to.Count);
        return id;
    }

    /// <summary>The tenant's daily sending limit (the platform's outbound limit, else a default), counted in recipients per UTC day.</summary>
    private async Task CountAsync(Guid tenant, int recipients, CancellationToken ct)
    {
        var limit = await db.Tenants.IgnoreQueryFilters().Where(t => t.Id == tenant).Select(t => t.OutboundDailyLimit).FirstOrDefaultAsync(ct);
        if (limit <= 0)
        {
            limit = CenterNotifications.DefaultDailyRecipients;
        }

        var key = $"bm:notify:{DateTime.UtcNow:yyyyMMdd}:{tenant:N}";
        var redis = valkey.GetDatabase();
        var used = await redis.StringIncrementAsync(key, recipients);
        if (used == recipients)
        {
            await redis.KeyExpireAsync(key, TimeSpan.FromHours(48));
        }

        if (used > limit)
        {
            await redis.StringDecrementAsync(key, recipients);
            throw new AppException("rate_limited", HttpStatusCode.TooManyRequests);
        }
    }
}
