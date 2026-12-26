using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BlueMail.Application.Features.Mail;

/// <summary>
/// Snooze (PROMPT 6.5): the conversation leaves the Inbox for "Snoozed"; at the chosen time, or as soon as a new
/// message arrives in it, it comes back to the top of the Inbox, unread. One active snooze per conversation (DB rule).
/// </summary>
public sealed class SnoozeService(BlueMailDbContext db, PgMailStore store)
{
    public async Task SnoozeAsync(MailboxAccess access, IReadOnlyCollection<Guid> threadIds, DateTimeOffset until, CancellationToken ct)
    {
        // Conversations of this mailbox only, one row each: a row was added for any ID and kept for ever, so made-up IDs (500 a
        // request) or snoozing the same conversation again and again filled the table (BUG-386).
        var wanted = threadIds.Distinct().Take(500).ToList();
        var threads = await db.Messages.IgnoreQueryFilters().AsNoTracking()
            .Where(m => m.TenantId == access.TenantId && m.MailboxId == access.MailboxId && wanted.Contains(m.ThreadId) && m.ExpungedAt == null)
            .Select(m => m.ThreadId).Distinct().ToListAsync(ct);
        foreach (var thread in threads)
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);

            // One after the other, and one row per conversation of the mailbox: two at once hit the unique index, and a colleague's
            // earlier snooze in a shared mailbox woke what was put off until later (BUG-582).
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtextextended({0}, 0))", ["snooze:" + thread.ToString("N")], ct);
            await db.Snoozes.IgnoreQueryFilters().Where(s => s.MailboxId == access.MailboxId && s.ThreadId == thread).ExecuteDeleteAsync(ct);
            db.Snoozes.Add(new Snooze
            {
                Id = Guid.NewGuid(), TenantId = access.TenantId, UserId = access.ActorUserId, MailboxId = access.MailboxId, ThreadId = thread, UntilAt = until.ToUniversalTime(),
                Status = SnoozeStatus.Active, CreatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            db.ChangeTracker.Clear();
        }

        // What is in the Inbox leaves it; of a conversation with nothing there, its newest message. Not its deleted, archived or sent mail:
        // all of it came "back" to the Inbox later (BUG-625).
        var live = await LiveAsync(access, threadIds, ct);
        var inbox = (await store.InSystemLabelsAsync(access, live.Select(m => m.Id).ToList(), [SystemLabels.Inbox], ct)).ToHashSet();
        var ids = live.GroupBy(m => m.Thread)
            .SelectMany(g => g.Any(m => inbox.Contains(m.Id)) ? g.Where(m => inbox.Contains(m.Id)) : g.Where(m => !m.Draft).OrderByDescending(m => m.At).Take(1))
            .Select(m => m.Id).ToList();
        await store.ApplyAsync(access, ids, new MessageChange { AddSystem = [SystemLabels.Snoozed], RemoveSystem = [SystemLabels.Inbox] }, ct);
    }

    /// <summary>Unsnooze now (by the user, at the time, or because new mail arrived): back in the Inbox, newest message unread.</summary>
    /// <param name="dueOnly">Only snoozes whose time has come: not one the person put off again since the due ones were read.</param>
    public async Task WakeAsync(MailboxAccess access, IReadOnlyCollection<Guid> threadIds, SnoozeStatus status, CancellationToken ct, bool dueOnly = false)
    {
        var active = await db.Snoozes.IgnoreQueryFilters()
            .Where(s => s.MailboxId == access.MailboxId && threadIds.Contains(s.ThreadId) && s.Status == SnoozeStatus.Active
                        && (!dueOnly || s.UntilAt <= DateTimeOffset.UtcNow)).Select(s => s.Id).ToListAsync(ct);
        if (active.Count == 0)
        {
            return; // another worker or request already did it
        }

        var snoozed = await store.InSystemLabelsAsync(access, await store.ResolveMessagesAsync(access, threadIds, [], ct), [SystemLabels.Snoozed], ct);
        var live = await LiveAsync(access, threadIds, ct);
        var back = live.Where(m => snoozed.Contains(m.Id)).ToList(); // nothing when it was deleted meanwhile: it stays deleted (BUG-625)
        var threads = back.Select(m => m.Thread).ToHashSet();
        var latest = live.Where(m => !m.Draft && threads.Contains(m.Thread)).GroupBy(m => m.Thread).Select(g => g.MaxBy(m => m.At)!.Id).ToList();

        // Unread before it moves: when the move fails and is tried again, "snoozed" still says what to do.
        await store.ApplyAsync(access, latest, new MessageChange { Seen = false }, ct);
        await store.ApplyAsync(access, snoozed.Except(back.Select(m => m.Id)).ToList(), new MessageChange { RemoveSystem = [SystemLabels.Snoozed] }, ct);
        await store.ApplyAsync(access, back.Select(m => m.Id).ToList(), new MessageChange { RemoveSystem = [SystemLabels.Snoozed], AddSystem = [SystemLabels.Inbox] }, ct);

        // Last: marked first, an error or a stop in between left the conversation in Snoozed for ever (BUG-495). By id: one snoozed again
        // meanwhile is another row.
        await db.Snoozes.IgnoreQueryFilters().Where(s => active.Contains(s.Id) && s.Status == SnoozeStatus.Active)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, status).SetProperty(x => x.WokenAt, DateTimeOffset.UtcNow), ct);
    }

    private sealed record ThreadMessage(Guid Id, Guid Thread, DateTimeOffset At, bool Draft);

    /// <summary>The messages of the conversations that are not in Trash or Spam.</summary>
    private async Task<List<ThreadMessage>> LiveAsync(MailboxAccess access, IReadOnlyCollection<Guid> threadIds, CancellationToken ct)
    {
        var wanted = threadIds.ToList();
        var all = await db.Messages.IgnoreQueryFilters().AsNoTracking()
            .Where(m => m.TenantId == access.TenantId && m.MailboxId == access.MailboxId && wanted.Contains(m.ThreadId) && m.DeletedAt == null && m.ExpungedAt == null)
            .Select(m => new ThreadMessage(m.Id, m.ThreadId, m.ReceivedAt, m.Draft)).ToListAsync(ct);
        var binned = (await store.InSystemLabelsAsync(access, all.Select(m => m.Id).ToList(), [SystemLabels.Trash, SystemLabels.Spam], ct)).ToHashSet();
        return all.Where(m => !binned.Contains(m.Id)).ToList();
    }

    /// <summary>New mail in a snoozed conversation brings it back at once.</summary>
    public async Task WakeOnNewMailAsync(Guid tenant, Guid mailboxId, Guid threadId, CancellationToken ct)
    {
        if (await db.Snoozes.IgnoreQueryFilters().AnyAsync(s => s.MailboxId == mailboxId && s.ThreadId == threadId && s.Status == SnoozeStatus.Active, ct))
        {
            await WakeAsync(PgMailStore.SystemAccess(tenant, mailboxId), [threadId], SnoozeStatus.Woken, ct);
        }
    }
}

