using BlueMail.Application.Common;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Persistence;
using BlueMail.Infrastructure.Security;
using BlueMail.MailStore;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.Mail;

/// <summary>Opens the caller's mailbox; "not yours" and "does not exist" give the same answer (no probing).</summary>
public sealed class MailboxOpener(IMailStore store, ICurrentUser me)
{
    public async Task<MailboxAccess> OpenAsync(Guid? mailboxId, CancellationToken ct)
    {
        try
        {
            return await store.OpenAsync(me.TenantId, me.UserId, mailboxId, ct);
        }
        catch (MailboxAccessDeniedException)
        {
            throw AppException.NotFound("mailbox_not_found");
        }
    }
}

// ---------- list ----------

public sealed record ListConversationsQuery(Guid? MailboxId, Guid? LabelId, string? View, bool UnreadOnly, bool Threads, string? Cursor, int Limit,
    string? Q = null, string Sort = ConversationSort.Date, bool Ascending = false) : IRequest<ConversationPage>;

public sealed class ListConversationsValidator : AbstractValidator<ListConversationsQuery>
{
    public ListConversationsValidator()
    {
        RuleFor(x => x.Limit).InclusiveBetween(1, PgMailStore.MaxPageSize);
        RuleFor(x => x.View).Must(v => v is null or "label" or "all").WithErrorCode("invalid_view");
        RuleFor(x => x.LabelId).NotNull().When(x => x.View is null or "label");
        RuleFor(x => x.Cursor).MaximumLength(200);
        RuleFor(x => x.Sort).Must(ConversationSort.All.Contains).WithErrorCode("invalid_sort");
        RuleFor(x => x.Q).MaximumLength(MailStore.Search.SearchParser.MaxLength).WithErrorCode(ValidationCodes.TooLong);
    }
}

public sealed class ListConversationsHandler(MailboxOpener opener, PgMailStore store, SearchContexts contexts) : IRequestHandler<ListConversationsQuery, ConversationPage>
{
    public async Task<ConversationPage> Handle(ListConversationsQuery q, CancellationToken ct)
    {
        var access = await opener.OpenAsync(q.MailboxId, ct);
        var view = q.View == "all" ? MailView.AllMail : MailView.Label;
        MailStore.Search.SearchNode? search = null;
        IReadOnlyList<string> me = [];
        if (!string.IsNullOrWhiteSpace(q.Q))
        {
            var owner = await contexts.ForMailboxAsync(access.TenantId, access.MailboxId, access.ActorUserId, ct);
            search = SearchContexts.Parse(q.Q, owner);
            me = owner.Addresses;
        }

        return await store.ListConversationsAsync(access, new ConversationQuery(view, q.LabelId, q.UnreadOnly, q.Threads, q.Cursor, q.Limit, search, me, q.Sort, q.Ascending), ct);
    }
}

// ---------- thread ----------

public sealed record AttachmentDto(Guid Id, string PartPath, string? FileName, string ContentType, long Size, bool Inline, VirusStatus VirusStatus,
    string? DownloadUrl, string? ViewUrl, bool OfficeView = false);

public sealed record MessageDto(MessageView Message, IReadOnlyList<AttachmentDto> Attachments, string RawUrl);

public sealed record ThreadDto(Guid ThreadId, string? Subject, bool Muted, IReadOnlyList<MessageDto> Messages, bool Pinned = false);

public sealed record GetThreadQuery(Guid? MailboxId, Guid ThreadId) : IRequest<ThreadDto>;

