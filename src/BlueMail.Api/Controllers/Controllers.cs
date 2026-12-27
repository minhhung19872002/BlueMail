using BlueMail.Api.Auth;
using BlueMail.Application.Common;
using BlueMail.Application.Features.Admin.Tenants;
using BlueMail.Application.Features.Admin.Users;
using BlueMail.Application.Features.Mail;
using BlueMail.Application.Features.Me;
using BlueMail.Application.Web;
using BlueMail.Domain.Identity;
using BlueMail.Domain.Tenants;
using MediatR;
using Microsoft.AspNetCore.Mvc;

namespace BlueMail.Api.Controllers;

// Controllers only translate HTTP <-> MediatR; no business logic here (PROMPT 12).

[ApiController]
[Route("api/v1/me")]
public sealed class MeController(ISender mediator) : ControllerBase
{
    [HttpGet]
    [SelfGuarded("Returns the caller's own profile only.")]
    public async Task<ApiResponse<MeDto>> Get(CancellationToken ct) => ApiResponses.Ok(await mediator.Send(new GetMeQuery(), ct));

    /// <summary>Offline mail (D32): whether the organisation allows it, and this session's key for the browser's copy.</summary>
    [HttpGet("offline")]
    [SelfGuarded("The caller's own session key only.")]
    public async Task<ApiResponse<BlueMail.Application.Features.Mail.OfflineAccessDto>> Offline(CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Mail.GetOfflineAccessQuery(), ct));

    /// <summary>Feedback to the organisation's administrators (P-MAIL-17, BlueAdmin contract 11.1); 403 feedback_disabled when the policy is off.</summary>
    [HttpPost("feedback")]
    [SelfGuarded("Sends the caller's own feedback to their own organisation.")]
    public async Task<ApiResponse<BlueMail.Application.Features.Me.SendFeedbackResult>> Feedback([FromBody] BlueMail.Application.Features.Me.SendFeedbackCommand body,
        CancellationToken ct) => ApiResponses.Ok(await mediator.Send(body, ct));

    /// <summary>Whether to ask "would you recommend BlueMail?" now (P-MAIL-28). A yes is given once in 90 days.</summary>
    [HttpPost("survey/ask")]
    [SelfGuarded("About the caller only.")]
    public async Task<ApiResponse<BlueMail.Application.Features.Me.SurveyAskDto>> AskSurvey(CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Me.AskSurveyCommand(), ct));

    [HttpPost("survey")]
    [SelfGuarded("The caller's own answer, kept without their name.")]
    public async Task<ApiResponse<Unit>> AnswerSurvey([FromBody] BlueMail.Application.Features.Me.AnswerSurveyCommand body, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(body, ct));

    /// <summary>The organisation's logo (branding <c>logoUrl</c>), fetched through SafeHttpFetcher: the page may load images only from itself.</summary>
    [HttpGet("brand-logo")]
    [SelfGuarded("The logo of the caller's own organisation only.")]
    public async Task<IActionResult> BrandLogo(CancellationToken ct)
    {
        var logo = await mediator.Send(new BlueMail.Application.Features.Me.GetBrandLogoQuery(), ct);
        Response.Headers.CacheControl = "private, max-age=3600";
        return File(logo.Content, logo.ContentType);
    }

    /// <summary>The organisation's custom app tiles (P-MAIL-18, BlueAdmin contract 2.5); empty when BlueAdmin has none or cannot be reached.</summary>
    [HttpGet("launcher-tiles")]
    [SelfGuarded("The tiles of the caller's own organisation, read with the caller's own exchanged token.")]
    public async Task<ApiResponse<BlueMail.Application.Features.Me.LauncherTilesDto>> LauncherTiles(CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Me.GetLauncherTilesQuery(BearerToken()), ct));

    /// <summary>A tile's icon fetched through SafeHttpFetcher: the page may load images only from itself.</summary>
    [HttpGet("launcher-tiles/{id}/icon")]
    [SelfGuarded("An icon of a tile of the caller's own organisation only.")]
    public async Task<IActionResult> LauncherTileIcon(string id, CancellationToken ct)
    {
        var icon = await mediator.Send(new BlueMail.Application.Features.Me.GetLauncherTileIconQuery(id, BearerToken()), ct);
        Response.Headers.CacheControl = "private, max-age=3600";
        return File(icon.Content, icon.ContentType);
    }

    /// <summary>The organisation's messages for the caller (P-MAIL-25, BlueAdmin contract 2.6); empty when there are none or BlueAdmin is away.</summary>
    [HttpGet("org-messages")]
    [SelfGuarded("The caller's own messages, read with the caller's own exchanged token.")]
    public async Task<ApiResponse<BlueMail.Application.Features.Me.OrgMessagesDto>> OrgMessages([FromQuery] string? locale, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Me.GetOrgMessagesQuery(locale ?? "en", BearerToken()), ct));

    public sealed record OrgMessageEventBody(string? Event);

    /// <summary>What the caller did with a message; answered the same whether BlueAdmin took it or not.</summary>
    [HttpPost("org-messages/{id}/events")]
    [SelfGuarded("Reports the caller's own reading, with the caller's own exchanged token.")]
    public async Task<ApiResponse<bool>> OrgMessageEvent(string id, [FromBody] OrgMessageEventBody body, CancellationToken ct)
    {
        await mediator.Send(new BlueMail.Application.Features.Me.ReportOrgMessageCommand(id, body.Event ?? "", BearerToken()), ct);
        return ApiResponses.Ok(true);
    }

    /// <summary>The person's BlueID access token (the web's BFF puts it on every API call); never logged.</summary>
    private string BearerToken() =>
        Request.Headers.Authorization.ToString() is { } h && h.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? h[7..].Trim() : "";

    [HttpGet("settings")]
    [SelfGuarded("The caller's own settings only.")]
    public async Task<ApiResponse<BlueMail.Application.Features.Me.MailSettings>> Settings(CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Me.GetSettingsQuery(), ct));

    [HttpPut("settings")]
    [SelfGuarded("The caller's own settings only.")]
    public async Task<ApiResponse<BlueMail.Application.Features.Me.MailSettings>> SaveSettings([FromBody] BlueMail.Application.Features.Me.MailSettings body,
        CancellationToken ct) => ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Me.SaveSettingsCommand(body), ct));

    [HttpPatch("settings")]
    [SelfGuarded("The caller's own settings only.")]
    public async Task<ApiResponse<BlueMail.Application.Features.Me.MailSettings>> ChangeSettings([FromBody] System.Text.Json.JsonElement body, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Me.ChangeSettingsCommand(body), ct));

    [HttpPut("profile")]
    [SelfGuarded("The caller's own profile only.")]
    public async Task<ApiResponse<bool>> SaveProfile([FromBody] BlueMail.Application.Features.Me.SaveProfileCommand body, CancellationToken ct)
    {
        await mediator.Send(body, ct);
        return ApiResponses.Ok(true);
    }
}

