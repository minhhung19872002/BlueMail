using System.Globalization;
using System.Text;
using BlueMail.Application.Common;
using BlueMail.Application.Features.Calendar;
using BlueMail.Application.Features.Rules;
using BlueMail.Application.Features.Sending;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Localization;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using BlueMail.Mime;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.Mail;

/// <summary>SENT (a receipt went out), DECLINED (marked without sending) or ALREADY (answered before, by any client).</summary>
public sealed record ReadReceiptResult(string Outcome);

/// <summary>
/// Answer a read receipt request (Outlook "The sender has requested a read receipt"): send = true sends an MDN,
/// false declines. Automatic is the ALWAYS setting (the disposition mode then says so, RFC 8098 3.2.6).
/// </summary>
public sealed record AnswerReadReceiptCommand(Guid? MailboxId, Guid MessageId, bool Send, bool Automatic = false) : IRequest<ReadReceiptResult>;

public sealed class AnswerReadReceiptHandler(MailboxOpener opener, PgMailStore store, BlueMailDbContext db, SystemMail mail,
    BmSettings settings) : IRequestHandler<AnswerReadReceiptCommand, ReadReceiptResult>
{
    public async Task<ReadReceiptResult> Handle(AnswerReadReceiptCommand c, CancellationToken ct)
    {
        var access = await opener.OpenAsync(c.MailboxId, ct);
        if ((access.Rights & (MailboxRights.Write | MailboxRights.SendAs)) != (MailboxRights.Write | MailboxRights.SendAs))
        {
            throw AppException.Forbidden("mailbox_read_only");
        }

        var m = await store.GetMessageAsync(access, c.MessageId, ct) ?? throw AppException.NotFound("message_not_found");
        if (m.ReadReceiptTo is not { } to)
        {
            throw AppException.BadRequest("read_receipt_not_requested");
        }

        if (m.ReadReceiptSent)
        {
            return new ReadReceiptResult("ALREADY");
        }

        // Mail in Spam never confirms the address is read (a receipt is what a spammer wants).
        var spam = await db.Labels.IgnoreQueryFilters().AsNoTracking()
            .Where(l => l.TenantId == access.TenantId && l.MailboxId == access.MailboxId && l.SystemKey == SystemLabels.Spam && l.DeletedAt == null)
            .Select(l => (Guid?)l.Id).FirstOrDefaultAsync(ct);
        if (c.Send && spam is { } s && m.LabelIds.Contains(s))
        {
            throw AppException.BadRequest("read_receipt_spam");
        }

        // A colleague asking as a shared mailbox the reader may send as is not the reader (BUG-687).
        var mine = (await MailboxIdentity.SelfAddressesAsync(db, access, ct)).ToList();
        if (c.Send && mine.Contains(to, StringComparer.OrdinalIgnoreCase))
        {
            throw AppException.BadRequest("read_receipt_not_requested"); // our own request: nothing to confirm
        }

        // Without asking only to a sender who is who they say (RFC 8098 2.1): the receipt goes back to the From address, and that
        // address came from inside or passed DMARC. Anyone can put a stranger's address in From (BUG-199).
        if (c.Send && c.Automatic && (!to.Equals(m.From?.Address, StringComparison.OrdinalIgnoreCase)
                                      || !(m.AuthResults is null || SenderProof.Result(m.AuthResults, m.From.Address) == "pass")))
        {
            throw AppException.BadRequest("read_receipt_ask");
        }

        // $MDNSent first (RFC 3503): only the one request that sets it sends, so two windows or two clicks send one receipt.
        var claimed = await store.ApplyAsync(access, [m.Id], new MessageChange { AddKeywords = [ReadReceipts.SentKeyword] }, ct);
        if (claimed.Messages == 0)
        {
            return new ReadReceiptResult("ALREADY");
        }

        if (!c.Send)
        {
            return new ReadReceiptResult("DECLINED");
        }

        // Claimed: sent even when the reader closes the window now, and free again when it could not be sent (BUG-561).
        ct = CancellationToken.None;
        try
        {
            return await SendAsync(access, m, to, mine, c.Automatic, ct);
        }
        catch (Exception e) when (e is not AppException { Status: System.Net.HttpStatusCode.BadRequest })
        {
            await store.ApplyAsync(access, [m.Id], new MessageChange { RemoveKeywords = [ReadReceipts.SentKeyword] }, ct);
            throw;
        }
    }

    private async Task<ReadReceiptResult> SendAsync(MailboxAccess access, MessageView m, string to, List<string> mine, bool automatic, CancellationToken ct)
    {
        // As the address the mail came to, when it is one of mine (like an invitation answer).
        // A shared mailbox (or a colleague's) answers as itself, never from the member's own address (BUG-205).
        var identity = await MailboxIdentity.OfAsync(db, access, ct);
        var from = identity.Shared ? identity.Email
            : m.To.Concat(m.Cc).Select(a => a.Address).FirstOrDefault(a => mine.Contains(a, StringComparer.OrdinalIgnoreCase)) ?? mine[0];
        var user = await db.Users.IgnoreQueryFilters().AsNoTracking().FirstAsync(u => u.Id == access.ActorUserId, ct);
        var bytes = MdnBuilder.Build(new MdnInput(new MailboxAddress(identity.Shared ? identity.Name : user.DisplayName, from), to, m.Subject ?? "", m.RfcMessageId, m.SentAt,
            m.To.Select(a => a.Address).ToList(), DateTimeOffset.UtcNow, automatic, settings.MailHostname,
            CultureInfo.GetCultureInfo(user.Locale ?? "en"), CalendarLimits.Zone(user.TimeZone), await OriginalRecipientAsync(access, m.Id, ct)));
        var signed = await mail.SignAsync(access.TenantId, from[(from.LastIndexOf('@') + 1)..], bytes, ct);
        // RFC 8098 2.1 / 3: the MDN goes with a null envelope sender, so nothing (no DSN, no MDN) comes back for it.
        if (!await mail.SendAsync(access.TenantId, access.ActorUserId, "", to, signed, notification: true, user.Locale, null, ct))
        {
            throw AppException.BadRequest("read_receipt_unreachable");
        }

        return new ReadReceiptResult("SENT");
    }

    /// <summary>The Original-Recipient field our MX wrote from the ORCPT parameter (RFC 8098 2.3), for the report.</summary>
    private async Task<string?> OriginalRecipientAsync(MailboxAccess access, Guid messageId, CancellationToken ct)
    {
        // Our MX puts it among the first headers: the beginning is enough, not the whole message in memory (BUG-297).
        using var raw = new MemoryStream();
        if (!await store.CopyRawAsync(access, messageId, raw, 64 * 1024, ct))
        {
            return null;
        }

        raw.Position = 0;
        var value = MimeMessage.Parse(raw).Headers["Original-Recipient"]?.Value()?.Trim();
        return value is { Length: > 2 } && value.IndexOf(';', StringComparison.Ordinal) > 0 && !value.Any(char.IsControl) ? value : null;
    }
}