public sealed class GetThreadHandler(MailboxOpener opener, PgMailStore store, SignedUrls signer, BmSettings settings) : IRequestHandler<GetThreadQuery, ThreadDto>
{
    /// <summary>Types the browser may display inline from our origin (served with nosniff and a sandbox CSP).</summary>
    public static readonly IReadOnlySet<string> Viewable = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "image/png", "image/jpeg", "image/gif", "image/webp", "application/pdf", "text/plain" };

    public async Task<ThreadDto> Handle(GetThreadQuery q, CancellationToken ct)
    {
        var access = await opener.OpenAsync(q.MailboxId, ct);
        var thread = await store.GetThreadAsync(access, q.ThreadId, ct) ?? throw AppException.NotFound("thread_not_found");
        var messages = thread.Messages.Select(m => new MessageDto(m with { Attachments = [] },
            m.Attachments.Select(a => Attachment(access, m.Id, a)).ToList(),
            Url(SignedUrls.Grant(SignedKind.Raw, access.TenantId, access.ActorUserId, access.MailboxId, m.Id, download: true)))).ToList();
        return new ThreadDto(thread.ThreadId, thread.Subject, thread.Muted, messages, thread.Messages.Any(m => m.Pinned));
    }

    private AttachmentDto Attachment(MailboxAccess access, Guid messageId, AttachmentInfo a)
    {
        if (a.VirusStatus == VirusStatus.Infected)
        {
            return new AttachmentDto(a.Id, a.PartPath, a.FileName, a.ContentType, a.Size, a.Inline, a.VirusStatus, null, null);
        }

        var download = Url(SignedUrls.Grant(SignedKind.Part, access.TenantId, access.ActorUserId, access.MailboxId, messageId, a.PartPath, download: true));
        var view = Viewable.Contains(a.ContentType)
            ? Url(SignedUrls.Grant(SignedKind.Part, access.TenantId, access.ActorUserId, access.MailboxId, messageId, a.PartPath))
            : null;
        return new AttachmentDto(a.Id, a.PartPath, a.FileName, a.ContentType, a.Size, a.Inline, a.VirusStatus, download, view,
            settings.OfficeUrl is not null && OfficeFiles.IsOfficeFile(a.FileName));
    }

    private string Url(SignedGrant g) => settings.WebUrl + "/api/v1/mail/p/" + signer.Sign(g);
}

// ---------- body ----------

/// <summary>Smime: the S/MIME status (null: not S/MIME). Attachments: those inside encrypted or opaque-signed mail (they replace the stored list).</summary>
public sealed record MessageBodyDto(string? HtmlDocument, string? Text, bool HasRemoteImages, bool RemoteImagesShown, bool SenderTrusted, string? Calendar,
    string? ZipUrl, bool ConvertedToText = false, SmimeSummary? Smime = null, IReadOnlyList<AttachmentDto>? Attachments = null)
{
    /// <summary>Only the beginning of a very long body is shown (as Gmail clips): the whole message is in the original.</summary>
    public bool Clipped { get; init; }
}

public sealed record GetMessageBodyQuery(Guid? MailboxId, Guid MessageId, bool ShowImages, bool ShowHtml = false) : IRequest<MessageBodyDto>;