public sealed record OfficeViewBody(string? Part);

public sealed record SaveToDriveBody(IReadOnlyList<string>? Parts);

[ApiController]
[Route("api/v1/mail")]
public sealed class MailController(ISender mediator) : ControllerBase
{
    private const string Guarded = "Mailbox access is checked by IMailStore.OpenAsync (own mailbox or granted shared mailbox).";

    /// <summary>Outlook "Storage": space per folder and the largest messages.</summary>
    [HttpGet("storage")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<BlueMail.Application.Features.Mail.StorageDto>> Storage([FromQuery] Guid? mailboxId, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Mail.GetStorageQuery(mailboxId), ct));

    [HttpGet("labels")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<LabelsDto>> Labels([FromQuery] Guid? mailboxId, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new GetLabelsQuery(mailboxId), ct));

    public sealed record LabelBody(string Name, Guid? ParentId, string? ColorBg, string? ColorText, string? ShowInList = null, bool? ShowInMessageList = null);

    [HttpPost("labels")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<Guid>> CreateLabel([FromQuery] Guid? mailboxId, [FromBody] LabelBody body, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new SaveLabelCommand(mailboxId, null, body.Name, body.ParentId, body.ColorBg, body.ColorText), ct));

    [HttpPut("labels/{id:guid}")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<Guid>> UpdateLabel(Guid id, [FromQuery] Guid? mailboxId, [FromBody] LabelBody body, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new SaveLabelCommand(mailboxId, id, body.Name, null, body.ColorBg, body.ColorText, body.ShowInList, body.ShowInMessageList), ct));

