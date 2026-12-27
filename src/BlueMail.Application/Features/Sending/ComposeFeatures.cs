using System.Net;
using System.Text;
using BlueMail.Application.Common;
using BlueMail.Application.Features.Mail;
using BlueMail.Domain.Common;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Localization;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.Sending;

internal static class ComposeErrors
{
    /// <summary>Maps compose problems to API errors with stable codes.</summary>
    public static async Task<T> Guard<T>(Func<Task<T>> run)
    {
        try
        {
            return await run();
        }
        catch (ComposeException e)
        {
            var code = e.Code.Split(':')[0];
            throw code switch
            {
                "draft_not_found" => AppException.NotFound(code),
                "draft_changed" or "already_sending" or "draft_sending" => AppException.Conflict(code),
                "from_not_allowed" => AppException.Forbidden(code),
                "daily_send_limit" or "personal_daily_send_limit" => new AppException(code, System.Net.HttpStatusCode.TooManyRequests),
                _ => AppException.BadRequest(code, e.Code.Contains(':', StringComparison.Ordinal)
                    ? new Dictionary<string, object?> { ["address"] = e.Code[(e.Code.IndexOf(':') + 1)..] }
                    : null),
            };
        }
    }
}

public sealed record FromOptionsQuery(Guid? MailboxId) : IRequest<IReadOnlyList<SenderPolicy.FromOption>>;

public sealed class FromOptionsHandler(MailboxOpener opener, SenderPolicy senders) : IRequestHandler<FromOptionsQuery, IReadOnlyList<SenderPolicy.FromOption>>
{
    public async Task<IReadOnlyList<SenderPolicy.FromOption>> Handle(FromOptionsQuery q, CancellationToken ct) =>
        await senders.OptionsAsync(await opener.OpenAsync(q.MailboxId, ct), ct);
}

// ---------- drafts ----------

public sealed record SaveDraftCommand(Guid? MailboxId, Guid? DraftId, int? Version, DraftState State) : IRequest<DraftService.DraftDto>;

public sealed class SaveDraftValidator : AbstractValidator<SaveDraftCommand>
{
    public SaveDraftValidator()
    {
        RuleFor(x => x.State.Subject).MaximumLength(998).WithErrorCode(ValidationCodes.TooLong);
        RuleFor(x => x.State.Html.Length).LessThanOrEqualTo(5_000_000).WithErrorCode(ValidationCodes.TooLong);
        RuleFor(x => x.State.To.Count + x.State.Cc.Count + x.State.Bcc.Count).LessThanOrEqualTo(SendService.MaxRecipients).WithErrorCode(ValidationCodes.TooMany);
        RuleFor(x => x.State.Attachments.Count).LessThanOrEqualTo(ComposeFromMessageHandler.MaxAttachments).WithErrorCode(ValidationCodes.TooMany);
        RuleFor(x => x.State.ReplyTo == null ? 0 : x.State.ReplyTo.Count).LessThanOrEqualTo(10).WithErrorCode(ValidationCodes.TooMany);
    }
}

public sealed class SaveDraftHandler(MailboxOpener opener, DraftService drafts) : IRequestHandler<SaveDraftCommand, DraftService.DraftDto>
{
    public async Task<DraftService.DraftDto> Handle(SaveDraftCommand c, CancellationToken ct)
    {
        var access = await opener.OpenAsync(c.MailboxId, ct);
        return await ComposeErrors.Guard(() => drafts.SaveAsync(access, c.DraftId, c.Version, c.State, ct));
    }
}

public sealed record GetDraftQuery(Guid? MailboxId, Guid? DraftId, Guid? MessageId) : IRequest<DraftService.DraftDto>;

public sealed class GetDraftHandler(MailboxOpener opener, DraftService drafts, BlueMailDbContext db) : IRequestHandler<GetDraftQuery, DraftService.DraftDto>
{
    public async Task<DraftService.DraftDto> Handle(GetDraftQuery q, CancellationToken ct)
    {
        var access = await opener.OpenAsync(q.MailboxId, ct);
        var id = q.DraftId ?? (q.MessageId is { } m ? await drafts.FindByMessageAsync(access, m, ct) : null);
        var dto = id is { } d && await drafts.GetAsync(access, d, ct) is { } found ? found : throw AppException.NotFound("draft_not_found");

        // The draft came back from a send that failed for good (BUG-112): say why.
        var last = await db.Outgoing.IgnoreQueryFilters().AsNoTracking().Where(o => o.DraftId == dto.Id && o.TenantId == access.TenantId)
            .OrderByDescending(o => o.CreatedAt).Select(o => new { o.Status, o.Error }).FirstOrDefaultAsync(ct);
        if (last is not { Status: OutgoingStatus.Failed, Error: { } error })
        {
            return dto;
        }

        var culture = System.Globalization.CultureInfo.CurrentUICulture;
        var code = error.Split(':')[0];
        var args = error.Contains(':', StringComparison.Ordinal) ? new Dictionary<string, object?> { ["address"] = error[(error.IndexOf(':') + 1)..] } : null;
        return dto with { SendError = JsonStringLocalizerFactory.Format(
            JsonStringLocalizerFactory.Get("error." + code, culture), culture, args) };
    }
}

