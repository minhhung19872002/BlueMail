using System.IO.Compression;
using BlueMail.Application.Common;
using BlueMail.Domain.Common;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Net;
using BlueMail.Infrastructure.Security;
using BlueMail.MailStore;
using StackExchange.Redis;

namespace BlueMail.Application.Features.Mail;

/// <summary>What a signed URL serves; the response disposes <see cref="Content"/> (a temporary file for large ones, BUG-274).</summary>
public sealed record ServedContent(Stream Content, string ContentType, string? FileName, bool Download);

/// <summary>
/// Serves what a signed URL grants. The signature proves BlueMail issued it; access to the mailbox is checked
/// again (a revoked shared-mailbox grant stops working before the URL expires).
/// </summary>
public sealed class SignedContent(SignedUrls signer, IMailStore stores, PgMailStore store, SafeHttpFetcher fetcher, BlueMail.Infrastructure.Persistence.BlueMailDbContext db,
    BlueId.BlueIdMailRevocations marks, IConnectionMultiplexer valkey)
{
    /// <summary>
    /// Outside images one person has BlueMail fetch in an hour. Browsers keep each for an hour (Cache-Control), so this counts
    /// different images; without it one image link of a message sent to oneself, asked for again and again, had BlueMail send a
    /// GET to its site at the API's rate (BUG-349).
    /// </summary>
    public const int MaxImagesPerHour = 2000;

    /// <summary>
    /// The sign-in the link was made in still holds (BUG-218), as for IMAP (MailLoginService.StillValidAsync): the person is active, their
    /// security stamp unchanged (disabled, deleted, every session or the password ended) and the session not ended (sign-out, revocation).
    /// </summary>
    public static Task<bool> StillSignedInAsync(BlueMail.Infrastructure.Persistence.BlueMailDbContext db, BlueId.BlueIdMailRevocations marks, SignedGrant g,
        CancellationToken ct) => StillSignedInAsync(db, marks, g.TenantId, g.UserId, g.Session, g.Stamp, ct);

    /// <inheritdoc cref="StillSignedInAsync(BlueMail.Infrastructure.Persistence.BlueMailDbContext, BlueId.BlueIdMailRevocations, SignedGrant, CancellationToken)"/>
    public static async Task<bool> StillSignedInAsync(BlueMail.Infrastructure.Persistence.BlueMailDbContext db, BlueId.BlueIdMailRevocations marks, Guid tenant,
        Guid userId, Guid session, string? stamp, CancellationToken ct)
    {
        if (stamp is null || session == Guid.Empty)
        {
            return false;
        }

        var user = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstOrDefaultAsync(
            Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.IgnoreQueryFilters(db.Users).Where(u => u.Id == userId && u.TenantId == tenant)
                .Select(u => new { u.SecurityStamp, u.Status, u.DeletedAt }), ct);
        return user is { DeletedAt: null, Status: BlueMail.Domain.Identity.UserStatus.Active } && user.SecurityStamp is { } current && SignedUrls.StampTag(current) == stamp
               && !await marks.IsSessionRevokedAsync(session)
               // Suspending a tenant ends its web sessions at BlueID; links made before end with them (BUG-245).
               && !await Admin.Tenants.TenantState.IsSuspendedAsync(db, tenant, ct)
               // Neither for who may not use the web any more: the API refuses them, and an open attachment link went on for two hours (BUG-750).
               && await Common.WebAccess.RefusalAsync(db, tenant, userId, ct) is null;
    }

    public async Task<ServedContent> ServeAsync(string token, SignedKind expected, CancellationToken ct)
    {
        var g = signer.Verify(token);
        if (g is null || (g.Kind == SignedKind.Image) != (expected == SignedKind.Image) || !await StillSignedInAsync(db, marks, g, ct))
        {
            throw AppException.NotFound("link_expired");
        }

        MailboxAccess access;
        try
        {
            access = await stores.OpenAsync(g.TenantId, g.UserId, g.MailboxId, ct);
        }
        catch (MailboxAccessDeniedException)
        {
            throw AppException.NotFound("link_expired");
        }

        switch (g.Kind)
        {
            case SignedKind.Image:
                await HourlyBudget.TakeAsync(valkey, "image", g.TenantId, g.UserId, MaxImagesPerHour);
                try
                {
                    var img = await fetcher.FetchAsync(g.Url ?? "", ct);
                    return new ServedContent(new MemoryStream(img.Content, writable: false), img.ContentType, null, false);
                }
                catch (FetchException e)
                {
                    throw e.Reason == FetchFailure.Forbidden ? AppException.Forbidden("image_blocked") : AppException.NotFound("image_unavailable");
                }

            case SignedKind.Raw:
            {
                var file = BlobStore.TempFile();
                try
                {
                    if (!await store.CopyRawAsync(access, g.MessageId, file, ct))
                    {
                        throw AppException.NotFound("message_not_found");
                    }

                    file.Position = 0;
                    var m = await store.GetMessageAsync(access, g.MessageId, ct);
                    return new ServedContent(file, "message/rfc822", FileNameFor(m?.Subject, ".eml"), true);
                }
                catch
                {
                    await file.DisposeAsync();
                    throw;
                }
            }

            case SignedKind.Part:
            {
                var part = await store.OpenPartAsync(access, g.MessageId, g.Part ?? "", ct) ?? throw AppException.NotFound("attachment_not_found");
                if (part.Info.VirusStatus == VirusStatus.Infected)
                {
                    await part.Content.DisposeAsync();
                    throw AppException.Forbidden("attachment_infected");
                }

                var type = GetThreadHandler.Viewable.Contains(part.Info.ContentType) ? part.Info.ContentType.ToLowerInvariant() : "application/octet-stream";
                var download = g.Download || type == "application/octet-stream";
                return new ServedContent(part.Content, type == "text/plain" ? "text/plain; charset=utf-8" : type,
                    SafeFileName(part.Info.FileName ?? "attachment"), download);
            }

            case SignedKind.Zip:
            {
                var m = await store.GetMessageAsync(access, g.MessageId, ct) ?? throw AppException.NotFound("message_not_found");
                var zipStream = BlobStore.TempFile();
                using (var zip = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: true))
                {
                    // The message is read once for all its files (BUG-321: once per file, and a message may hold 10 000).
                    var names = new ZipNames();
                    var files = m.Attachments.Where(a => !a.Inline && a.VirusStatus != VirusStatus.Infected).DistinctBy(a => a.PartPath).ToDictionary(a => a.PartPath, StringComparer.Ordinal);
                    await store.ForEachPartAsync(access, m.Id, [.. files.Keys], async (info, content, t) =>
                    {
                        var name = names.Next(SafeFileName(files[info.PartPath].FileName ?? "attachment"));
                        var entry = zip.CreateEntry(name, CompressionLevel.Fastest);
                        await using var es = await entry.OpenAsync(t);
                        await content.CopyToAsync(es, t);
                    }, ct);
                }

                zipStream.Position = 0;
                return new ServedContent(zipStream, "application/zip", FileNameFor(m.Subject, ".zip"), true);
            }

            default:
                throw AppException.NotFound("link_expired");
        }
    }

    /// <summary>A file name safe on every OS: no path parts, control or reserved characters, never empty or dots only.</summary>
    public static string SafeFileName(string name)
    {
        var lastSep = name.LastIndexOfAny(['/', '\\']);
        if (lastSep >= 0)
        {
            name = name[(lastSep + 1)..]; // keep the file name, drop any path the sender put in front of it
        }

        var chars = name.Select(c => char.IsControl(c) || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' ? '_' : c).ToArray();
        var s = new string(chars).Trim().TrimEnd('.', ' ');
        s = s.TrimStart('.');
        if (s.Length > 200)
        {
            var ext = Path.GetExtension(s);
            s = s[..(200 - Math.Min(ext.Length, 20))] + (ext.Length <= 20 ? ext : "");
        }

        return s.Length == 0 ? "attachment" : s;
    }

    private static string FileNameFor(string? subject, string ext)
    {
        var s = SafeFileName(string.IsNullOrWhiteSpace(subject) ? "message" : subject);
        return TextCut.At(s, 80) + ext;
    }
}

/// <summary>The names in one archive: the second "a.txt" is "a (2).txt" (names that differ only in case are the same).</summary>
public sealed class ZipNames
{
    private readonly HashSet<string> _used = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The next number to try per name: from 2 each time, thousands of files of one name took minutes.</summary>
    private readonly Dictionary<string, int> _next = new(StringComparer.OrdinalIgnoreCase);

    public string Next(string name)
    {
        var candidate = name;
        var ext = Path.GetExtension(name);
        var stem = Path.GetFileNameWithoutExtension(name);
        var i = _next.GetValueOrDefault(name, 2);
        for (; !_used.Add(candidate); i++)
        {
            candidate = $"{stem} ({i}){ext}";
        }

        _next[name] = i;

        return candidate;
    }
}