    [HttpDelete("labels/{id:guid}")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<bool>> DeleteLabel(Guid id, [FromQuery] Guid? mailboxId, CancellationToken ct)
    {
        await mediator.Send(new DeleteLabelCommand(mailboxId, id), ct);
        return ApiResponses.Ok(true);
    }

    [HttpGet("conversations")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<BlueMail.MailStore.ConversationPage>> Conversations([FromQuery] Guid? mailboxId, [FromQuery] Guid? labelId, [FromQuery] string? view,
        [FromQuery] bool unreadOnly = false, [FromQuery] bool threads = true, [FromQuery] string? cursor = null, [FromQuery] int limit = 50, [FromQuery] string? q = null,
        [FromQuery] string sort = "date", [FromQuery] bool asc = false, CancellationToken ct = default) =>
        ApiResponses.Ok(await mediator.Send(new ListConversationsQuery(mailboxId, labelId, view, unreadOnly, threads, cursor, limit, q, sort, asc), ct));

    [HttpGet("threads/{id:guid}")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<ThreadDto>> Thread(Guid id, [FromQuery] Guid? mailboxId, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new GetThreadQuery(mailboxId, id), ct));

    [HttpGet("messages/{id:guid}/body")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<MessageBodyDto>> Body(Guid id, [FromQuery] Guid? mailboxId, [FromQuery] bool showImages = false, [FromQuery] bool showHtml = false,
        CancellationToken ct = default) =>
        ApiResponses.Ok(await mediator.Send(new GetMessageBodyQuery(mailboxId, id, showImages, showHtml), ct));

    /// <summary>A picture inside a message, shown in the text that quotes it (bearer token: fetched by the app).</summary>
    [HttpGet("messages/{id:guid}/picture")]
    [SelfGuarded(Guarded)]
    public async Task<IActionResult> Picture(Guid id, [FromQuery] Guid? mailboxId, [FromQuery] string? part, CancellationToken ct)
    {
        var (type, content) = await mediator.Send(new GetPictureQuery(mailboxId, id, part ?? ""), ct);
        Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        return File(content, type);
    }

    [HttpGet("messages/{id:guid}/original")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<OriginalDto>> Original(Guid id, [FromQuery] Guid? mailboxId, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new GetOriginalQuery(mailboxId, id), ct));

    /// <summary>Opens an Office attachment in BlueOffice (read-only WOPI, docs/16): the URL and token the reading pane posts.</summary>
    [HttpPost("messages/{id:guid}/office-view")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<OfficeViewDto>> OfficeView(Guid id, [FromQuery] Guid? mailboxId, [FromBody] OfficeViewBody b, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new StartOfficeViewCommand(mailboxId, id, b.Part ?? ""), ct));

    /// <summary>Saves attachments to the person's BlueDrive (docs/16 D1) with a token BlueID exchanges for theirs.</summary>
    [HttpPost("messages/{id:guid}/save-to-drive")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<SaveToDriveDto>> SaveToDrive(Guid id, [FromQuery] Guid? mailboxId, [FromBody] SaveToDriveBody b, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new SaveToDriveCommand(mailboxId, id, b.Parts ?? [], BearerToken()), ct));

    /// <summary>The person's BlueID access token (the web's BFF puts it on every API call); never logged.</summary>
    private string BearerToken() =>
        Request.Headers.Authorization.ToString() is { } h && h.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? h[7..].Trim() : "";

    [HttpGet("snoozed")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<IReadOnlyList<BlueMail.Application.Features.Mail.SnoozedDto>>> Snoozed([FromQuery] Guid? mailboxId, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Mail.ListSnoozedQuery(mailboxId), ct));

    [HttpPost("messages/{id:guid}/unsubscribe")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<BlueMail.Application.Features.Mail.UnsubscribeResult>> Unsubscribe(Guid id, [FromQuery] Guid? mailboxId, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Mail.UnsubscribeCommand(id, mailboxId), ct));

    [HttpPost("messages/{id:guid}/recall")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<BlueMail.Application.Features.Mail.RecallResult>> Recall(Guid id, [FromQuery] Guid? mailboxId, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Mail.RecallMessageCommand(mailboxId, id), ct));

    [HttpPost("messages/{id:guid}/trust-images")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<bool>> TrustImages(Guid id, [FromQuery] Guid? mailboxId, CancellationToken ct)
    {
        await mediator.Send(new TrustImageSenderCommand(mailboxId, id), ct);
        return ApiResponses.Ok(true);
    }

    public sealed record ActionBody(string Action, IReadOnlyList<Guid>? ThreadIds, IReadOnlyList<Guid>? MessageIds, Guid? LabelId, Guid? FromLabelId,
        DateTimeOffset? SnoozeUntil = null);

    [HttpPost("actions")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<BlueMail.MailStore.ChangeResult>> Action([FromQuery] Guid? mailboxId, [FromBody] ActionBody body, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new MailActionCommand(mailboxId, body.Action, body.ThreadIds ?? [], body.MessageIds ?? [], body.LabelId, body.FromLabelId,
            body.SnoozeUntil), ct));

    public sealed record BulkJobBody(string Action, Guid? LabelId, Guid? FromLabelId, DateTimeOffset? SnoozeUntil, Guid? ScopeLabelId, string? Query, bool MessagesOnly = false);

    public sealed record InviteResponseBody(string Response, bool SendReply = true, DateTimeOffset? ProposedStart = null, DateTimeOffset? ProposedEnd = null, string? Comment = null, DateOnly? OccurrenceDate = null);

    /// <summary>An action on every conversation of a list or search, run in the background (PROMPT 8.3).</summary>
    [HttpPost("bulk-jobs")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<BlueMail.Application.Features.Mail.BulkJobDto>> StartBulkJob([FromQuery] Guid? mailboxId, [FromBody] BulkJobBody body, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Mail.StartBulkJobCommand(mailboxId, body.Action, body.LabelId, body.FromLabelId, body.SnoozeUntil,
            body.ScopeLabelId, body.Query, body.MessagesOnly), ct));

    [HttpGet("bulk-jobs/{id:guid}")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<BlueMail.Application.Features.Mail.BulkJobDto>> BulkJob(Guid id, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Mail.GetBulkJobQuery(id), ct));

    /// <summary>Clean Up Conversation: messages quoted in full by a later one (the web moves them to Trash).</summary>
    [HttpGet("threads/{id:guid}/redundant")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<IReadOnlyList<Guid>>> Redundant(Guid id, [FromQuery] Guid? mailboxId, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new FindRedundantQuery(mailboxId, id), ct));

    /// <summary>The mailboxes the user can open: their own and granted shared ones (pass the id as mailboxId to the mail endpoints).</summary>
    [HttpGet("mailboxes")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<IReadOnlyList<MyMailboxDto>>> Mailboxes(CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new ListMyMailboxesQuery(), ct));

    /// <summary>The meeting invitation in a message (iMIP card, PROMPT 6.3); null data when it carries none.</summary>
    [HttpGet("messages/{id:guid}/invite")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<BlueMail.Application.Features.Calendar.InviteDto?>> Invite(Guid id, [FromQuery] Guid? mailboxId, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Calendar.GetInviteQuery(mailboxId, id), ct));

    /// <summary>Yes / Maybe / No to an invitation: recorded, and the iTIP REPLY goes to the organizer unless sendReply is false.</summary>
    [HttpPost("messages/{id:guid}/invite/respond")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<BlueMail.Application.Features.Calendar.InviteDto>> RespondInvite(Guid id, [FromQuery] Guid? mailboxId, [FromBody] InviteResponseBody body,
        CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Calendar.RespondInviteCommand(mailboxId, id, body.Response, body.SendReply,
            body.ProposedStart, body.ProposedEnd, body.Comment, body.OccurrenceDate), ct));

    /// <summary>Outlook "Preview links in email": title, description and site of a public page (null when it has none).</summary>
    [HttpGet("link-preview")]
    [SelfGuarded("reads public pages only (SafeHttpFetcher); no mailbox data")]
    public async Task<ApiResponse<BlueMail.Application.Features.Mail.LinkPreviewDto?>> LinkPreview([FromQuery] string url, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Mail.LinkPreviewQuery(url), ct));

    /// <summary>Outlook "Accept proposal": the organizer moves the meeting to the time a guest proposed (COUNTER) and sends the update.</summary>
    [HttpPost("messages/{id:guid}/invite/accept-proposal")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<BlueMail.Application.Features.Calendar.InviteDto>> AcceptProposal(Guid id, [FromQuery] Guid? mailboxId, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Calendar.AcceptProposalCommand(mailboxId, id), ct));

    /// <summary>Outlook "Decline" on a proposal: the meeting stays and the guest gets a DECLINECOUNTER (RFC 5546 3.2.8), with an optional note.</summary>
    [HttpPost("messages/{id:guid}/invite/decline-proposal")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<BlueMail.Application.Features.Calendar.InviteDto>> DeclineProposal(Guid id, [FromQuery] Guid? mailboxId,
        [FromBody] DeclineProposalBody? body, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Calendar.DeclineProposalCommand(mailboxId, id, body?.Comment), ct));

    public sealed record DeclineProposalBody(string? Comment);

    public sealed record ReadReceiptBody(bool Send, bool Automatic = false);

    /// <summary>Send or decline the read receipt a message asks for (RFC 8098 MDN; $MDNSent marks it answered).</summary>
    [HttpPost("messages/{id:guid}/read-receipt")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<BlueMail.Application.Features.Mail.ReadReceiptResult>> ReadReceipt(Guid id, [FromQuery] Guid? mailboxId, [FromBody] ReadReceiptBody body,
        CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Mail.AnswerReadReceiptCommand(mailboxId, id, body.Send, body.Automatic), ct));

    /// <summary>Offline mail (D32): a page of the last days' conversations with their bodies, for the browser's encrypted copy.</summary>
    [HttpGet("offline/package")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<BlueMail.Application.Features.Mail.OfflinePackageDto>> OfflinePackage([FromQuery] Guid? mailboxId, [FromQuery] int days = 30,
        [FromQuery] string? cursor = null, [FromQuery] Guid[]? threadIds = null, CancellationToken ct = default) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Mail.GetOfflinePackageQuery(mailboxId, days, cursor,
            ThreadIds: threadIds is { Length: > 0 } ? threadIds : null), ct));

    [HttpGet("changes")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<BlueMail.MailStore.MailChanges>> Changes([FromQuery] Guid? mailboxId, [FromQuery] long sinceModseq, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new GetChangesQuery(mailboxId, sinceModseq), ct));
}

[ApiController]
[Route("api/v1/admin/spam")]
public sealed class AdminSpamController(ISender mediator) : ControllerBase
{
    [HttpGet("settings")]
    [RequirePermission(Permissions.AdminSpamEdit)]
    public async Task<ApiResponse<BlueMail.Application.Features.Antispam.SpamSettingsDto>> Settings(CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Antispam.GetSpamSettingsQuery(), ct));

    [HttpPut("settings")]
    [RequirePermission(Permissions.AdminSpamEdit)]
    public async Task<ApiResponse<bool>> SaveSettings([FromBody] BlueMail.Application.Features.Antispam.SaveSpamSettingsCommand body, CancellationToken ct)
    {
        await mediator.Send(body, ct);
        return ApiResponses.Ok(true);
    }

    public sealed record ToggleBody(bool Enabled);

    [HttpPut("lists/{id:int}")]
    [RequirePermission(Permissions.AdminSpamEdit)]
    public async Task<ApiResponse<bool>> ToggleList(int id, [FromBody] ToggleBody body, CancellationToken ct)
    {
        await mediator.Send(new BlueMail.Application.Features.Antispam.ToggleDnsblCommand(id, body.Enabled), ct);
        return ApiResponses.Ok(true);
    }
}

[ApiController]
[Route("api/v1/admin/quarantine")]
public sealed class AdminQuarantineController(ISender mediator) : ControllerBase
{
    [HttpGet]
    [RequirePermission(Permissions.AdminQuarantineView)]
    public async Task<ApiResponse<Paged<BlueMail.Application.Features.Antispam.QuarantineItemDto>>> List([FromQuery] string? status, [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50, CancellationToken ct = default) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Antispam.ListQuarantineQuery(status, page, pageSize), ct));