public sealed record DiscardDraftCommand(Guid? MailboxId, Guid DraftId) : IRequest<Unit>;

public sealed class DiscardDraftHandler(MailboxOpener opener, DraftService drafts) : IRequestHandler<DiscardDraftCommand, Unit>
{
    public async Task<Unit> Handle(DiscardDraftCommand c, CancellationToken ct)
    {
        var access = await opener.OpenAsync(c.MailboxId, ct);
        return await ComposeErrors.Guard(async () =>
        {
            await drafts.DiscardAsync(access, c.DraftId, ct);
            return Unit.Value;
        });
    }
}

// ---------- send ----------

public sealed record SendDraftCommand(Guid? MailboxId, Guid DraftId, DateTimeOffset? ScheduleAt, bool Archive, int UndoSeconds, string UserAccessToken = "")
    : IRequest<SendService.SendResult>;

public sealed class SendDraftValidator : AbstractValidator<SendDraftCommand>
{
    public SendDraftValidator() =>
        RuleFor(x => x.ScheduleAt).Must(t => t is null || t < DateTimeOffset.UtcNow.AddYears(2)).WithErrorCode("schedule_too_far");
}

public sealed class SendDraftHandler(MailboxOpener opener, SendService sends, DraftService drafts, Mail.DriveSharing sharing)
    : IRequestHandler<SendDraftCommand, SendService.SendResult>
{
    public async Task<SendService.SendResult> Handle(SendDraftCommand c, CancellationToken ct)
    {
        var access = await opener.OpenAsync(c.MailboxId, ct);
        var draft = await drafts.GetAsync(access, c.DraftId, ct);
        var sent = await ComposeErrors.Guard(() => sends.SendAsync(access, c.DraftId, c.ScheduleAt, c.Archive, c.UndoSeconds, ct));
        if (draft?.State is not { DriveLinks.Count: > 0 } s)
        {
            return sent;
        }

        // Linked BlueDrive files (docs/16 D3): recipients get access once the send is accepted, while the person's token is at hand
        // (the dispatcher has none). Undo leaves the access given, as Outlook does; the answers tell the sender who cannot open a file.
        return sent with { DriveShares = await sharing.GrantAsync(c.UserAccessToken, s.DriveLinks, s.AllRecipients.Select(r => r.Address).ToList(), ct) };
    }
}

public sealed record CancelSendCommand(Guid? MailboxId, Guid OutgoingId) : IRequest<Guid>;

public sealed class CancelSendHandler(MailboxOpener opener, SendService sends) : IRequestHandler<CancelSendCommand, Guid>
{
    public async Task<Guid> Handle(CancelSendCommand c, CancellationToken ct) =>
        await sends.CancelAsync(await opener.OpenAsync(c.MailboxId, ct), c.OutgoingId, ct) ?? throw AppException.Conflict("too_late_to_undo");
}

public sealed record OutgoingDto(Guid Id, Guid DraftId, string Status, DateTimeOffset SendAt);

public sealed record PendingSendsQuery(Guid? MailboxId) : IRequest<IReadOnlyList<OutgoingDto>>;

public sealed class PendingSendsHandler(MailboxOpener opener, SendService sends) : IRequestHandler<PendingSendsQuery, IReadOnlyList<OutgoingDto>>
{
    public async Task<IReadOnlyList<OutgoingDto>> Handle(PendingSendsQuery q, CancellationToken ct) =>
        (await sends.PendingAsync(await opener.OpenAsync(q.MailboxId, ct), ct))
        .Select(o => new OutgoingDto(o.Id, o.DraftId, Infrastructure.Persistence.EnumNames.ToUpperSnake(o.Status.ToString()), o.SendAt)).ToList();
}

// ---------- reply / forward prefill ----------

public sealed record ComposeFromMessageQuery(Guid? MailboxId, Guid MessageId, string Mode) : IRequest<DraftState>;

public sealed class ComposeFromMessageValidator : AbstractValidator<ComposeFromMessageQuery>
{
    public ComposeFromMessageValidator() =>
        RuleFor(x => x.Mode).Must(m => m is "reply" or "replyAll" or "forward" or "forwardAttachment" or "resend").WithErrorCode("invalid_mode");
}