/// <summary>
/// Background mailbox housekeeping in the API process: wakes due snoozes (claimed with SKIP LOCKED so several
/// instances share the work). Purging Trash/Spam and collecting blobs are Hangfire jobs (Jobs/PeriodicJobs).
/// </summary>
public sealed class MailMaintenanceWorker(IServiceScopeFactory scopes, ILogger<MailMaintenanceWorker> log) : BackgroundService
{
    public static readonly TimeSpan TrashRetention = TimeSpan.FromDays(30);

    private DateTimeOffset _lastHoldSync = DateTimeOffset.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await WakeDueAsync(stoppingToken);
                if (DateTimeOffset.UtcNow - _lastHoldSync > TimeSpan.FromHours(6))
                {
                    _lastHoldSync = DateTimeOffset.UtcNow;
                    await using var scope = scopes.CreateAsyncScope();
                    foreach (var e in scope.ServiceProvider.GetServices<BlueId.IExternalLegalHold>())
                    {
                        await e.SyncAllAsync(stoppingToken); // renew BlueID's legal-hold records, retry failed ones
                    }

                    // BlueAdmin's requests and operations are kept 7 days (contract 8).
                    var cutoff = DateTimeOffset.UtcNow - AdminCenter.CenterOperations.Keep;
                    await scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>().CenterRequests.IgnoreQueryFilters()
                        .Where(r => r.CreatedAt < cutoff).ExecuteDeleteAsync(stoppingToken);
                }

                await Task.Delay(TimeSpan.FromSeconds(15), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Mail maintenance failed");
                await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
            }
        }
    }

    /// <summary>
    /// Wakes every snooze that is due; returns how many. Two instances doing the same one at once put it in the same place. One that
    /// fails is tried again in five minutes and holds up nobody else's (BUG-495).
    /// </summary>
    public async Task<int> WakeDueAsync(CancellationToken ct)
    {
        var woken = 0;
        while (true)
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            var due = await db.Snoozes.IgnoreQueryFilters().AsNoTracking().Where(s => s.Status == SnoozeStatus.Active && s.UntilAt <= DateTimeOffset.UtcNow)
                .OrderBy(s => s.UntilAt).Take(50).ToListAsync(ct);
            if (due.Count == 0)
            {
                return woken;
            }

            var service = scope.ServiceProvider.GetRequiredService<SnoozeService>();
            foreach (var s in due)
            {
                try
                {
                    await service.WakeAsync(PgMailStore.SystemAccess(s.TenantId, s.MailboxId), [s.ThreadId], SnoozeStatus.Woken, ct, dueOnly: true);
                    woken++;
                }
                catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    log.LogError(e, "Snooze {Snooze} did not wake; again in five minutes", s.Id);
                    var again = DateTimeOffset.UtcNow.AddMinutes(5);
                    await db.Snoozes.IgnoreQueryFilters().Where(x => x.Id == s.Id && x.Status == SnoozeStatus.Active)
                        .ExecuteUpdateAsync(x => x.SetProperty(y => y.UntilAt, again), ct);
                }
            }
        }
    }
}

public sealed record SnoozedDto(Guid ThreadId, DateTimeOffset UntilAt);

public sealed record ListSnoozedQuery(Guid? MailboxId) : MediatR.IRequest<IReadOnlyList<SnoozedDto>>;

public sealed class ListSnoozedHandler(MailboxOpener opener, BlueMailDbContext db) : MediatR.IRequestHandler<ListSnoozedQuery, IReadOnlyList<SnoozedDto>>
{
    public async Task<IReadOnlyList<SnoozedDto>> Handle(ListSnoozedQuery q, CancellationToken ct)
    {
        var access = await opener.OpenAsync(q.MailboxId, ct);
        access.Require(MailboxRights.Read); // a member with "send as" only does not see the mailbox's threads (BUG-234)
        return await db.Snoozes.IgnoreQueryFilters().AsNoTracking().Where(s => s.MailboxId == access.MailboxId && s.Status == SnoozeStatus.Active)
            .OrderBy(s => s.UntilAt).Take(1000).Select(s => new SnoozedDto(s.ThreadId, s.UntilAt)).ToListAsync(ct);
    }
}
