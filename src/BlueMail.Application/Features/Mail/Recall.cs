using System.Text.Json;
using BlueMail.Application.Common;
using BlueMail.Domain.Audit;
using BlueMail.Infrastructure.Audit;
using BlueMail.Infrastructure.Persistence;
using BlueMail.Infrastructure.Security;
using BlueMail.MailStore;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.Mail;

/// <summary>Per recipient: RECALLED (unread copies removed), READ (already opened: left alone), EXTERNAL (outside the organisation), GONE (no copy left).</summary>
public sealed record RecallRecipient(string Address, string Outcome);

public sealed record RecallResult(IReadOnlyList<RecallRecipient> Recipients);

public sealed record RecallMessageCommand(Guid? MailboxId, Guid MessageId) : IRequest<RecallResult>;

/// <summary>
/// Outlook "Recall This Message": removes the copies of a sent message from the mailboxes of recipients in the same
/// organisation who have not opened it. Only for mail sent through BlueMail from this mailbox (a mail.outgoing row with
/// the same Message-ID); mail that left the organisation cannot be called back. Removal is the store's expunge, so a
/// legal hold or the minimum keep time still keeps the message for compliance, hidden from the recipient.
/// </summary>
public sealed class RecallMessageHandler(MailboxOpener opener, PgMailStore store, BlueMailDbContext db, RecipientResolver resolver, ICurrentUser me, AuditWriter audit)
    : IRequestHandler<RecallMessageCommand, RecallResult>
{
    public const int MaxRecipients = 500;

    public async Task<RecallResult> Handle(RecallMessageCommand c, CancellationToken ct)
    {
        var access = await opener.OpenAsync(c.MailboxId, ct);
        access.Require(MailboxRights.Write);
        // It takes back mail from colleagues' mailboxes in the mailbox's name: only who may send from it (BUG-366).
        if ((access.Rights & (MailboxRights.SendAs | MailboxRights.SendOnBehalf)) == 0)
        {
            throw new MailboxAccessDeniedException();
        }

        var sent = await db.Messages.IgnoreQueryFilters().AsNoTracking()
            .Where(m => m.Id == c.MessageId && m.TenantId == access.TenantId && m.MailboxId == access.MailboxId && m.DeletedAt == null && m.ExpungedAt == null)
            .Select(m => new { m.RfcMessageId, m.FromAddr, m.ToAddrs, m.CcAddrs, m.BccAddrs })
            .FirstOrDefaultAsync(ct) ?? throw AppException.NotFound("message_not_found");
        var rfcId = sent.RfcMessageId?.Trim('<', '>');
        if (string.IsNullOrEmpty(rfcId)
            || !await db.Outgoing.IgnoreQueryFilters().AnyAsync(o => o.TenantId == access.TenantId && o.MailboxId == access.MailboxId
                                                                   && (o.RfcMessageId == rfcId || o.RfcMessageId == "<" + rfcId + ">"), ct))
        {
            throw AppException.BadRequest("recall_not_sent_here");
        }

        var recipients = Addresses(sent.ToAddrs).Concat(Addresses(sent.CcAddrs)).Concat(Addresses(sent.BccAddrs))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxRecipients).ToList();
        var results = new List<RecallRecipient>();
        var recalled = 0;
        foreach (var address in recipients)
        {
            var r = await resolver.ResolveAsync(address, 0, ct);
            if (r.Status is not (RecipientStatus.Ok or RecipientStatus.OverQuota) || r.TenantId != access.TenantId)
            {
                results.Add(new RecallRecipient(address, "EXTERNAL"));
                continue;
            }

            var mailboxes = r.MailboxIds.Where(mb => mb != access.MailboxId).ToList();
            var copies = await db.Messages.IgnoreQueryFilters().AsNoTracking()
                .Where(m => m.TenantId == access.TenantId && mailboxes.Contains(m.MailboxId) && m.DeletedAt == null && m.ExpungedAt == null
                            && (m.RfcMessageId == rfcId || m.RfcMessageId == "<" + rfcId + ">") && m.FromAddr == sent.FromAddr)
                .Select(m => new { m.Id, m.MailboxId, m.Seen }).ToListAsync(ct);
            if (copies.Count == 0)
            {
                results.Add(new RecallRecipient(address, "GONE"));
                continue;
            }

            // A recipient who opened it keeps it (as Outlook); a group's unread copies go even if a member read theirs.
            var unread = copies.Where(x => !x.Seen).ToList();
            foreach (var mailbox in unread.GroupBy(x => x.MailboxId))
            {
                await store.ApplyAsync(MailStore.PgMailStore.SystemAccess(access.TenantId, mailbox.Key), mailbox.Select(x => x.Id).ToList(),
                    new MessageChange { Expunge = true }, ct);
                recalled += mailbox.Count();
            }

            results.Add(new RecallRecipient(address, unread.Count > 0 ? "RECALLED" : "READ"));
        }

        await audit.WriteAsync(new AuditEntry("mail.recall", AuditResult.Success, me.TenantId, me.UserId, me.Email, me.Ip, me.UserAgent, "message", c.MessageId.ToString(),
            NewValueJson: JsonSerializer.Serialize(new { recipients = recipients.Count, removed = recalled })), ct);
        return new RecallResult(results);
    }

    private static IEnumerable<string> Addresses(string json)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrEmpty(json) ? "[]" : json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return doc.RootElement.EnumerateArray()
            .Where(e => e.ValueKind == JsonValueKind.Object && e.TryGetProperty("address", out var a) && a.ValueKind == JsonValueKind.String)
            .Select(e => e.GetProperty("address").GetString()!.Trim()).Where(a => a.Length > 0).ToList();
    }
}