/// <summary>
/// Reply / reply all / forward (PROMPT 6.4): In-Reply-To and References chained, "Re:"/"Fwd:" added once, the
/// original quoted (blockquote with attribution), recipients chosen per RFC 5322 3.6.3 (Reply-To wins over From;
/// reply all adds To/Cc minus the replier's own addresses). Forward carries the original files as attachments.
/// </summary>
public sealed class ComposeFromMessageHandler(MailboxOpener opener, PgMailStore store, SenderPolicy senders, SearchContexts contexts, BlueMailDbContext db)
    : IRequestHandler<ComposeFromMessageQuery, DraftState>
{
    public async Task<DraftState> Handle(ComposeFromMessageQuery q, CancellationToken ct)
    {
        var access = await opener.OpenAsync(q.MailboxId, ct);
        var m = await store.GetMessageAsync(access, q.MessageId, ct) ?? throw AppException.NotFound("message_not_found");
        var content = await store.GetContentAsync(access, q.MessageId, ct);
        var mine = (await senders.OptionsAsync(access, ct)).Select(o => o.Address).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // "Mine" is every address one may write from, shared mailboxes too; "self" the open mailbox's own. Mail from a shared mailbox one may
        // send as was answered to oneself, and "reply all" left that mailbox out (BUG-685).
        var owner = await contexts.ForMailboxAsync(access.TenantId, access.MailboxId, access.ActorUserId, ct);
        var self = owner.Addresses.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var sentByMe = m.From is { } author && (self.Contains(author.Address)
            || (mine.Contains(author.Address) && (await store.InSystemLabelsAsync(access, [m.Id], [SystemLabels.Sent], ct)).Count > 0));
        // Mail I sent goes on from the same address; an answer comes from the address the message was sent to, when it is one of ours.
        var addressed = m.To.Concat(m.Cc).Select(a => a.Address).Where(mine.Contains).ToList();
        var from = sentByMe && mine.Contains(m.From!.Address) ? m.From.Address : addressed.FirstOrDefault(self.Contains) ?? addressed.FirstOrDefault() ?? mine.First();

        var subject = m.Subject ?? "";
        if (q.Mode == "resend")
        {
            return await ResendAsync(access, m, content, mine, subject, ct);
        }

        // The header block is written in the user's language and time zone (the request culture), as Outlook does.
        var zone = owner.Zone;
        var pictures = new Dictionary<string, DraftAttachment>(StringComparer.Ordinal);
        var quoted = Quote(m, content, System.Globalization.CultureInfo.CurrentUICulture, zone, pictures, q.Mode == "forward" ? long.MaxValue : MaxReplyPictureBytes);
        var refs = (m.RfcMessageId is null ? [] : new List<string> { m.RfcMessageId }).ToList();
        if (q.Mode == "forwardAttachment")
        {
            // Outlook "Forward as attachment": an empty body and the original as a message/rfc822 part (.eml).
            var name = string.Concat((string.IsNullOrWhiteSpace(subject) ? "message" : subject.Trim())
                .Select(ch => Path.GetInvalidFileNameChars().Contains(ch) || char.IsControl(ch) ? '_' : ch));
            return new DraftState
            {
                From = from,
                Subject = Prefix("Fwd:", subject, ["fwd", "fw", "tr", "wg", "rv", "enc", "ct", "chuyển tiếp"]),
                Html = "<p></p>",
                References = refs,
                ReplyToMessageId = m.Id,
                Mode = "forward",
                Attachments = [new DraftAttachment("message", null, m.Id, null, TextCut.At(name, 120) + ".eml", "message/rfc822", m.Size)],
            };
        }

        if (q.Mode == "forward")
        {
            return new DraftState
            {
                From = from,
                Subject = Prefix("Fwd:", subject, ["fwd", "fw", "tr", "wg", "rv", "enc", "ct", "chuyển tiếp"]),
                Html = "<p></p>" + quoted,
                InReplyTo = null,
                References = refs,
                ReplyToMessageId = m.Id,
                Mode = "forward",
                Attachments = [.. pictures.Values, .. FilesOf(m, content)],
            };
        }

        var replyTargets = m.ReplyTo.Count > 0 ? m.ReplyTo : m.From is { } f ? [f] : [];
        // Replying to a message I sent goes to its original recipients (like Gmail).
        if (sentByMe)
        {
            replyTargets = m.To;
        }

        var to = replyTargets.Select(a => new DraftAddress(a.Name, a.Address)).ToList();
        var cc = new List<DraftAddress>();
        if (q.Mode == "replyAll")
        {
            var seen = new HashSet<string>(to.Select(a => a.Address), StringComparer.OrdinalIgnoreCase);
            foreach (var a in m.To.Concat(m.Cc))
            {
                if (!self.Contains(a.Address) && !a.Address.Equals(from, StringComparison.OrdinalIgnoreCase) && seen.Add(a.Address))
                {
                    cc.Add(new DraftAddress(a.Name, a.Address));
                }
            }
        }

        return new DraftState
        {
            From = from,
            To = to,
            Cc = cc,
            Subject = Prefix("Re:", subject, ["re", "aw", "sv", "vs", "antw", "odp", "res", "tl", "trả lời"]),
            Html = "<p></p>" + quoted,
            InReplyTo = m.RfcMessageId,
            References = await ReferencesAsync(access, m, ct),
            ReplyToMessageId = m.Id,
            Mode = q.Mode,
            Attachments = [.. pictures.Values],
        };
    }

    /// <summary>
    /// Outlook "Resend This Message": a new draft with the same recipients (Bcc too), subject, body and files, only for
    /// mail this mailbox sent.
    /// </summary>
    private async Task<DraftState> ResendAsync(MailboxAccess access, MessageView m, MessageContent? content, HashSet<string> mine, string subject, CancellationToken ct)
    {
        if (m.From is not { } sender || !mine.Contains(sender.Address))
        {
            throw AppException.BadRequest("resend_not_mine");
        }

        var bccJson = await db.Messages.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.Id == m.Id && x.TenantId == access.TenantId && x.MailboxId == access.MailboxId).Select(x => x.BccAddrs).FirstOrDefaultAsync(ct) ?? "[]";
        static List<DraftAddress> Addresses(IEnumerable<AddressDto> list) => list.Select(a => new DraftAddress(a.Name, a.Address)).ToList();
        var bcc = System.Text.Json.JsonSerializer.Deserialize<List<AddressDto>>(bccJson, DraftState.Json) ?? [];
        // Only the beginning of a very long body is quoted, as it is shown (BUG-292).
        var pictures = new Dictionary<string, DraftAttachment>(StringComparer.Ordinal);
        var html = MailHtml.Clip(content?.Html, Mail.GetMessageBodyHandler.MaxHtmlChars).Text is { } h
            ? MailHtml.Sanitize(h, PictureOf(m, content!, pictures), u => u, showRemote: false).Html
            : "<p>" + WebUtility.HtmlEncode(content?.Text ?? m.Snippet ?? "").Replace("\n", "<br>", StringComparison.Ordinal) + "</p>";
        return new DraftState
        {
            From = sender.Address,
            To = Addresses(m.To),
            Cc = Addresses(m.Cc),
            Bcc = Addresses(bcc.Where(a => !string.IsNullOrWhiteSpace(a.Address))),
            ReplyTo = Addresses(m.ReplyTo),
            Subject = subject,
            Html = html,
            Mode = "new",
            Attachments = [.. pictures.Values, .. FilesOf(m, content)],
        };
    }

    private async Task<IReadOnlyList<string>> ReferencesAsync(MailboxAccess access, MessageView m, CancellationToken ct)
    {
        // RFC 5322 3.6.4: parent's References + parent's Message-ID (kept to a sane length).
        var thread = await store.GetThreadAsync(access, m.ThreadId, ct);
        var ids = thread?.Messages.Where(x => x.ReceivedAt <= m.ReceivedAt).Select(x => x.RfcMessageId).Where(x => x is not null).Select(x => x!).ToList() ?? [];
        if (m.RfcMessageId is not null && !ids.Contains(m.RfcMessageId))
        {
            ids.Add(m.RfcMessageId);
        }

        return ids.Count > 20 ? [ids[0], .. ids.TakeLast(19)] : ids;
    }

    public static string Prefix(string prefix, string subject, string[] known)
    {
        var s = subject.TrimStart();
        var colon = s.IndexOfAny([':', '：']);
        if (colon > 0 && colon <= 15 && known.Contains(s[..colon].Trim().ToLowerInvariant()))
        {
            return s;
        }

        return prefix + " " + s;
    }

    /// <summary>Outlook's reply header: From, Sent (local date and time), To, Cc, Subject, then the original.</summary>
    public static string QuoteHeader(MessageView m, System.Globalization.CultureInfo culture, TimeZoneInfo zone)
    {
        static string Person(AddressDto a) => a.Name is { Length: > 0 } n ? $"{n} <{a.Address}>" : a.Address;
        string T(string key) => JsonStringLocalizerFactory.Get(key, culture);
        var local = TimeZoneInfo.ConvertTime(m.SentAt ?? m.ReceivedAt, zone);
        var dtf = culture.DateTimeFormat;
        var when = local.ForMail(dtf.LongDatePattern + " " + dtf.ShortTimePattern, culture);
        var rows = new List<(string Key, string Value)>
        {
            ("quote.from", m.From is null ? "" : Person(m.From)),
            ("quote.sent", when),
            ("quote.to", string.Join("; ", m.To.Select(Person))),
        };
        if (m.Cc.Count > 0)
        {
            rows.Add(("quote.cc", string.Join("; ", m.Cc.Select(Person))));
        }

        rows.Add(("quote.subject", m.Subject ?? ""));
        return "<p>" + string.Join("<br>", rows.Select(r => "<b>" + Esc(T(r.Key)) + ":</b> " + Esc(r.Value))) + "</p>";
    }

    /// <summary>Escapes markup only; letters such as "ã" stay as they are (WebUtility would write &amp;#227;).</summary>
    private static string Esc(string s) => s.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
        .Replace(">", "&gt;", StringComparison.Ordinal).Replace("\"", "&quot;", StringComparison.Ordinal);

    /// <summary>Pictures of the quoted text a draft carries; a newsletter may show hundreds.</summary>
    public const int MaxQuotedPictures = 50;

    /// <summary>A reply says something new: it does not become too large to send because of the photos it answers.</summary>
    public const long MaxReplyPictureBytes = 10L * 1024 * 1024;

    /// <summary>Files of one draft, pictures included.</summary>
    public const int MaxAttachments = 100;

    /// <summary>The files of a message as its reader sees them: of encrypted mail those inside, not the sealed layer.</summary>
    private static IReadOnlyList<AttachmentInfo> PartsOf(MessageView m, MessageContent? content) => content?.Attachments ?? m.Attachments;

    private static IEnumerable<DraftAttachment> FilesOf(MessageView m, MessageContent? content) =>
        PartsOf(m, content).Where(a => !a.Inline && a.VirusStatus != VirusStatus.Infected)
            .Select(a => new DraftAttachment("part", null, m.Id, a.PartPath, a.FileName ?? "attachment", a.ContentType, a.Size));

    /// <summary>
    /// A picture in the text goes along with the quoted text: an answered or forwarded message lost its screenshots without a word,
    /// they were neither in the text nor among the files (BUG-668).
    /// </summary>
    private static Func<string, string?> PictureOf(MessageView m, MessageContent content, Dictionary<string, DraftAttachment> pictures,
        long maxBytes = long.MaxValue)
    {
        // Looked up once: the sender of the message decides how many pictures and files it names.
        var parts = PartsOf(m, content).Where(a => a.VirusStatus != VirusStatus.Infected && a.ContentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            .DistinctBy(a => a.PartPath).ToDictionary(a => a.PartPath, StringComparer.Ordinal);
        var room = Math.Min(MaxQuotedPictures, MaxAttachments - FilesOf(m, content).Count());
        return cid =>
        {
            if (!content.ContentIds.TryGetValue(cid, out var path) || !parts.TryGetValue(path, out var part))
            {
                return null;
            }

            if (!pictures.ContainsKey(path))
            {
                if (pictures.Count >= room || pictures.Values.Sum(p => p.Size) + part.Size > maxBytes)
                {
                    return null;
                }

                pictures[path] = new DraftAttachment("part", null, m.Id, path, part.FileName ?? "picture", part.ContentType, part.Size, Inline: true);
            }

            return "cid:" + DraftAttachment.PartPictureId(m.Id, path);
        };
    }

    private static string Quote(MessageView m, MessageContent? content, System.Globalization.CultureInfo culture, TimeZoneInfo zone,
        Dictionary<string, DraftAttachment> pictures, long maxPictureBytes)
    {
        var body = MailHtml.Clip(content?.Html, Mail.GetMessageBodyHandler.MaxHtmlChars).Text is { } html // BUG-292
            ? MailHtml.Sanitize(html, PictureOf(m, content!, pictures, maxPictureBytes), u => u, showRemote: false).Html
            : "<pre>" + WebUtility.HtmlEncode(content?.Text ?? m.Snippet ?? "") + "</pre>";
        var sb = new StringBuilder();
        sb.Append("<div class=\"bm-quote\"><hr>").Append(QuoteHeader(m, culture, zone));
        sb.Append("<blockquote style=\"margin:0 0 0 .8ex;border-inline-start:1px solid #ccc;padding-inline-start:1ex\">").Append(body).Append("</blockquote></div>");
        return sb.ToString();
    }
}

