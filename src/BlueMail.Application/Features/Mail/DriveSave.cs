using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using BlueID.AspNetCore;
using BlueMail.Application.Common;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Configuration;
using BlueMail.MailStore;
using MediatR;
using Microsoft.Extensions.Logging;

namespace BlueMail.Application.Features.Mail;

// "Save to OneDrive" for attachments (docs/16 R-MAIL-D1, BlueDrive's answer 3.1): BlueMail trades the person's token for one of BlueDrive
// (BlueID Token Exchange, scope drive.write), asks for the "Email attachments" folder on every save (the person may have renamed or
// deleted it) and uploads each file into it; BlueDrive renames on a clash ("Name (1).ext").

public sealed record SaveToDriveCommand(Guid? MailboxId, Guid MessageId, IReadOnlyList<string> Parts, string UserAccessToken) : IRequest<SaveToDriveDto>;

public sealed record SavedToDriveDto(string Part, string FileId, string Name);

public sealed record SaveToDriveDto(string FolderUrl, IReadOnlyList<SavedToDriveDto> Files);

/// <summary>BlueDrive's HTTP API for BlueMail; <see cref="Handler"/> replaces the network in tests (like <c>CloudHttp.Handler</c>).</summary>
public sealed class DriveClient : IDisposable
{
    public const string Scope = "drive.write";
    public const int MaxParts = 50;

    /// <summary>BlueDrive's limit for a one-shot upload (its answer 3.1): bigger files would need tus, which attachments never need.</summary>
    public const long MaxUploadBytes = 512L * 1024 * 1024;

    public static HttpMessageHandler? Handler { get; set; }

    private readonly HttpClient shared = new() { Timeout = TimeSpan.FromMinutes(5) };

    public void Dispose() => shared.Dispose();

    /// <summary>The test handler is read on every call (this client is a singleton built before a test sets it).</summary>
    private Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct) =>
        Handler is { } h ? new HttpClient(h, disposeHandler: false).SendAsync(req, ct) : shared.SendAsync(req, ct);

    public async Task<(string Id, string WebUrl)> AttachmentsFolderAsync(string api, string token, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, api + "/me/special-folders/email-attachments");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var res = await SendAsync(req, ct);
        var doc = await ReadAsync(res, ct);
        return (doc.GetProperty("id").ToString(), doc.GetProperty("webUrl").GetString() ?? "");
    }

    public async Task<(string FileId, string Name)> UploadAsync(string api, string token, string folderId, string name, string contentType, byte[] content,
        CancellationToken ct)
    {
        var url = $"{api}/folders/{Uri.EscapeDataString(folderId)}/content?name={Uri.EscapeDataString(name)}&conflict=rename";
        using var req = new HttpRequestMessage(HttpMethod.Put, url) { Content = new ByteArrayContent(content) };
        req.Content.Headers.ContentType = MediaTypeHeaderValue.TryParse(contentType, out var ctype) ? ctype : new MediaTypeHeaderValue("application/octet-stream");
        req.Content.Headers.ContentLength = content.LongLength;
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var res = await SendAsync(req, ct);
        var doc = await ReadAsync(res, ct);
        return (doc.GetProperty("fileId").ToString(), doc.GetProperty("name").GetString() ?? name);
    }

    /// <summary>BlueDrive's refusals carry a <c>code</c> (its answer 3.1); BlueMail reads that, never the HTTP status alone.</summary>
    private static async Task<JsonElement> ReadAsync(HttpResponseMessage res, CancellationToken ct)
    {
        var text = await res.Content.ReadAsStringAsync(ct);
        if (res.IsSuccessStatusCode)
        {
            using var ok = JsonDocument.Parse(text);
            return ok.RootElement.Clone();
        }

        string? code = null;
        try
        {
            using var problem = JsonDocument.Parse(text);
            code = problem.RootElement.TryGetProperty("code", out var c) ? c.GetString() : null;
        }
        catch (JsonException)
        {
            // Not BlueDrive's problem document (a proxy page): treated as Drive being unavailable.
        }

        throw code switch
        {
            "quota_exceeded" => AppException.Conflict("drive_quota_exceeded"),
            "file_too_large" => AppException.BadRequest("drive_file_too_large"),
            "file_type_blocked" => AppException.BadRequest("drive_file_type_blocked"),
            "not_licensed" or "product_not_licensed" or "drive_not_licensed" => AppException.Forbidden("drive_not_licensed"),
            // The exchanged token lacks drive.write (the platform's rule gives fewer scopes): BlueMail is not allowed, as when BlueID refuses.
            "insufficient_scope" => AppException.Forbidden("drive_not_allowed"),
            _ => new AppException("drive_unavailable", HttpStatusCode.BadGateway),
        };
    }
}

public sealed class SaveToDriveHandler(IMailStore stores, PgMailStore store, ICurrentUser me, BmSettings settings, IBlueIdTokenExchange exchange, DriveClient drive,
    ILogger<SaveToDriveHandler> log) : IRequestHandler<SaveToDriveCommand, SaveToDriveDto>
{
    public async Task<SaveToDriveDto> Handle(SaveToDriveCommand c, CancellationToken ct)
    {
        if (settings.DriveApiUrl is not { } api || settings.DriveResource is not { } resource)
        {
            throw AppException.NotFound("drive_unavailable");
        }

        var parts = c.Parts.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.Ordinal).ToList();
        if (parts.Count is 0 or > DriveClient.MaxParts)
        {
            throw new ValidationFailedException([new FieldError("parts", "field_invalid")]);
        }

        // Read every file first: nothing reaches Drive when one of them cannot go (gone, dangerous, too big).
        var access = await stores.OpenAsync(me.TenantId, me.UserId, c.MailboxId, ct);
        var files = new List<(string Part, AttachmentInfo Info, byte[] Content)>();
        foreach (var p in parts)
        {
            var part = await store.GetPartAsync(access, c.MessageId, p, ct) ?? throw AppException.NotFound("attachment_not_found");
            if (part.Info.VirusStatus == VirusStatus.Infected)
            {
                throw AppException.Forbidden("attachment_infected");
            }

            if (part.Content.LongLength > DriveClient.MaxUploadBytes)
            {
                throw AppException.BadRequest("drive_file_too_large");
            }

            files.Add((p, part.Info, part.Content));
        }

        string token;
        try
        {
            token = (await exchange.ExchangeAsync(c.UserAccessToken, resource, DriveClient.Scope, ct)).AccessToken;
        }
        catch (BlueIdException e)
        {
            // No exchange rule BlueMail -> BlueDrive, or the person's session ended: Drive cannot be reached for them.
            log.LogWarning(e, "Token exchange for BlueDrive refused");
            throw AppException.Forbidden("drive_not_allowed");
        }

        var folder = await drive.AttachmentsFolderAsync(api, token, ct);
        var saved = new List<SavedToDriveDto>();
        foreach (var (p, info, content) in files)
        {
            var (fileId, name) = await drive.UploadAsync(api, token, folder.Id, SignedContent.SafeFileName(info.FileName ?? "attachment"),
                info.ContentType ?? "application/octet-stream", content, ct);
            saved.Add(new SavedToDriveDto(p, fileId, name));
        }

        return new SaveToDriveDto(folder.WebUrl, saved);
    }
}
