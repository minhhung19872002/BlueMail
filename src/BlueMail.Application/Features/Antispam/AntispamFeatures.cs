using System.Text.Json;
using BlueMail.Application.Common;
using BlueMail.Application.Features.Sending;
using BlueMail.Domain.Audit;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Audit;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using BlueMail.Mime;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BlueMail.Application.Features.Antispam;

/// <summary>
/// "Report phishing" (PROMPT 6.9): the message goes to Spam, Bayes learns it, and a copy (the original as a
/// message/rfc822 attachment) is delivered to the organisation's security mailbox when one is configured.
/// The address must be a mailbox of the tenant: reports never leave the organisation.
/// </summary>
public sealed class PhishingReports(BlueMailDbContext db, PgMailStore store, RecipientResolver resolver, BmSettings settings, ILogger<PhishingReports> log,
    StackExchange.Redis.IConnectionMultiplexer valkey)
{
    /// <summary>Copies a person sends to the security mailbox in an hour: one full selection (BUG-359).</summary>
    public const int MaxPerHour = 50;

    public const string BudgetKind = "phishreport";

    /// <summary>How long a reported message is remembered, so reporting it again sends no second copy.</summary>
    public static readonly TimeSpan Remember = TimeSpan.FromDays(30);

    public async Task ForwardAsync(MailboxAccess access, IReadOnlyCollection<Guid> messageIds, CancellationToken ct)
    {
        var address = await db.SpamSettings.IgnoreQueryFilters().Where(s => s.TenantId == access.TenantId).Select(s => s.PhishingReportAddress).FirstOrDefaultAsync(ct);
        if (string.IsNullOrWhiteSpace(address))
        {
            return;
        }

        var target = await resolver.ResolveAsync(address, 0, ct);
        if (target.Status != RecipientStatus.Ok || target.TenantId != access.TenantId)
        {
            log.LogWarning("Phishing report address {Address} of tenant {Tenant} is not a mailbox of the tenant", address, access.TenantId);
            return;
        }

        var reporter = await db.Users.IgnoreQueryFilters().AsNoTracking().Where(u => u.Id == access.ActorUserId).Select(u => u.PrimaryEmail).FirstAsync(ct);
        var cache = valkey.GetDatabase();
        var failed = 0;
        ct = CancellationToken.None; // the messages are in Spam already: a closed browser does not keep them from the security team
        foreach (var id in messageIds.Take(50))
        {
            // Each message once per reporter, and a bounded number of copies an hour: reports of the same 50 large messages
            // again and again filled the security mailbox until real reports bounced (BUG-359). The move to Spam still happens.
            var sent = (StackExchange.Redis.RedisKey)("bm:phish:" + access.ActorUserId.ToString("N") + ":" + id.ToString("N"));
            if (await cache.KeyExistsAsync(sent))
            {
                continue;
            }

            try
            {
                await HourlyBudget.TakeAsync(valkey, BudgetKind, access.TenantId, access.ActorUserId, MaxPerHour);
            }
            catch (AppException)
            {
                log.LogWarning("Phishing reports of user {User} past {Max} this hour: no more copies to the security mailbox", access.ActorUserId, MaxPerHour);
                break;
            }

            // Claimed before, so two clicks at once send one; given back when nobody got the report, or it never could be sent (BUG-518).
            await cache.StringSetAsync(sent, "1", Remember);
            try
            {
                if (!await ForwardOneAsync(id))
                {
                    failed++;
                    await cache.KeyDeleteAsync(sent);
                }
            }
            catch (Exception e)
            {
                log.LogError(e, "Phishing report of message {Message} failed", id);
                failed++;
                await cache.KeyDeleteAsync(sent);
            }
        }

        if (failed > 0)
        {
            throw new AppException("phishing_report_not_sent", System.Net.HttpStatusCode.ServiceUnavailable);
        }

        // False: no mailbox of the security address took it.
        async Task<bool> ForwardOneAsync(Guid id)
        {
            var original = await store.GetMessageAsync(access, id, ct);
            // Up to 50 messages of up to 50 MB each, read and wrapped into a report one by one: within the API's budget (BUG-288).
            using var memory = await Scanning.MessageMemory.ReserveAsync((original?.Size ?? 0) * 4, ct);
            using var raw = new MemoryStream();
            if (original is null || !await store.CopyRawAsync(access, id, raw, ct))
            {
                return true; // gone: nothing to report
            }

            var bytes = raw.ToArray();
            var report = new MessageBuilder
            {
                From = new MailboxAddress("BlueMail", "postmaster@" + settings.MailHostname),
                To = [new MailboxAddress(null, address)],
                Subject = "[Phishing report] " + (original.Subject ?? ""),
                MessageId = MessageBuilder.NewMessageId(settings.MailHostname),
                Date = DateTimeOffset.UtcNow,
                TextBody = $"Reported as phishing by {reporter} on {DateTimeOffset.UtcNow:u}.\r\nOriginal sender: {original.From?.Address}\r\nThe original message is attached unchanged.\r\n",
                Attachments = [new BuilderAttachment { FileName = "reported.eml", ContentType = "message/rfc822", Open = () => new MemoryStream(bytes, writable: false) }],
                ExtraHeaders = [("Auto-Submitted", "auto-generated")],
            }.ToBytes();
            var delivered = target.MailboxIds.Count == 0; // a group of people outside only: as before, nothing to deliver here
            foreach (var mb in target.MailboxIds)
            {
                try
                {
                    await OutgoingDispatcher.DeliverRawAsync(store, access.TenantId, report, new MailboxDelivery(mb, [SystemLabels.Inbox]), ct);
                    delivered = true;
                }
                catch (Exception e)
                {
                    log.LogError(e, "Phishing report of message {Message} was not delivered to mailbox {Mailbox}", id, mb);
                }
            }

            return delivered;
        }
    }
}