    [HttpPost("{id:guid}/release")]
    [RequirePermission(Permissions.AdminQuarantineEdit)]
    public async Task<ApiResponse<bool>> Release(Guid id, CancellationToken ct)
    {
        await mediator.Send(new BlueMail.Application.Features.Antispam.DecideQuarantineCommand(id, true), ct);
        return ApiResponses.Ok(true);
    }

    [HttpDelete("{id:guid}")]
    [RequirePermission(Permissions.AdminQuarantineEdit)]
    public async Task<ApiResponse<bool>> Delete(Guid id, CancellationToken ct)
    {
        await mediator.Send(new BlueMail.Application.Features.Antispam.DecideQuarantineCommand(id, false), ct);
        return ApiResponses.Ok(true);
    }
}

/// <summary>
/// Content fetched by the browser without the bearer token (images in the sandboxed iframe, downloads).
/// The signed token is the credential; access to the mailbox is re-checked when serving.
/// </summary>
[ApiController]
[Route("api/v1/mail")]
public sealed class MailContentController(SignedContent content) : ControllerBase
{
    [HttpGet("p/{token}")]
    [Microsoft.AspNetCore.Authorization.AllowAnonymous]
    public Task<IActionResult> Part(string token, CancellationToken ct) => Serve(token, BlueMail.Infrastructure.Security.SignedKind.Part, ct);