public sealed class GetMessageBodyHandler(MailboxOpener opener, PgMailStore store, SignedUrls signer, BmSettings settings, BlueMailDbContext db)
    : IRequestHandler<GetMessageBodyQuery, MessageBodyDto>
{
    /// <summary>HTML shown of one body (characters); newsletters are well below. Gmail clips at about 100 KB.</summary>
    public const int MaxHtmlChars = 256 * 1024;

    /// <summary>Plain text shown of one body (characters).</summary>
    public const int MaxTextChars = 1024 * 1024;

    public async Task<MessageBodyDto> Handle(GetMessageBodyQuery q, CancellationToken ct)
    {
        var access = await opener.OpenAsync(q.MailboxId, ct);
        var message = await store.GetMessageAsync(access, q.MessageId, ct) ?? throw AppException.NotFound("message_not_found");
        var content = await store.GetContentAsync(access, q.MessageId, ct);
        if (content is null)
        {
            return new MessageBodyDto(null, message.Snippet, false, false, false, null, null);
        }

        // A stranger's body of 10 MB of HTML took 2 GB of allocations and 48 s to clean, at every opening (BUG-292): only the
        // beginning is cleaned and shown, within the API's memory budget.
        var (clippedHtml, htmlClipped) = MailHtml.Clip(content.Html, MaxHtmlChars);
        var (clippedText, textClipped) = MailHtml.Clip(content.Text, MaxTextChars);
        content = content with { Html = clippedHtml, Text = clippedText };
        var clipped = htmlClipped || textClipped;
        using var memory = await Scanning.MessageMemory.ReserveAsync((content.Html?.Length ?? 0) * 100L, ct);

        var inner = content.Attachments?.Select(a => InnerAttachment(access, message.Id, a)).ToList();
        var mine = Me.MailSettings.Parse(await db.UserSettings.AsNoTracking().Where(s => s.UserId == access.ActorUserId).Select(s => s.Settings).FirstOrDefaultAsync(ct));
        // Outlook "Read all standard mail in plain text": the HTML is not sent to the browser at all, unless asked for this message.
        if (mine.ReadAsPlainText && !q.ShowHtml && content.Html is { } htmlOnly)
        {
            var files0 = message.Attachments.Count(a => !a.Inline && a.VirusStatus != VirusStatus.Infected);
            return new MessageBodyDto(null, content.Text ?? BlueMail.Mime.HtmlToText.Convert(htmlOnly), false, false, false, content.Calendar, null, ConvertedToText: true,
                Smime: content.Smime, Attachments: inner)
            {
                Clipped = clipped,
                ZipUrl = files0 > 1 && inner is null
                    ? settings.WebUrl + "/api/v1/mail/p/" + signer.Sign(SignedUrls.Grant(SignedKind.Zip, access.TenantId, access.ActorUserId, access.MailboxId, message.Id, download: true))
                    : null,
            };
        }

        // A sender trusted for images is trusted only when the From is theirs: not when DMARC failed, nor for an address of our own
        // domains that came from outside without passing it (a forged trusted sender would load a tracking image, BUG-201).
        var trusted = message.From is { } f && await store.IsImageSenderTrustedAsync(access, f.Address, ct) && await SenderProof.FromProvenAsync(db, access.TenantId, f.Address, message.AuthResults, ct);
        // Setting "external images: always show" (PROMPT 6.11), never for mail the filter considered spam.
        if (!trusted && message.SpamScore is null or < 5)
        {
            trusted = mine.ExternalImages == "ALWAYS";
        }
        string Sign(SignedGrant g) => signer.Sign(g);
        string? html = null;

        bool hasRemote = false, shown = false;
        if (content.Html is { } raw)
        {
            var infected = message.Attachments.Where(a => a.VirusStatus == VirusStatus.Infected).Select(a => a.PartPath).ToHashSet();
            var clean = MailHtml.Sanitize(raw,
                cid => content.ContentIds.TryGetValue(cid, out var part) && !infected.Contains(part)
                    ? settings.WebUrl + "/api/v1/mail/p/" + Sign(SignedUrls.Grant(SignedKind.Part, access.TenantId, access.ActorUserId, access.MailboxId, message.Id, part))
                    : null,
                url => settings.WebUrl + "/api/v1/mail/img/" + Sign(SignedUrls.Grant(SignedKind.Image, access.TenantId, access.ActorUserId, access.MailboxId, message.Id, url: url)),
                (q.ShowImages || trusted) && content.Smime is not { MayBeAltered: true });
            html = MailHtml.Document(clean.Html, settings.WebUrl, rtl: false);
            hasRemote = clean.HasRemoteImages;
            shown = clean.RemoteImagesShown;
        }

        var files = message.Attachments.Count(a => !a.Inline && a.VirusStatus != VirusStatus.Infected);
        var zip = files > 1 && inner is null
            ? settings.WebUrl + "/api/v1/mail/p/" + Sign(SignedUrls.Grant(SignedKind.Zip, access.TenantId, access.ActorUserId, access.MailboxId, message.Id, download: true))
            : null;
        return new MessageBodyDto(html, content.Text, hasRemote, shown, trusted, content.Calendar, zip, Smime: content.Smime, Attachments: inner) { Clipped = clipped };
    }

    /// <summary>A part inside opened S/MIME mail: served by its inner path (GetPartAsync opens the message again).</summary>
    private AttachmentDto InnerAttachment(MailboxAccess access, Guid messageId, AttachmentInfo a)
    {
        var download = settings.WebUrl + "/api/v1/mail/p/"
                       + signer.Sign(SignedUrls.Grant(SignedKind.Part, access.TenantId, access.ActorUserId, access.MailboxId, messageId, a.PartPath, download: true));
        var view = GetThreadHandler.Viewable.Contains(a.ContentType)
            ? settings.WebUrl + "/api/v1/mail/p/" + signer.Sign(SignedUrls.Grant(SignedKind.Part, access.TenantId, access.ActorUserId, access.MailboxId, messageId, a.PartPath))
            : null;
        return new AttachmentDto(a.Id, a.PartPath, a.FileName, a.ContentType, a.Size, a.Inline, a.VirusStatus, download, view);
    }
}

