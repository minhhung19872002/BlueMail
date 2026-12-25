using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using BlueMail.Domain.Common;
using BlueMail.Domain.Compliance;
using BlueMail.Domain.Mail;
using BlueMail.Domain.Migration;
using BlueMail.Infrastructure.Persistence;
using BlueMail.Infrastructure.Security;
using BlueMail.MailStore;
using BlueMail.Mime;
using BlueMail.Protocols.Imap;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BlueMail.Application.Features.Migration;

/// <summary>
/// Runs import jobs in the background (PROMPT 8: long work never runs inside an HTTP request). A job is claimed with a
/// lease; a crashed or restarted worker leaves the lease to expire and the job is picked up again - the dedup rows make
/// the second run import nothing twice.
/// </summary>
public sealed class ImportWorker(IServiceScopeFactory scopes, ILogger<ImportWorker> log) : BackgroundService
{
    public static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);
    internal const int FetchBatch = 25;

    /// <summary>Jobs at a time in this process, never two of one organisation (BUG-428).</summary>
    public const int Lanes = 2;

    /// <summary>
    /// The longest one run may take; what is left is imported by starting it again. A source that always makes a little progress (a
    /// mail server answering just before each timeout, a zip bomb of thousands of messages) kept everybody's imports waiting (BUG-428).
    /// </summary>
    public TimeSpan MaxRun { get; set; } = TimeSpan.FromHours(24);

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(Enumerable.Range(0, Lanes).Select(_ => LaneAsync(stoppingToken)));

    private async Task LaneAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await RunOnceAsync(stoppingToken))
                {
                    await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Import loop failed");
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            }
        }
    }

    /// <summary>Claims and runs one job; false when there was none.</summary>
    public async Task<bool> RunOnceAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        List<Guid> claimed;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            // One claim at a time: two at once would each see the organisation without a running job.
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended('bluemail.import-claim', 0))", ct);
            claimed = await db.Database.SqlQuery<Guid>($"""
                UPDATE migration.import_jobs SET status = 'RUNNING', started_at = coalesce(started_at, now()), locked_until = now() + {Lease}
                WHERE id = (SELECT j.id FROM migration.import_jobs j
                            WHERE (j.status = 'QUEUED' OR (j.status = 'RUNNING' AND j.locked_until < now()))
                              AND NOT EXISTS (SELECT 1 FROM migration.import_jobs r
                                              WHERE r.tenant_id = j.tenant_id AND r.id <> j.id AND r.status = 'RUNNING' AND r.locked_until >= now())
                            ORDER BY j.created_at FOR UPDATE OF j SKIP LOCKED LIMIT 1)
                RETURNING id AS value
                """).ToListAsync(ct);
            await tx.CommitAsync(ct);
        }

        if (claimed.Count == 0)
        {
            return false;
        }

        var job = await db.ImportJobs.IgnoreQueryFilters().AsNoTracking().FirstAsync(j => j.Id == claimed[0], ct);
        var run = new ImportRun(scope.ServiceProvider, job);
        string? error = null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(MaxRun);
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var lease = KeepLeaseAsync(job.Id, ended.Token);
        try
        {
            await run.ExecuteAsync(limit.Token);
        }
        catch (ImportCancelledException)
        {
            return true;
        }
        catch (ImapCommandException ex) when (ex.IsAuthenticationFailure)
        {
            error = "import_auth_failed";
        }
        catch (Exception ex) when (ex is IOException or System.Net.Sockets.SocketException or ImapProtocolException or System.Security.Authentication.AuthenticationException or HttpRequestException)
        {
            log.LogWarning(ex, "Import {Job} lost its source", job.Id);
            error = ex is System.Security.Authentication.AuthenticationException ? "import_tls_failed" : "import_connection_failed";
        }
        catch (ImportFailedException ex)
        {
            error = ex.Code;
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            // A command of the source timed out: the job fails, it is not taken again and again until it times out again (BUG-371).
            log.LogWarning(ex, "Import {Job}: the source stopped answering, or the time for one run is up", job.Id);
            error = "import_connection_failed";
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogError(ex, "Import {Job} failed", job.Id);
            error = "import_failed";
        }
        finally
        {
            await ended.CancelAsync();
            await lease;
        }

        // Whatever the end of the time looked like to the source's client.
        if (error is not null && limit.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            error = "import_too_long";
        }

        await run.FinishAsync(error, CancellationToken.None);
        return true;
    }

    /// <summary>
    /// Renews the lease while the job runs: the run itself does so only between batches, and a slow batch outlives the lease, which
    /// would hand the job to the other lane as well.
    /// </summary>
    private async Task KeepLeaseAsync(Guid job, CancellationToken ended)
    {
        while (true)
        {
            try
            {
                await Task.Delay(Lease / 5, ended);
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().ImportJobs.IgnoreQueryFilters()
                    .Where(j => j.Id == job && j.Status == JobStatus.Running)
                    .ExecuteUpdateAsync(j => j.SetProperty(x => x.LockedUntil, DateTimeOffset.UtcNow + Lease), ended);
            }
            catch (OperationCanceledException) when (ended.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Import {Job}: the lease was not renewed", job);
            }
        }
    }
}