    [HttpGet("img/{token}")]
    [Microsoft.AspNetCore.Authorization.AllowAnonymous]
    public Task<IActionResult> Image(string token, CancellationToken ct) => Serve(token, BlueMail.Infrastructure.Security.SignedKind.Image, ct);

    private async Task<IActionResult> Serve(string token, BlueMail.Infrastructure.Security.SignedKind kind, CancellationToken ct)
    {
        var c = await content.ServeAsync(token, kind, ct);
        // Our origin serves untrusted bytes: never sniff, never run anything, keep private.
        Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox; style-src 'unsafe-inline'";
        // Mail content is never kept by the browser: a cached copy would outlive the sign-in (BUG-218). Proxied outside images are public.
        Response.Headers.CacheControl = kind == BlueMail.Infrastructure.Security.SignedKind.Image ? "private, max-age=3600" : "no-store";
        var cd = new Microsoft.Net.Http.Headers.ContentDispositionHeaderValue(c.Download ? "attachment" : "inline");
        if (c.FileName is not null)
        {
            cd.FileNameStar = c.FileName;
            cd.FileName = new string(c.FileName.Select(ch => ch < 128 && ch >= 32 && ch != '"' ? ch : '_').ToArray());
        }

        Response.Headers.ContentDisposition = cd.ToString();
        return File(c.Content, c.ContentType);
    }
}