// ---------- tenant spam settings ----------

public sealed record SpamSettingsDto(double SpamThreshold, double RejectThreshold, bool Greylisting, string SuspiciousAttachments, string? PhishingReportAddress,
    IReadOnlyList<DnsblDto> Lists);

public sealed record DnsblDto(int Id, string Name, string Zone, string Kind, double Score, bool Enabled, bool Platform, string LicenseNote);

public sealed record GetSpamSettingsQuery : IRequest<SpamSettingsDto>;

public sealed class GetSpamSettingsHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<GetSpamSettingsQuery, SpamSettingsDto>
{
    public async Task<SpamSettingsDto> Handle(GetSpamSettingsQuery q, CancellationToken ct)
    {
        var s = await db.SpamSettings.AsNoTracking().FirstOrDefaultAsync(ct) ?? new SpamSettings { TenantId = me.TenantId };
        var lists = await db.DnsblSources.AsNoTracking().Where(l => l.TenantId == null || l.TenantId == me.TenantId).OrderBy(l => l.Id)
            .Select(l => new DnsblDto(l.Id, l.Name, l.Zone, l.Kind.ToString().ToUpperInvariant(), l.Score, l.Enabled, l.TenantId == null, l.LicenseNote)).ToListAsync(ct);
        return new SpamSettingsDto(s.SpamThreshold, s.RejectThreshold, s.Greylisting, EnumNames.ToUpperSnake(s.SuspiciousAttachments.ToString()), s.PhishingReportAddress, lists);
    }
}

public sealed record SaveSpamSettingsCommand(double SpamThreshold, double RejectThreshold, bool Greylisting, string SuspiciousAttachments, string? PhishingReportAddress)
    : IRequest<Unit>;

public sealed class SaveSpamSettingsValidator : AbstractValidator<SaveSpamSettingsCommand>
{
    public SaveSpamSettingsValidator()
    {
        RuleFor(x => x.SpamThreshold).InclusiveBetween(1, 30).WithErrorCode("spam_threshold_range");
        RuleFor(x => x.RejectThreshold).GreaterThan(x => x.SpamThreshold).WithErrorCode("reject_threshold_above_spam").LessThanOrEqualTo(100);
        RuleFor(x => x.SuspiciousAttachments).Must(v => v is "SPAM" or "QUARANTINE" or "REJECT").WithErrorCode("invalid_option");
        RuleFor(x => x.PhishingReportAddress).MaximumLength(320).WithErrorCode(ValidationCodes.TooLong);
    }
}

