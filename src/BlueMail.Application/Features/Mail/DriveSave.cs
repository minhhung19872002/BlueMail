using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BlueID.AspNetCore;
using BlueMail.Application.Common;
using BlueMail.Application.Features.Sending;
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
    private Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct) => SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, HttpCompletionOption option, CancellationToken ct)
    {
        try
        {
            return await (Handler is { } h ? new HttpClient(h, disposeHandler: false).SendAsync(req, option, ct) : shared.SendAsync(req, option, ct));
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            // Drive down or not answering in time: the same answer as a Drive error without a code, not a server error of BlueMail's.
            throw new AppException("drive_unavailable", HttpStatusCode.BadGateway);
        }
    }

    public async Task<(string Id, string WebUrl)> AttachmentsFolderAsync(string api, string token, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, api + "/me/special-folders/email-attachments");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var res = await SendAsync(req, ct);
        var doc = await ReadAsync(res, ct);
        return (doc.GetProperty("id").ToString(), doc.GetProperty("webUrl").GetString() ?? "");
    }

    public async Task<(string FileId, string Name)> UploadAsync(string api, string token, string folderId, string name, string contentType, Stream content,
        CancellationToken ct)
    {
        var url = $"{api}/folders/{Uri.EscapeDataString(folderId)}/content?name={Uri.EscapeDataString(name)}&conflict=rename";
        using var req = new HttpRequestMessage(HttpMethod.Put, url) { Content = new StreamContent(content) };
        req.Content.Headers.ContentType = MediaTypeHeaderValue.TryParse(contentType, out var ctype) ? ctype : new MediaTypeHeaderValue("application/octet-stream");
        req.Content.Headers.ContentLength = content.Length;
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var res = await SendAsync(req, ct);
        var doc = await ReadAsync(res, ct);
        return (doc.GetProperty("fileId").ToString(), doc.GetProperty("name").GetString() ?? name);
    }

    /// <summary>A file's content (<c>GET files/{id}/content</c>: a redirect to a short-lived signed URL, followed without the token).</summary>
    /// The content goes to a temporary file (the caller disposes it): copies go up to 150 MB, the API has a few hundred (BUG-284).
    public async Task<(string ContentType, FileStream Content)> DownloadAsync(string api, string token, string fileId, long maxBytes, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{api}/files/{Uri.EscapeDataString(fileId)}/content");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var res = await SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!res.IsSuccessStatusCode)
        {
            await ReadAsync(res, ct);
        }

        if (res.Content.Headers.ContentLength > maxBytes)
        {
            throw AppException.BadRequest("drive_file_too_large");
        }

        await using var body = await res.Content.ReadAsStreamAsync(ct);
        var copy = BlueMail.MailStore.BlobStore.TempFile();
        try
        {
            var buffer = new byte[81920];
            int n;
            while ((n = await body.ReadAsync(buffer, ct)) > 0)
            {
                if (copy.Length + n > maxBytes)
                {
                    throw AppException.BadRequest("drive_file_too_large");
                }

                await copy.WriteAsync(buffer.AsMemory(0, n), ct);
            }

            copy.Position = 0;
            return (res.Content.Headers.ContentType?.MediaType ?? "application/octet-stream", copy);
        }
        catch
        {
            await copy.DisposeAsync();
            throw;
        }
    }

    /// <summary>Gives recipients access to an item without any mail from Drive (<c>POST items/{id}/grant</c>, at most 50 a call).</summary>
    public async Task<IReadOnlyList<(string Email, string Outcome, string? Reason)>> GrantAsync(string api, string token, string itemId,
        IReadOnlyList<string> recipients, string role, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{api}/items/{Uri.EscapeDataString(itemId)}/grant")
        {
            Content = JsonContent.Create(new { recipients, role }),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var res = await SendAsync(req, ct);
        var doc = await ReadAsync(res, ct);
        return doc.GetProperty("results").EnumerateArray()
            .Select(x => (x.GetProperty("email").GetString() ?? "", x.GetProperty("outcome").GetString() ?? "refused",
                x.TryGetProperty("reason", out var why) && why.ValueKind == JsonValueKind.String ? why.GetString() : null))
            .ToList();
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

public sealed class SaveToDriveHandler(IMailStore stores, PgMailStore store, ICurrentUser me, DriveAccess driveAccess, DriveClient drive)
    : IRequestHandler<SaveToDriveCommand, SaveToDriveDto>
{
    public async Task<SaveToDriveDto> Handle(SaveToDriveCommand c, CancellationToken ct)
    {
        if (!driveAccess.Enabled)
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
        // Checked one by one and uploaded one by one: never every file of the message in memory at once (BUG-284).
        // The message is read once for the checks and once for the uploads, not twice per file (BUG-321).
        var found = new Dictionary<string, AttachmentInfo>(StringComparer.Ordinal);
        await store.ForEachPartAsync(access, c.MessageId, parts, async (info, content, t) =>
        {
            if (info.VirusStatus == VirusStatus.Infected)
            {
                throw AppException.Forbidden("attachment_infected");
            }

            long length = 0;
            var buffer = new byte[81920];
            int n;
            while ((n = await content.ReadAsync(buffer, t)) > 0)
            {
                length += n;
                if (length > DriveClient.MaxUploadBytes)
                {
                    throw AppException.BadRequest("drive_file_too_large");
                }
            }

            found[info.PartPath] = info;
        }, ct);
        if (parts.Any(p => !found.ContainsKey(p)))
        {
            throw AppException.NotFound("attachment_not_found");
        }

        var token = await driveAccess.TokenAsync(c.UserAccessToken, ct);
        var api = driveAccess.Api;
        var folder = await drive.AttachmentsFolderAsync(api, token, ct);
        var saved = new List<SavedToDriveDto>();
        await store.ForEachPartAsync(access, c.MessageId, parts, async (info, content, t) =>
        {
            // Through a temporary file (BUG-286): files go up to the message size, and the upload states its length.
            await using var file = MailStore.BlobStore.TempFile();
            await content.CopyToAsync(file, t);
            file.Position = 0;
            var (fileId, name) = await drive.UploadAsync(api, token, folder.Id, SignedContent.SafeFileName(info.FileName ?? "attachment"),
                info.ContentType ?? "application/octet-stream", file, t);
            saved.Add(new SavedToDriveDto(info.PartPath, fileId, name));
        }, ct);

        return new SaveToDriveDto(folder.WebUrl, saved);
    }
}

/// <summary>A person's token for BlueDrive, exchanged at BlueID (contract 9) for the token BlueMail received from them.</summary>
public sealed class DriveAccess(BmSettings settings, IBlueIdTokenExchange exchange, ILogger<DriveAccess> log)
{
    public bool Enabled => settings.DriveApiUrl is not null && settings.DriveResource is not null;

    public string Api => settings.DriveApiUrl ?? throw AppException.NotFound("drive_unavailable");

    public async Task<string> TokenAsync(string userAccessToken, CancellationToken ct)
    {
        if (!Enabled)
        {
            throw AppException.NotFound("drive_unavailable");
        }

        try
        {
            return (await exchange.ExchangeAsync(userAccessToken, settings.DriveResource!, DriveClient.Scope, ct)).AccessToken;
        }
        catch (BlueIdException e)
        {
            log.LogWarning(e, "Token exchange for BlueDrive refused");
            throw AppException.Forbidden("drive_not_allowed");
        }
    }
}

// ---------- Attach from BlueDrive (docs/16 D2, D3) ----------

/// <summary>Outlook "Attach as copy": the file becomes an upload of the person (scanned, then attached by the web like any upload).</summary>
public sealed record UploadFromDriveCommand(string FileId, string Name, string UserAccessToken = "") : IRequest<UploadInfo>;

public sealed class UploadFromDriveHandler(DriveAccess access, DriveClient drive, UploadService uploads) : IRequestHandler<UploadFromDriveCommand, UploadInfo>
{
    /// <summary>Copies are attachments: bigger files go as a link.</summary>
    public const long MaxCopyBytes = 150L * 1024 * 1024;

    public async Task<UploadInfo> Handle(UploadFromDriveCommand c, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(c.FileId) || c.FileId.Length > 100)
        {
            throw new ValidationFailedException([new FieldError("fileId", "field_invalid")]);
        }

        var token = await access.TokenAsync(c.UserAccessToken, ct);
        var (contentType, file) = await drive.DownloadAsync(access.Api, token, c.FileId.Trim(), MaxCopyBytes, ct);
        await using var content = file;
        var info = await uploads.CreateAsync(string.IsNullOrWhiteSpace(c.Name) ? "file" : c.Name, contentType, content.Length, ct);
        var buffer = new byte[(int)Math.Min(UploadStore.MaxChunkBytes, Math.Max(1, content.Length))];
        for (var offset = 0L; offset < content.Length;)
        {
            var size = (int)Math.Min(buffer.Length, content.Length - offset);
            await content.ReadExactlyAsync(buffer.AsMemory(0, size), ct);
            using var chunk = new MemoryStream(buffer, 0, size, writable: false);
            info = await uploads.AppendAsync(info.Id, offset, chunk, size, ct);
            offset += size;
        }

        return info;
    }
}

/// <summary>What BlueDrive did for one recipient of one linked file: granted, link_only (already had access) or refused (with a reason).</summary>
public sealed record DriveShareResult(string FileId, string FileName, string Email, string Outcome, string? Reason);

/// <summary>Outlook "Share link": recipients get access to the linked files when the message is sent (docs/16 D3).</summary>
public sealed class DriveSharing(DriveAccess access, DriveClient drive, ILogger<DriveSharing> log)
{
    public const int MaxLinks = 20;

    /// <summary>Valid links that are still in the text (a link the person deleted from the message gives no one access).</summary>
    public static IReadOnlyList<DraftDriveLink> Normalize(IReadOnlyList<DraftDriveLink>? links, string html) =>
        (links ?? [])
            .Where(l => !string.IsNullOrWhiteSpace(l.Id) && l.Id.Length <= 100 && InText(l.WebUrl ?? "\0", html)
                && Uri.TryCreate(l.WebUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp))
            .DistinctBy(l => l.Id)
            .Take(MaxLinks)
            .Select(l => l with { Name = BlueMail.Domain.Common.TextCut.At(l.Name ?? "", 255), Role = l.Role == "edit" ? "edit" : "view" })
            .ToList();

    /// <summary>As it is, or as an attribute writes it ("&amp;amp;").</summary>
    private static bool InText(string url, string html) =>
        html.Contains(url, StringComparison.Ordinal) || html.Contains(url.Replace("&", "&amp;", StringComparison.Ordinal), StringComparison.Ordinal);

    public async Task<IReadOnlyList<DriveShareResult>> GrantAsync(string userAccessToken, IReadOnlyList<DraftDriveLink> links,
        IReadOnlyList<string> recipients, CancellationToken ct)
    {
        var to = recipients.Select(r => r.Trim().ToLowerInvariant()).Where(r => r.Length > 0).Distinct().ToList();
        IReadOnlyList<DriveShareResult> AllRefused(DraftDriveLink l, string reason) =>
            to.Select(r => new DriveShareResult(l.Id, l.Name, r, "refused", reason)).ToList();
        string token;
        try
        {
            token = await access.TokenAsync(userAccessToken, ct);
        }
        catch (AppException e)
        {
            // The mail still goes (the sender may undo it): every recipient is reported as unable to open the files.
            return links.SelectMany(l => AllRefused(l, e.Code)).ToList();
        }

        var results = new List<DriveShareResult>();
        foreach (var l in links)
        {
            try
            {
                foreach (var batch in to.Chunk(50))
                {
                    results.AddRange((await drive.GrantAsync(access.Api, token, l.Id, batch, l.Role, ct))
                        .Select(x => new DriveShareResult(l.Id, l.Name, x.Email, x.Outcome, x.Reason)));
                }
            }
            catch (AppException e)
            {
                log.LogInformation("BlueDrive refused sharing a linked file: {Code}", e.Code);
                results.AddRange(AllRefused(l, e.Code));
            }
        }

        return results;
    }
}