[ApiController]
[Route("api/v1/admin/users")]
public sealed class AdminUsersController(ISender mediator) : ControllerBase
{
    [HttpGet]
    [RequirePermission(Permissions.AdminUsersView)]
    public async Task<ApiResponse<Paged<UserDto>>> List([FromQuery] string? search, [FromQuery] int page = 1, [FromQuery] int pageSize = 50,
        CancellationToken ct = default) =>
        ApiResponses.Ok(await mediator.Send(new ListUsersQuery(search, page, pageSize), ct));

    [HttpGet("by-sub/{sub}")]
    [RequirePermission(Permissions.AdminUsersView)]
    public async Task<ApiResponse<Guid>> BySub(string sub, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Admin.Users.FindUserBySubQuery(sub), ct));
}

[ApiController]
[Route("api/v1/admin/tenants")]
public sealed class AdminTenantsController(ISender mediator) : ControllerBase
{
    [HttpGet]
    [RequirePermission(Permissions.PlatformTenantsView)]
    public async Task<ApiResponse<Paged<TenantDto>>> List([FromQuery] int page = 1, [FromQuery] int pageSize = 50, CancellationToken ct = default) =>
        ApiResponses.Ok(await mediator.Send(new ListTenantsQuery(page, pageSize), ct));

    public sealed record StatusBody(TenantStatus Status);

    [HttpPut("{id:guid}/status")]
    [RequirePermission(Permissions.PlatformTenantsEdit)]
    public async Task<ApiResponse<bool>> SetStatus(Guid id, [FromBody] StatusBody body, CancellationToken ct)
    {
        await mediator.Send(new SetTenantStatusCommand(id, body.Status), ct);
        return ApiResponses.Ok(true);
    }
}

/// <summary>The user's calendar (Outlook-like calendar): events in a window, create/update/delete, invitations by iMIP.</summary>
[ApiController]
[Route("api/v1/calendar")]
public sealed class CalendarController(ISender mediator) : ControllerBase
{
    private const string Guarded = "own calendar of the signed-in user";

    public sealed record EventBody(string Summary, string? Location, string? Description, DateTimeOffset Start, DateTimeOffset End, bool AllDay,
        string? TimeZone, string? RecurrenceRule, IReadOnlyList<BlueMail.Application.Features.Calendar.AttendeeInput>? Attendees, int? ReminderMinutes,
        string? Color, string? ShowAs = null, bool Private = false, bool UpdateOnlyChanged = false);