// ---------- recipient suggestions ----------

public sealed record SuggestedAddress(string? Name, string Address, string Kind);

public sealed record SuggestRecipientsQuery(Guid? MailboxId, string Q) : IRequest<IReadOnlyList<SuggestedAddress>>;

/// <summary>Suggestions from the organisation (users, groups, shared mailboxes, mail contacts) and from people this mailbox wrote with.</summary>
public sealed class SuggestRecipientsHandler(MailboxOpener opener, BlueMailDbContext db) : IRequestHandler<SuggestRecipientsQuery, IReadOnlyList<SuggestedAddress>>
{
    public async Task<IReadOnlyList<SuggestedAddress>> Handle(SuggestRecipientsQuery q, CancellationToken ct)
    {
        var access = await opener.OpenAsync(q.MailboxId, ct);
        var term = q.Q.Trim().ToLowerInvariant();
        if (term.Length == 0 || term.Length > 100)
        {
            return [];
        }

        var like = Common.LikePattern.Contains(term);
        var hidden = db.DirectoryOverrides.AsNoTracking().Where(o => o.HideFromDirectory).Select(o => o.UserId);
        var contacts = await db.Contacts.AsNoTracking().Where(c => c.UserId == access.ActorUserId && c.DeletedAt == null &&
                (EF.Functions.ILike(EF.Functions.Unaccent(c.DisplayName), EF.Functions.Unaccent(like), Common.LikePattern.Escape) || c.EmailKeys.Any(e => EF.Functions.ILike(e, like, Common.LikePattern.Escape))))
            .OrderBy(c => c.IsAutoSaved).ThenByDescending(c => c.ContactCount).Take(8).Select(c => new { c.DisplayName, c.EmailKeys }).ToListAsync(ct);
        // The name without accents here too, as the database compared it: "nguyen" found Nguyễn above and dropped them again (BUG-751).
        var folded = MailStore.Search.LatinTextFolder.Instance.Fold(term);
        var fromContacts = contacts.SelectMany(c => c.EmailKeys.Where(e => e.Contains(term, StringComparison.Ordinal) || MailStore.Search.LatinTextFolder.Instance.Fold(c.DisplayName).Contains(folded, StringComparison.Ordinal))
            .Select(e => new SuggestedAddress(c.DisplayName, e, "contact"))).ToList();
        var users = await db.Users.AsNoTracking().Where(u => u.TenantId == access.TenantId && u.DeletedAt == null && !hidden.Contains(u.Id) &&
                (EF.Functions.ILike(u.PrimaryEmail, like, Common.LikePattern.Escape) || EF.Functions.ILike(EF.Functions.Unaccent(u.DisplayName), EF.Functions.Unaccent(like), Common.LikePattern.Escape)))
            .OrderBy(u => EF.Functions.Collate(u.DisplayName, NameOrder.Collation)).Take(8).Select(u => new SuggestedAddress(u.DisplayName, u.PrimaryEmail, "user")).ToListAsync(ct);
        var groups = await db.Groups.AsNoTracking().Where(g => g.TenantId == access.TenantId && g.DeletedAt == null &&
                (EF.Functions.ILike(g.Email, like, Common.LikePattern.Escape) || EF.Functions.ILike(EF.Functions.Unaccent(g.Name), EF.Functions.Unaccent(like), Common.LikePattern.Escape)))
            .OrderBy(g => EF.Functions.Collate(g.Name, NameOrder.Collation)).ThenBy(g => g.Email).Take(4).Select(g => new SuggestedAddress(g.Name, g.Email, "group")).ToListAsync(ct);
        var shared = await db.SharedMailboxes.AsNoTracking().Where(s => s.TenantId == access.TenantId && s.DeletedAt == null && s.GroupId == null && // the group above
                (EF.Functions.ILike(s.Email, like, Common.LikePattern.Escape) || EF.Functions.ILike(EF.Functions.Unaccent(s.Name), EF.Functions.Unaccent(like), Common.LikePattern.Escape)))
            .OrderBy(s => EF.Functions.Collate(s.Name, NameOrder.Collation)).ThenBy(s => s.Email).Take(4).Select(s => new SuggestedAddress(s.Name, s.Email, "shared")).ToListAsync(ct);
        // The organisation's mail contacts (P-MAIL-12) are in the address book like Outlook's GAL contacts.
        var orgContacts = await db.OrgContacts.AsNoTracking().Where(c => c.TenantId == access.TenantId && !c.HiddenFromDirectory &&
                (EF.Functions.ILike(c.Email, like, Common.LikePattern.Escape) || EF.Functions.ILike(EF.Functions.Unaccent(c.DisplayName), EF.Functions.Unaccent(like), Common.LikePattern.Escape)))
            .OrderBy(c => EF.Functions.Collate(c.DisplayName, NameOrder.Collation)).Take(4).Select(c => new SuggestedAddress(c.DisplayName, c.Email, "orgContact")).ToListAsync(ct);
        // Who wrote to the mailbox is its mail: only for those who may read it (a member with "send as" only may not, BUG-234).
        // Only those the mailbox answered: any stranger's From, spam and phishing too, was offered next to the colleague of the same
        // name, an address the person never wrote to (BUG-342).
        var people = (access.Rights & MailboxRights.Read) == 0 ? [] : await db.Messages.IgnoreQueryFilters().AsNoTracking()
            .Where(m => m.TenantId == access.TenantId && m.MailboxId == access.MailboxId && m.FromAddr != null && m.ExpungedAt == null && m.Answered &&
                        (EF.Functions.ILike(m.FromAddr!, like, Common.LikePattern.Escape) || EF.Functions.ILike(EF.Functions.Unaccent(m.FromName ?? ""), EF.Functions.Unaccent(like), Common.LikePattern.Escape)))
            .GroupBy(m => m.FromAddr!)
            .OrderByDescending(g => g.Max(m => m.ReceivedAt)).Take(8)
            .Select(g => new SuggestedAddress(g.Max(m => m.FromName), g.Key, "recent")).ToListAsync(ct);
        return fromContacts.Concat(users).Concat(groups).Concat(shared).Concat(orgContacts).Concat(people)
            .DistinctBy(a => a.Address, StringComparer.OrdinalIgnoreCase).Take(12).ToList();
    }
}