internal sealed class ImportCancelledException : Exception;

internal sealed class ImportFailedException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

/// <summary>One execution of a job: counters, heartbeat, errors, and the source-specific loops.</summary>
internal sealed partial class ImportRun(IServiceProvider sp, ImportJob job)
{
    private readonly BlueMailDbContext _db = sp.GetRequiredService<BlueMailDbContext>();
    private readonly PgMailStore _store = sp.GetRequiredService<PgMailStore>();
    private readonly MailImporter _importer = sp.GetRequiredService<MailImporter>();
    private int _imported;
    private int _skipped;
    private int _failed;
    private int? _storedErrors;
    private int _total;
    /// <summary>Source keys this job imported, skipped or reported, so a new connection neither repeats nor recounts them.</summary>
    private readonly HashSet<string> _settled = new(StringComparer.Ordinal);
    private string? _folder;
    private DateTimeOffset _lastBeat = DateTimeOffset.UtcNow;

    public async Task ExecuteAsync(CancellationToken ct)
    {
        var mailboxId = await _db.Mailboxes.IgnoreQueryFilters()
            .Where(m => m.TenantId == job.TenantId && m.OwnerId == job.UserId && m.DeletedAt == null).Select(m => (Guid?)m.Id).FirstOrDefaultAsync(ct)
            ?? throw new ImportFailedException("import_no_mailbox");
        var access = PgMailStore.SystemAccess(job.TenantId, mailboxId);
        var labels = new ImportLabels(_store, access);
        switch (job.Source)
        {
            case ImportSource.Imap:
                await RunImapAsync(access, labels, ct);
                break;
            case ImportSource.M365 or ImportSource.Google:
                await RunCloudAsync(access, labels, ct);
                break;
            default:
                await RunFileAsync(access, labels, ct);
                break;
        }
    }

    // ---- IMAP ----

    /// <summary>
    /// Connections lost after some progress (a Microsoft 365 token expires after about an hour, servers end long sessions)
    /// are opened again with fresh credentials and the import goes on where it was; a connection that brings nothing fails the job.
    /// </summary>
    internal const int MaxReconnects = 20;

    private async Task RunImapAsync(MailboxAccess access, ImportLabels labels, CancellationToken ct)
    {
        var total = _total;
        for (var reconnects = 0; ; reconnects++)
        {
            var settled = _settled.Count;
            try
            {
                await RunImapConnectionAsync(access, labels, ct);
                return;
            }
            catch (Exception e) when (e is IOException or System.Net.Sockets.SocketException or (ImapProtocolException and not ImapCommandException)
                                      && _settled.Count > settled && reconnects < MaxReconnects)
            {
                sp.GetRequiredService<ILogger<ImportWorker>>().LogWarning(e, "Import {Job}: source connection lost, connecting again", job.Id);
                _db.ChangeTracker.Clear();
                _total = total; // counted again from the source's folders
                await Task.Delay(ReconnectDelay, ct);
            }
        }
    }

    internal static TimeSpan ReconnectDelay { get; set; } = TimeSpan.FromSeconds(5);