// ---------- actions ----------

public static class MailActionNames
{
    public const string MarkRead = "markRead", MarkUnread = "markUnread", Star = "star", Unstar = "unstar", Important = "important",
        NotImportant = "notImportant", Archive = "archive", MoveToInbox = "moveToInbox", Trash = "trash", Untrash = "untrash", Spam = "spam",
        NotSpam = "notSpam", AddLabel = "addLabel", RemoveLabel = "removeLabel", MoveTo = "moveTo", DeleteForever = "deleteForever",
        Mute = "mute", Unmute = "unmute", ReportPhishing = "reportPhishing", Snooze = "snooze", Unsnooze = "unsnooze",
        Pin = "pin", Unpin = "unpin";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        MarkRead, MarkUnread, Star, Unstar, Important, NotImportant, Archive, MoveToInbox, Trash, Untrash, Spam, NotSpam, AddLabel, RemoveLabel,
        MoveTo, DeleteForever, Mute, Unmute, ReportPhishing, Snooze, Unsnooze, Pin, Unpin,
    };
}

/// <summary>One action on threads and/or messages. <see cref="FromLabelId"/> is the list the user acts from (for "move").</summary>
public sealed record MailActionCommand(Guid? MailboxId, string Action, IReadOnlyList<Guid> ThreadIds, IReadOnlyList<Guid> MessageIds, Guid? LabelId, Guid? FromLabelId,
    DateTimeOffset? SnoozeUntil = null) : IRequest<ChangeResult>;

public sealed class MailActionValidator : AbstractValidator<MailActionCommand>
{
    public const int MaxItems = 500; // larger selections run as background jobs (PROMPT 8.3)

    public MailActionValidator()
    {
        RuleFor(x => x.Action).Must(MailActionNames.All.Contains).WithErrorCode("invalid_action");
        RuleFor(x => x.ThreadIds.Count + x.MessageIds.Count).InclusiveBetween(1, MaxItems).WithErrorCode("selection_size");
        RuleFor(x => x.LabelId).NotNull().When(x => x.Action is MailActionNames.AddLabel or MailActionNames.RemoveLabel or MailActionNames.MoveTo);
        RuleFor(x => x.SnoozeUntil).NotNull().WithErrorCode("snooze_time_required")
            .Must(t => t > DateTimeOffset.UtcNow && t < DateTimeOffset.UtcNow.AddYears(5)).WithErrorCode("snooze_time_invalid")
            .When(x => x.Action == MailActionNames.Snooze);
    }
}

