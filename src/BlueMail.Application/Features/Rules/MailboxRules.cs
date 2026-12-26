using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueMail.Dkim;
using BlueMail.Domain.Common;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using BlueMail.MailStore.Search;
using BlueMail.Mime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace BlueMail.Application.Features.Rules;

/// <summary>Filter actions (PROMPT 6.8), stored as JSON in mail.filters.actions.</summary>
public sealed record FilterActions
{
    public bool SkipInbox { get; init; }
    public bool MarkRead { get; init; }
    public bool Star { get; init; }
    public IReadOnlyList<Guid> LabelIds { get; init; } = [];
    public string? ForwardTo { get; init; }
    public bool Trash { get; init; }
    public bool NeverSpam { get; init; }

    /// <summary>ALWAYS / NEVER / null.</summary>
    public string? Important { get; init; }

    /// <summary>PRIMARY / SOCIAL / PROMOTIONS / UPDATES / FORUMS / null.</summary>
    public string? Category { get; init; }

    /// <summary>Outlook "Stop processing more rules": filters after this one do not run for the message.</summary>
    public bool StopProcessing { get; init; }

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static FilterActions Parse(string json) => JsonSerializer.Deserialize<FilterActions>(json, Json) ?? new FilterActions();

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>
    /// A filter brought from elsewhere without its forward would still delete or archive: the mail is then nowhere the person looks.
    /// Such a filter comes switched off (BUG-692). Filed under a label it is found there.
    /// </summary>
    public bool HidesMailWithoutForward(bool hasLabels) => Trash || (SkipInbox && !hasLabels);

    public bool IsEmpty => !SkipInbox && !MarkRead && !Star && LabelIds.Count == 0 && ForwardTo is null && !Trash && !NeverSpam && Important is null && Category is null
                           && !StopProcessing;
}

/// <summary>What arrived, as the delivery path knows it.</summary>
public sealed record IncomingMessage(
    MessageFacts Facts,
    byte[] Raw,
    string? EnvelopeFrom,
    DateTimeOffset ReceivedAt,
    bool IsSpam,
    bool SpamIsFinal,
    string? AuthServId = null,
    string? AuthResults = null,
    ArcStatus ArcChain = ArcStatus.None)
{
    /// <summary>The results as the message is stored with them (JSON): with the domains SPF and DKIM passed for, which the header value read here lacks (BUG-748).</summary>
    public string? StoredAuth { get; init; }

    public string? Auth => StoredAuth ?? AuthResults;
}

/// <summary>Where one copy goes and what happens after it is stored.</summary>
/// <param name="ForwardedInstead">The forwarding address for which the copy went to Trash ("don't keep a copy"), or null.</param>
public sealed record MailboxPlan(MailboxDelivery Delivery, IReadOnlyList<string> ForwardTo, bool Vacation, IReadOnlyList<Guid> MatchedFilters, bool Blocked,
    Organization? Organization = null, string? ForwardedInstead = null);

