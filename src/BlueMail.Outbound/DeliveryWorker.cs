using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using BlueMail.Application.Features.Sending;
using BlueMail.Dns;
using BlueMail.Domain.Admin;
using BlueMail.Domain.Common;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using BlueMail.Protocols.Smtp;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Outbound;

public sealed record OutboundOptions
{
    public required string Helo { get; init; }
    public int SmtpPort { get; init; } = 25;
    public int BatchSize { get; init; } = 100;
    public int MaxParallelDomains { get; init; } = 32;
    public TimeSpan Lease { get; init; } = TimeSpan.FromMinutes(15);
    public bool UseIpv6 { get; init; }

    /// <summary>A message whose content is on its way when the process stops may take this much longer (less than the host's stop limit).</summary>
    public TimeSpan StopGrace { get; init; } = TimeSpan.FromSeconds(40);

    /// <summary>A server that has not answered for this long gives its turn to others while it is waited for.</summary>
    public TimeSpan SilentAfter { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a connected server is kept waiting for a turn and for memory; then the message is put back.</summary>
    public TimeSpan Patience { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Relay everything through this host instead of MX (PROMPT 2.4 smarthost), "host:port".</summary>
    public string? Smarthost { get; init; }

    /// <summary>DANE for SMTP (RFC 7672): validate DNSSEC and use TLSA records of MX hosts. Env BM_DANE (default on).</summary>
    public bool Dane { get; init; } = true;

    /// <summary>
    /// MX hosts that resolve to private, loopback or other non-public addresses may be used (dev and test networks only).
    /// Env BM_OUTBOUND_PRIVATE_MX=allow; off by default (BUG-309).
    /// </summary>
    public bool AllowPrivateMx { get; init; }

    /// <summary>Test hook: time source.</summary>
    public Func<DateTimeOffset> Clock { get; init; } = () => DateTimeOffset.UtcNow;
}

internal sealed record Claimed(long Id, Guid MessageId, Guid TenantId, string Rcpt, string Domain, int Attempts, string? LastMx);

/// <summary>
/// Delivers the outbound queue (PROMPT 2.4). Recipients are claimed with a lease (UPDATE ... locked_until ...
/// FOR UPDATE SKIP LOCKED), so any number of workers can run; a crashed worker's lease expires and the recipient
/// is taken again. The outcome is written right after the remote server answers, per recipient.
/// </summary>
public sealed class DeliveryWorker(
    IServiceScopeFactory scopes,
    MxResolver mx,
    MtaStsResolver sts,
    DnsClient dns,
    OutboundOptions options,
    SendingIps sources,
    Verp verp,
    DnssecValidator dnssec,
    ILogger<DeliveryWorker> log) : IDisposable
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _domainSlots = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _domainBackoff = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _domainRate = new(StringComparer.OrdinalIgnoreCase);
    private List<DestinationLimit>? _limits;

    private readonly SemaphoreSlim _turns = new(options.MaxParallelDomains);

    public void Dispose() => _turns.Dispose();

    private DateTimeOffset _lastOwed;
    private Task _owed = Task.CompletedTask;
    private DateTimeOffset _lastRenewed;

    /// <summary>Recipients claimed and not settled yet, with their domains.</summary>
    private readonly ConcurrentDictionary<long, string> _held = new();

    /// <summary>One pass over due recipients. Returns how many recipients were attempted.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var (count, done) = await StartAsync(ct);
        await done;
        return count;
    }

    /// <summary>
    /// Claims due recipients and starts their delivery without waiting for it: <paramref name="ct"/> stops both. One silent server held
    /// the pass, and with it everyone's mail, for minutes.
    /// </summary>
    internal async Task<(int Count, Task Done)> StartAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        _limits ??= await db.DestinationLimits.AsNoTracking().ToListAsync(ct);
        var now = options.Clock();
        await RenewLeasesAsync(db, now, ct);
        if (now - _lastOwed >= TimeSpan.FromMinutes(1) && _owed.IsCompleted)
        {
            _lastOwed = now;
            _owed = Task.Run(() => SendOwedAsync(ct), CancellationToken.None); // beside the mail: a notice may wait long for memory
        }

        if (_held.Count >= options.BatchSize * 10)
        {
            return (0, _owed);
        }

        // A domain with enough of its mail waiting for a connection here gets no more for now: the others have their turn.
        var full = _held.Values.GroupBy(d => d, StringComparer.Ordinal).Where(g => g.Count() >= 2 * Math.Max(1, LimitFor(g.Key).MaxConnections)).Select(g => g.Key).ToArray();
        var batch = await db.Database.SqlQuery<ClaimedRow>($"""
            UPDATE mta.outbound_recipients r SET locked_until = {now + options.Lease}
            WHERE r.id IN (
                SELECT id FROM mta.outbound_recipients
                WHERE status IN ('QUEUED', 'DEFERRED') AND next_attempt_at <= {now} AND (locked_until IS NULL OR locked_until < {now})
                    AND domain <> ALL ({full})
                ORDER BY next_attempt_at
                LIMIT {options.BatchSize}
                FOR UPDATE SKIP LOCKED)
            RETURNING r.id, r.outbound_message_id AS message_id, r.tenant_id, r.rcpt, r.domain, r.attempts, r.next_attempt_at, r.last_mx -- snake_case: the naming convention applies to SqlQuery types
            """).ToListAsync(ct);
        if (batch.Count == 0)
        {
            return (0, _owed);
        }

        // The rest of a domain's mail stays free: a hundred each of ten domains with silent servers were all that is held at a time.
        var kept = batch.GroupBy(b => b.Domain, StringComparer.Ordinal)
            .SelectMany(d => d.GroupBy(b => b.MessageId).OrderBy(m => m.Min(b => b.NextAttemptAt)).Take(ShareOf(d.Key)).SelectMany(m => m)).ToList();
        if (kept.Count < batch.Count)
        {
            var free = batch.Except(kept).Select(b => b.Id).ToArray();
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE mta.outbound_recipients SET locked_until = NULL WHERE id = ANY ({free}) AND status IN ('QUEUED', 'DEFERRED')", ct);
            batch = kept;
        }