public sealed class MailActionHandler(MailboxOpener opener, PgMailStore store, Antispam.SpamLearning learning, Antispam.PhishingReports phishing,
    SnoozeService snoozes) : IRequestHandler<MailActionCommand, ChangeResult>
{
    public async Task<ChangeResult> Handle(MailActionCommand c, CancellationToken ct)
    {
        var access = await opener.OpenAsync(c.MailboxId, ct);
        if ((access.Rights & MailboxRights.Write) == 0)
        {
            throw AppException.Forbidden("mailbox_read_only");
        }

        if (c.Action is MailActionNames.Mute or MailActionNames.Unmute or MailActionNames.Snooze or MailActionNames.Unsnooze)
        {
            var threads = c.ThreadIds.ToList();
            if (c.MessageIds.Count > 0)
            {
                threads.AddRange(await store.GetMessagesThreadsAsync(access, c.MessageIds, ct));
            }

            switch (c.Action)
            {
                case MailActionNames.Snooze:
                    await snoozes.SnoozeAsync(access, threads, c.SnoozeUntil!.Value, ct);
                    break;
                case MailActionNames.Unsnooze:
                    await snoozes.WakeAsync(access, threads, Domain.Mail.SnoozeStatus.Cancelled, ct);
                    break;
                default:
                    await store.SetThreadMutedAsync(access, threads, c.Action == MailActionNames.Mute, ct);
                    if (c.Action == MailActionNames.Mute)
                    {
                        // Muting archives the conversation now; later replies stay out of the Inbox (MailboxRules).
                        await store.ApplyAsync(access, await store.ResolveMessagesAsync(access, threads, [], ct),
                            new MessageChange { RemoveSystem = [SystemLabels.Inbox] }, ct);
                    }

                    break;
            }

            return new ChangeResult(threads.Count, 0);
        }

        var ids = await TargetsAsync(access, c, ct);
        var change = await ChangeFor(access, c, ids, ct);
        try
        {
            var result = await store.ApplyAsync(access, ids, change, ct);
            // "Report spam" / "Not spam" / "Report phishing" teach the user's and the tenant's Bayes models (PROMPT 6.9).
            if (c.Action is MailActionNames.Spam or MailActionNames.ReportPhishing or MailActionNames.NotSpam)
            {
                await learning.LearnAsync(access, ids, spam: c.Action != MailActionNames.NotSpam, ct);
            }

            if (c.Action == MailActionNames.ReportPhishing)
            {
                await phishing.ForwardAsync(access, ids, ct);
            }

            return result;
        }
        catch (LabelNotFoundException)
        {
            throw AppException.NotFound("label_not_found");
        }
    }

    /// <summary>
    /// The messages an action is about. A conversation may have some of its messages in Trash or Spam and others elsewhere: "restore", "not
    /// spam" and "delete forever" mean the ones there, and moving a conversation the ones of the list it is moved from (BUG-620).
    /// </summary>
    private async Task<IReadOnlyList<Guid>> TargetsAsync(MailboxAccess access, MailActionCommand c, CancellationToken ct)
    {
        var named = c.MessageIds.Count == 0 ? [] : await store.ResolveMessagesAsync(access, [], c.MessageIds, ct);
        if (c.ThreadIds.Count == 0)
        {
            return named;
        }

        var ofThreads = await store.ResolveMessagesAsync(access, c.ThreadIds, [], ct);
        switch (c.Action)
        {
            case MailActionNames.DeleteForever:
                ofThreads = await store.InSystemLabelsAsync(access, ofThreads, [SystemLabels.Trash, SystemLabels.Spam], ct);
                break;
            case MailActionNames.Untrash:
                ofThreads = await store.InSystemLabelsAsync(access, ofThreads, [SystemLabels.Trash], ct);
                break;
            case MailActionNames.NotSpam:
                ofThreads = await store.InSystemLabelsAsync(access, ofThreads, [SystemLabels.Spam], ct);
                break;
            case MailActionNames.Spam or MailActionNames.ReportPhishing:
                // Not one's own answers and drafts, nor what is deleted already: Spam is emptied after 30 days, and it teaches the filter (BUG-631).
                var own = await store.InSystemLabelsAsync(access, ofThreads, [SystemLabels.Sent, SystemLabels.Drafts, SystemLabels.Scheduled, SystemLabels.Trash], ct);
                var came = await store.InSystemLabelsAsync(access, own, [SystemLabels.Inbox], ct); // mail to oneself
                ofThreads = ofThreads.Except(own.Except(came)).ToList();
                break;
            case MailActionNames.MoveTo:
                var binned = (await store.InSystemLabelsAsync(access, ofThreads, [SystemLabels.Trash, SystemLabels.Spam], ct)).ToHashSet();
                if (binned.Count > 0 && binned.Count < ofThreads.Count)
                {
                    var fromBin = c.FromLabelId is { } from && await store.IsTrashOrSpamAsync(access, from, ct);
                    ofThreads = ofThreads.Where(id => binned.Contains(id) == fromBin).ToList();
                }

                break;
        }

        return ofThreads.Union(named).ToList();
    }

    private async Task<MessageChange> ChangeFor(MailboxAccess access, MailActionCommand c, IReadOnlyList<Guid> ids, CancellationToken ct)
    {
        IReadOnlyList<Guid> Label() => c.LabelId is { } l ? [l] : [];
        switch (c.Action)
        {
            case MailActionNames.MarkRead: return new MessageChange { Seen = true };
            case MailActionNames.MarkUnread: return new MessageChange { Seen = false };
            case MailActionNames.Star: return new MessageChange { Starred = true };
            case MailActionNames.Unstar: return new MessageChange { Starred = false };
            case MailActionNames.Important: return new MessageChange { Important = true };
            case MailActionNames.NotImportant: return new MessageChange { Important = false };
            case MailActionNames.Archive: return new MessageChange { RemoveSystem = [SystemLabels.Inbox] };
            case MailActionNames.MoveToInbox: return new MessageChange { AddSystem = [SystemLabels.Inbox], RemoveSystem = [SystemLabels.Trash, SystemLabels.Spam] };
            case MailActionNames.Trash: return new MessageChange { AddSystem = [SystemLabels.Trash], RemoveSystem = [SystemLabels.Inbox, SystemLabels.Spam, SystemLabels.Snoozed] };
            case MailActionNames.Untrash: return new MessageChange { AddSystem = [SystemLabels.Inbox], RemoveSystem = [SystemLabels.Trash] };
            case MailActionNames.Spam: return new MessageChange { AddSystem = [SystemLabels.Spam], RemoveSystem = [SystemLabels.Inbox, SystemLabels.Trash, SystemLabels.Snoozed] };
            case MailActionNames.NotSpam: return new MessageChange { AddSystem = [SystemLabels.Inbox], RemoveSystem = [SystemLabels.Spam] };
            case MailActionNames.ReportPhishing: return new MessageChange { AddSystem = [SystemLabels.Spam], RemoveSystem = [SystemLabels.Inbox, SystemLabels.Trash, SystemLabels.Snoozed] };
            case MailActionNames.Pin: return new MessageChange { AddKeywords = [Pinning.Keyword] };
            case MailActionNames.Unpin: return new MessageChange { RemoveKeywords = [Pinning.Keyword] };
            case MailActionNames.AddLabel: return new MessageChange { AddLabels = Label() };
            case MailActionNames.RemoveLabel: return new MessageChange { RemoveLabels = Label() };
            case MailActionNames.MoveTo:
                // Gmail "Move to": add the target, remove the list the user is in (Inbox when unknown).
                var remove = c.FromLabelId is { } from ? new List<Guid> { from } : [];
                return new MessageChange
                {
                    AddLabels = Label(), RemoveLabels = remove,
                    // Out of Trash and Spam too: what stayed there as well was deleted for good after 30 days (BUG-621).
                    RemoveSystem = c.FromLabelId is null ? [SystemLabels.Inbox, SystemLabels.Trash, SystemLabels.Spam] : [],
                };
            case MailActionNames.DeleteForever:
                // Only from Trash or Spam (PROMPT 6.2: no accidental permanent delete from other lists).
                var allowed = await store.InTrashOrSpamAsync(access, ids, ct);
                if (!allowed)
                {
                    throw AppException.BadRequest("delete_forever_needs_trash");
                }

                return new MessageChange { Expunge = true };
            default:
                throw AppException.BadRequest("invalid_action");
        }
    }
}