    /// <summary>Outlook "Add a global calendar" (Vietnamese lunar): the lunar date of each day in [from, to].</summary>
    [HttpGet("lunar")]
    [SelfGuarded("computed dates only, no user data")]
    public async Task<ApiResponse<IReadOnlyList<BlueMail.Application.Features.Calendar.LunarDateDto>>> Lunar([FromQuery] DateOnly from, [FromQuery] DateOnly to,
        CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Calendar.LunarDatesQuery(from, to), ct));

    [HttpGet("events")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<IReadOnlyList<BlueMail.Application.Features.Calendar.EventOccurrenceDto>>> Events([FromQuery] DateTimeOffset from,
        [FromQuery] DateTimeOffset to, [FromQuery] Guid? owner, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Calendar.ListEventsQuery(from, to, owner), ct));

    /// <summary>The published-calendar link (Outlook "Publish Online"): whether one exists and its detail.</summary>
    [HttpGet("feed")]
    [SelfGuarded("own calendar link of the signed-in user")]
    public async Task<ApiResponse<BlueMail.Application.Features.Calendar.CalendarFeedDto>> Feed(CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Calendar.GetCalendarFeedQuery(), ct));

    /// <summary>{ detail: BUSY | FULL | null }: makes a new secret link (the old one stops working), or removes it.</summary>
    [HttpPut("feed")]
    [SelfGuarded("own calendar link of the signed-in user")]
    public async Task<ApiResponse<BlueMail.Application.Features.Calendar.CalendarFeedDto>> Publish([FromBody] BlueMail.Application.Features.Calendar.PublishCalendarCommand body,
        CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(body, ct));

    /// <summary>"E-mail Calendar": my events of a range as an ICS file to attach to a message.</summary>
    [HttpGet("export.ics")]
    [SelfGuarded("own calendar of the signed-in user")]
    public async Task<IActionResult> ExportIcs([FromQuery] DateTimeOffset from, [FromQuery] DateTimeOffset to, [FromQuery] string detail = "BUSY", CancellationToken ct = default)
    {
        var ics = await mediator.Send(new BlueMail.Application.Features.Calendar.ExportCalendarQuery(from, to, detail), ct);
        return File(System.Text.Encoding.UTF8.GetBytes(ics), "text/calendar; charset=utf-8", "calendar.ics");
    }

    /// <summary>The published calendar as ICS for other calendar apps; the secret in the link is the credential.</summary>
    [HttpGet("feed/{token}.ics")]
    [Microsoft.AspNetCore.Authorization.AllowAnonymous]
    public async Task<IActionResult> FeedIcs(string token, CancellationToken ct)
    {
        var ics = await mediator.Send(new BlueMail.Application.Features.Calendar.CalendarFeedIcsQuery(token), ct);
        if (ics is null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "private, max-age=300";
        Response.Headers["X-Robots-Tag"] = "noindex";
        return Content(ics, "text/calendar; charset=utf-8");
    }

    /// <summary>Who sees my calendar, and whose calendars I may open (Outlook "Share Calendar").</summary>
    [HttpGet("shares")]
    [SelfGuarded("own calendar shares of the signed-in user")]
    public async Task<ApiResponse<BlueMail.Application.Features.Calendar.CalendarSharesDto>> Shares(CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Calendar.ListCalendarSharesQuery(), ct));

    /// <summary>{ email, permission: VIEW | EDIT | NONE } shares my calendar with a colleague, or stops sharing.</summary>
    [HttpPut("shares")]
    [SelfGuarded("own calendar shares of the signed-in user")]
    public async Task<ApiResponse<BlueMail.Application.Features.Calendar.CalendarSharesDto>> SetShare([FromBody] BlueMail.Application.Features.Calendar.SetCalendarShareCommand body,
        CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(body, ct));

    /// <summary>The organisation's meeting rooms (Room Finder); invite a room's address to book it.</summary>
    [HttpGet("rooms")]
    [SelfGuarded("the caller's own organisation's rooms: names, addresses, capacity, place")]
    public async Task<ApiResponse<IReadOnlyList<BlueMail.Application.Features.Calendar.RoomDto>>> Rooms(CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Calendar.ListRoomsQuery(), ct));

    /// <summary>Busy times of people of the organisation (no event details), for planning a meeting.</summary>
    [HttpGet("freebusy")]
    [SelfGuarded("free/busy of the caller's own organisation only; times without details")]
    public async Task<ApiResponse<IReadOnlyList<BlueMail.Application.Features.Calendar.FreeBusyDto>>> FreeBusy([FromQuery] string[] address,
        [FromQuery] DateTimeOffset from, [FromQuery] DateTimeOffset to, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Calendar.FreeBusyQuery(address, from, to), ct));

    [HttpPost("events")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<BlueMail.Application.Features.Calendar.EventOccurrenceDto>> Create([FromBody] EventBody b, [FromQuery] Guid? owner, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(ToCommand(null, b) with { Owner = owner }, ct));

    [HttpPut("events/{id:guid}")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<BlueMail.Application.Features.Calendar.EventOccurrenceDto>> Update(Guid id, [FromBody] EventBody b, [FromQuery] Guid? owner,
        [FromQuery] DateTimeOffset? occurrence, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(ToCommand(id, b) with { Owner = owner, Occurrence = occurrence }, ct));

    /// <summary>Deletes the event, or with <c>occurrence</c> only that occurrence of a series.</summary>
    public sealed record ForwardBody(IReadOnlyList<string> Addresses);

    /// <summary>Outlook "Forward" on a meeting: the organizer adds guests; a guest invites others and the organizer is told.</summary>
    [HttpPost("events/{id:guid}/forward")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<BlueMail.Application.Features.Calendar.EventOccurrenceDto>> Forward(Guid id, [FromBody] ForwardBody b, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Calendar.ForwardEventCommand(id, b.Addresses ?? []), ct));

    [HttpDelete("events/{id:guid}")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<bool>> Delete(Guid id, [FromQuery] DateTimeOffset? occurrence, [FromQuery] Guid? owner, CancellationToken ct,
        [FromQuery] bool decline = false) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Calendar.DeleteEventCommand(id, occurrence, owner, decline), ct));

    private static BlueMail.Application.Features.Calendar.SaveEventCommand ToCommand(Guid? id, EventBody b) =>
        new(id, b.Summary ?? "", b.Location, b.Description, b.Start, b.End, b.AllDay, b.TimeZone, b.RecurrenceRule, b.Attendees, b.ReminderMinutes, b.Color, null, b.ShowAs, b.Private, b.UpdateOnlyChanged);
}