        batch.ForEach(b => _held[b.Id] = b.Domain);

        var groups = batch.Select(b => new Claimed(b.Id, b.MessageId, b.TenantId, b.Rcpt, b.Domain, b.Attempts, b.LastMx))
            .GroupBy(c => (c.MessageId, c.Domain)).ToList();
        return (batch.Count, Task.WhenAll([_owed, .. groups.ConvertAll(g => Task.Run(() => DeliverClaimedAsync(g.Key.MessageId, g.Key.Domain, g.ToList(), ct), CancellationToken.None))]));
    }

    private async Task SendOwedAsync(CancellationToken ct)
    {
        try
        {
            await SendOwedNoticesAsync(ct);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogError(e, "Failure notices still owed could not be sent; trying again in a minute");
        }
    }

    private async Task DeliverClaimedAsync(Guid messageId, string domain, List<Claimed> rcpts, CancellationToken ct)
    {
        try
        {
            await DeliverGroupAsync(messageId, domain, rcpts, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogError(e, "Delivery of {Message} to {Domain} failed unexpectedly", messageId, domain);
            await CountFailureAsync(messageId, rcpts, ct);
        }
        finally
        {
            rcpts.ForEach(r => _held.TryRemove(r.Id, out _));
        }
    }

    /// <summary>
    /// What is still being delivered, or waits for its turn, stays ours: servers may take longer over a message than a lease lasts, and
    /// another worker (this one too) would send it a second time.
    /// </summary>
    private async Task RenewLeasesAsync(BlueMailDbContext db, DateTimeOffset now, CancellationToken ct)
    {
        if (now - _lastRenewed < options.Lease / 5)
        {
            return;
        }

        var ids = _held.Keys.ToArray();
        if (ids.Length > 0)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE mta.outbound_recipients SET locked_until = {now + options.Lease}
                WHERE id = ANY ({ids}) AND status IN ('QUEUED', 'DEFERRED') AND locked_until IS NOT NULL
                """, ct);
        }

        _lastRenewed = now;
    }

    /// <summary>
    /// An attempt that ended in an unexpected error (e.g. storage unreachable) is one like any other: only leaving its lease to expire
    /// meant every 15 minutes forever when the error lasts, never given up, and the sender never told (BUG-494).
    /// </summary>
    private async Task CountFailureAsync(Guid messageId, List<Claimed> rcpts, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            var msg = await db.OutboundMessages.AsNoTracking().IgnoreQueryFilters().FirstAsync(m => m.Id == messageId, ct);
            var outcome = Outcome.Deferred("451 4.3.0 local problem while sending", null, null, null);
            await RecordAsync(scope.ServiceProvider, msg, [.. (await UnrecordedAsync(db, rcpts, ct)).Select(r => (r, outcome))], ct);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogError(e, "The failed attempt for {Message} was not recorded; its lease expires", messageId); // the database itself is away
        }
    }

    /// <summary>Those of the claimed recipients whose outcome is not stored yet (storing it ends the lease).</summary>
    private static async Task<List<Claimed>> UnrecordedAsync(BlueMailDbContext db, List<Claimed> rcpts, CancellationToken ct)
    {
        var ids = rcpts.ConvertAll(r => r.Id);
        var open = await db.OutboundRecipients.IgnoreQueryFilters().Where(r => ids.Contains(r.Id) && r.LockedUntil != null
            && (r.Status == RecipientDeliveryStatus.Queued || r.Status == RecipientDeliveryStatus.Deferred)).Select(r => r.Id).ToListAsync(ct);
        return rcpts.FindAll(r => open.Contains(r.Id));
    }

    private sealed record ClaimedRow(long Id, Guid MessageId, Guid TenantId, string Rcpt, string Domain, int Attempts, DateTimeOffset NextAttemptAt, string? LastMx);

    /// <summary>Messages of one domain taken at once: enough for its connections, and for three seconds of its rate.</summary>
    private int ShareOf(string domain)
    {
        var limit = LimitFor(domain);
        return Math.Max(2 * Math.Max(1, limit.MaxConnections), limit.MaxMessagesPerMinute / 20);
    }

    private DestinationLimit LimitFor(string domain)
    {
        var limits = _limits ?? [];
        return limits.FirstOrDefault(l => l.DomainPattern.Equals(domain, StringComparison.OrdinalIgnoreCase))
               ?? limits.FirstOrDefault(l => l.DomainPattern.StartsWith("*.", StringComparison.Ordinal) && domain.EndsWith(l.DomainPattern[1..], StringComparison.OrdinalIgnoreCase))
               ?? limits.FirstOrDefault(l => l.DomainPattern == "*")
               ?? new DestinationLimit { DomainPattern = "*", MaxConnections = 10, MaxMessagesPerMinute = 600 };
    }

    /// <summary>
    /// Domains tracked at once (connection slots, rate, backoff). Entries were never dropped, and strangers choose domains this
    /// process sends to (out-of-office replies): past the bound the idle ones are forgotten (BUG-334).
    /// </summary>
    internal const int MaxTrackedDomains = 10_000;

    internal static void ForgetIdleDomains(ConcurrentDictionary<string, DateTimeOffset> backoff, ConcurrentDictionary<string, Queue<DateTimeOffset>> rate,
        ConcurrentDictionary<string, SemaphoreSlim> slots, Func<string, int> maxConnections, DateTimeOffset now, int max = MaxTrackedDomains)
    {
        if (backoff.Count >= max)
        {
            foreach (var (d, until) in backoff)
            {
                if (until <= now)
                {
                    backoff.TryRemove(d, out _);
                }
            }
        }

        if (rate.Count >= max)
        {
            foreach (var (d, q) in rate)
            {
                lock (q)
                {
                    if (q.Count == 0 || q.Last() < now.AddMinutes(-1))
                    {
                        rate.TryRemove(d, out _);
                    }
                }
            }
        }

        if (slots.Count >= max)
        {
            foreach (var (d, slot) in slots)
            {
                if (slot.CurrentCount >= maxConnections(d))
                {
                    slots.TryRemove(d, out _); // nobody holds it
                }
            }
        }
    }

    private bool RateAllows(string domain, int perMinute)
    {
        var q = _domainRate.GetOrAdd(domain, _ => new Queue<DateTimeOffset>());
        lock (q)
        {
            var now = options.Clock();
            while (q.Count > 0 && q.Peek() < now.AddMinutes(-1))
            {
                q.Dequeue();
            }

            if (q.Count >= perMinute)
            {
                return false;
            }

            q.Enqueue(now);
            return true;
        }
    }

    private async Task DeliverGroupAsync(Guid messageId, string domain, List<Claimed> rcpts, CancellationToken ct)
    {
        // The domain's connection first: mail that waits for a slow server takes none of the turns the others share.
        var slot = _domainSlots.GetOrAdd(domain, d => new SemaphoreSlim(Math.Max(1, LimitFor(d).MaxConnections)));
        await WaitAsync(slot, rcpts, ct);
        try
        {
            await WaitAsync(_turns, rcpts, ct);
            var turn = new Turn(_turns);
            try
            {
                await DeliverInTurnAsync(messageId, domain, rcpts, turn, ct);
            }
            finally
            {
                turn.GiveBack();
            }
        }
        finally
        {
            slot.Release();
        }
    }

    /// <summary>One of the turns, held from the start; given back while a server is silent, and taken again once it speaks.</summary>
    private sealed class Turn(SemaphoreSlim turns)
    {
        private bool _held = true;

        public void GiveBack()
        {
            if (_held)
            {
                _held = false;
                turns.Release();
            }
        }

        public async Task TakeAsync(CancellationToken ct)
        {
            if (!_held)
            {
                await turns.WaitAsync(ct);
                _held = true;
            }
        }
    }

    /// <summary>Waits for a turn. At a stop the recipients are free at once: nothing was begun, and their lease made them wait after the restart.</summary>
    private async Task WaitAsync(SemaphoreSlim turn, List<Claimed> rcpts, CancellationToken ct)
    {
        try
        {
            await turn.WaitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            await using var scope = scopes.CreateAsyncScope();
            var ids = rcpts.ConvertAll(r => r.Id);
            await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().OutboundRecipients.IgnoreQueryFilters()
                .Where(r => ids.Contains(r.Id) && (r.Status == RecipientDeliveryStatus.Queued || r.Status == RecipientDeliveryStatus.Deferred))
                .ExecuteUpdateAsync(r => r.SetProperty(x => x.LockedUntil, (DateTimeOffset?)null), CancellationToken.None);
            throw;
        }
    }

    private async Task DeliverInTurnAsync(Guid messageId, string domain, List<Claimed> rcpts, Turn turn, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<BlueMailDbContext>();
        rcpts = await UnrecordedAsync(db, rcpts, ct); // the wait for the turn may have been long: an administrator cancelled some meanwhile
        if (rcpts.Count == 0)
        {
            return;
        }

        var msg = await db.OutboundMessages.AsNoTracking().IgnoreQueryFilters().FirstAsync(m => m.Id == messageId, ct);

        rcpts = await DeliverHereAsync(sp, msg, rcpts, ct);
        if (rcpts.Count == 0)
        {
            return;
        }

        if (_domainBackoff.TryGetValue(domain, out var until) && until > options.Clock())
        {
            await RecordAsync(sp, msg, rcpts.Select(r => (r, Outcome.Deferred("421 4.7.0 local backoff: receiver asked to slow down", null, null, null))).ToList(), ct);
            return;
        }

        ForgetIdleDomains(_domainBackoff, _domainRate, _domainSlots, d => Math.Max(1, LimitFor(d).MaxConnections), options.Clock());
        var limit = LimitFor(domain);
        if (!RateAllows(domain, Math.Max(1, limit.MaxMessagesPerMinute)))
        {
            // Not an attempt: put back shortly without counting.
            await db.OutboundRecipients.IgnoreQueryFilters().Where(r => rcpts.Select(x => x.Id).Contains(r.Id))
                .ExecuteUpdateAsync(r => r.SetProperty(x => x.LockedUntil, (DateTimeOffset?)null).SetProperty(x => x.NextAttemptAt, options.Clock().AddSeconds(30)), ct);
            return;
        }

        var from = await sources.ChooseAsync(msg.TenantId, ct);
        if (from.Count == 0)
        {
            // Every address of the pool is at its warm-up cap (or unusable): not an attempt, try again later.
            await db.OutboundRecipients.IgnoreQueryFilters().Where(r => rcpts.Select(x => x.Id).Contains(r.Id))
                .ExecuteUpdateAsync(r => r.SetProperty(x => x.LockedUntil, (DateTimeOffset?)null).SetProperty(x => x.NextAttemptAt, options.Clock().AddMinutes(30)), ct);
            return;
        }

        Dictionary<string, Outcome> results;
        try
        {
            results = await AttemptAsync(sp, domain, msg, rcpts.Select(r => r.Rcpt).ToList(), from, turn, ct);
        }
        catch (NoRoomException)
        {
            // Not an attempt: the server would have hung up on a message that waits here, and that counted against it.
            await db.OutboundRecipients.IgnoreQueryFilters().Where(r => rcpts.Select(x => x.Id).Contains(r.Id))
                .ExecuteUpdateAsync(r => r.SetProperty(x => x.LockedUntil, (DateTimeOffset?)null).SetProperty(x => x.NextAttemptAt, options.Clock().AddSeconds(30)), ct);
            return;
        }

        // Stored even when the process stops now: a restart in this moment sent the message again.
        try
        {
            await RecordAsync(sp, msg, rcpts.Select(r => (r, results[r.Rcpt])).ToList(), CancellationToken.None);
        }
        catch (Exception e)
        {
            // The receiver may have the message: without the outcome it is sent again. Once more, with the reply's codes only (BUG-494).
            log.LogError(e, "The outcome of {Message} to {Domain} was not stored; storing it without the reply's words", messageId, domain);
            await using var again = scopes.CreateAsyncScope();
            var left = await UnrecordedAsync(again.ServiceProvider.GetRequiredService<BlueMailDbContext>(), rcpts, CancellationToken.None);
            await RecordAsync(again.ServiceProvider, msg, [.. left.Select(r => (r, results[r.Rcpt] with { Response = CodesOf(results[r.Rcpt].Response), Mx = null }))],
                CancellationToken.None);
        }

        var handedOver = results.Values.Where(o => o.Status == RecipientDeliveryStatus.Delivered).ToList();
        if (handedOver.Count > 0 && handedOver[0].SourceId is { } ipId) // one transaction delivers them all
        {
            await sources.CountAsync(ipId, handedOver.Count, CancellationToken.None);
        }

        if (msg.SenderUserId is { } sender && results.Values.Any(o => o.Suppress))
        {
            await sp.GetRequiredService<SenderReputation>().EvaluateAsync(msg.TenantId, sender, ct);
        }
    }

    /// <summary>
    /// Mail for our own people that waited for their mailbox (<see cref="Application.Features.Rules.SystemMail.QueueNotReadyAsync"/>).
    /// Returns the recipients that are somebody else's.
    /// </summary>
    private async Task<List<Claimed>> DeliverHereAsync(IServiceProvider sp, OutboundMessage msg, List<Claimed> rcpts, CancellationToken ct)
    {
        var host = sp.GetRequiredService<Infrastructure.Configuration.BmSettings>().MailHostname;
        var ours = rcpts.FindAll(r => host.Equals(r.LastMx, StringComparison.OrdinalIgnoreCase));
        if (ours.Count == 0)
        {
            return rcpts;
        }

        using var memory = await Application.Scanning.MessageMemory.ReserveAsync(msg.Size * 4, ct); // as a submitted message (BUG-272)
        var message = await ReadMessageAsync(sp, msg, ct);
        foreach (var r in ours)
        {
            await using var own = scopes.CreateAsyncScope();
            Outcome outcome;
            try
            {
                if (await own.ServiceProvider.GetRequiredService<Application.Features.Rules.SystemMail>().DeliverQueuedAsync(msg, r.Rcpt, message, ct) is not { } reply)
                {
                    continue;
                }

                outcome = new Outcome(reply[0] switch
                {
                    '2' => RecipientDeliveryStatus.Delivered,
                    '4' => RecipientDeliveryStatus.Deferred,
                    _ => RecipientDeliveryStatus.Bounced,
                }, reply, host, null, null);
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogError(e, "Delivery of {Message} to a mailbox here failed", msg.Id);
                outcome = Outcome.Deferred("451 4.3.0 local problem while delivering", host, null, null);
            }

            await RecordAsync(sp, msg, [(r, outcome)], CancellationToken.None);
            rcpts = rcpts.FindAll(x => x.Id != r.Id);
        }

        return rcpts;
    }

    internal sealed record Outcome(RecipientDeliveryStatus Status, string Response, string? Mx, string? Ip, bool? Tls, bool Suppress = false)
    {
        /// <summary>The pool address it left from, when delivered.</summary>
        public int? SourceId { get; init; }

        public static Outcome Deferred(string response, string? mx, string? ip, bool? tls) => new(RecipientDeliveryStatus.Deferred, response, mx, ip, tls);
        public static Outcome Bounced(string response, string? mx, string? ip, bool? tls, bool suppress = false) => new(RecipientDeliveryStatus.Bounced, response, mx, ip, tls, suppress);
    }

    /// <summary>Tries the MX hosts in order until one gives a definite answer for the recipients.</summary>
    private async Task<Dictionary<string, Outcome>> AttemptAsync(IServiceProvider sp, string domain, OutboundMessage msg, List<string> rcpts,
        IReadOnlyList<SourceIp> from, Turn turn, CancellationToken ct)
    {
        Dictionary<string, Outcome> All(Outcome o) => rcpts.ToDictionary(r => r, _ => o, StringComparer.OrdinalIgnoreCase);
        var usable = from.ToList();
        var source = from[0]; // for reports about what happens before a connection

        IReadOnlyList<MxHost> hosts;
        int port = options.SmtpPort;
        StsPolicy? policy = null;
        var mxSecure = false;
        if (options.Smarthost is { } smart)
        {
            var colon = smart.LastIndexOf(':');
            hosts = [new MxHost(colon > 0 ? smart[..colon] : smart, 0)];
            if (colon > 0)
            {
                port = int.Parse(smart[(colon + 1)..], CultureInfo.InvariantCulture);
            }
        }
        else
        {
            var route = await mx.ResolveAsync(domain, ct);
            switch (route.Error)
            {
                case RouteError.NoSuchDomain:
                    return All(Outcome.Bounced("550 5.1.2 Recipient domain does not exist (" + domain + ")", null, null, null));
                case RouteError.NullMx:
                    return All(Outcome.Bounced("556 5.1.10 Recipient domain accepts no mail (null MX)", null, null, null));
                case RouteError.Temporary:
                    return All(Outcome.Deferred("451 4.4.3 DNS lookup failed for " + domain + ": " + route.Detail, null, null, null));
            }

            hosts = route.Hosts;
            if (options.Dane)
            {
                var signedMx = await dnssec.ResolveAsync(domain, DnsType.MX, ct);
                if (signedMx.Status == DnssecStatus.Bogus)
                {
                    // RFC 7672 2.2.1: a bogus MX answer is a lookup failure - wait, never fall back to an unauthenticated answer.
                    await TlsResultAsync(domain, "tlsa", "", "", source, TlsFailures.DnssecInvalid, ct);
                    return All(Outcome.Deferred("451 4.7.5 DNSSEC validation failed for the MX of " + domain + ": " + signedMx.Reason, null, null, null));
                }

                mxSecure = signedMx.Status == DnssecStatus.Secure;
                if (mxSecure)
                {
                    var secured = MxResolver.Secured(domain, signedMx);
                    switch (secured.Error)
                    {
                        case RouteError.NullMx:
                            return All(Outcome.Bounced("556 5.1.10 Recipient domain accepts no mail (null MX)", null, null, null));
                        case RouteError.Temporary:
                            return All(Outcome.Deferred("451 4.7.5 DNSSEC: " + secured.Detail, null, null, null));
                    }

                    hosts = secured.Hosts;
                }
            }

            policy = await sts.GetAsync(domain, ct);
            if (policy is { Mode: StsMode.Enforce })
            {
                // RFC 8461 4.1: only MX hosts listed in the policy may be used.
                hosts = hosts.Where(h => policy.Matches(h.Host)).ToList();
                if (hosts.Count == 0)
                {
                    return All(Outcome.Deferred("451 4.7.5 No MX host matches the MTA-STS policy of " + domain, null, null, null));
                }
            }
        }

        Dictionary<string, Outcome>? last = null;
        // A stranger's domain decides how many MX hosts and addresses it lists: 100 MX hosts that never answer held a delivery
        // slot and the message's memory share for hours (every address waits ConnectTimeout). Like Postfix (smtp_mx_address_limit)
        // only the first few are tried, and only public addresses: the MX of a domain on the internet is never one of ours (BUG-309).
        var tried = 0;
        foreach (var host in options.Smarthost is null ? hosts.Take(MaxMxHosts) : hosts)
        {
            if (tried >= MaxAddresses)
            {
                break;
            }

            List<IPAddress> ips;
            if (IPAddress.TryParse(host.Host, out var literal))
            {
                ips = [literal]; // smarthost given by address: nothing to resolve
            }
            else
            {
                var (status, addresses) = await dns.LookupAddressesAsync(host.Host, ipv6: false, ct);
                ips = status == DnsStatus.Ok ? addresses.ToList() : [];
            }

            if (options.UseIpv6 && !IPAddress.TryParse(host.Host, out _))
            {
                var (s6, a6) = await dns.LookupAddressesAsync(host.Host, ipv6: true, ct);
                if (s6 == DnsStatus.Ok)
                {
                    ips.AddRange(a6);
                }
            }

            if (options.Smarthost is null && !options.AllowPrivateMx)
            {
                ips = ips.Where(Infrastructure.Net.SafeHttpFetcher.IsPublic).ToList();
            }

            DanePolicy? dane = null;
            if (options.Dane && options.Smarthost is null && ips.Count > 0)
            {
                dane = await Dns.Dane.PolicyAsync(dnssec, host.Host, port, mxSecure, ct);
                if (dane.State == DaneState.Unavailable)
                {
                    // RFC 7672 2.2.1: TLSA lookup failed - this host cannot be used now, the next one may be.
                    await TlsResultAsync(domain, "tlsa", host.Host, "", source, TlsFailures.DnssecInvalid, ct);
                    last = All(Outcome.Deferred("451 4.7.5 TLSA lookup failed for " + host.Host + ": " + dane.Reason, host.Host, null, null));
                    continue;
                }
            }

            foreach (var ip in ips.Where(i => usable.Exists(u => u.Reaches(i))).Take(Math.Min(3, MaxAddresses - tried)).ToList())
            {
                tried++;
                HostAttempt? r = null;
                while (usable.Find(u => u.Reaches(ip)) is { } own)
                {
                    r = await TryHostAsync(sp, domain, host.Host, ip, port, msg, rcpts, policy, dane, own, turn, ct);
                    if (!r.SourceUnusable)
                    {
                        break;
                    }

                    // Never counted as used, a pool address missing on this host was the least used, so first, for every message of the
                    // tenant: all of them failed until they expired.
                    log.LogError("Sending IP {Ip} cannot be used on this host; trying the pool's next one", own.Address);
                    usable.Remove(own);
                }

                if (r is null)
                {
                    continue; // the addresses that reach it turned out unusable
                }

                if (r.Definite)
                {
                    return r.Results;
                }

                last = r.Results;
            }
        }

        return last ?? All(Outcome.Deferred("451 4.4.4 No reachable MX host for " + domain, null, null, null));
    }

    /// <summary>MX hosts of one domain looked at per attempt (BUG-309).</summary>
    internal const int MaxMxHosts = 10;

    /// <summary>Addresses connected to per attempt, over all MX hosts (Postfix smtp_mx_address_limit, BUG-309).</summary>
    internal const int MaxAddresses = 5;

    private sealed record HostAttempt(bool Definite, Dictionary<string, Outcome> Results, bool SourceUnusable = false);

    private async Task<HostAttempt> TryHostAsync(IServiceProvider sp, string domain, string host, IPAddress ip, int port, OutboundMessage msg,
        List<string> rcpts, StsPolicy? policy, DanePolicy? dane, SourceIp source, Turn turn, CancellationToken ct)
    {
        // DANE takes precedence over MTA-STS (RFC 8461 2).
        var useDane = dane is { State: DaneState.Required };
        var stsRequired = !useDane && policy is { Mode: StsMode.Enforce };
        var policyType = useDane ? "tlsa" : policy is not null ? "sts" : "no-policy-found";
        var policyString = useDane ? TlsaLines(dane!.Records) : policy is not null ? PolicyText(policy.Lines()) : null;
        await using var client = new SmtpClient(new SmtpClientOptions
        {
            Helo = source.Helo,
            LocalAddress = source.Address,
            StopGrace = options.StopGrace,
            Tls = useDane || stsRequired ? TlsRequirement.Required : TlsRequirement.Opportunistic,
            ValidCertificateNames = stsRequired ? [host] : [],
            CertificateCheck = useDane ? (leaf, chain) => Dns.Dane.Matches(dane!, host, leaf, chain) : null,
        });
        var mxName = host;
        var ipText = ip.ToString();
        var greeted = false;
        try
        {
            var connecting = client.ConnectAsync(host, ip, port, ct);
            if (await Task.WhenAny(connecting, Task.Delay(options.SilentAfter, ct)) != connecting)
            {
                turn.GiveBack(); // a few silent servers had every turn, for minutes
            }

            await connecting;
            greeted = true;
            await TlsResultAsync(domain, policyType, host, ipText, source, client.TlsActive ? null : TlsFailures.StartTlsNotSupported, ct, policyString);
            // Up to MaxParallelDomains copies of one large message at once ran the container out of memory, and after the restart the
            // same batch did it again: nothing went out (BUG-273). Taken once the server answers: silent ones held the memory of all.
            using var memory = await RoomAsync(client, turn, msg.Size * 2, ct);
            var content = await ReadMessageAsync(sp, msg, ct);
            var (perRcpt, final) = await client.SendAsync(ReturnPath(msg, rcpts[0]), rcpts, content, msg.SmtpUtf8, msg.EightBit, ct, msg.NotifySuccess);
            await client.QuitAsync(ct);
            var results = new Dictionary<string, Outcome>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in perRcpt)
            {
                var resp = r.Response;
                Outcome o;
                if (!resp.IsPositive)
                {
                    o = resp.IsPermanent
                        ? Outcome.Bounced(resp.ToString(), mxName, ipText, client.TlsActive, Throttle.IsUnknownUser(resp.Code, resp.Enhanced))
                        : Outcome.Deferred(resp.ToString(), mxName, ipText, client.TlsActive);
                }
                else if (final is null)
                {
                    o = Outcome.Deferred("451 4.3.0 no data phase", mxName, ipText, client.TlsActive);
                }
                else if (final.IsPositive)
                {
                    o = new Outcome(RecipientDeliveryStatus.Delivered, final.ToString(), mxName, ipText, client.TlsActive) { SourceId = source.Id };
                }
                else
                {
                    o = final.IsPermanent ? Outcome.Bounced(final.ToString(), mxName, ipText, client.TlsActive) : Outcome.Deferred(final.ToString(), mxName, ipText, client.TlsActive);
                }

                results[r.Recipient] = o;
            }

            return new HostAttempt(true, results);
        }
        catch (SmtpClientException e)
        {
            if (!greeted && e.Response is null && e.Message.Contains("TLS", StringComparison.Ordinal))
            {
                // The connection stopped at TLS: what the policy required was not met (RFC 8460 4.3).
                var failure = e.Message.Contains("STARTTLS", StringComparison.Ordinal) ? TlsFailures.StartTlsNotSupported
                    : useDane ? TlsFailures.TlsaInvalid
                    : TlsFailures.ValidationFailure;
                await TlsResultAsync(domain, policyType, host, ipText, source, failure, ct, policyString);
            }

            var text = e.Response?.ToString() ?? "451 4.4.2 " + e.Message;
            var outcome = e.Transient || e.Response is { IsPermanent: false }
                ? Outcome.Deferred(text, mxName, ipText, client.TlsActive)
                : Outcome.Bounced(text, mxName, ipText, client.TlsActive);
            if (e.Response is { } resp && Throttle.IsRateLimit(resp.Code, resp.Enhanced, resp.Text))
            {
                var rcptDomain = rcpts[0][(rcpts[0].LastIndexOf('@') + 1)..];
                _domainBackoff[rcptDomain] = options.Clock().AddMinutes(5); // every recipient of this group has the same domain
            }

            // A permanent answer to the whole transaction is definite; connection problems try the next host.
            return new HostAttempt(outcome.Status == RecipientDeliveryStatus.Bounced, rcpts.ToDictionary(r => r, _ => outcome, StringComparer.OrdinalIgnoreCase),
                e.LocalAddressUnusable);
        }
    }

    /// <summary>A turn (when it was given back) and the memory for a message, while the server waits: not longer than most servers do.</summary>
    private async Task<IDisposable> RoomAsync(SmtpClient client, Turn turn, long bytes, CancellationToken ct)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
        patience.CancelAfter(options.Patience);
        try
        {
            await turn.TakeAsync(patience.Token);
            return await Application.Scanning.MessageMemory.ReserveAsync(bytes, patience.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await client.QuitAsync(ct);
            throw new NoRoomException();
        }
    }

    /// <summary>This process has no turn or no memory for the message now: nothing the server did.</summary>
    private sealed class NoRoomException : Exception;

    /// <summary>
    /// MAIL FROM: a VERP address for our users' mail (late bounces find the message), made for the recipients' domain (one
    /// transaction has recipients of one domain); SRS and null senders unchanged.
    /// </summary>
    private string ReturnPath(OutboundMessage msg, string recipient)
    {
        if (msg.IsNotification || string.IsNullOrEmpty(msg.EnvelopeFrom) || Application.Features.Rules.Srs.IsSrs(msg.EnvelopeFrom) || msg.SenderUserId is null)
        {
            return msg.EnvelopeFrom;
        }

        return verp.Encode(msg.Id, msg.EnvelopeFrom[(msg.EnvelopeFrom.LastIndexOf('@') + 1)..], Verp.DomainOf(recipient));
    }

    /// <summary>One TLS outcome for SMTP TLS reporting (RFC 8460), counted per day, domain, policy, MX and addresses.</summary>
    private async Task TlsResultAsync(string domain, string policyType, string mx, string receivingIp, SourceIp source, string? failure, CancellationToken ct,
        string? policyString = null)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var day = DateOnly.FromDateTime(options.Clock().UtcDateTime);
        var sending = source.Address?.ToString() ?? "";
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO mta.tls_results (day, policy_domain, policy_type, mx_host, receiving_ip, sending_ip, failure_type, policy_string, count)
                VALUES ({day}, {domain.ToLowerInvariant()}, {policyType}, {mx.ToLowerInvariant()}, {receivingIp}, {sending}, {failure}, {policyString}, 1)
                ON CONFLICT (day, policy_domain, policy_type, mx_host, receiving_ip, sending_ip, failure_type)
                DO UPDATE SET count = mta.tls_results.count + 1, policy_string = coalesce(EXCLUDED.policy_string, mta.tls_results.policy_string)
                """, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogWarning(e, "TLS report counter for {Domain} not recorded", domain); // a statistic: the mail goes out all the same
        }
    }

    /// <summary>TLSA records in presentation form ("3 1 1 ab12…", RFC 6698 2.2) for the report's policy-string; at most 4000 characters.</summary>
    internal static string? TlsaLines(IReadOnlyList<Dns.TlsaData> records)
    {
        return PolicyText(records.Select(r => $"{r.Usage} {r.Selector} {r.MatchingType} {Convert.ToHexStringLower(r.Certificate)}"));
    }

    // Longer than its column, the insert failed and with it every delivery to the domain (BUG-492).
    private static string? PolicyText(IEnumerable<string> lines)
    {
        var text = string.Join('\n', lines);
        return text.Length is 0 or > 4000 ? null : text;
    }

    private async Task RecordAsync(IServiceProvider sp, OutboundMessage msg, List<(Claimed Rcpt, Outcome Outcome)> outcomes, CancellationToken ct)
    {
        var db = sp.GetRequiredService<BlueMailDbContext>();
        var now = options.Clock();
        var dsnFailed = new List<DsnRecipient>();
        var dsnDelayed = new List<DsnRecipient>();
        var owed = new List<OutboundRecipient>();
        foreach (var (r, o) in outcomes)
        {
            var attempts = r.Attempts + 1;
            var status = o.Status;
            DateTimeOffset? delayNotice = null;
            if (status == RecipientDeliveryStatus.Deferred && now - msg.CreatedAt >= RetrySchedule.GiveUpAfter)
            {
                status = RecipientDeliveryStatus.Expired;
            }

            var next = now + RetrySchedule.After(attempts);
            var row = await db.OutboundRecipients.IgnoreQueryFilters().FirstAsync(x => x.Id == r.Id, ct);
            // An administrator cancelled it while it was being tried: it is not tried again, and the sender gets no notice (as for any cancel).
            var cancelled = row.Status == RecipientDeliveryStatus.Cancelled && status != RecipientDeliveryStatus.Delivered;
            var response = TextCut.At(o.Response, 1000);
            row.Attempts = attempts;
            row.LockedUntil = null;
            row.LastMx = o.Mx;
            row.LastIp = o.Ip;
            row.LastTls = o.Tls;
            if (!cancelled)
            {
                row.Status = status;
                row.NextAttemptAt = next;
                row.LastResponse = response;
            }

            if (status == RecipientDeliveryStatus.Delivered)
            {
                row.DeliveredAt = now;
            }

            var dsn = new DsnRecipient(r.Rcpt, status == RecipientDeliveryStatus.Deferred ? DsnAction.Delayed : DsnAction.Failed, StatusCode(o.Response, status),
                o.Mx, o.Response, now);
            if (!cancelled && status is RecipientDeliveryStatus.Bounced or RecipientDeliveryStatus.Expired && row.DsnSentAt is null && !msg.IsNotification)
            {
                dsnFailed.Add(dsn);
                owed.Add(row);
                row.LockedUntil = now + options.Lease; // a notice is owed: SendOwedNoticesAsync sends it when this process does not
            }
            else if (!cancelled && status == RecipientDeliveryStatus.Deferred && row.DelayNoticeAt is null && now - msg.CreatedAt >= RetrySchedule.DelayNoticeAfter && !msg.IsNotification)
            {
                dsnDelayed.Add(dsn);
                row.DelayNoticeAt = now;
                delayNotice = now;
            }

            if (o.Suppress)
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO mta.suppressions (tenant_id, address, reason, detail, created_at, expires_at)
                    VALUES ({msg.TenantId}, {r.Rcpt.ToLowerInvariant()}, 'HARD_BOUNCE', {response}, now(), now() + interval '90 days')
                    ON CONFLICT (tenant_id, address) DO UPDATE SET detail = excluded.detail, expires_at = excluded.expires_at
                    """, ct);
            }

            db.MailLog.Add(new MailLogEntry
            {
                TenantId = msg.TenantId,
                Direction = MailDirection.Outbound,
                RfcMessageId = msg.RfcMessageId,
                EnvelopeFrom = msg.EnvelopeFrom,
                Rcpt = r.Rcpt,
                Size = msg.Size,
                Status = status switch
                {
                    RecipientDeliveryStatus.Delivered => MailLogStatus.Delivered,
                    RecipientDeliveryStatus.Deferred => MailLogStatus.Deferred,
                    _ => MailLogStatus.Bounced,
                },
                RemoteIp = o.Ip,
                RemoteHost = o.Mx,
                SmtpResponse = response,
                Details = System.Text.Json.JsonSerializer.Serialize(new { attempt = attempts, tls = o.Tls, delayNotice }),
                OccurredAt = now,
            });
        }

        await db.SaveChangesAsync(ct);
        try
        {
            if (dsnFailed.Count > 0)
            {
                await NotifyAsync(sp, msg, dsnFailed, ct);
                await NoticeSentAsync(db, owed.ConvertAll(r => r.Id), ct);
            }

            if (dsnDelayed.Count > 0)
            {
                await NotifyAsync(sp, msg, dsnDelayed, ct);
            }
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogError(e, "The notice about {Message} was not delivered to its sender", msg.Id);
        }
    }

    private Task NoticeSentAsync(BlueMailDbContext db, List<long> rows, CancellationToken ct)
    {
        var now = options.Clock();
        return db.OutboundRecipients.IgnoreQueryFilters().Where(r => rows.Contains(r.Id))
            .ExecuteUpdateAsync(r => r.SetProperty(x => x.DsnSentAt, now).SetProperty(x => x.LockedUntil, (DateTimeOffset?)null), ct);
    }

    private sealed record OwedRow(long Id, Guid MessageId);

    /// <summary>
    /// Failure notices whose delivery failed or was cut off. The row said "told" before the notice was in the mailbox, so its sender never
    /// learned that the message did not arrive (BUG-497). A row owes one while it has a final status and a lease.
    /// </summary>
    internal async Task<int> SendOwedNoticesAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var now = options.Clock();
        var claimed = await db.Database.SqlQuery<OwedRow>($"""
            UPDATE mta.outbound_recipients r SET locked_until = {now + options.Lease}
            WHERE r.id IN (
                SELECT id FROM mta.outbound_recipients
                WHERE status IN ('BOUNCED', 'EXPIRED') AND locked_until < {now}
                ORDER BY locked_until
                LIMIT {options.BatchSize}
                FOR UPDATE SKIP LOCKED)
            RETURNING r.id, r.outbound_message_id AS message_id
            """).ToListAsync(ct);
        foreach (var g in claimed.GroupBy(c => c.MessageId))
        {
            try
            {
                await using var own = scopes.CreateAsyncScope();
                var data = own.ServiceProvider.GetRequiredService<BlueMailDbContext>();
                var ids = g.Select(x => x.Id).ToList();
                var msg = await data.OutboundMessages.AsNoTracking().IgnoreQueryFilters().FirstAsync(m => m.Id == g.Key, ct);
                var rows = await data.OutboundRecipients.AsNoTracking().IgnoreQueryFilters().Where(r => ids.Contains(r.Id)).ToListAsync(ct);
                if (rows.TrueForAll(r => now - r.NextAttemptAt < RetrySchedule.GiveUpAfter))
                {
                    await NotifyAsync(own.ServiceProvider, msg, rows.ConvertAll(r => new DsnRecipient(r.Rcpt, DsnAction.Failed,
                        StatusCode(r.LastResponse ?? "", r.Status), r.LastMx, r.LastResponse ?? "", now)), ct);
                }
                else
                {
                    log.LogError("The notice about {Message} is given up", g.Key);
                }

                await NoticeSentAsync(data, ids, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogError(e, "The notice about {Message} still cannot be delivered to its sender", g.Key);
            }
        }

        return claimed.Count;
    }

    /// <summary>The message in one array: the blob is <see cref="OutboundMessage.Size"/> bytes (no stream buffer plus a copy, BUG-273).</summary>
    private static async Task<byte[]> ReadMessageAsync(IServiceProvider sp, OutboundMessage msg, CancellationToken ct)
    {
        var raw = new MemoryStream(msg.Size is > 0 and < int.MaxValue ? (int)msg.Size : 0);
        await sp.GetRequiredService<BlobStore>().ReadAsync(msg.TenantId, msg.BlobSha256, raw, ct: ct);
        return raw.Length == raw.Capacity && raw.TryGetBuffer(out var whole) && whole.Offset == 0 && whole.Count == whole.Array!.Length
            ? whole.Array
            : raw.ToArray();
    }

    /// <summary>"250 2.0.0" of "250 2.0.0 queued as …".</summary>
    internal static string CodesOf(string response)
    {
        var parts = response.Split(' ', 3);
        return parts.Length > 1 && parts[1].Length <= 11 && parts[1].All(c => char.IsAsciiDigit(c) || c == '.')
            ? parts[0] + " " + parts[1]
            : parts[0].Length == 3 && parts[0].All(char.IsAsciiDigit) ? parts[0] : "";
    }

    private static string StatusCode(string response, RecipientDeliveryStatus status)
    {
        var parts = response.Split(' ');
        if (parts.Length > 1 && parts[1].Count(c => c == '.') == 2 && char.IsAsciiDigit(parts[1][0]))
        {
            return parts[1];
        }

        return status == RecipientDeliveryStatus.Deferred ? "4.0.0" : status == RecipientDeliveryStatus.Expired ? "4.4.7" : "5.0.0";
    }

    /// <summary>
    /// DSNs for our users' own mail go straight into their mailbox. A forwarded message (SRS return path) bounces to
    /// the original sender, as SRS intends (PROMPT 6.8), from the null sender.
    /// </summary>
    private async Task NotifyAsync(IServiceProvider sp, OutboundMessage msg, List<DsnRecipient> rcpts, CancellationToken ct)
    {
        using var memory = await Application.Scanning.MessageMemory.ReserveAsync(msg.Size * 2, ct); // the original is read in (BUG-273)
        var db = sp.GetRequiredService<BlueMailDbContext>();
        if (Application.Features.Rules.Srs.IsSrs(msg.EnvelopeFrom))
        {
            var originalSender = sp.GetRequiredService<Application.Features.Rules.Srs>().Reverse(msg.EnvelopeFrom);
            if (originalSender is null)
            {
                return;
            }

            var forwarded = await OriginalAsync(sp, msg, ct);
            var dsnId = $"dsn-{Guid.NewGuid():N}@{options.Helo}";
            var bounce = DsnBuilder.Build(options.Helo, originalSender, null, MimeSubject(forwarded), msg.RfcMessageId, DsnBuilder.HeadersOf(forwarded), rcpts, msg.CreatedAt,
                dsnId, options.Clock());
            await sp.GetRequiredService<Application.Features.Rules.SystemMail>().SendAsync(msg.TenantId, null, "", originalSender, bounce, notification: true, null, dsnId, ct);
            return;
        }

        if (msg.SenderUserId is not { } user)
        {
            return;
        }

        var mailbox = await db.Mailboxes.IgnoreQueryFilters().AsNoTracking().Where(m => m.TenantId == msg.TenantId && m.OwnerId == user && m.DeletedAt == null && m.LockedAt == null)
            .Select(m => (Guid?)m.Id).FirstOrDefaultAsync(ct);
        if (mailbox is null)
        {
            return;
        }

        var original = await OriginalAsync(sp, msg, ct);
        var subject = MimeSubject(original);
        var delayed = rcpts.All(r => r.Action == DsnAction.Delayed);
        var id = $"dsn-{(delayed ? "d" : "f")}-{Guid.NewGuid():N}@{options.Helo}";
        var dsn = DsnBuilder.Build(options.Helo, msg.EnvelopeFrom, msg.SenderLocale, subject, msg.RfcMessageId, DsnBuilder.HeadersOf(original), rcpts, msg.CreatedAt, id,
            options.Clock());
        await OutgoingDispatcher.DeliverRawAsync(sp.GetRequiredService<PgMailStore>(), msg.TenantId, dsn,
            new MailboxDelivery(mailbox.Value, [SystemLabels.Inbox, SystemLabels.CategoryUpdates]), ct);
    }

    /// <summary>The message for its notice; empty when storage lost it: the sender is told all the same, without its headers (BUG-494).</summary>
    private async Task<byte[]> OriginalAsync(IServiceProvider sp, OutboundMessage msg, CancellationToken ct)
    {
        try
        {
            return await ReadMessageAsync(sp, msg, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogWarning(e, "The notice about {Message} goes without its headers", msg.Id);
            return [];
        }
    }

    private static string MimeSubject(byte[] raw)
    {
        try
        {
            var s = new MemoryStream(raw, writable: false);
            return Mime.MimeMessage.Parse(s).Subject ?? "";
        }
        catch (InvalidDataException)
        {
            return "";
        }
    }
}