/// <summary>
/// Server-side mailbox rules, run in the delivery path (PROMPT 2.1 step 8, 6.8) for mail from the Internet and
/// internal mail alike: blocked senders, filters (same query tree as search), automatic forwarding (verified
/// addresses only, SRS + ARC, loop-safe) and vacation replies (RFC 3834).
/// </summary>
public sealed class MailboxRules(BlueMailDbContext db, PgMailStore store, SystemMail mail, Srs srs, BmSettings settings, InboxOrganizer organizer,
    ILogger<MailboxRules> log, AwayDecliner away, Calendar.ReservationImporter reservations)
{
    public const int MaxReceivedForForwarding = 25;

    /// <summary>
    /// Received fields beyond which an arriving message is a loop (RFC 5321 6.3; Postfix's hopcount_limit is 50): groups of two
    /// organisations with each other as outside members, or an outside forward back to us, would pass it round for ever (BUG-252).
    /// </summary>
    public const int MaxHops = 50;

    public static bool TooManyHops(BlueMail.Mime.MimeMessage m) => m.Headers.All("Received").Skip(MaxHops).Any();
    public static readonly TimeSpan VacationInterval = TimeSpan.FromDays(4);

    /// <summary>Senders one person's away message answers in a day (BUG-336).</summary>
    public const int MaxVacationRepliesPerDay = 500;
    public const string LoopHeader = "X-BlueMail-Loop";

    private static readonly Dictionary<string, string> Categories = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PRIMARY"] = SystemLabels.CategoryPrimary, ["SOCIAL"] = SystemLabels.CategorySocial, ["PROMOTIONS"] = SystemLabels.CategoryPromotions,
        ["UPDATES"] = SystemLabels.CategoryUpdates, ["FORUMS"] = SystemLabels.CategoryForums,
    };

    public async Task<MailboxPlan> PlanAsync(Guid tenant, Guid mailboxId, IReadOnlyList<string> deliveredTo, IncomingMessage m, CancellationToken ct)
    {
        var mailbox = await db.Mailboxes.IgnoreQueryFilters().AsNoTracking().FirstAsync(x => x.Id == mailboxId, ct);
        var userId = mailbox.OwnerKind == MailboxOwnerKind.User ? mailbox.OwnerId : (Guid?)null;
        var from = m.Facts.From?.Address.ToLowerInvariant();

        // 1. Blocked senders: always Spam; filters cannot pull it back.
        if (userId is { } uid && from is not null && await IsBlockedAsync(tenant, uid, from, ct))
        {
            return new MailboxPlan(new MailboxDelivery(mailboxId, [SystemLabels.Spam], DeliveredTo: deliveredTo), [], false, [], true);
        }

        // Blocked top-level domains (Outlook "International"): Spam like a blocked sender, unless the sender is a safe sender.
        if (userId is { } tldUser && from is not null && await IsBlockedInternationalAsync(tenant, tldUser, from, m.Facts, ct)
            && !await IsSafeAsync(tenant, tldUser, from, Mail.SenderProof.Result(m.Auth, from), ct))
        {
            return new MailboxPlan(new MailboxDelivery(mailboxId, [SystemLabels.Spam], DeliveredTo: deliveredTo), [], false, [], true);
        }

        // Outlook "Safe Senders" (and "also trust email from my Contacts"): not Spam unless the verdict is final.
        if (m.IsSpam && !m.SpamIsFinal && userId is { } safeUser
            && ((from is not null && await IsSafeAsync(tenant, safeUser, from, Mail.SenderProof.Result(m.Auth, from), ct)) || await IsToSafeRecipientAsync(tenant, safeUser, m, ct)))
        {
            m = m with { IsSpam = false };
        }

        var labels = new List<string>(m.IsSpam ? [SystemLabels.Spam] : [SystemLabels.Inbox, SystemLabels.CategoryPrimary]);

        // 2. Tab, automatic importance, muted conversations (explainable rules, PROMPT 6.5/6.6). Filters may override.
        var owner = await new Mail.SearchContexts(db).ForMailboxAsync(tenant, mailboxId, null, ct);
        var me = owner.Addresses.Concat(deliveredTo.Select(d => d.ToLowerInvariant())).ToHashSet();
        Organization? org = null;
        if (!m.IsSpam)
        {
            var dmarcPass = m.Auth is null || Mail.SenderProof.Result(m.Auth, from) == "pass";
            org = await organizer.OrganizeAsync(tenant, mailboxId, userId, me, m.Facts, ct, fromVerified: dmarcPass,
                fromVouched: dmarcPass || FromVouched(m.Auth!, m.Facts.From?.Address));
            labels.Remove(SystemLabels.CategoryPrimary);
            labels.Add(org.Category);
            if (org.MutedThread && !org.Personal)
            {
                labels.Remove(SystemLabels.Inbox); // muted: archived unless addressed to you personally
            }
        }

        // 3. Filters, in order; every matching filter applies (as Gmail) until one says "stop processing more rules" (Outlook).
        var filters = await db.Filters.IgnoreQueryFilters().AsNoTracking()
            .Where(f => f.TenantId == tenant && f.MailboxId == mailboxId && f.IsEnabled && f.DeletedAt == null).OrderBy(f => f.SortOrder).ThenBy(f => f.CreatedAt)
            .ToListAsync(ct);
        var seen = false;
        bool? important = null;
        var extra = new List<Guid>();
        var forwards = new List<string>();
        string? forwardedInstead = null;
        var matched = new List<Guid>();
        if (filters.Count > 0)
        {
            var parsed = new List<(MailFilter Filter, SearchNode Node)>();
            foreach (var f in filters)
            {
                try
                {
                    if (SearchParser.Parse(f.Criteria, new SearchContext(owner.Zone, m.ReceivedAt)) is { } node)
                    {
                        parsed.Add((f, node));
                    }
                }
                catch (SearchSyntaxException e)
                {
                    log.LogWarning("Filter {Filter} has an invalid query ({Code}); skipped", f.Id, e.Code);
                }
            }

            var subject = SearchSubject.FromFacts(m.Facts, m.ReceivedAt, m.Raw.LongLength, deliveredTo, labels);
            var folder = await PgTextFolder.CreateAsync(await OpenAsync(ct), SearchMatcher.TextsToFold(subject, parsed.Select(p => p.Node)), ct);
            var matcher = new SearchMatcher(folder, owner.Addresses);
            var acting = new List<FilterActions>();
            foreach (var (f, node) in parsed)
            {
                if (!matcher.Matches(node, subject))
                {
                    continue;
                }

                matched.Add(f.Id);
                acting.Add(FilterActions.Parse(f.Actions));
                if (acting[^1].StopProcessing)
                {
                    break;
                }
            }

            // "Never send it to Spam" does not rescue a From that is not its sender's, as a safe sender does not (BUG-204). Before what the
            // filters do: after an earlier one it put the mail back in the Inbox, with a second category.
            if (acting.Any(a => a.NeverSpam) && labels.Contains(SystemLabels.Spam) && !m.SpamIsFinal
                && (m.Auth is null || await Mail.SenderProof.FromProvenAsync(db, tenant, from, m.Auth, ct)))
            {
                labels.Remove(SystemLabels.Spam);
                labels.AddRange([SystemLabels.Inbox, org?.Category ?? SystemLabels.CategoryPrimary]);
            }

            foreach (var a in acting)
            {
                if (a.SkipInbox)
                {
                    labels.Remove(SystemLabels.Inbox);
                }

                if (a.Trash)
                {
                    labels.RemoveAll(l => l is SystemLabels.Inbox or SystemLabels.Spam);
                    labels.Add(SystemLabels.Trash);
                }

                if (a.Star)
                {
                    labels.Add(SystemLabels.Starred);
                }

                if (a.Category is { } c && Categories.TryGetValue(c, out var cat))
                {
                    labels.RemoveAll(l => l.StartsWith("CATEGORY_", StringComparison.Ordinal));
                    labels.Add(cat);
                }

                seen |= a.MarkRead;
                important = a.Important switch { "ALWAYS" => true, "NEVER" => false, _ => important };
                extra.AddRange(a.LabelIds);
                if (a.ForwardTo is { } to && userId is not null)
                {
                    forwards.Add(to);
                }
            }
        }

        var spam = labels.Contains(SystemLabels.Spam);

        // Someone turned off at BlueID (a leaver) still receives mail, but nothing goes out in their name: no forwards (the
        // mail then stays in the Inbox), no automatic replies (docs/00 D41). Only what an administrator set (card, leaver steps)
        // goes on: the forward and the automatic reply (docs/00 D43); the person's own filters do not forward.
        var turnedOff = userId is { } person && await IsTurnedOffAsync(person, ct);
        if (turnedOff || spam)
        {
            // Spam is never passed on, by a filter either (BUG-196): a filter that says "not spam" has taken it out of Spam above.
            forwards.Clear();
        }

        // 4. Automatic forwarding (never for spam, as Gmail). A shared mailbox has only what an administrator set (P-MAIL-21): it has no
        // rules page of its own, and what a person had set for themselves does not go on when their mailbox becomes a shared one.
        var owner2 = mailbox.OwnerId;
        var adminOnly = turnedOff || userId is null;
        string? instead = null;
        if (!spam)
        {
            var active = await db.ForwardingAddresses.IgnoreQueryFilters().AsNoTracking()
                .FirstOrDefaultAsync(x => x.TenantId == tenant && x.UserId == owner2 && x.IsActive && x.VerifiedAt != null && x.DeletedAt == null
                                          && (!adminOnly || x.AdminSetAt != null), ct);
            if (active is not null)
            {
                forwards.Add(active.TargetEmail);
                if (!active.KeepCopy && !labels.Contains(SystemLabels.Trash))
                {
                    instead = active.TargetEmail;
                }
            }
        }

        var verified = forwards.Count == 0 ? [] : await VerifiedTargetsAsync(tenant, owner2, forwards, ct);
        // "Don't keep a copy" only for a forward that is allowed to go: one the policy dropped left the mail in Trash, where nothing
        // brought it back (BUG-401).
        if (instead is not null && verified.Contains(instead, StringComparer.OrdinalIgnoreCase))
        {
            labels.RemoveAll(l => l is SystemLabels.Inbox);
            labels.Add(SystemLabels.Trash);
            forwardedInstead = instead;
        }

        // In Trash because a filter deleted it: no reply. In Trash only because it is forwarded without a copy: the reply goes (docs/00 D43).
        var vacation = !spam && (!labels.Contains(SystemLabels.Trash) || forwardedInstead is not null)
                       && (!adminOnly || await db.Vacations.IgnoreQueryFilters().AnyAsync(v => v.UserId == owner2 && v.TenantId == tenant && v.AdminSetAt != null, ct));
        var isImportant = important ?? (!spam && (org?.Important ?? false));
        if (FlagRequested(m, spam))
        {
            labels.Add(SystemLabels.Starred); // Outlook "Flag for Recipients": arrives flagged
        }

        if (isImportant)
        {
            labels.Add(SystemLabels.Important);
        }

        var category = labels.FirstOrDefault(l => l.StartsWith("CATEGORY_", StringComparison.Ordinal))?["CATEGORY_".Length..];
        var delivery = new MailboxDelivery(mailboxId, labels.Distinct().ToList(), seen, category, isImportant, extra.Distinct().ToList(), DeliveredTo: deliveredTo);
        return new MailboxPlan(delivery, verified, vacation, matched, false, org,
            forwardedInstead is not null && verified.Contains(forwardedInstead, StringComparer.OrdinalIgnoreCase) ? forwardedInstead : null);
    }

    /// <summary>
    /// After the copy is stored: forwards and the vacation reply. Failures are logged, never fail the delivery: the copy is in the mailbox,
    /// a new try would be a second one or leave these steps out (BUG-501). For the same reason a client that hangs up does not stop them.
    /// </summary>
    public async Task AfterDeliveryAsync(Guid tenant, Guid mailboxId, MailboxPlan plan, IncomingMessage m, Guid? threadId = null, Guid? messageId = null)
    {
        try
        {
            await StepsAfterDeliveryAsync(tenant, mailboxId, plan, m, threadId, messageId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "The steps after a delivery to mailbox {Mailbox} failed", mailboxId);
            db.ChangeTracker.Clear();
        }
    }

    private async Task StepsAfterDeliveryAsync(Guid tenant, Guid mailboxId, MailboxPlan plan, IncomingMessage m, Guid? threadId, Guid? messageId, CancellationToken ct)
    {
        if (threadId is { } thread && !plan.Blocked && plan.Delivery.SystemLabels.Contains(SystemLabels.Inbox))
        {
            // New mail in a snoozed conversation brings it back now (PROMPT 6.5).
            try
            {
                await new Mail.SnoozeService(db, store).WakeOnNewMailAsync(tenant, mailboxId, thread, ct);
            }
            catch (Exception ex)
            {
                StepFailed(ex, "Waking a snoozed conversation", mailboxId);
            }
        }

        if (messageId is { } flagged && !plan.Blocked && FlagRequested(m, plan.Delivery.SystemLabels.Contains(SystemLabels.Spam)))
        {
            try
            {
                await FollowUpTaskAsync(tenant, mailboxId, flagged, threadId, m, ct);
            }
            catch (Exception ex)
            {
                StepFailed(ex, "The follow-up task of a flagged message", mailboxId);
            }
        }

        // Outlook "Events from email": only from senders whose domain vouches for the message (DMARC pass), never from spam.
        if (messageId is { } booking && !plan.Blocked && !m.IsSpam && Dmarc(m.Auth) == "pass" && m.Facts.Parts.Any(p => p.Type == "text/html"))
        {
            try
            {
                var owner = await db.Mailboxes.IgnoreQueryFilters().AsNoTracking().Where(x => x.Id == mailboxId && x.OwnerKind == MailboxOwnerKind.User)
                    .Select(x => (Guid?)x.OwnerId).FirstOrDefaultAsync(ct);
                if (owner is { } userId && Me.MailSettings.Parse(await db.UserSettings.IgnoreQueryFilters().AsNoTracking()
                        .Where(s => s.UserId == userId).Select(s => s.Settings).FirstOrDefaultAsync(ct)).EventsFromEmail)
                {
                    await reservations.ImportAsync(await store.OpenAsync(tenant, userId, mailboxId, ct), booking, ct);
                }
            }
            catch (Exception ex)
            {
                StepFailed(ex, "Adding the bookings of a message to the calendar", mailboxId);
            }
        }

        // Meeting mail in Spam is left alone: no automatic answer (it tells the sender the address is read and the person away),
        // no tidying of other invitations (BUG-197).
        if (messageId is { } mid && !plan.Blocked && !plan.Delivery.SystemLabels.Contains(SystemLabels.Spam) && m.Facts.Parts.Any(p => p.Type == "text/calendar"))
        {
            try
            {
                await away.CheckAsync(tenant, mailboxId, mid, ct);
            }
            catch (Exception ex)
            {
                StepFailed(ex, "Reading or declining an invitation", mailboxId);
            }
        }

        if (plan.ForwardTo.Count == 0 && !plan.Vacation)
        {
            return;
        }

        var mailbox = await db.Mailboxes.IgnoreQueryFilters().AsNoTracking().FirstAsync(x => x.Id == mailboxId, ct);
        var owner1 = mailbox.OwnerKind == MailboxOwnerKind.User
            ? await db.Users.IgnoreQueryFilters().Where(u => u.Id == mailbox.OwnerId).Select(u => new RuleOwner(u.Id, u.Id, u.PrimaryEmail, u.DisplayName, u.Locale)).FirstAsync(ct)
            : await db.SharedMailboxes.IgnoreQueryFilters().Where(s => s.Id == mailbox.OwnerId).Select(s => new RuleOwner(s.Id, null, s.Email, s.Name, null)).FirstAsync(ct);
        foreach (var target in plan.ForwardTo)
        {
            var sent = false;
            try
            {
                sent = await ForwardAsync(tenant, owner1.PersonId, owner1.Email, mailboxId, target, m, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogError(ex, "Forwarding to {Target} failed for mailbox {Mailbox}", target, mailboxId);
                db.ChangeTracker.Clear();
            }

            // "Don't keep a copy" put the mail in Trash for the forward: a forward that did not go (the daily limit, a loop, an unknown
            // address here) left it there unseen until Trash was emptied (BUG-340). It comes back to the Inbox.
            if (!sent && messageId is { } kept && string.Equals(target, plan.ForwardedInstead, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    await store.ApplyAsync(PgMailStore.SystemAccess(tenant, mailboxId), [kept],
                        new MessageChange { AddSystem = [SystemLabels.Inbox], RemoveSystem = [SystemLabels.Trash] }, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    log.LogError(ex, "Putting back mail whose forward failed did not work for mailbox {Mailbox}", mailboxId);
                    db.ChangeTracker.Clear();
                }
            }
        }

        if (plan.Vacation)
        {
            try
            {
                await VacationAsync(tenant, owner1, plan.Delivery.DeliveredTo ?? [], m, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogError(ex, "Vacation reply failed for mailbox {Mailbox}", mailboxId);
            }
        }
    }

    /// <summary>In whose name a mailbox forwards and answers; <see cref="PersonId"/> (whose daily limit counts) is null for a shared mailbox.</summary>
    private sealed record RuleOwner(Guid Id, Guid? PersonId, string Email, string Name, string? Locale);

    /// <summary>
    /// One step failed: the next ones still run, and without what it left unsaved, which each later save would try again (BUG-551).
    /// </summary>
    private void StepFailed(Exception ex, string step, Guid mailboxId)
    {
        log.LogError(ex, "{Step} failed for mailbox {Mailbox}", step, mailboxId);
        db.ChangeTracker.Clear();
    }

    /// <summary>
    /// A sender's flag request is honoured for mail that is not Spam and comes from inside (no authentication results:
    /// internal delivery) or passed DMARC, so nobody outside can fill someone's task list.
    /// </summary>
    private static bool FlagRequested(IncomingMessage m, bool spam) =>
        m.Facts.FlagRequest is not null && !spam && (m.Auth is null || Mail.SenderProof.Result(m.Auth, m.Facts.From?.Address) == "pass");

    /// <summary>The follow-up of a flagged message, as the user's own "Follow up" makes it: a task linked to the message.</summary>
    private async Task FollowUpTaskAsync(Guid tenant, Guid mailboxId, Guid messageId, Guid? threadId, IncomingMessage m, CancellationToken ct)
    {
        var mailbox = await db.Mailboxes.IgnoreQueryFilters().AsNoTracking().FirstAsync(x => x.Id == mailboxId, ct);
        if (mailbox.OwnerKind != MailboxOwnerKind.User)
        {
            return;
        }

        var zone = await db.Users.IgnoreQueryFilters().Where(u => u.Id == mailbox.OwnerId).Select(u => u.TimeZone).FirstOrDefaultAsync(ct);
        DateOnly? due = m.Facts.ReplyBy is { } by
            ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(by, Calendar.CalendarLimits.Zone(zone)).DateTime)
            : null;
        var subject = string.IsNullOrWhiteSpace(m.Facts.Subject) ? "(?)" : m.Facts.Subject!.Trim();
        // Any domain with DMARC can flag mail: each made an open task, past the bound the person's own tasks have, and then the
        // person could add none (BUG-335). Mail fills at most half of the bound; the message keeps its flag either way.
        await using var tx = await Common.PersonLock.BeginAsync(db, "tasks", mailbox.OwnerId, ct);
        if (await db.Tasks.IgnoreQueryFilters().CountAsync(x => x.UserId == mailbox.OwnerId && x.CompletedAt == null && x.DeletedAt == null, ct)
            >= MaxOpenTasksFromMail)
        {
            return;
        }

        db.Tasks.Add(new Domain.Calendar.TaskItem
        {
            Id = Guid.NewGuid(), TenantId = tenant, UserId = mailbox.OwnerId, Title = TextCut.At(subject, 500),
            Notes = m.Facts.FlagRequest, DueDate = due, MessageId = messageId, ThreadId = threadId,
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>Open tasks below which flagged mail still adds a follow-up task (half of what the person may have open, BUG-335).</summary>
    public const int MaxOpenTasksFromMail = Calendar.TaskViews.MaxOpen / 2;

    // ---------- blocked senders ----------

    /// <summary>The person is not active at BlueID (turned off): their mailbox receives, but sends nothing by itself (docs/00 D41).</summary>
    public Task<bool> IsTurnedOffAsync(Guid userId, CancellationToken ct) =>
        db.Users.IgnoreQueryFilters().AnyAsync(u => u.Id == userId && u.Status != BlueMail.Domain.Identity.UserStatus.Active, ct);

    /// <summary>
    /// An address, domain or "@domain" as the sender lists keep and compare it: lower-case, the domain in A-labels (xn--)
    /// without a final dot. Compared as written, "côngty.vn" on a list did not stop "x@xn--cngty-6ta.vn" (BUG-379).
    /// </summary>
    public static string ListForm(string value)
    {
        var v = value.Trim().ToLowerInvariant();
        var at = v.LastIndexOf('@');
        var domain = v[(at + 1)..];
        var ascii = domain.StartsWith("*.", StringComparison.Ordinal)
            ? "*." + BlueMail.Domain.Common.EmailAddress.NormalizeDomainOrSelf(domain[2..])
            : BlueMail.Domain.Common.EmailAddress.NormalizeDomainOrSelf(domain);
        return v[..(at + 1)] + ascii;
    }

    public async Task<bool> IsBlockedAsync(Guid tenant, Guid userId, string from, CancellationToken ct)
    {
        from = ListForm(from);
        var domain = from.Contains('@', StringComparison.Ordinal) ? from[(from.LastIndexOf('@') + 1)..] : from;
        var candidates = new[] { from, domain, "@" + domain };
        return await db.BlockedSenders.IgnoreQueryFilters().AnyAsync(b => b.TenantId == tenant && b.UserId == userId && b.DeletedAt == null
                                                                         && candidates.Contains(b.AddressOrDomain), ct);
    }

    /// <summary>Outlook "Safe Recipients": the message is addressed (To/Cc) to an address or domain on the user's list.</summary>
    public async Task<bool> IsToSafeRecipientAsync(Guid tenant, Guid userId, IncomingMessage m, CancellationToken ct)
    {
        if (Dmarc(m.Auth) == "fail" || (m.Facts.To.Count == 0 && m.Facts.Cc.Count == 0))
        {
            return false;
        }

        var settings = Me.MailSettings.Parse(await db.UserSettings.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.TenantId == tenant && s.UserId == userId).Select(s => s.Settings).FirstOrDefaultAsync(ct));
        if (settings.SafeRecipients.Count == 0)
        {
            return false;
        }

        var safe = settings.SafeRecipients.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return m.Facts.To.Concat(m.Facts.Cc).Select(a => ListForm(a.Address))
            .Any(a => safe.Contains(a) || (a.LastIndexOf('@') is var at and >= 0 && safe.Contains(a[(at + 1)..])));
    }

    /// <summary>
    /// Outlook "International": the sender's domain ends in a blocked top-level domain, or a text part of the message uses an
    /// encoding of a blocked language group.
    /// </summary>
    public async Task<bool> IsBlockedInternationalAsync(Guid tenant, Guid userId, string from, MessageFacts facts, CancellationToken ct)
    {
        var settings = Me.MailSettings.Parse(await db.UserSettings.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.TenantId == tenant && s.UserId == userId).Select(s => s.Settings).FirstOrDefaultAsync(ct));
        var tld = from[(from.LastIndexOf('.') + 1)..];
        if (tld.Length >= 2 && from.Contains('@', StringComparison.Ordinal) && settings.BlockedTopLevelDomains.Contains(tld, StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }

        return Me.BlockedEncodings.Matches(facts.Parts.Where(p => p.Type.StartsWith("text/", StringComparison.Ordinal)).Select(p => p.Charset),
            settings.BlockedEncodings);
    }

    /// <summary>
    /// The DMARC result of a message ("pass", "fail", "none"…, null without one): from the Authentication-Results value the MX hands to delivery ("dmarc=pass …"), or from
    /// the JSON a stored message keeps (mail.messages.auth_results, {"dmarc":"pass",…}). Reading only the first form left every
    /// check on stored mail without a result (BUG-192).
    /// </summary>
    public static string? Dmarc(string? authResults) => AuthResult(authResults, "dmarc");

    /// <summary>A DKIM signature or SPF pass of the From address's own (organisational) domain vouches for it, with or without DMARC.</summary>
    internal static bool FromVouched(string authResults, string? from) =>
        from?.LastIndexOf('@') is int at and > 0
        && Sending.FeedbackProcessor.SpeaksFor(Mail.UnsubscribeHandler.Vouching(AuthJson(authResults)).Domains, from[(at + 1)..].ToLowerInvariant());

    /// <summary>The result of one method ("spf", "dmarc") in either form <see cref="Dmarc"/> reads; null without one.</summary>
    public static string? AuthResult(string? authResults, string method)
    {
        if (authResults is null)
        {
            return null;
        }

        if (authResults.TrimStart().StartsWith('{'))
        {
            try
            {
                using var json = JsonDocument.Parse(authResults);
                return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty(method, out var d) && d.ValueKind == JsonValueKind.String
                    ? d.GetString()!.ToLowerInvariant()
                    : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        // "method=" where a resinfo starts (after ';' or white space, or at the start), never inside a property value, a quoted string
        // or a comment (RFC 8601): the MAIL FROM's local part is quoted text the sender chose, and `"a dmarc=pass b"@evil` read as a
        // DMARC pass for a forged From (BUG-417). An unclosed quote or comment ends the search.
        var key = method + "=";
        var quoted = false;
        var depth = 0;
        for (var i = 0; i < authResults.Length; i++)
        {
            var c = authResults[i];
            if (quoted)
            {
                if (c == '\\')
                {
                    i++;
                }
                else if (c == '"')
                {
                    quoted = false;
                }

                continue;
            }

            if (depth > 0)
            {
                if (c == '\\')
                {
                    i++;
                }
                else if (c == '(')
                {
                    depth++;
                }
                else if (c == ')')
                {
                    depth--;
                }

                continue;
            }

            if (c == '"')
            {
                quoted = true;
                continue;
            }

            if (c == '(')
            {
                depth = 1;
                continue;
            }

            if ((i == 0 || authResults[i - 1] is ';' or ' ' or '\t' or '\r' or '\n')
                && string.Compare(authResults, i, key, 0, key.Length, StringComparison.OrdinalIgnoreCase) == 0)
            {
                var rest = authResults[(i + key.Length)..];
                var end = rest.IndexOfAny([' ', ';', '\t', '\r', '\n', '(', '"']);
                return (end < 0 ? rest : rest[..end]).ToLowerInvariant();
            }
        }

        return null;
    }

    /// <summary>
    /// The envelope sender of a message is its sender's (an automatic reply may go there): internal delivery, SPF passed for it,
    /// or DMARC passed for a From in the same domain. Anyone can write any MAIL FROM; replying to a forged one sends mail to a
    /// stranger (backscatter, BUG-198).
    /// </summary>
    public static bool EnvelopeVouched(IncomingMessage m)
    {
        if (m.Auth is null)
        {
            return true;
        }

        if (AuthResult(m.Auth, "spf") == "pass")
        {
            return true;
        }

        var envelope = m.EnvelopeFrom?.ToLowerInvariant();
        var from = m.Facts.From?.Address.ToLowerInvariant();
        return Dmarc(m.Auth) == "pass" && envelope is not null && from is not null
               && envelope[(envelope.LastIndexOf('@') + 1)..] == from[(from.LastIndexOf('@') + 1)..];
    }

    /// <summary>
    /// A safe sender of the user (address, domain or "@domain"), honoured unless DMARC failed (a forged From cannot use it, as
    /// Exchange Online does) or the address is of our own domains and came from outside without DMARC, or an address in the
    /// user's own contacts when DMARC passed.
    /// </summary>
    public async Task<bool> IsSafeAsync(Guid tenant, Guid userId, string from, string? dmarc, CancellationToken ct)
    {
        if (dmarc == "fail")
        {
            return false;
        }

        from = ListForm(from); // BUG-379
        var domain = from.Contains('@', StringComparison.Ordinal) ? from[(from.LastIndexOf('@') + 1)..] : from;
        // An address of our own domains that came over the MX without DMARC is not the colleague the user trusts: that is the
        // forged "the director writes" mail (BUG-191), and a safe sender entry must not take it out of Spam (BUG-203).
        var lower = domain;
        if (dmarc is not null && dmarc != "pass" && await Mail.SenderProof.IsOwnAsync(db, tenant, lower, ct))
        {
            return false;
        }

        var candidates = new[] { from, domain, "@" + domain };
        if (await db.SafeSenders.IgnoreQueryFilters().AnyAsync(s => s.TenantId == tenant && s.UserId == userId && s.DeletedAt == null
                                                                    && candidates.Contains(s.AddressOrDomain), ct))
        {
            return true;
        }

        if (dmarc != "pass")
        {
            return false;
        }

        // Contacts the user saved ("Also trust email from my Contacts") and, when asked, people the user wrote to (auto-saved).
        var settings = Me.MailSettings.Parse(await db.UserSettings.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.TenantId == tenant && s.UserId == userId).Select(s => s.Settings).FirstOrDefaultAsync(ct));
        if (!settings.TrustContacts && !settings.TrustPeopleIEmail)
        {
            return false;
        }

        return await db.Contacts.IgnoreQueryFilters().AnyAsync(c => c.TenantId == tenant && c.UserId == userId && c.DeletedAt == null && c.EmailKeys.Contains(from)
                                                                     && (c.IsAutoSaved ? settings.TrustPeopleIEmail : settings.TrustContacts), ct);
    }

    // ---------- forwarding ----------

    private async Task<IReadOnlyList<string>> VerifiedTargetsAsync(Guid tenant, Guid userId, List<string> targets, CancellationToken ct)
    {
        var lower = targets.Select(t => t.ToLowerInvariant()).Distinct().ToList();
        var ok = await db.ForwardingAddresses.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenant && x.UserId == userId && x.VerifiedAt != null && x.DeletedAt == null && lower.Contains(x.TargetEmail))
            .Select(x => x.TargetEmail).ToListAsync(ct);
        var allowExternal = await new BlueMail.Application.Features.Admin.Policies.PolicyService(db).BoolAsync(tenant, await new BlueMail.Application.Features.Admin.Policies.PolicyService(db).OrgUnitOfAsync(userId, ct),
            BlueMail.Application.Features.Admin.Policies.PolicyKeys.AllowExternalForwarding, ct);
        if (allowExternal)
        {
            return ok;
        }

        // Only verified domains are inside: mail is routed as ours only to them (RecipientResolver), an added one is not yet (BUG-401).
        var domains = await db.Domains.IgnoreQueryFilters().AsNoTracking().Where(d => d.TenantId == tenant && d.DeletedAt == null && d.VerifiedAt != null)
            .Select(d => d.Domain).ToListAsync(ct);
        return ok.Where(t => domains.Contains(t[(t.LastIndexOf('@') + 1)..])).ToList();
    }

    /// <summary>Token of a mailbox in the loop header: a forward never passes the same mailbox twice.</summary>
    public string LoopToken(Guid mailboxId) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.ASCII.GetBytes(settings.MailHostname), mailboxId.ToByteArray()))[..16];

    public static int CountHeader(byte[] raw, string name)
    {
        // Only the header block, case-insensitive field names at line starts.
        var text = Encoding.Latin1.GetString(raw, 0, Math.Min(raw.Length, 256 * 1024));
        var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var head = end < 0 ? text : text[..end];
        var count = 0;
        foreach (var line in head.Split("\r\n"))
        {
            if (line.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase))
            {
                count++;
            }
        }

        return count;
    }

    public static bool HeaderContains(byte[] raw, string name, string value)
    {
        var text = Encoding.Latin1.GetString(raw, 0, Math.Min(raw.Length, 256 * 1024));
        var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var head = (end < 0 ? text : text[..end]).Replace("\r\n\t", " ", StringComparison.Ordinal).Replace("\r\n ", " ", StringComparison.Ordinal);
        return head.Split("\r\n").Any(l => l.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase) && l.Contains(value, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>True when the forward went out (or was delivered here).</summary>
    private async Task<bool> ForwardAsync(Guid tenant, Guid? userId, string userEmail, Guid mailboxId, string target, IncomingMessage m, CancellationToken ct)
    {
        var token = LoopToken(mailboxId);
        if (CountHeader(m.Raw, "Received") > MaxReceivedForForwarding || HeaderContains(m.Raw, LoopHeader, token))
        {
            log.LogWarning("Forwarding loop detected for mailbox {Mailbox}; not forwarding to {Target}", mailboxId, target);
            return false;
        }

        var ourDomain = userEmail[(userEmail.LastIndexOf('@') + 1)..];
        var envelope = srs.Forward(m.EnvelopeFrom ?? "", ourDomain);
        byte[] message = [.. Encoding.ASCII.GetBytes(LoopHeader + ": " + token + "\r\n"), .. m.Raw];
        message = m.AuthResults is not null
            ? await mail.ArcSealAsync(tenant, ourDomain, message, m.AuthServId ?? settings.MailHostname, m.AuthResults, m.ArcChain, ct)
            : await mail.SignAsync(tenant, ourDomain, message, ct); // internal mail has no signature of its own yet
        return await mail.SendAsync(tenant, userId, envelope, target, message, notification: string.IsNullOrEmpty(envelope), null, m.Facts.RfcMessageId, ct,
            m.Auth is null ? null : AuthJson(m.Auth), postedBy: userEmail);
    }

    /// <summary>
    /// Authentication results as a stored message keeps them (mail.messages.auth_results) from the Authentication-Results value the
    /// MX hands to delivery; a JSON value is kept as it is.
    /// </summary>
    public static string AuthJson(string authResults) =>
        authResults.TrimStart().StartsWith('{')
            ? authResults
            : JsonSerializer.Serialize(new
            {
                spf = AuthResult(authResults, "spf") ?? "none",
                dkim = AuthResult(authResults, "dkim") is { } d ? new[] { new { result = d } } : [],
                dmarc = AuthResult(authResults, "dmarc") ?? "none",
                arc = AuthResult(authResults, "arc") ?? "none",
            });

    // ---------- vacation (RFC 3834) ----------

    /// <summary>RFC 3834 section 2 and 3.1: whether an automatic reply may be sent at all, independent of the user's settings.</summary>
    public static bool MayAutoReply(MessageFacts f, string? envelopeFrom, IReadOnlyCollection<string> userAddresses, IReadOnlyCollection<string> deliveredTo)
    {
        if (string.IsNullOrEmpty(envelopeFrom) || f.AutoSubmitted || f.Bulk || f.ListId is not null || f.ListUnsubscribe is not null)
        {
            return false; // null return path, auto-submitted, Precedence bulk/list/junk, mailing lists
        }

        var sender = envelopeFrom.ToLowerInvariant();
        var local = sender[..Math.Max(0, sender.IndexOf('@'))];
        if (local is "mailer-daemon" or "postmaster" or "listserv" or "majordomo" or "noreply" or "no-reply" or "do-not-reply" or "donotreply"
            || local.StartsWith("owner-", StringComparison.Ordinal) || local.EndsWith("-request", StringComparison.Ordinal)
            || local.StartsWith("bounce", StringComparison.Ordinal))
        {
            return false;
        }

        if (userAddresses.Contains(sender))
        {
            return false;
        }

        // Personal: one of our addresses must be in To or Cc (not only a Bcc or a list expansion), RFC 3834 3.1.1.
        var personal = f.To.Concat(f.Cc).Select(a => a.Address.ToLowerInvariant()).ToHashSet();
        return userAddresses.Concat(deliveredTo.Select(d => d.ToLowerInvariant())).Any(personal.Contains);
    }

    private async Task VacationAsync(Guid tenant, RuleOwner owner, IReadOnlyList<string> deliveredTo, IncomingMessage m, CancellationToken ct)
    {
        var (userId, userEmail) = (owner.Id, owner.Email);
        var v = await db.Vacations.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(x => x.UserId == userId && x.TenantId == tenant, ct);
        var now = DateTimeOffset.UtcNow;
        if (v is null || !v.Enabled || (v.StartAt is { } s && now < s) || (v.EndAt is { } e && now >= e))
        {
            return;
        }

        var addresses = await db.UserAliases.IgnoreQueryFilters().AsNoTracking().Where(a => a.UserId == userId && a.DeletedAt == null)
            .Select(a => a.Email.ToLower()).ToListAsync(ct);
        addresses.Add(userEmail.ToLowerInvariant());
        if (!MayAutoReply(m.Facts, m.EnvelopeFrom, addresses, deliveredTo) || !EnvelopeVouched(m))
        {
            return;
        }

        var sender = m.EnvelopeFrom!.ToLowerInvariant();
        var senderDomain = sender[(sender.LastIndexOf('@') + 1)..];
        // A domain only added is not the organisation's yet: its owners are outside (BUG-552, as BUG-401).
        var inside = await db.Domains.IgnoreQueryFilters().AnyAsync(d => d.TenantId == tenant && d.Domain == senderDomain && d.DeletedAt == null && d.VerifiedAt != null, ct);
        if (v.OnlyOrganization && !inside)
        {
            return;
        }

        // Outlook "Outside my organization": its own message when one is set.
        var html = !inside && v.ExternalHtml is { Length: > 0 } outside ? outside : v.Html;

        if (v.OnlyContacts && !await db.Contacts.IgnoreQueryFilters().AnyAsync(c => c.TenantId == tenant && c.UserId == userId && c.DeletedAt == null
                                                                                  && c.EmailKeys.Contains(sender), ct))
        {
            return;
        }

        // Once per sender per interval; atomic so two parallel deliveries reply once. A domain with DMARC has addresses without end,
        // and each was answered: at most MaxVacationRepliesPerDay senders a day (BUG-336).
        var c = await OpenAsync(ct);
        await using (var cmd = new NpgsqlCommand("""
            INSERT INTO mail.vacation_replies (tenant_id, user_id, sender, last_replied_at)
            SELECT @t, @u, @s, now()
            WHERE (SELECT count(*) FROM (SELECT 1 FROM mail.vacation_replies WHERE user_id = @u AND last_replied_at > now() - interval '1 day' LIMIT @max) d) < @max
            ON CONFLICT (user_id, sender) DO UPDATE SET last_replied_at = now()
              WHERE mail.vacation_replies.last_replied_at < now() - @interval
            RETURNING id
            """, c))
        {
            cmd.Parameters.AddWithValue("t", tenant);
            cmd.Parameters.AddWithValue("u", userId);
            cmd.Parameters.AddWithValue("s", sender);
            cmd.Parameters.AddWithValue("interval", VacationInterval);
            cmd.Parameters.AddWithValue("max", MaxVacationRepliesPerDay);
            if (await cmd.ExecuteScalarAsync(ct) is null)
            {
                return;
            }
        }

        var subject = string.IsNullOrWhiteSpace(v.Subject) ? "Auto: " + (m.Facts.Subject ?? "") : v.Subject;
        // MessageBuilder adds the angle brackets.
        var refs = m.Facts.References.Concat(m.Facts.RfcMessageId is null ? [] : [m.Facts.RfcMessageId]).TakeLast(20).ToList();
        var reply = new MessageBuilder
        {
            From = new MailboxAddress(owner.Name, userEmail),
            To = [new MailboxAddress(null, m.EnvelopeFrom!)],
            Subject = subject,
            MessageId = MessageBuilder.NewMessageId(settings.MailHostname),
            Date = DateTimeOffset.UtcNow,
            InReplyTo = m.Facts.RfcMessageId,
            References = refs,
            HtmlBody = html,
            TextBody = HtmlToText.Convert(html),
            ExtraHeaders = [("Auto-Submitted", "auto-replied"), ("X-Auto-Response-Suppress", "All")],
        }.ToBytes();
        var signed = await mail.SignAsync(tenant, userEmail[(userEmail.LastIndexOf('@') + 1)..], reply, ct);
        // RFC 3834 3.3: the reply goes to the return path and carries a null return path itself.
        await mail.SendAsync(tenant, owner.PersonId, "", m.EnvelopeFrom!, signed, notification: true, owner.Locale, null, ct);
    }

    private async Task<NpgsqlConnection> OpenAsync(CancellationToken ct)
    {
        var c = (NpgsqlConnection)db.Database.GetDbConnection();
        if (c.State != System.Data.ConnectionState.Open)
        {
            await db.Database.OpenConnectionAsync(ct);
        }

        return c;
    }
}