// ---------- changes, labels, trust, original ----------

public sealed record GetChangesQuery(Guid? MailboxId, long SinceModseq) : IRequest<MailChanges>;

public sealed class GetChangesHandler(MailboxOpener opener, PgMailStore store) : IRequestHandler<GetChangesQuery, MailChanges>
{
    public async Task<MailChanges> Handle(GetChangesQuery q, CancellationToken ct) =>
        await store.GetChangesAsync(await opener.OpenAsync(q.MailboxId, ct), Math.Max(0, q.SinceModseq), ct);
}

public sealed record SaveLabelCommand(Guid? MailboxId, Guid? LabelId, string Name, Guid? ParentId, string? ColorBg, string? ColorText,
    string? ShowInList = null, bool? ShowInMessageList = null) : IRequest<Guid>;

public sealed class SaveLabelValidator : AbstractValidator<SaveLabelCommand>
{
    public SaveLabelValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(225).Must(n => !n.Contains('/', StringComparison.Ordinal)).WithErrorCode("label_name_slash");
        RuleFor(x => x.ColorBg).Matches("^#[0-9a-fA-F]{6}$").When(x => x.ColorBg is not null);
        RuleFor(x => x.ColorText).Matches("^#[0-9a-fA-F]{6}$").When(x => x.ColorText is not null);
        RuleFor(x => x.ShowInList).Must(v => v is null or "SHOW" or "HIDE" or "IF_UNREAD").WithErrorCode("invalid_option");
    }
}