// ---------- signatures & templates ----------

public sealed record SignatureDto(Guid Id, string Name, string Html, bool IsDefaultNew, bool IsDefaultReply, string? FromAddress);

public sealed record ListSignaturesQuery : IRequest<IReadOnlyList<SignatureDto>>;

public sealed class ListSignaturesHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<ListSignaturesQuery, IReadOnlyList<SignatureDto>>
{
    public async Task<IReadOnlyList<SignatureDto>> Handle(ListSignaturesQuery q, CancellationToken ct) =>
        await db.Signatures.AsNoTracking().Where(s => s.UserId == me.UserId).OrderBy(s => EF.Functions.Collate(s.Name, NameOrder.Collation))
            .Select(s => new SignatureDto(s.Id, s.Name, s.Html, s.IsDefaultNew, s.IsDefaultReply, s.FromAddress)).ToListAsync(ct);
}

public sealed record SaveSignatureCommand(Guid? Id, string Name, string Html, bool IsDefaultNew, bool IsDefaultReply, string? FromAddress) : IRequest<Guid>;

public sealed class SaveSignatureValidator : AbstractValidator<SaveSignatureCommand>
{
    public SaveSignatureValidator()
    {
        RuleFor(x => x.Name).NotEmpty().WithErrorCode(ValidationCodes.Required).MaximumLength(200).WithErrorCode(ValidationCodes.TooLong);
        RuleFor(x => x.Html.Length).LessThanOrEqualTo(100_000).WithErrorCode(ValidationCodes.TooLong);
    }
}