public sealed class SaveSpamSettingsHandler(BlueMailDbContext db, ICurrentUser me, RecipientResolver resolver, AuditWriter audit) : IRequestHandler<SaveSpamSettingsCommand, Unit>
{
    public async Task<Unit> Handle(SaveSpamSettingsCommand c, CancellationToken ct)
    {
        var address = string.IsNullOrWhiteSpace(c.PhishingReportAddress) ? null : c.PhishingReportAddress.Trim().ToLowerInvariant();
        if (address is not null)
        {
            var r = await resolver.ResolveAsync(address, 0, ct);
            if (r.Status != RecipientStatus.Ok || r.TenantId != me.TenantId)
            {
                throw AppException.BadRequest("phishing_address_not_internal");
            }
        }

        var s = await db.SpamSettings.FirstOrDefaultAsync(ct);
        if (s is null)
        {
            s = new SpamSettings { TenantId = me.TenantId };
            db.SpamSettings.Add(s);
        }

        s.SpamThreshold = c.SpamThreshold;
        s.RejectThreshold = c.RejectThreshold;
        s.Greylisting = c.Greylisting;
        s.SuspiciousAttachments = Enum.Parse<SuspiciousAttachmentAction>(EnumNames.FromUpperSnake(c.SuspiciousAttachments), true);
        s.PhishingReportAddress = address;
        s.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        await audit.WriteAsync(new AuditEntry("spam.settings.update", AuditResult.Success, me.TenantId, me.UserId, me.Email, me.Ip, me.UserAgent, "spam_settings",
            me.TenantId.ToString(), NewValueJson: JsonSerializer.Serialize(c)), ct);
        return Unit.Value;
    }
}

/// <summary>Turns a block list on or off for the tenant. Platform lists are copied as tenant rows when changed.</summary>
public sealed record ToggleDnsblCommand(int Id, bool Enabled) : IRequest<Unit>;

public sealed class ToggleDnsblHandler(BlueMailDbContext db, ICurrentUser me, AuditWriter audit) : IRequestHandler<ToggleDnsblCommand, Unit>
{
    public async Task<Unit> Handle(ToggleDnsblCommand c, CancellationToken ct)
    {
        var source = await db.DnsblSources.FirstOrDefaultAsync(l => l.Id == c.Id && (l.TenantId == null || l.TenantId == me.TenantId), ct)
                     ?? throw AppException.NotFound("list_not_found");
        if (source.TenantId is null)
        {
            // A tenant cannot change the platform row; it gets its own copy with the chosen state.
            var own = await db.DnsblSources.FirstOrDefaultAsync(l => l.TenantId == me.TenantId && l.Zone == source.Zone, ct);
            if (own is null)
            {
                own = new DnsblSource { TenantId = me.TenantId, Name = source.Name, Zone = source.Zone, Kind = source.Kind, Score = source.Score, LicenseNote = source.LicenseNote };
                db.DnsblSources.Add(own);
            }

            source = own;
        }

        source.Enabled = c.Enabled;
        await db.SaveChangesAsync(ct);
        await audit.WriteAsync(new AuditEntry("spam.dnsbl." + (c.Enabled ? "enable" : "disable"), AuditResult.Success, me.TenantId, me.UserId, me.Email, me.Ip,
            me.UserAgent, "dnsbl", source.Zone), ct);
        return Unit.Value;
    }
}

// ---------- quarantine ----------

public sealed record QuarantineItemDto(Guid Id, DateTimeOffset CreatedAt, string? FromAddress, string? EnvelopeFrom, string? Subject, string Reason, double? SpamScore,
    int Recipients, string Status, string? Report);

