using BlueMail.Application.Common;
using BlueMail.Application.Features.Mail;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using BlueMail.Scanner;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BlueMail.Application.Features.Sending;

public sealed record UploadInfo(Guid Id, string FileName, string ContentType, long Length, long Offset, string? ScanStatus);

/// <summary>
/// Resumable uploads (tus 1.0 core: creation, HEAD offset, PATCH append; PROMPT 6.4). A PATCH must start at the
/// stored offset, so a resumed upload never duplicates or skips bytes. When the last byte arrives the file is
/// scanned (BlueMail.Scanner, tenant policy for blocked extensions).
/// </summary>
public sealed class UploadService(BlueMailDbContext db, UploadStore store, IFileScanner scanner, ICurrentUser me, Admin.Policies.PolicyService policies,
    ILogger<UploadService> log)
{
    public const long MaxFileBytes = 2L * 1024 * 1024 * 1024;
    public const int MaxOpenUploads = 200;

    /// <summary>
    /// Bytes one person keeps in uploads not yet expired (large-file links keep theirs 31 days). Without it, 200 x 2 GB stayed in
    /// storage outside every quota (BUG-225).
    /// </summary>
    public const long MaxOpenBytes = 10 * MaxFileBytes;
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(2);

    public async Task<UploadInfo> CreateAsync(string fileName, string? contentType, long length, CancellationToken ct)
    {
        if (length is < 0 or > MaxFileBytes)
        {
            throw AppException.BadRequest("upload_too_large");
        }

        // Counted and added under a lock of the person: requests at once each saw nothing held and each took 2 GB (BUG-307).
        await using var tx = await Common.PersonLock.BeginAsync(db, "uploads", me.UserId, ct);
        // Everything still stored counts, expired or not: a draft naming an upload keeps it past its two days (the collector leaves it),
        // and counting only the unexpired let a person keep 20 GB more every two days (BUG-411).
        var open = await db.Uploads.CountAsync(u => u.UserId == me.UserId && u.DeletedAt == null, ct);
        if (open >= MaxOpenUploads)
        {
            throw AppException.BadRequest("too_many_uploads");
        }

        var held = await db.Uploads.Where(u => u.UserId == me.UserId && u.DeletedAt == null).SumAsync(u => (long?)u.Length, ct) ?? 0;
        if (held + length > MaxOpenBytes)
        {
            throw AppException.BadRequest("uploads_too_large");
        }

        var name = SignedContent.SafeFileName(string.IsNullOrWhiteSpace(fileName) ? "file" : fileName);
        var blocked = await policies.ListAsync(me.TenantId, await policies.OrgUnitOfAsync(me.UserId, ct), Admin.Policies.PolicyKeys.BlockedExtensions, ct);
        if (Admin.Policies.PolicyService.ExtensionBlocked(blocked, name))
        {
            throw AppException.BadRequest("attachment_type_blocked"); // policy blocked_extensions (PROMPT 7.4)
        }

        var u = new Upload
        {
            TenantId = me.TenantId,
            UserId = me.UserId,
            FileName = name,
            // From a header, which loses no U+0000 at the door as JSON does: printable ASCII or nothing (BUG-486).
            ContentType = string.IsNullOrWhiteSpace(contentType) || contentType.Length > 255 || contentType.Any(c => c is < ' ' or > '~')
                ? "application/octet-stream" : contentType,
            Length = length,
            ExpiresAt = DateTimeOffset.UtcNow.Add(Lifetime),
        };
        db.Uploads.Add(u);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        if (length == 0)
        {
            await FinishAsync(u, ct);
        }

        return Info(u);
    }

    public async Task<UploadInfo> GetAsync(Guid id, CancellationToken ct) => Info(await ScannedAsync(await Find(id, ct), ct));

    /// <summary>
    /// The offset reaches the length before the scan runs: a request that went away (or a scanner that failed) during the scan
    /// left a whole file that was never scanned, and it was sent as an attachment or a public link all the same (BUG-318). Such
    /// an upload is scanned when it is next asked for (tus HEAD, a last PATCH, opening it); compose refuses it until then.
    /// </summary>
    private async Task<Upload> ScannedAsync(Upload u, CancellationToken ct)
    {
        if (u.Offset == u.Length && u.ScanStatus is null)
        {
            await FinishAsync(u, ct);
        }

        return u;
    }

    /// <summary>tus checksum extension: algorithms an Upload-Checksum header may name (BCL hashes only).</summary>
    public const string ChecksumAlgorithms = "sha1,sha256,sha512,md5";

    /// <summary>
    /// Appends one PATCH body at <paramref name="offset"/>. With <paramref name="checksum"/> (tus Upload-Checksum: "algorithm
    /// base64-digest") the part is stored only when its digest matches: 460 otherwise, the offset does not move.
    /// </summary>
    public async Task<UploadInfo> AppendAsync(Guid id, long offset, Stream body, long? contentLength, CancellationToken ct, string? checksum = null)
    {
        (Func<byte[], byte[]> Hash, byte[] Digest)? expected = checksum is null ? null : ParseChecksum(checksum);
        var u = await Find(id, ct);
        if (offset == u.Length && u.Offset == u.Length && u.ScanStatus is null)
        {
            return Info(await ScannedAsync(u, ct)); // the last PATCH again, after its scan was cut off (BUG-318)
        }

        if (offset != u.Offset)
        {
            throw AppException.Conflict("upload_offset_mismatch", new Dictionary<string, object?> { ["offset"] = u.Offset });
        }

        var remaining = u.Length - u.Offset;
        var max = (int)Math.Min(UploadStore.MaxChunkBytes, remaining);
        if (contentLength is { } cl && (cl > max || cl <= 0))
        {
            throw AppException.BadRequest("upload_chunk_size");
        }

        // A chunk is in memory a few times (read, encrypted, sent; read back to scan at the end): within the process's budget,
        // so that many uploads at once wait instead of running the API out of memory (BUG-284).
        using var memory = await Scanning.MessageMemory.ReserveAsync(4L * max, ct);
        var buffer = new byte[max];
        var read = 0;
        int n;
        while (read < max && (n = await body.ReadAsync(buffer.AsMemory(read, max - read), ct)) > 0)
        {
            read += n;
        }

        if (read == 0 || (read == max && await body.ReadAsync(new byte[1], ct) > 0))
        {
            throw AppException.BadRequest("upload_chunk_size");
        }

        var chunk = read == max ? buffer : buffer[..read];
        if (expected is { } want && !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(want.Hash(chunk), want.Digest))
        {
            throw new AppException("upload_checksum_mismatch", (System.Net.HttpStatusCode)460); // tus: 460 Checksum Mismatch
        }

        // The part is stored only by the PATCH that holds the offset: storing first let the one that lost the race overwrite the part
        // the winner stored and had scanned (BUG-410). The body was read before the lock, so a slow client holds nothing.
        await using (var tx = await Common.PersonLock.BeginAsync(db, "upload", u.Id, ct))
        {
            var now = await db.Uploads.AsNoTracking().Where(x => x.Id == u.Id).Select(x => new { x.Offset, x.Chunks }).FirstAsync(ct);
            if (now.Offset != offset || now.Chunks != u.Chunks)
            {
                throw AppException.Conflict("upload_offset_mismatch", new Dictionary<string, object?> { ["offset"] = now.Offset });
            }

            await store.PutChunkAsync(u.TenantId, u.Id, u.Chunks, chunk, ct);
            await db.Uploads.Where(x => x.Id == u.Id)
                .ExecuteUpdateAsync(x => x.SetProperty(y => y.Offset, offset + read).SetProperty(y => y.Chunks, u.Chunks + 1).SetProperty(y => y.UpdatedAt, DateTimeOffset.UtcNow), ct);
            await tx.CommitAsync(ct);
        }

        u.Offset = offset + read;
        u.Chunks++;
        if (u.Offset == u.Length)
        {
            await FinishAsync(u, ct);
        }

        return Info(u);
    }

    private static (Func<byte[], byte[]> Hash, byte[] Digest) ParseChecksum(string header)
    {
        var parts = header.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        Func<byte[], byte[]>? hash = parts.Length == 2 ? parts[0].ToLowerInvariant() switch
        {
            "sha1" => System.Security.Cryptography.SHA1.HashData,
            "sha256" => System.Security.Cryptography.SHA256.HashData,
            "sha512" => System.Security.Cryptography.SHA512.HashData,
            "md5" => System.Security.Cryptography.MD5.HashData,
            _ => null,
        } : null;
        var digest = new byte[64];
        if (hash is null || !Convert.TryFromBase64String(parts[1].Trim(), digest, out var length) || length != hash([]).Length)
        {
            throw AppException.BadRequest("upload_checksum_invalid"); // tus: 400 for an algorithm the server does not support
        }

        return (hash, digest[..length]);
    }

    // One scan of an upload at a time (uploads are served by the API process only): a second request during the scan failed on the
    // temporary file, with a 500, and a copy for each would fill the disk (BUG-478). Uploads that share a gate only wait.
    private static readonly SemaphoreSlim[] ScanGates = [.. Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1))];

    private async Task FinishAsync(Upload u, CancellationToken ct)
    {
        var gate = ScanGates[(uint)u.Id.GetHashCode() % ScanGates.Length];
        await gate.WaitAsync(ct);
        try
        {
            u.ScanStatus = await db.Uploads.AsNoTracking().Where(x => x.Id == u.Id).Select(x => x.ScanStatus).FirstOrDefaultAsync(ct);
            if (u.ScanStatus is null)
            {
                await ScanAsync(u, ct);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task ScanAsync(Upload u, CancellationToken ct)
    {
        // Up to 2 GB (an mbox import): scanned from a temporary file, never held in memory (BUG-051).
        await using var content = new FileStream(Path.Combine(Path.GetTempPath(), "bm-upload-" + u.Id.ToString("N")), FileMode.Create, FileAccess.ReadWrite,
            FileShare.None, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        await store.CopyToAsync(u.TenantId, u.Id, u.Chunks, content, ct);
        content.Position = 0;
        var result = await scanner.ScanAsync(content, u.FileName, ct);
        var status = result.Status switch
        {
            ScanStatus.Malicious => nameof(VirusStatus.Infected),
            ScanStatus.Suspicious => nameof(VirusStatus.Suspicious),
            _ => nameof(VirusStatus.Clean),
        };
        await db.Uploads.Where(x => x.Id == u.Id).ExecuteUpdateAsync(x => x.SetProperty(y => y.ScanStatus, status), ct);
        u.ScanStatus = status;
    }

    /// <summary>
    /// A finished upload and how to write its content (decrypted chunk by chunk): uploads go up to 2 GB, and reading one whole
    /// into memory ran the API out of it (BUG-284).
    /// </summary>
    public async Task<(UploadInfo Info, Func<Stream, CancellationToken, Task> WriteTo)> OpenAsync(Guid id, CancellationToken ct)
    {
        var u = await Find(id, ct);
        if (u.Offset != u.Length)
        {
            throw AppException.BadRequest("upload_incomplete");
        }

        await ScannedAsync(u, ct);

        return (Info(u), (output, t) => store.CopyToAsync(u.TenantId, u.Id, u.Chunks, output, t));
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        var u = await Find(id, ct);
        u.DeletedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        try
        {
            await store.DeleteAsync(u.TenantId, u.Id, CancellationToken.None);
            await db.Uploads.IgnoreQueryFilters().Where(x => x.Id == u.Id).ExecuteUpdateAsync(x => x.SetProperty(y => y.Chunks, 0), CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Deleted for the person already; the collector removes what is still stored of a deleted upload (BUG-524).
            log.LogWarning(ex, "The content of deleted upload {Upload} is still stored; the collector removes it", u.Id);
        }
    }

    private async Task<Upload> Find(Guid id, CancellationToken ct) =>
        await db.Uploads.FirstOrDefaultAsync(x => x.Id == id && x.UserId == me.UserId && x.ExpiresAt > DateTimeOffset.UtcNow, ct)
        ?? throw AppException.NotFound("upload_not_found");

    private static UploadInfo Info(Upload u) => new(u.Id, u.FileName, u.ContentType, u.Length, u.Offset, u.ScanStatus);
}

/// <summary>Download links for files above the attachment limit (PROMPT 6.4): 30 days, counted, token stored hashed.</summary>
public sealed class LargeFiles(BlueMailDbContext db, UploadStore store)
{
    public sealed record LargeFile(string FileName, string ContentType, long Size, Func<Stream, CancellationToken, Task> WriteTo);

    public async Task<LargeFile?> OpenAsync(string token, CancellationToken ct)
    {
        if (token.Length is < 16 or > 64)
        {
            return null;
        }

        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(token)));
        var f = await db.LargeAttachments.IgnoreQueryFilters().FirstOrDefaultAsync(x => x.TokenHash == hash && x.DeletedAt == null && x.ExpiresAt > DateTimeOffset.UtcNow, ct);
        if (f is null || await Admin.Tenants.TenantState.IsSuspendedAsync(db, f.TenantId, ct))
        {
            return null;
        }

        var uploadId = Guid.ParseExact(f.ObjectKey.Split('/')[2], "N");
        var up = await db.Uploads.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(u => u.Id == uploadId && u.TenantId == f.TenantId && u.DeletedAt == null, ct);
        if (up is null) // or deleted: its content is gone, an empty file was served as whole (BUG-678)
        {
            return null;
        }

        await db.LargeAttachments.IgnoreQueryFilters().Where(x => x.Id == f.Id).ExecuteUpdateAsync(x => x.SetProperty(y => y.DownloadCount, y => y.DownloadCount + 1), ct);
        return new LargeFile(f.FileName, f.ContentType, f.Size, (output, token2) => store.CopyToAsync(f.TenantId, up.Id, up.Chunks, output, token2));
    }
}