public sealed class SaveSignatureHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<SaveSignatureCommand, Guid>
{
    /// <summary>Signatures one person keeps (each up to 100 KB): without a bound, one account could fill the database (BUG-219).</summary>
    public const int MaxSignatures = 100;

    /// <summary>HTML of all of one person's signatures together: the list sends them all at once (BUG-378).</summary>
    public const int MaxTotalChars = 2_000_000;

    public async Task<Guid> Handle(SaveSignatureCommand c, CancellationToken ct)
    {
        // Under the person's lock for changes too: the total size counts every signature (BUG-307, BUG-378).
        await using var tx = await Common.PersonLock.BeginAsync(db, "signatures", me.UserId, ct);
        if (c.Id is null && await db.Signatures.CountAsync(x => x.UserId == me.UserId, ct) >= MaxSignatures)
        {
            throw AppException.BadRequest("too_many_signatures");
        }

        var s = c.Id is { } id
            ? await db.Signatures.FirstOrDefaultAsync(x => x.Id == id && x.UserId == me.UserId, ct) ?? throw AppException.NotFound("signature_not_found")
            : db.Signatures.Add(new Signature { TenantId = me.TenantId, UserId = me.UserId }).Entity;
        s.Name = c.Name.Trim();
        // Stored sanitized: signatures are inserted into outgoing HTML and shown in the editor.
        s.Html = MailHtml.Sanitize(c.Html, _ => null, u => u, showRemote: true).Html;
        var others = await db.Signatures.AsNoTracking().Where(x => x.UserId == me.UserId && x.Id != s.Id).SumAsync(x => (long)x.Html.Length, ct);
        if (others + s.Html.Length > MaxTotalChars)
        {
            throw AppException.BadRequest("signatures_too_large");
        }

        s.IsDefaultNew = c.IsDefaultNew;
        s.IsDefaultReply = c.IsDefaultReply;
        s.FromAddress = c.FromAddress?.ToLowerInvariant();
        if (c.IsDefaultNew || c.IsDefaultReply)
        {
            foreach (var other in await db.Signatures.Where(x => x.UserId == me.UserId && x.Id != s.Id && x.FromAddress == s.FromAddress).ToListAsync(ct))
            {
                other.IsDefaultNew &= !c.IsDefaultNew;
                other.IsDefaultReply &= !c.IsDefaultReply;
            }
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            throw AppException.Conflict("signature_exists");
        }

        await tx.CommitAsync(ct);
        return s.Id;
    }
}