public sealed record ListQuarantineQuery(string? Status, int Page, int PageSize) : IRequest<Paged<QuarantineItemDto>>;

public sealed class ListQuarantineHandler(BlueMailDbContext db) : IRequestHandler<ListQuarantineQuery, Paged<QuarantineItemDto>>
{
    public async Task<Paged<QuarantineItemDto>> Handle(ListQuarantineQuery q, CancellationToken ct)
    {
        var (page, size) = Paging.Clamp(q.Page, q.PageSize);
        var status = q.Status?.ToUpperInvariant() switch { "RELEASED" => QuarantineStatus.Released, "DELETED" => QuarantineStatus.Deleted, _ => QuarantineStatus.Held };
        var query = db.Quarantine.AsNoTracking().Where(x => x.Status == status);
        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Skip((page - 1) * size).Take(size).ToListAsync(ct);
        return new Paged<QuarantineItemDto>(rows.Select(x => new QuarantineItemDto(x.Id, x.CreatedAt, x.FromAddress, x.EnvelopeFrom, x.Subject, x.Reason, x.SpamScore,
            (JsonSerializer.Deserialize<List<Guid>>(x.Recipients)?.Count ?? 0) + x.OutsideRecipients.Count, EnumNames.ToUpperSnake(x.Status.ToString()), x.Report)).ToList(), total, page, size);
    }
}

public sealed record DecideQuarantineCommand(Guid Id, bool Release) : IRequest<Unit>;