/// <summary>The user's to-dos (Outlook To Do): smart lists, create from scratch or from a message, complete, delete.</summary>
[ApiController]
[Route("api/v1/tasks")]
public sealed class TasksController(ISender mediator) : ControllerBase
{
    private const string Guarded = "own tasks of the signed-in user";

    public sealed record TaskBody(string? Title, string? Notes, DateOnly? DueDate, bool Important, bool Completed, Guid? MessageId, string? Category = null,
        DateTimeOffset? ReminderAt = null, string? Recurrence = null, IReadOnlyList<BlueMail.Application.Features.Calendar.TaskStep>? Steps = null,
        DateOnly? StartDate = null, string? Status = null, int PercentComplete = 0);

    [HttpGet]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<IReadOnlyList<BlueMail.Application.Features.Calendar.TaskDto>>> List([FromQuery] string view = "my", CancellationToken ct = default) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Calendar.ListTasksQuery(view), ct));

    [HttpPost]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<BlueMail.Application.Features.Calendar.TaskDto>> Create([FromBody] TaskBody b, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Calendar.SaveTaskCommand(null, b.Title, b.Notes, b.DueDate, b.Important, b.Completed, b.MessageId, b.Category, b.ReminderAt, b.Recurrence, b.Steps, b.StartDate, b.Status, b.PercentComplete), ct));

    [HttpPut("{id:guid}")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<BlueMail.Application.Features.Calendar.TaskDto>> Update(Guid id, [FromBody] TaskBody b, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Calendar.SaveTaskCommand(id, b.Title, b.Notes, b.DueDate, b.Important, b.Completed, null, b.Category, b.ReminderAt, b.Recurrence, b.Steps, b.StartDate, b.Status, b.PercentComplete), ct));

    [HttpPatch("{id:guid}")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<BlueMail.Application.Features.Calendar.TaskDto>> Change(Guid id, [FromBody] System.Text.Json.JsonElement body, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Calendar.ChangeTaskCommand(id, body), ct));

    [HttpDelete("{id:guid}")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<bool>> Delete(Guid id, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Calendar.DeleteTaskCommand(id), ct));

    public sealed record AssignBody(string Email);

    [HttpPost("{id:guid}/assign")]
    [SelfGuarded(Guarded)]
    public async Task<ApiResponse<BlueMail.Application.Features.Calendar.TaskDto>> Assign(Guid id, [FromBody] AssignBody b, CancellationToken ct) =>
        ApiResponses.Ok(await mediator.Send(new BlueMail.Application.Features.Calendar.AssignTaskCommand(id, b.Email ?? ""), ct));
}