public sealed class SaveLabelHandler(MailboxOpener opener, PgMailStore store) : IRequestHandler<SaveLabelCommand, Guid>
{
    public async Task<Guid> Handle(SaveLabelCommand c, CancellationToken ct)
    {
        var access = await opener.OpenAsync(c.MailboxId, ct);
        try
        {
            if (c.LabelId is { } id)
            {
                await store.UpdateLabelAsync(access, id, c.Name, c.ColorBg, c.ColorText,
                    c.ShowInList is null ? null : Enum.Parse<LabelVisibility>(EnumNames.FromUpperSnake(c.ShowInList), true), c.ShowInMessageList, ct);
                return id;
            }

            return await store.CreateLabelAsync(access, c.Name, c.ParentId, c.ColorBg, c.ColorText, ct);
        }
        catch (LabelNotFoundException)
        {
            throw AppException.NotFound("label_not_found");
        }
        catch (LabelConflictException)
        {
            throw AppException.Conflict("label_exists");
        }
        catch (LabelLimitException)
        {
            throw AppException.BadRequest("too_many_labels");
        }
    }
}

public sealed record DeleteLabelCommand(Guid? MailboxId, Guid LabelId) : IRequest<Unit>;

public sealed class DeleteLabelHandler(MailboxOpener opener, PgMailStore store) : IRequestHandler<DeleteLabelCommand, Unit>
{
    public async Task<Unit> Handle(DeleteLabelCommand c, CancellationToken ct)
    {
        try
        {
            await store.DeleteLabelAsync(await opener.OpenAsync(c.MailboxId, ct), c.LabelId, ct);
            return Unit.Value;
        }
        catch (LabelNotFoundException)
        {
            throw AppException.NotFound("label_not_found");
        }
    }
}

public sealed record TrustImageSenderCommand(Guid? MailboxId, Guid MessageId) : IRequest<Unit>;