    private async Task RunImapConnectionAsync(MailboxAccess access, ImportLabels labels, CancellationToken ct)
    {
        var options = sp.GetRequiredService<ImportOptions>();
        var (address, error) = await options.CheckAsync(job.Host!, job.Port, ct);
        if (address is null)
        {
            throw new ImportFailedException(error!);
        }

        var keys = sp.GetRequiredService<TenantKeyProvider>();
        var password = Encoding.UTF8.GetString(await keys.DecryptAsync(job.TenantId, "import-password", job.Id, job.PasswordCipher ?? throw new ImportFailedException("import_failed"), ct));
        await using var client = new ImapClient(options.Client(job.Tls));
        await client.ConnectAsync(job.Host!, address, job.Port, ct);
        await ImportSignIn.SignInAsync(client, job.Username!, password, job.OAuthTenant, job.OAuthClientId, sp.GetRequiredService<M365AppTokens>(), ct);
        var folders = (await client.ListAsync(ct)).Where(f => f.Selectable).ToList();

        // Gmail shows every message in [Gmail]/All Mail with its labels; Spam and Trash are the only mail outside it.
        var gmail = client.IsGmail;
        var sources = gmail
            ? folders.Where(f => f.SpecialUse is "\\ALL" or "\\JUNK" or "\\TRASH").ToList()
            : folders.Where(f => f.SpecialUse != "\\ALL" || folders.Count == 1).ToList();

        var prefix = $"imap:{job.Host!.ToLowerInvariant()}:{job.Username!.ToLowerInvariant()}:";
        var plan = new List<(ImapFolder Folder, ImapSelected Selected)>();
        foreach (var f in sources)
        {
            var (opened, refusal) = await client.TryExamineAsync(f, ct);
            if (opened is not { } s)
            {
                // Reported once; the other folders are imported (BUG-566).
                if (_settled.Add(prefix + f.RawName))
                {
                    await ErrorAsync(f.Name, null, "source_folder_unreadable", refusal, ct);
                }

                continue;
            }

            plan.Add((f, s));
            _total += (int)Math.Min(s.Exists, int.MaxValue);
        }

        await BeatAsync(force: true, ct);
        foreach (var (folder, _) in plan)
        {
            _folder = folder.Name;
            var selected = await client.ExamineAsync(folder, ct);
            var folderKey = $"{prefix}{folder.RawName}:{selected.UidValidity}:";
            var uids = await client.UidSearchAsync("ALL", ct);
            var done = await DoneUidsAsync(access, folderKey, ct);
            // Messages this job already took (or reported) on an earlier connection are not counted twice.
            _skipped += uids.Count(u => done.Contains(u) && !_settled.Contains(folderKey + u));
            var todo = uids.Where(u => !done.Contains(u) && !_settled.Contains(folderKey + u)).ToList();

            // Sizes first: a message too large for BlueMail is reported, not fetched.
            var sizes = new Dictionary<uint, long>();
            await client.UidFetchAsync(todo, withBody: false, m =>
            {
                sizes[m.Uid] = m.Size ?? 0;
                return Task.CompletedTask;
            }, ct);
            foreach (var big in todo.Where(u => sizes.GetValueOrDefault(u) > MailImporter.MaxMessageBytes))
            {
                await ErrorAsync(folder.Name, big, "too_large", null, ct);
                _settled.Add(folderKey + big);
            }

            var (folderSystem, folderUser) = ImportMapping.Folder(folder);
            foreach (var batch in todo.Where(u => sizes.GetValueOrDefault(u) <= MailImporter.MaxMessageBytes).Chunk(ImportWorker.FetchBatch))
            {
                var answered = new HashSet<uint>();
                try
                {
                    await client.UidFetchAsync(batch, withBody: true, async m =>
                    {
                        answered.Add(m.Uid);
                        var flags = ImportMapping.Flags(m.Flags);
                        if (flags.Deleted)
                        {
                            _skipped++; // marked for deletion on the source: not carried over
                            _settled.Add(folderKey + m.Uid);
                            return;
                        }

                        var system = new List<string>();
                        var user = new List<IReadOnlyList<string>>();
                        if (gmail)
                        {
                            var (s, u) = ImportMapping.GmailLabels(m.GmailLabels);
                            system.AddRange(s);
                            user.AddRange(u);
                        }

                        if (folderSystem is not null)
                        {
                            system.Add(folderSystem);
                        }

                        if (folderUser is not null && !gmail)
                        {
                            user.Add(folderUser);
                        }

                        if (flags.Flagged)
                        {
                            system.Add(SystemLabels.Starred);
                        }

                        await using var content = m.Body!.OpenRead();
                        await ImportOneAsync(access, labels, folder.Name, m.Uid, new ImportItem(folderKey + m.Uid, content, m.InternalDate, system, user,
                            flags.Seen, flags.Answered, flags.Forwarded, flags.Keywords), ct);
                        _settled.Add(folderKey + m.Uid);
                    }, ct);
                }
                catch (ImapCommandException e) when (e.Response.Status == ImapStatus.No)
                {
                    // The source could not give some of these (Exchange and BlueMail answer the others, then NO): report
                    // each one left out and go on; running the import again later picks them up.
                    foreach (var uid in batch.Where(u => !answered.Contains(u)))
                    {
                        await ErrorAsync(folder.Name, uid, "source_unreadable", e.Response.Text, ct);
                        _settled.Add(folderKey + uid);
                    }
                }

                await BeatAsync(force: false, ct);
            }
        }

        await client.LogoutAsync(ct);
    }