public sealed record DeleteSignatureCommand(Guid Id) : IRequest<Unit>;

public sealed class DeleteSignatureHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<DeleteSignatureCommand, Unit>
{
    public async Task<Unit> Handle(DeleteSignatureCommand c, CancellationToken ct)
    {
        // Removed for good: a soft-deleted row kept its HTML for ever and let create-and-delete pass MaxSignatures (BUG-219).
        var n = await db.Signatures.Where(x => x.Id == c.Id && x.UserId == me.UserId).ExecuteDeleteAsync(ct);
        return n == 0 ? throw AppException.NotFound("signature_not_found") : Unit.Value;
    }
}

public sealed record TemplateDto(Guid Id, string Name, string Subject, string Html);

public sealed record ListTemplatesQuery : IRequest<IReadOnlyList<TemplateDto>>;

public sealed class ListTemplatesHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<ListTemplatesQuery, IReadOnlyList<TemplateDto>>
{
    public async Task<IReadOnlyList<TemplateDto>> Handle(ListTemplatesQuery q, CancellationToken ct) =>
        await db.Templates.AsNoTracking().Where(t => t.UserId == me.UserId).OrderBy(t => EF.Functions.Collate(t.Name, NameOrder.Collation))
            .Select(t => new TemplateDto(t.Id, t.Name, t.Subject, t.Html)).ToListAsync(ct);
}