public sealed record MdnInput(
    MailboxAddress From,
    string To,
    string OriginalSubject,
    string? OriginalMessageId,
    DateTimeOffset? OriginalSentAt,
    IReadOnlyList<string> OriginalTo,
    DateTimeOffset ReadAt,
    bool Automatic,
    string ReportingHost,
    CultureInfo Culture,
    TimeZoneInfo Zone,
    string? OriginalRecipient = null);

/// <summary>
/// Message Disposition Notification (RFC 8098) in a multipart/report (RFC 6522): a readable part in the reader's
/// language, as Outlook writes it, and the machine-readable message/disposition-notification part.
/// </summary>
public static class MdnBuilder
{
    public static byte[] Build(MdnInput i)
    {
        var culture = i.Culture;
        string Local(DateTimeOffset d) => TimeZoneInfo.ConvertTime(d, i.Zone).ToString("g", culture);
        var args = new Dictionary<string, object?>
        {
            ["subject"] = i.OriginalSubject,
            ["to"] = string.Join(", ", i.OriginalTo),
            ["sent"] = i.OriginalSentAt is { } sent ? Local(sent) : "",
            ["read"] = Local(i.ReadAt),
        };
        var text = JsonStringLocalizerFactory.Format(JsonStringLocalizerFactory.Get("mdn.body", culture), culture, args);

        var report = new StringBuilder();
        report.Append("Reporting-UA: ").Append(i.ReportingHost).Append("; BlueMail\r\n");
        if (i.OriginalRecipient is { } original)
        {
            // RFC 8098 3.2.3: copied as delivered, on one line (a decoded encoded-word may hold a line break, BUG-162).
            report.Append("Original-Recipient: ").Append(original.ReplaceLineEndings(" ")).Append("\r\n");
        }

        report.Append("Final-Recipient: rfc822;").Append(i.From.Address).Append("\r\n");
        if (i.OriginalMessageId is { } id)
        {
            report.Append("Original-Message-ID: <").Append(id.ReplaceLineEndings(" ")).Append(">\r\n");
        }

        report.Append("Disposition: ").Append(i.Automatic ? "automatic-action/MDN-sent-automatically" : "manual-action/MDN-sent-manually")
            .Append("; displayed\r\n");

        var mediaType = Ascii.IsValid(i.From.Address) ? "message/disposition-notification" : "message/global-disposition-notification"; // RFC 6533
        return new MessageBuilder
        {
            From = i.From,
            To = [new MailboxAddress(null, i.To)],
            Subject = JsonStringLocalizerFactory.Format(JsonStringLocalizerFactory.Get("mdn.subject", culture), culture, args),
            Date = i.ReadAt,
            MessageId = MessageBuilder.NewMessageId(i.ReportingHost),
            InReplyTo = i.OriginalMessageId,
            References = i.OriginalMessageId is null ? [] : [i.OriginalMessageId],
            TextBody = text,
            ExtraHeaders = i.Automatic ? [("Auto-Submitted", "auto-replied")] : [],
            Report = ("disposition-notification", mediaType, report.ToString()),
        }.ToBytes();
    }
}
