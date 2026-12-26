using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using BlueMail.Domain.Compliance;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BlueMail.Application.Features.Compliance;

/// <summary>
/// Background compliance work (PROMPT 8: long work outside HTTP): builds exports (claimed with a lease, like the other
/// job queues), applies DELETE_AFTER retention, removes for good what holds and KEEP_MIN no longer keep, and deletes
/// expired export files.
/// </summary>
public sealed class ComplianceWorker(IServiceScopeFactory scopes, ILogger<ComplianceWorker> log) : BackgroundService
{
    /// <summary>How long a claimed export is this worker's without a sign of life (shorter in a test).</summary>
    public TimeSpan Lease { get; init; } = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan ExportLifetime = TimeSpan.FromDays(7);
    public static readonly TimeSpan HousekeepingEvery = TimeSpan.FromHours(1);
    private DateTimeOffset _lastHousekeeping = DateTimeOffset.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (DateTimeOffset.UtcNow - _lastHousekeeping > HousekeepingEvery)
                {
                    _lastHousekeeping = DateTimeOffset.UtcNow;
                    await HousekeepingAsync(stoppingToken);
                }

                if (!await RunExportOnceAsync(stoppingToken))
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
                log.LogError(ex, "Compliance loop failed");
                await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
            }
        }
    }

    public async Task<bool> RunExportOnceAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var claimed = await db.Database.SqlQuery<Guid>($"""
            UPDATE compliance.data_exports SET status = 'RUNNING', started_at = coalesce(started_at, now()), locked_until = now() + {Lease}
            WHERE id = (SELECT id FROM compliance.data_exports
                        WHERE status = 'QUEUED' OR (status = 'RUNNING' AND locked_until < now())
                        ORDER BY created_at FOR UPDATE SKIP LOCKED LIMIT 1)
            RETURNING id AS value
            """).ToListAsync(ct);
        if (claimed.Count == 0)
        {
            return false;
        }

        var export = await db.DataExports.IgnoreQueryFilters().AsNoTracking().FirstAsync(e => e.Id == claimed[0], ct);
        var path = Path.Combine(Path.GetTempPath(), "bm-export-" + export.Id.ToString("N") + ".zip");
        using var ended = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var lease = KeepLeaseAsync(export.Id, ended.Token);
        try
        {
            var incomplete = await BuildAsync(scope.ServiceProvider, export, path, ct);
            var exports = scope.ServiceProvider.GetRequiredService<ExportStore>();
            // From here on something may be stored: housekeeping removes it when the job does not end well (BUG-524).
            await db.DataExports.IgnoreQueryFilters().Where(e => e.Id == export.Id).ExecuteUpdateAsync(e => e.SetProperty(x => x.Chunks, 1), ct);
            var chunks = await exports.PutFileAsync(export.TenantId, export.Id, path, ct);
            string sha;
            await using (var f = File.OpenRead(path))
            {
                sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(f, ct));
            }

            var size = new FileInfo(path).Length;
            // Only a job still running is done: one cancelled meanwhile (its person erased, BUG-276) keeps no files.
            var finished = await db.DataExports.IgnoreQueryFilters().Where(e => e.Id == export.Id && e.Status == JobStatus.Running).ExecuteUpdateAsync(e => e
                .SetProperty(x => x.Status, JobStatus.Done).SetProperty(x => x.Error, incomplete ? "export_incomplete" : null).SetProperty(x => x.Chunks, chunks).SetProperty(x => x.SizeBytes, size).SetProperty(x => x.Sha256, sha)
                .SetProperty(x => x.FinishedAt, DateTimeOffset.UtcNow).SetProperty(x => x.ExpiresAt, DateTimeOffset.UtcNow + ExportLifetime)
                .SetProperty(x => x.LockedUntil, (DateTimeOffset?)null), ct);
            if (finished == 0 && !await db.DataExports.IgnoreQueryFilters().AnyAsync(e => e.Id == export.Id && e.Status == JobStatus.Done, ct))
            {
                // Not those of an export another worker finished meanwhile: they have the same names.
                await exports.DeleteAsync(export.TenantId, export.Id, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogError(ex, "Export {Export} failed", export.Id);
            await db.DataExports.IgnoreQueryFilters().Where(e => e.Id == export.Id && e.Status == JobStatus.Running).ExecuteUpdateAsync(e => e // a cancelled one stays so
                .SetProperty(x => x.Status, JobStatus.Failed).SetProperty(x => x.Error, "export_failed").SetProperty(x => x.FinishedAt, DateTimeOffset.UtcNow), ct);
        }
        finally
        {
            await ended.CancelAsync();
            await lease;
            File.Delete(path);
        }

        return true;
    }

    /// <summary>
    /// Renews the lease while the export runs: the run itself does so only between messages, and searching a large tenant or
    /// storing a large file outlives the lease, which would let another worker build the same export.
    /// </summary>
    private async Task KeepLeaseAsync(Guid export, CancellationToken ended)
    {
        while (true)
        {
            try
            {
                await Task.Delay(Lease / 5, ended);
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().DataExports.IgnoreQueryFilters()
                    .Where(e => e.Id == export && e.Status == JobStatus.Running)
                    .ExecuteUpdateAsync(e => e.SetProperty(x => x.LockedUntil, DateTimeOffset.UtcNow + Lease), ended);
            }
            catch (OperationCanceledException) when (ended.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Export {Export}: the lease was not renewed", export);
            }
        }
    }

    /// <summary>True when the file lacks something; its INCOMPLETE.txt says what.</summary>
    private async Task<bool> BuildAsync(IServiceProvider sp, DataExport export, string path, CancellationToken ct)
    {
        var db = sp.GetRequiredService<BlueMailDbContext>();
        var builder = sp.GetRequiredService<ExportBuilder>();
        var done = 0;
        var lastBeat = DateTimeOffset.UtcNow;
        async Task Tick()
        {
            done++;
            if (DateTimeOffset.UtcNow - lastBeat > TimeSpan.FromSeconds(2))
            {
                lastBeat = DateTimeOffset.UtcNow;
                await db.DataExports.IgnoreQueryFilters().Where(e => e.Id == export.Id).ExecuteUpdateAsync(e => e
                    .SetProperty(x => x.Done, done).SetProperty(x => x.LockedUntil, DateTimeOffset.UtcNow + Lease), ct);
            }
        }

        await using var file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.Asynchronous);
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
        {
            switch (export.Kind)
            {
                case ExportKind.UserData:
                    await builder.UserDataAsync(zip, export.TenantId, export.SubjectUserId!.Value, "", Tick, ct);
                    await builder.FinishAsync(zip, ct);
                    break;
                case ExportKind.Tenant:
                    await builder.TenantAsync(zip, export.TenantId, Tick, ct);
                    await builder.FinishAsync(zip, ct);
                    break;
                case ExportKind.EDiscovery:
                    {
                        var scope = sp.GetRequiredService<ComplianceScope>();
                        var store = sp.GetRequiredService<PgMailStore>();
                        var node = await scope.ParseAsync(export.TenantId, export.Query, ct);
                        var boxes = JsonSerializer.Deserialize<List<Guid>>(export.Mailboxes) ?? [];
                        var (hits, more) = await HitsAsync(store, export.TenantId, boxes.Count > 0 ? boxes : null, node, ExportBuilder.MaxEDiscoveryMessages, ct);
                        await db.DataExports.IgnoreQueryFilters().Where(e => e.Id == export.Id).ExecuteUpdateAsync(e => e.SetProperty(x => x.Total, hits.Count), ct);
                        await builder.EDiscoveryAsync(zip, export, hits, more, Tick, ct);
                        break;
                    }
            }
        }

        await db.DataExports.IgnoreQueryFilters().Where(e => e.Id == export.Id).ExecuteUpdateAsync(e => e.SetProperty(x => x.Done, done), ct);
        return builder.Incomplete;
    }

    /// <summary>The newest <paramref name="max"/> messages that match, hidden ones too, and whether there are more.</summary>
    internal static async Task<(IReadOnlyList<ComplianceHit> Hits, bool More)> HitsAsync(PgMailStore store, Guid tenant, IReadOnlyCollection<Guid>? mailboxes,
        MailStore.Search.SearchNode? node, int max, CancellationToken ct)
    {
        var hits = new List<ComplianceHit>();
        while (true)
        {
            (DateTimeOffset, Guid)? after = hits.Count == 0 ? null : (hits[^1].ReceivedAt, hits[^1].MessageId);
            var page = await store.ComplianceSearchAsync(tenant, mailboxes, node, null, includeHidden: true, after, Math.Min(5000, max - hits.Count + 1), ct);
            hits.AddRange(page);
            if (hits.Count > max)
            {
                hits.RemoveRange(max, hits.Count - max);
                return (hits, true);
            }

            if (page.Count == 0)
            {
                return (hits, false);
            }
        }
    }

    /// <summary>Retention, final removal of released mail, expired export files.</summary>
    public async Task HousekeepingAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<BlueMailDbContext>();
        var store = sp.GetRequiredService<PgMailStore>();
        var compliance = sp.GetRequiredService<ComplianceScope>();

        foreach (var rule in await db.RetentionRules.IgnoreQueryFilters().AsNoTracking()
                     .Where(r => r.Action == RetentionAction.DeleteAfter && r.IsEnabled && r.DeletedAt == null).ToListAsync(ct))
        {
            var removed = 0;
            try
            {
                var node = await compliance.ParseAsync(rule.TenantId, rule.Query, ct);
                var mailboxes = await compliance.MailboxesAsync(rule.TenantId, null, rule.OrgUnitId, ct);
                var hits = await store.ComplianceSearchAsync(rule.TenantId, mailboxes, node, DateTimeOffset.UtcNow.AddDays(-rule.Days), includeHidden: false, null, 5000, ct);
                foreach (var g in hits.GroupBy(h => h.MailboxId))
                {
                    try
                    {
                        // The expunge itself keeps held messages and those inside KEEP_MIN (docs/00 D22).
                        removed += (await store.ApplyAsync(PgMailStore.SystemAccess(rule.TenantId, g.Key), g.Select(h => h.MessageId).ToList(),
                            new MessageChange { Expunge = true }, ct)).Messages;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                    {
                        log.LogError(ex, "Retention rule {Rule} failed in mailbox {Mailbox}; again at the next run", rule.Id, g.Key); // the others go on (BUG-499)
                    }
                }
            }
            catch (Application.Common.AppException ex)
            {
                log.LogWarning("Retention rule {Rule} skipped: {Code}", rule.Id, ex.Code);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // E.g. a search past the database's time limit: it stopped the rules of every organisation after it, and the removal of
                // released mail and of expired exports, at every run (BUG-499).
                log.LogError(ex, "Retention rule {Rule} failed; again at the next run", rule.Id);
                continue;
            }

            await db.RetentionRules.IgnoreQueryFilters().Where(r => r.Id == rule.Id).ExecuteUpdateAsync(r => r
                .SetProperty(x => x.LastRunAt, DateTimeOffset.UtcNow).SetProperty(x => x.LastRunDeleted, removed), ct);
        }

        try
        {
            var failed = new Dictionary<Guid, Exception>();
            int failedBefore;
            do
            {
                failedBefore = failed.Count;
                await store.ExpungeReleasedAsync(20_000, failed, ct);
            }
            while (failed.Count > failedBefore); // one that failed may have taken the others' places

            foreach (var (mailbox, ex) in failed)
            {
                log.LogError(ex, "Released mail of mailbox {Mailbox} could not be removed; the others' was, this one again at the next run", mailbox);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogError(ex, "Released mail could not be removed; again at the next run"); // the expired exports below still go
        }

        var exports = sp.GetRequiredService<ExportStore>();
        foreach (var e in await db.DataExports.IgnoreQueryFilters().Where(e => e.Chunks > 0
                         && ((e.Status == JobStatus.Done && e.ExpiresAt < DateTimeOffset.UtcNow) || e.Status == JobStatus.Failed || e.Status == JobStatus.Cancelled))
                     .OrderBy(e => e.ExpiresAt).Take(100).ToListAsync(ct))
        {
            try
            {
                await exports.DeleteAsync(e.TenantId, e.Id, ct);
                await db.DataExports.IgnoreQueryFilters().Where(x => x.Id == e.Id).ExecuteUpdateAsync(x => x.SetProperty(y => y.Chunks, 0), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogError(ex, "The files of export {Export} could not be removed; again at the next run", e.Id);
            }
        }
    }
}