/// <summary>Release delivers the held copy to its recipients' Inbox; delete discards it. Both are audited.</summary>
public sealed class DecideQuarantineHandler(BlueMailDbContext db, PgMailStore store, BlobStore blobs, ICurrentUser me, AuditWriter audit, IServiceProvider services,
    ILogger<DecideQuarantineHandler> log) : IRequestHandler<DecideQuarantineCommand, Unit>
{
    public async Task<Unit> Handle(DecideQuarantineCommand c, CancellationToken ct)
    {
        var item = await db.Quarantine.FirstOrDefaultAsync(x => x.Id == c.Id && x.Status == QuarantineStatus.Held, ct) ?? throw AppException.NotFound("quarantine_not_found");
        // Claim first: two administrators clicking "release" at once must not deliver twice.
        var claimed = await db.Quarantine.Where(x => x.Id == item.Id && x.Status == QuarantineStatus.Held).ExecuteUpdateAsync(x => x
            .SetProperty(y => y.Status, c.Release ? QuarantineStatus.Released : QuarantineStatus.Deleted)
            .SetProperty(y => y.DecidedBy, me.UserId).SetProperty(y => y.DecidedAt, DateTimeOffset.UtcNow), ct);
        if (claimed == 0)
        {
            throw AppException.Conflict("quarantine_already_decided");
        }

        // Decided: carried out and recorded even when the browser closes (BUG-517).
        ct = CancellationToken.None;
        var left = new List<Guid>();
        var leftOutside = new List<string>();
        if (c.Release)
        {
            try
            {
                await ReleaseAsync();
            }
            catch (Exception e)
            {
                log.LogError(e, "Quarantined message {Item} could not be released", item.Id);
                left = JsonSerializer.Deserialize<List<Guid>>(item.Recipients) ?? [];
                leftOutside = item.OutsideRecipients;
            }

            if (left.Count + leftOutside.Count > 0)
            {
                // Who did not get it can still get it: held again, for them only.
                var recipients = JsonSerializer.Serialize(left);
                await db.Quarantine.Where(x => x.Id == item.Id).ExecuteUpdateAsync(x => x.SetProperty(y => y.Status, QuarantineStatus.Held)
                    .SetProperty(y => y.Recipients, recipients).SetProperty(y => y.OutsideRecipients, leftOutside).SetProperty(y => y.DecidedBy, (Guid?)null).SetProperty(y => y.DecidedAt, (DateTimeOffset?)null), ct);
            }
        }

        await audit.WriteAsync(new AuditEntry(c.Release ? "quarantine.release" : "quarantine.delete", left.Count + leftOutside.Count == 0 ? AuditResult.Success : AuditResult.Failure, me.TenantId,
            me.UserId, me.Email, me.Ip, me.UserAgent, "quarantine", item.Id.ToString(),
            NewValueJson: JsonSerializer.Serialize(new { item.Subject, item.FromAddress, item.Reason, notDelivered = left.Count + leftOutside.Count })), ct);
        return left.Count + leftOutside.Count == 0 ? Unit.Value : throw new AppException("quarantine_not_released", System.Net.HttpStatusCode.ServiceUnavailable);

        // Who did not get it goes into left and leftOutside.
        async Task ReleaseAsync()
        {
            using var memory = await Scanning.MessageMemory.ReserveAsync(item.Size * 4, ct); // BUG-288
            using var raw = new MemoryStream(item.Size is > 0 and < int.MaxValue ? (int)item.Size : 0);
            await blobs.ReadAsync(item.TenantId, item.BlobSha256, raw, ct: ct);
            var bytes = raw.ToArray();
            var wanted = JsonSerializer.Deserialize<List<Guid>>(item.Recipients) ?? [];
            // Released mail keeps what the MX found: with no results it would pass for mail from inside (BUG-208). Rows from before
            // the column: only a moderated post can have come from inside; anything else came over the MX ("{}": nothing proven).
            var auth = item.AuthResults ?? (item.Reason == Admin.Directory.GroupPosting.ModerationReason ? null : "{}");
            // A mailbox locked since the message was held receives nothing (docs/13 3.4, BUG-110).
            var open = await db.Mailboxes.IgnoreQueryFilters().AsNoTracking()
                .Where(m => m.TenantId == item.TenantId && wanted.Contains(m.Id) && m.DeletedAt == null && m.LockedAt == null).Select(m => m.Id).ToListAsync(ct);
            // A file held as suspicious still says so once released (BUG-267).
            var statuses = await Scanning.MessageScan.StatusesAsync(services, bytes, ct);
            var failed = new List<Guid>();
            var failedOutside = new List<string>();
            foreach (var mb in wanted.Where(open.Contains))
            {
                try
                {
                    await OutgoingDispatcher.DeliverRawAsync(store, item.TenantId, bytes, new MailboxDelivery(mb, [SystemLabels.Inbox]), ct, auth, statuses);
                }
                catch (Exception e)
                {
                    log.LogError(e, "Quarantined message {Item} was not delivered to mailbox {Mailbox}", item.Id, mb);
                    failed.Add(mb);
                }
            }

            if (item.OutsideRecipients.Count > 0)
            {
                // As the MX passes a post on (BUG-554): from outside with a return path of ours, unchanged; from inside signed like any mail.
                var mail = services.GetRequiredService<Rules.SystemMail>();
                var host = services.GetRequiredService<BlueMail.Infrastructure.Configuration.BmSettings>().MailHostname;
                var envelope = auth is null ? item.EnvelopeFrom ?? "" : services.GetRequiredService<Rules.Srs>().Forward(item.EnvelopeFrom ?? "", host[(host.IndexOf('.') + 1)..]);
                var from = item.FromAddress ?? "";
                var outgoing = auth is null && from.Contains('@', StringComparison.Ordinal) ? await mail.SignAsync(item.TenantId, from[(from.LastIndexOf('@') + 1)..], bytes, ct) : bytes;
                var rfcId = BlueMail.Mime.MimeMessage.Parse(new MemoryStream(bytes, writable: false)).MessageId;
                foreach (var member in item.OutsideRecipients)
                {
                    try
                    {
                        await mail.SendAsync(item.TenantId, null, envelope, member, outgoing, notification: envelope.Length == 0, null, rfcId, ct, auth);
                    }
                    catch (Exception e)
                    {
                        log.LogError(e, "Quarantined message {Item} was not sent to the outside member {Member}", item.Id, member);
                        failedOutside.Add(member);
                    }
                }
            }

            (left, leftOutside) = (failed, failedOutside);
        }
    }
}