public sealed record SaveTemplateCommand(Guid? Id, string Name, string Subject, string Html) : IRequest<Guid>;

public sealed class SaveTemplateValidator : AbstractValidator<SaveTemplateCommand>
{
    public SaveTemplateValidator()
    {
        RuleFor(x => x.Name).NotEmpty().WithErrorCode(ValidationCodes.Required).MaximumLength(200).WithErrorCode(ValidationCodes.TooLong);
        RuleFor(x => x.Subject).MaximumLength(998).WithErrorCode(ValidationCodes.TooLong);
        RuleFor(x => x.Html.Length).LessThanOrEqualTo(2_000_000).WithErrorCode(ValidationCodes.TooLong);
    }
}

public sealed class SaveTemplateHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<SaveTemplateCommand, Guid>
{
    /// <summary>Templates one person keeps (each up to 2 MB of HTML): bounded like signatures (BUG-219).</summary>
    public const int MaxTemplates = 200;

    /// <summary>HTML of all of one person's templates together: the list sends them all at once (BUG-375).</summary>
    public const int MaxTotalChars = 10_000_000;

    public async Task<Guid> Handle(SaveTemplateCommand c, CancellationToken ct)
    {
        // Under the person's lock for changes too: the total size counts every template (BUG-307, BUG-375).
        await using var tx = await Common.PersonLock.BeginAsync(db, "templates", me.UserId, ct);
        if (c.Id is null && await db.Templates.CountAsync(x => x.UserId == me.UserId, ct) >= MaxTemplates)
        {
            throw AppException.BadRequest("too_many_templates");
        }

        var t = c.Id is { } id
            ? await db.Templates.FirstOrDefaultAsync(x => x.Id == id && x.UserId == me.UserId, ct) ?? throw AppException.NotFound("template_not_found")
            : db.Templates.Add(new MailTemplate { TenantId = me.TenantId, UserId = me.UserId }).Entity;
        t.Name = c.Name.Trim();
        t.Subject = c.Subject;
        // Up to 2 million characters: cleaning that takes a few hundred MB, so saves wait within the API's budget (BUG-292).
        using (await Scanning.MessageMemory.ReserveAsync(c.Html.Length * 100L, ct))
        {
            t.Html = MailHtml.Sanitize(c.Html, _ => null, u => u, showRemote: true).Html;
        }

        var others = await db.Templates.AsNoTracking().Where(x => x.UserId == me.UserId && x.Id != t.Id).SumAsync(x => (long)x.Html.Length, ct);
        if (others + t.Html.Length > MaxTotalChars)
        {
            throw AppException.BadRequest("templates_too_large");
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            throw AppException.Conflict("template_exists");
        }

        await tx.CommitAsync(ct);
        return t.Id;
    }
}

public sealed record DeleteTemplateCommand(Guid Id) : IRequest<Unit>;

public sealed class DeleteTemplateHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<DeleteTemplateCommand, Unit>
{
    public async Task<Unit> Handle(DeleteTemplateCommand c, CancellationToken ct)
    {
        var n = await db.Templates.Where(x => x.Id == c.Id && x.UserId == me.UserId).ExecuteDeleteAsync(ct); // BUG-219, as signatures
        return n == 0 ? throw AppException.NotFound("template_not_found") : Unit.Value;
    }
}