public sealed class TrustImageSenderHandler(MailboxOpener opener, PgMailStore store) : IRequestHandler<TrustImageSenderCommand, Unit>
{
    public async Task<Unit> Handle(TrustImageSenderCommand c, CancellationToken ct)
    {
        var access = await opener.OpenAsync(c.MailboxId, ct);
        var m = await store.GetMessageAsync(access, c.MessageId, ct) ?? throw AppException.NotFound("message_not_found");
        if (m.From is { } f)
        {
            await store.TrustImageSenderAsync(access, f.Address, ct);
        }

        return Unit.Value;
    }
}

public sealed record OriginalDto(string Headers, string? AuthResults, long Size, string RawUrl);

/// <summary>A picture inside a message, for the text that quotes it in the compose window (BUG-668).</summary>
public sealed record GetPictureQuery(Guid? MailboxId, Guid MessageId, string Part) : IRequest<(string ContentType, Stream Content)>;

public sealed class GetPictureHandler(MailboxOpener opener, PgMailStore store) : IRequestHandler<GetPictureQuery, (string ContentType, Stream Content)>
{
    public async Task<(string ContentType, Stream Content)> Handle(GetPictureQuery q, CancellationToken ct)
    {
        var access = await opener.OpenAsync(q.MailboxId, ct);
        var part = await store.OpenPartAsync(access, q.MessageId, q.Part, ct) ?? throw AppException.NotFound("attachment_not_found");
        var type = part.Info.ContentType.ToLowerInvariant();
        if (part.Info.VirusStatus == VirusStatus.Infected || type is not ("image/png" or "image/jpeg" or "image/gif" or "image/webp"))
        {
            await part.Content.DisposeAsync();
            throw AppException.NotFound("attachment_not_found");
        }

        return (type, part.Content);
    }
}

public sealed record GetOriginalQuery(Guid? MailboxId, Guid MessageId) : IRequest<OriginalDto>;

public sealed class GetOriginalHandler(MailboxOpener opener, PgMailStore store, SignedUrls signer, BmSettings settings) : IRequestHandler<GetOriginalQuery, OriginalDto>
{
    public const int MaxShownBytes = 512 * 1024;

    /// <summary>
    /// UTF-8, otherwise Latin-1. The cut at <see cref="MaxShownBytes"/> may fall inside a character: that one is left out, it does not
    /// make the rest something else than UTF-8 (every accented letter of a long message was shown as two wrong ones, BUG-755).
    /// </summary>
    public static string Text(ReadOnlySpan<byte> shown, bool cut)
    {
        for (var n = 1; cut && n <= Math.Min(3, shown.Length); n++)
        {
            if (System.Text.Rune.DecodeFromUtf8(shown[^n..], out _, out _) == System.Buffers.OperationStatus.NeedMoreData)
            {
                shown = System.Text.Unicode.Utf8.IsValid(shown[..^n]) ? shown[..^n] : shown;
                break;
            }
        }

        return System.Text.Unicode.Utf8.IsValid(shown) ? System.Text.Encoding.UTF8.GetString(shown) : System.Text.Encoding.Latin1.GetString(shown);
    }

    public async Task<OriginalDto> Handle(GetOriginalQuery q, CancellationToken ct)
    {
        var access = await opener.OpenAsync(q.MailboxId, ct);
        var m = await store.GetMessageAsync(access, q.MessageId, ct) ?? throw AppException.NotFound("message_not_found");
        // Only what is shown is read (BUG-274): the whole of a 50 MB message was read for its first 512 KB.
        using var raw = new MemoryStream();
        await store.CopyRawAsync(access, q.MessageId, raw, MaxShownBytes, ct);
        var bytes = raw.ToArray();
        var shown = bytes.AsSpan(0, Math.Min(bytes.Length, MaxShownBytes));
        var text = Text(shown, cut: m.Size > shown.Length);
        var url = settings.WebUrl + "/api/v1/mail/p/" + signer.Sign(SignedUrls.Grant(SignedKind.Raw, access.TenantId, access.ActorUserId, access.MailboxId, m.Id, download: true));
        return new OriginalDto(text, m.AuthResults, m.Size, url);
    }
}