    private async Task<HashSet<uint>> DoneUidsAsync(MailboxAccess access, string folderKey, CancellationToken ct)
    {
        var keys = await _db.ImportedMessages.IgnoreQueryFilters()
            .Where(x => x.TenantId == access.TenantId && x.MailboxId == access.MailboxId && x.SourceKey.StartsWith(folderKey)).Select(x => x.SourceKey).ToListAsync(ct);
        return keys.Select(k => uint.TryParse(k[folderKey.Length..], out var u) ? u : 0).Where(u => u > 0).ToHashSet();
    }

    // ---- mbox / .eml / .zip of either ----

    private async Task RunFileAsync(MailboxAccess access, ImportLabels labels, CancellationToken ct)
    {
        var uploads = sp.GetRequiredService<UploadStore>();
        var path = Path.Combine(Path.GetTempPath(), "bm-import-" + job.Id.ToString("N"));
        try
        {
            byte[] fileSha;
            await using (var file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.Asynchronous))
            {
                await uploads.CopyToAsync(job.TenantId, job.UploadId ?? throw new ImportFailedException("import_failed"), job.UploadChunks, file, ct);
                file.Position = 0;
                fileSha = await SHA256.HashDataAsync(file, ct);
            }

            var fileKey = "file:" + Convert.ToHexStringLower(fileSha) + ":";
            var name = Path.GetFileNameWithoutExtension(job.FileName ?? "import");
            IReadOnlyList<string> fileLabel = [string.IsNullOrWhiteSpace(name) ? "Import" : name];
            _folder = job.FileName;
            await using var input = File.OpenRead(path);
            if (job.Source == ImportSource.Mbox)
            {
                await RunMboxAsync(access, labels, input, fileKey, fileLabel, ct);
            }
            else if (IsZip(input))
            {
                using var zip = new ZipArchive(input, ZipArchiveMode.Read);
                foreach (var e in zip.Entries)
                {
                    if (Path.GetExtension(e.FullName).ToLowerInvariant() is ".mbox" or ".mbx")
                    {
                        // A Google Takeout and BlueMail's own export are a zip of mbox files: the import said "done" with no mail in it (BUG-694).
                        _folder = e.FullName;
                        try
                        {
                            await using var mbox = e.Open();
                            await RunMboxAsync(access, labels, mbox, fileKey + e.FullName + ":", [.. fileLabel, Path.GetFileNameWithoutExtension(e.FullName)], ct);
                        }
                        catch (Exception x) when (x is InvalidDataException or NotSupportedException)
                        {
                            await ErrorAsync(e.FullName, null, "unreadable", null, ct);
                        }

                        continue;
                    }

                    if (!e.FullName.EndsWith(".eml", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    _total++;
                    // The size a zip entry declares is the sender's word: the copy itself stops at the limit (a zip bomb).
                    Stream? unpacked;
                    try
                    {
                        unpacked = e.Length > MailImporter.MaxMessageBytes ? null : await SpoolAsync(e.Open(), leaveOpen: false, ct);
                    }
                    catch (Exception x) when (x is InvalidDataException or NotSupportedException)
                    {
                        // Damaged, or packed in a way we cannot open (a password): the other messages of the file are imported (BUG-565).
                        await ErrorAsync(e.FullName, null, "unreadable", null, ct);
                        continue;
                    }

                    await using var body = unpacked;
                    if (body is null)
                    {
                        await ErrorAsync(e.FullName, null, "too_large", null, ct);
                        continue;
                    }

                    await ImportStreamAsync(access, labels, fileKey + e.FullName, body, null, fileLabel, null, ct);
                }
            }
            else
            {
                _total = 1;
                input.Position = 0;
                await using var body = await SpoolAsync(input, leaveOpen: true, ct);
                if (body is null)
                {
                    await ErrorAsync(job.FileName, null, "too_large", null, ct); // the whole upload was read into memory (BUG-281)
                }
                else
                {
                    await ImportStreamAsync(access, labels, fileKey + "0", body, null, fileLabel, null, ct);
                }
            }

            if (_total == 0 && _failed == 0)
            {
                throw new ImportFailedException("import_file_empty"); // not "done": the person took it for their mail being here (BUG-694)
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    private async Task RunMboxAsync(MailboxAccess access, ImportLabels labels, Stream mbox, string keyPrefix, IReadOnlyList<string> label, CancellationToken ct)
    {
        // Each message in a temporary file, never in memory: up to MaxMessageBytes in a worker of a few hundred MB (BUG-281).
        await foreach (var entry in Mbox.ReadAsync(mbox, MailImporter.MaxMessageBytes, BlobStore.TempFile, ct))
        {
            _total++;
            if (entry.TooLarge)
            {
                await ErrorAsync(_folder, entry.Offset, "too_large", null, ct);
                await BeatAsync(force: false, ct);
                continue;
            }

            await using var body = entry.Body!;
            await ImportStreamAsync(access, labels, keyPrefix + entry.Offset, body, entry.SeparatorDate, label, entry.Offset, ct);
        }
    }

    private static bool IsZip(Stream s)
    {
        Span<byte> head = stackalloc byte[4];
        var n = s.Read(head);
        s.Position = 0;
        return n == 4 && head[0] == 'P' && head[1] == 'K' && head[2] == 3 && head[3] == 4;
    }

    /// <summary>
    /// One message of an import file in a temporary file, at most <see cref="MailImporter.MaxMessageBytes"/> (null when larger);
    /// LF line ends become CRLF when the message has no CRLF at all (files saved on Unix). Disposes <paramref name="source"/>
    /// unless <paramref name="leaveOpen"/>.
    /// </summary>
    internal static async Task<Stream?> SpoolAsync(Stream source, bool leaveOpen, CancellationToken ct)
    {
        var copy = BlobStore.TempFile();
        var crlf = false;
        var lf = false;
        try
        {
            var buffer = new byte[81920];
            long total = 0;
            var lastCr = false;
            int n;
            while ((n = await source.ReadAsync(buffer, ct)) > 0)
            {
                total += n;
                if (total > MailImporter.MaxMessageBytes)
                {
                    await copy.DisposeAsync();
                    return null;
                }

                var span = buffer.AsSpan(0, n);
                if (!crlf)
                {
                    crlf = (lastCr && span[0] == '\n') || span.IndexOf("\r\n"u8) >= 0;
                    lf |= span.IndexOf((byte)'\n') >= 0;
                }

                lastCr = span[^1] == '\r';
                await copy.WriteAsync(buffer.AsMemory(0, n), ct);
            }
        }
        catch
        {
            await copy.DisposeAsync();
            throw;
        }
        finally
        {
            if (!leaveOpen)
            {
                await source.DisposeAsync();
            }
        }

        copy.Position = 0;
        if (crlf || !lf)
        {
            return copy;
        }

        // mbox files use LF; stored mail uses CRLF.
        await using (copy)
        {
            var converted = BlobStore.TempFile();
            var buffer = new byte[81920];
            var output = new byte[2 * buffer.Length];
            int n;
            while ((n = await copy.ReadAsync(buffer, ct)) > 0)
            {
                var o = 0;
                foreach (var b in buffer.AsSpan(0, n))
                {
                    if (b == '\n')
                    {
                        output[o++] = (byte)'\r';
                    }

                    output[o++] = b;
                }

                await converted.WriteAsync(output.AsMemory(0, o), ct);
            }

            converted.Position = 0;
            return converted;
        }
    }

    private async Task ImportStreamAsync(MailboxAccess access, ImportLabels labels, string key, Stream content, DateTimeOffset? separatorDate,
        IReadOnlyList<string> fileLabel, long? position, CancellationToken ct)
    {
        MimeMessage parsed;
        try
        {
            parsed = MimeMessage.Parse(content);
            content.Position = 0;
        }
        catch (Exception e) when (e is FormatException or InvalidDataException or ArgumentException)
        {
            await ErrorAsync(job.FileName, position, "unreadable", null, ct);
            return;
        }

        var state = ImportMapping.MboxState(parsed);
        var user = new List<IReadOnlyList<string>>(state.User);
        if (!state.HasLabels)
        {
            user.Add(fileLabel); // no labels in the file: everything under a label named after it
        }

        await ImportOneAsync(access, labels, job.FileName, position, new ImportItem(key, content, separatorDate ?? parsed.Date, state.System, user,
            state.Seen, state.Answered, state.Forwarded), ct);
        await BeatAsync(force: false, ct);
    }

    // ---- shared ----

    private async Task ImportOneAsync(MailboxAccess access, ImportLabels labels, string? folder, long? uid, ImportItem item, CancellationToken ct)
    {
        try
        {
            var (outcome, code) = await _importer.ImportAsync(access, item, labels, ct);
            switch (outcome)
            {
                case ImportOutcome.Imported or ImportOutcome.Merged:
                    _imported++;
                    break;
                case ImportOutcome.Skipped:
                    _skipped++;
                    break;
                default:
                    await ErrorAsync(folder, uid, code ?? "import_failed", null, ct);
                    break;
            }
        }
        catch (Exception e) when (e is not OperationCanceledException and not ImportCancelledException)
        {
            sp.GetRequiredService<ILogger<ImportWorker>>().LogWarning(e, "Import {Job}: message {Folder}/{Uid} failed", job.Id, folder, uid);
            _db.ChangeTracker.Clear();
            await ErrorAsync(folder, uid, "import_failed", e.GetType().Name, ct);
        }
    }

    private async Task ErrorAsync(string? folder, long? uid, string code, string? detail, CancellationToken ct)
    {
        _failed++;
        // Rows of an earlier run of this job count too (a lost lease starts a new run).
        _storedErrors ??= await _db.ImportErrors.IgnoreQueryFilters().CountAsync(e => e.JobId == job.Id, ct);
        if (_storedErrors >= ImportLimits.MaxStoredErrors)
        {
            return;
        }

        _storedErrors++;
        _db.ImportErrors.Add(new ImportError
        {
            // Both come from the source (an IMAP answer up to 64 KB, a Graph id): cut to the columns, or the row is not saved (BUG-232).
            TenantId = job.TenantId, JobId = job.Id, Folder = TextCut.At(folder, 1000), Uid = uid, Code = code,
            Detail = TextCut.At(detail, 2000),
            OccurredAt = DateTimeOffset.UtcNow,
        });
        await _db.SaveChangesAsync(ct);
        _db.ChangeTracker.Clear();
    }

    /// <summary>Saves progress, renews the lease and stops when the job was cancelled meanwhile.</summary>
    private async Task BeatAsync(bool force, CancellationToken ct)
    {
        if (!force && DateTimeOffset.UtcNow - _lastBeat < TimeSpan.FromSeconds(2))
        {
            return;
        }

        _lastBeat = DateTimeOffset.UtcNow;
        var status = await _db.ImportJobs.IgnoreQueryFilters().Where(j => j.Id == job.Id).Select(j => j.Status).FirstAsync(ct);
        if (status == JobStatus.Cancelled)
        {
            throw new ImportCancelledException();
        }

        await _db.ImportJobs.IgnoreQueryFilters().Where(j => j.Id == job.Id).ExecuteUpdateAsync(j => j
            .SetProperty(x => x.Total, _total).SetProperty(x => x.Imported, _imported).SetProperty(x => x.Skipped, _skipped)
            .SetProperty(x => x.Failed, _failed).SetProperty(x => x.CurrentFolder, _folder).SetProperty(x => x.Report, ReportJson())
            .SetProperty(x => x.LockedUntil, DateTimeOffset.UtcNow + ImportWorker.Lease), ct);
    }

    public async Task FinishAsync(string? error, CancellationToken ct)
    {
        _db.ChangeTracker.Clear();
        // The password is kept only while the job can still run (PROMPT 8.1: no secrets lying around).
        await _db.ImportJobs.IgnoreQueryFilters().Where(j => j.Id == job.Id && j.Status == JobStatus.Running).ExecuteUpdateAsync(j => j
            .SetProperty(x => x.Status, error is null ? JobStatus.Done : JobStatus.Failed).SetProperty(x => x.Error, error)
            .SetProperty(x => x.Total, _total).SetProperty(x => x.Imported, _imported).SetProperty(x => x.Skipped, _skipped)
            .SetProperty(x => x.Failed, _failed).SetProperty(x => x.FinishedAt, DateTimeOffset.UtcNow).SetProperty(x => x.LockedUntil, (DateTimeOffset?)null)
            .SetProperty(x => x.Report, ReportJson())
            .SetProperty(x => x.PasswordCipher, (byte[]?)null), ct);
    }
}
