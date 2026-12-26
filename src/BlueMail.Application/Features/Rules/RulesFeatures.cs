using System.Globalization;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueMail.Application.Common;
using BlueMail.Application.Features.Mail;
using BlueMail.Domain.Audit;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Audit;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Localization;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using BlueMail.MailStore.Search;
using BlueMail.Mime;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using MailboxAddress = BlueMail.Mime.MailboxAddress;

namespace BlueMail.Application.Features.Rules;

// ---------- filters ----------

/// <param name="Problem">Why no mail meets it: the code of what is wrong in its condition, which deliveries skip. Null when it can be read.</param>
public sealed record FilterDto(Guid Id, string Criteria, FilterActions Actions, int SortOrder, bool IsEnabled, string? Problem = null);

public sealed record ListFiltersQuery : IRequest<IReadOnlyList<FilterDto>>;

public sealed class ListFiltersHandler(MailboxOpener opener, BlueMailDbContext db) : IRequestHandler<ListFiltersQuery, IReadOnlyList<FilterDto>>
{
    public async Task<IReadOnlyList<FilterDto>> Handle(ListFiltersQuery q, CancellationToken ct)
    {
        var access = await opener.OpenAsync(null, ct);
        var rows = await db.Filters.AsNoTracking().Where(f => f.MailboxId == access.MailboxId && f.UserId == access.ActorUserId)
            .OrderBy(f => f.SortOrder).ThenBy(f => f.CreatedAt).ToListAsync(ct);
        var filters = rows.Select(f => (Row: f, Actions: FilterActions.Parse(f.Actions))).ToList();
        // Without labels deleted since: the form sent them back and saving the filter was refused (BUG-564).
        var there = await FilterRules.LabelsThereAsync(db, access, filters.SelectMany(f => f.Actions.LabelIds), ct);
        return filters.Select(f => new FilterDto(f.Row.Id, f.Row.Criteria, f.Actions with { LabelIds = [.. f.Actions.LabelIds.Where(there.Contains)] },
            f.Row.SortOrder, f.Row.IsEnabled, ProblemOf(f.Row.Criteria))).ToList();
    }

    private static string? ProblemOf(string criteria)
    {
        try
        {
            SearchParser.Parse(criteria, SearchContext.Utc());
            return null;
        }
        catch (SearchSyntaxException e)
        {
            return e.Code;
        }
    }
}

public sealed record SaveFilterCommand(Guid? Id, string Criteria, FilterActions Actions, bool IsEnabled = true) : IRequest<Guid>;

public sealed class SaveFilterValidator : AbstractValidator<SaveFilterCommand>
{
    public SaveFilterValidator()
    {
        RuleFor(x => x.Criteria).NotEmpty().WithErrorCode("filter_no_criteria").MaximumLength(SearchParser.MaxLength).WithErrorCode(ValidationCodes.TooLong);
        RuleFor(x => x.Actions).NotNull().Must(a => !a.IsEmpty).WithErrorCode("filter_no_action");
        RuleFor(x => x.Actions.Important).Must(v => v is null or "ALWAYS" or "NEVER").WithErrorCode("invalid_option");
        RuleFor(x => x.Actions.Category).Must(v => v is null or "PRIMARY" or "SOCIAL" or "PROMOTIONS" or "UPDATES" or "FORUMS").WithErrorCode("invalid_option");
        RuleFor(x => x.Actions.LabelIds.Count).LessThanOrEqualTo(20);
    }
}

/// <summary>Shared checks of filter actions: labels of the caller's mailbox, forwarding only to verified addresses.</summary>
public sealed class FilterRules(BlueMailDbContext db)
{
    public const int MaxFilters = 1000;

    /// <summary>Which of these labels still are the mailbox's own.</summary>
    public static async Task<HashSet<Guid>> LabelsThereAsync(BlueMailDbContext db, MailboxAccess access, IEnumerable<Guid> labels, CancellationToken ct)
    {
        var ids = labels.Distinct().ToList();
        return ids.Count == 0 ? [] : (await db.Labels.IgnoreQueryFilters().AsNoTracking()
            .Where(l => ids.Contains(l.Id) && l.TenantId == access.TenantId && l.MailboxId == access.MailboxId && l.DeletedAt == null).Select(l => l.Id).ToListAsync(ct)).ToHashSet();
    }

    public async Task CheckAsync(MailboxAccess access, FilterActions a, CancellationToken ct)
    {
        if (a.LabelIds.Count > 0)
        {
            var own = await db.Labels.AsNoTracking().CountAsync(l => a.LabelIds.Contains(l.Id) && l.MailboxId == access.MailboxId && l.SystemKey == null && l.DeletedAt == null, ct);
            if (own != a.LabelIds.Distinct().Count())
            {
                throw AppException.BadRequest("label_not_found");
            }
        }

        if (a.ForwardTo is { } to && !await db.ForwardingAddresses.AnyAsync(f => f.UserId == access.ActorUserId && f.TargetEmail == to.ToLowerInvariant()
                                                                                   && f.VerifiedAt != null && f.DeletedAt == null, ct))
        {
            throw AppException.BadRequest("forward_not_verified");
        }
    }
}

public sealed class SaveFilterHandler(MailboxOpener opener, BlueMailDbContext db, SearchContexts contexts, FilterRules rules) : IRequestHandler<SaveFilterCommand, Guid>
{
    public async Task<Guid> Handle(SaveFilterCommand c, CancellationToken ct)
    {
        var access = await opener.OpenAsync(null, ct);
        var owner = await contexts.ForMailboxAsync(access.TenantId, access.MailboxId, access.ActorUserId, ct);
        if (SearchContexts.ParseRule(c.Criteria, owner) is null)
        {
            throw AppException.BadRequest("filter_no_criteria");
        }

        var actions = c.Actions with { ForwardTo = c.Actions.ForwardTo?.Trim().ToLowerInvariant() is { Length: > 0 } f ? f : null };
        await rules.CheckAsync(access, actions, ct);
        MailFilter? row;
        // Every message delivered runs the mailbox's filters: their number is counted and added under the mailbox's lock (BUG-312).
        await using var tx = c.Id is null ? await Common.PersonLock.BeginAsync(db, "filters", access.MailboxId, ct) : null;
        if (c.Id is { } id)
        {
            row = await db.Filters.FirstOrDefaultAsync(f => f.Id == id && f.MailboxId == access.MailboxId && f.UserId == access.ActorUserId, ct)
                  ?? throw AppException.NotFound("filter_not_found");
        }
        else
        {
            if (await db.Filters.CountAsync(f => f.MailboxId == access.MailboxId, ct) >= FilterRules.MaxFilters)
            {
                throw AppException.BadRequest("too_many_filters");
            }

            var next = await db.Filters.Where(f => f.MailboxId == access.MailboxId).MaxAsync(f => (int?)f.SortOrder, ct) ?? 0;
            row = new MailFilter { TenantId = access.TenantId, UserId = access.ActorUserId, MailboxId = access.MailboxId, SortOrder = next + 1 };
            db.Filters.Add(row);
        }

        row.Criteria = c.Criteria.Trim();
        row.Actions = actions.ToJson();
        row.IsEnabled = c.IsEnabled;
        await db.SaveChangesAsync(ct);
        if (tx is not null)
        {
            await tx.CommitAsync(ct);
        }

        return row.Id;
    }
}

public sealed record DeleteFilterCommand(Guid Id) : IRequest<Unit>;

public sealed class DeleteFilterHandler(MailboxOpener opener, BlueMailDbContext db) : IRequestHandler<DeleteFilterCommand, Unit>
{
    public async Task<Unit> Handle(DeleteFilterCommand c, CancellationToken ct)
    {
        var access = await opener.OpenAsync(null, ct);
        var n = await db.Filters.Where(f => f.Id == c.Id && f.MailboxId == access.MailboxId && f.UserId == access.ActorUserId)
            .ExecuteUpdateAsync(f => f.SetProperty(x => x.DeletedAt, DateTimeOffset.UtcNow), ct);
        return n == 0 ? throw AppException.NotFound("filter_not_found") : Unit.Value;
    }
}

public sealed record ReorderFiltersCommand(IReadOnlyList<Guid> Ids) : IRequest<Unit>;

public sealed class ReorderFiltersValidator : AbstractValidator<ReorderFiltersCommand>
{
    public ReorderFiltersValidator()
    {
        // An id twice ended in a 500 (ToDictionary), and the list had no bound (BUG-296).
        RuleFor(x => x.Ids).NotNull().WithErrorCode(ValidationCodes.Required);
        RuleFor(x => x.Ids.Count).LessThanOrEqualTo(FilterRules.MaxFilters).WithErrorCode(ValidationCodes.TooMany).When(x => x.Ids is not null);
        RuleFor(x => x.Ids).Must(ids => ids.Distinct().Count() == ids.Count).WithErrorCode(ValidationCodes.InvalidFormat)
            .When(x => x.Ids is not null && x.Ids.Count <= FilterRules.MaxFilters);
    }
}

public sealed class ReorderFiltersHandler(MailboxOpener opener, BlueMailDbContext db) : IRequestHandler<ReorderFiltersCommand, Unit>
{
    public async Task<Unit> Handle(ReorderFiltersCommand c, CancellationToken ct)
    {
        var access = await opener.OpenAsync(null, ct);
        var rows = await db.Filters.Where(f => f.MailboxId == access.MailboxId && f.UserId == access.ActorUserId).ToListAsync(ct);
        var order = c.Ids.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i);
        foreach (var f in rows)
        {
            f.SortOrder = order.TryGetValue(f.Id, out var i) ? i + 1 : rows.Count + f.SortOrder;
        }

        await db.SaveChangesAsync(ct);
        return Unit.Value;
    }
}

/// <summary>Counts what a query matches now (for "Also apply to N matching conversations" and the filter preview).</summary>
public sealed record CountMatchesQuery(string Criteria) : IRequest<int>;

public sealed class CountMatchesHandler(MailboxOpener opener, PgMailStore store, SearchContexts contexts) : IRequestHandler<CountMatchesQuery, int>
{
    public const int Cap = 5000;

    public async Task<int> Handle(CountMatchesQuery q, CancellationToken ct)
    {
        var access = await opener.OpenAsync(null, ct);
        var owner = await contexts.ForMailboxAsync(access.TenantId, access.MailboxId, access.ActorUserId, ct);
        var node = SearchContexts.ParseRule(q.Criteria, owner) ?? throw AppException.BadRequest("filter_no_criteria");
        return (await store.SearchMessagesAsync(access, node, owner.Addresses, null, Cap, ct)).Count;
    }
}

public sealed record FilterJobDto(Guid Id, string Status, int Total, int Done);

public sealed record ApplyFilterCommand(Guid FilterId) : IRequest<FilterJobDto>;

public sealed class ApplyFilterHandler(MailboxOpener opener, BlueMailDbContext db) : IRequestHandler<ApplyFilterCommand, FilterJobDto>
{
    public const int MaxActivePerUser = 3;

    public async Task<FilterJobDto> Handle(ApplyFilterCommand c, CancellationToken ct)
    {
        var access = await opener.OpenAsync(null, ct);
        _ = await db.Filters.AsNoTracking().FirstOrDefaultAsync(f => f.Id == c.FilterId && f.MailboxId == access.MailboxId && f.UserId == access.ActorUserId, ct)
            ?? throw AppException.NotFound("filter_not_found");

        // One queue serves every tenant in order: a person keeps only a few jobs in it (BUG-177), as with bulk mail jobs. Counted
        // and added under a lock of that person: requests at once all counted the same jobs and each added one (BUG-306).
        await using var tx = await Common.PersonLock.BeginAsync(db, "filter-jobs", access.ActorUserId, ct);
        var active = await db.FilterJobs.CountAsync(j => j.UserId == access.ActorUserId
            && (j.Status == FilterJobStatus.Queued || j.Status == FilterJobStatus.Running), ct);
        if (active >= MaxActivePerUser)
        {
            throw AppException.BadRequest("too_many_jobs");
        }

        var job = new FilterJob
        {
            Id = Guid.NewGuid(), TenantId = access.TenantId, UserId = access.ActorUserId, MailboxId = access.MailboxId, FilterId = c.FilterId,
            Status = FilterJobStatus.Queued, CreatedAt = DateTimeOffset.UtcNow,
        };
        db.FilterJobs.Add(job);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new FilterJobDto(job.Id, "QUEUED", 0, 0);
    }
}

public sealed record GetFilterJobQuery(Guid Id) : IRequest<FilterJobDto>;

public sealed class GetFilterJobHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<GetFilterJobQuery, FilterJobDto>
{
    public async Task<FilterJobDto> Handle(GetFilterJobQuery q, CancellationToken ct)
    {
        var j = await db.FilterJobs.AsNoTracking().FirstOrDefaultAsync(x => x.Id == q.Id && x.UserId == me.UserId, ct) ?? throw AppException.NotFound("job_not_found");
        return new FilterJobDto(j.Id, EnumNames.ToUpperSnake(j.Status.ToString()), j.Total, j.Done);
    }
}

public sealed record ExportFiltersQuery : IRequest<string>;

public sealed class ExportFiltersHandler(MailboxOpener opener, BlueMailDbContext db) : IRequestHandler<ExportFiltersQuery, string>
{
    public async Task<string> Handle(ExportFiltersQuery q, CancellationToken ct)
    {
        var access = await opener.OpenAsync(null, ct);
        var user = await db.Users.AsNoTracking().FirstAsync(u => u.Id == access.ActorUserId, ct);
        return GmailFilters.Export(await PortableAsync(db, access.TenantId, access.MailboxId, access.ActorUserId, ct), user.DisplayName, user.PrimaryEmail, DateTimeOffset.UtcNow);
    }

    /// <summary>The person's filters of a mailbox with their labels by name; also for the export of all their data, which runs for nobody signed in.</summary>
    public static async Task<IReadOnlyList<PortableFilter>> PortableAsync(BlueMailDbContext db, Guid tenantId, Guid mailboxId, Guid userId, CancellationToken ct)
    {
        var labels = await db.Labels.IgnoreQueryFilters().AsNoTracking().Where(l => l.TenantId == tenantId && l.MailboxId == mailboxId && l.DeletedAt == null)
            .ToDictionaryAsync(l => l.Id, l => (l.Name, l.ParentId), ct);
        var rows = await db.Filters.IgnoreQueryFilters().AsNoTracking()
            .Where(f => f.TenantId == tenantId && f.MailboxId == mailboxId && f.UserId == userId && f.DeletedAt == null).OrderBy(f => f.SortOrder).ToListAsync(ct);
        return rows.Select(f =>
        {
            var a = FilterActions.Parse(f.Actions);
            return new PortableFilter(f.Criteria, a with { LabelIds = [] }, a.LabelIds.Where(labels.ContainsKey).Select(Path).ToList()) { Enabled = f.IsEnabled };
        }).ToList();

        // As Gmail writes a label under another: "Work/Bills" (BUG-692).
        string Path(Guid id)
        {
            var path = "";
            Guid? at = id;
            for (var depth = 0; at is { } l && depth < PgMailStore.MaxLabelDepth && labels.TryGetValue(l, out var label); depth++, at = label.ParentId)
            {
                path = path.Length == 0 ? label.Name : label.Name + "/" + path;
            }

            return path;
        }
    }
}

public sealed record ImportResultDto(int Imported, IReadOnlyList<ImportProblemDto> Problems);

public sealed record ImportProblemDto(int Entry, string Code, string? Detail);

public sealed record ImportFiltersCommand(Stream Xml) : IRequest<ImportResultDto>;

/// <summary>Gmail import: labels are created when missing; forwards to unverified addresses are dropped and reported.</summary>
public sealed class ImportFiltersHandler(MailboxOpener opener, BlueMailDbContext db, PgMailStore store, SearchContexts contexts) : IRequestHandler<ImportFiltersCommand, ImportResultDto>
{
    public async Task<ImportResultDto> Handle(ImportFiltersCommand c, CancellationToken ct)
    {
        var access = await opener.OpenAsync(null, ct);
        IReadOnlyList<PortableFilter> filters;
        List<ImportProblemDto> problems;
        try
        {
            var (f, p) = GmailFilters.Import(c.Xml);
            filters = f;
            problems = p.Select(x => new ImportProblemDto(x.Entry, x.Code, x.Detail)).ToList();
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or FormatException)
        {
            throw AppException.BadRequest("not_gmail_filters");
        }

        var owner = await contexts.ForMailboxAsync(access.TenantId, access.MailboxId, access.ActorUserId, ct);
        var verified = await db.ForwardingAddresses.AsNoTracking().Where(x => x.UserId == access.ActorUserId && x.VerifiedAt != null).Select(x => x.TargetEmail).ToListAsync(ct);
        // The same limit as one at a time: every filter runs on every incoming message (BUG-236). Counted and added under the
        // mailbox's lock, as one at a time is (BUG-312): imports sent at once each filled the same room (BUG-352).
        await using var tx = await Common.PersonLock.BeginAsync(db, "filters", access.MailboxId, ct);
        var next = await db.Filters.Where(f => f.MailboxId == access.MailboxId).MaxAsync(f => (int?)f.SortOrder, ct) ?? 0;
        var room = FilterRules.MaxFilters - await db.Filters.CountAsync(f => f.MailboxId == access.MailboxId, ct);
        var labels = new Migration.ImportLabels(store, access);
        var added = new List<MailFilter>();
        var imported = 0;
        foreach (var f in filters)
        {
            if (imported >= room)
            {
                problems.Add(new ImportProblemDto(f.Entry, "too_many_filters", f.Criteria));
                continue;
            }

            try
            {
                SearchContexts.ParseRule(f.Criteria, owner);
            }
            catch (AppException e)
            {
                problems.Add(new ImportProblemDto(f.Entry, e.Code, f.Criteria));
                continue;
            }

            var actions = f.Actions;
            var enabled = f.Enabled;
            var lostForward = false;
            if (actions.ForwardTo is { } fw && !verified.Contains(fw))
            {
                problems.Add(new ImportProblemDto(f.Entry, "forward_not_verified", fw));
                actions = actions with { ForwardTo = null };
                lostForward = true;
            }

            var labelIds = new List<Guid>();
            foreach (var name in f.LabelNames)
            {
                var path = name.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (path.Length == 0)
                {
                    continue;
                }

                if (await labels.ResolveAsync(path, ct, exact: true) is { } labelId)
                {
                    labelIds.Add(labelId);
                }
                else
                {
                    problems.Add(new ImportProblemDto(f.Entry, "too_many_labels", name));
                }
            }

            actions = actions with { LabelIds = labelIds };
            if (actions.IsEmpty)
            {
                continue;
            }

            if (lostForward && enabled && actions.HidesMailWithoutForward(labelIds.Count > 0))
            {
                enabled = false;
                problems.Add(new ImportProblemDto(f.Entry, "forward_rule_off", null));
            }
            else if (enabled && labelIds.Count == 0 && f.LabelNames.Count > 0 && actions.HidesMailWithoutForward(hasLabels: false))
            {
                enabled = false; // filed under a label that could not be made, the mail would be nowhere (BUG-715)
                problems.Add(new ImportProblemDto(f.Entry, "label_rule_off", null));
            }

            added.Add(new MailFilter
            {
                TenantId = access.TenantId, UserId = access.ActorUserId, MailboxId = access.MailboxId, Criteria = f.Criteria, Actions = actions.ToJson(),
                SortOrder = ++next, IsEnabled = enabled,
            });
            imported++;
        }

        db.Filters.AddRange(added);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new ImportResultDto(imported, problems);
    }
}

// ---------- blocked senders ----------

public sealed record BlockedSenderDto(Guid Id, string AddressOrDomain, DateTimeOffset CreatedAt);

public sealed record ListBlockedQuery : IRequest<IReadOnlyList<BlockedSenderDto>>;

public sealed class ListBlockedHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<ListBlockedQuery, IReadOnlyList<BlockedSenderDto>>
{
    public async Task<IReadOnlyList<BlockedSenderDto>> Handle(ListBlockedQuery q, CancellationToken ct) =>
        await db.BlockedSenders.AsNoTracking().Where(b => b.UserId == me.UserId).OrderBy(b => b.AddressOrDomain)
            .Select(b => new BlockedSenderDto(b.Id, b.AddressOrDomain, b.CreatedAt)).ToListAsync(ct);
}

public sealed record BlockSenderCommand(string AddressOrDomain) : IRequest<Guid>;

public sealed class BlockSenderValidator : AbstractValidator<BlockSenderCommand>
{
    public BlockSenderValidator() =>
        RuleFor(x => x.AddressOrDomain).NotEmpty().MaximumLength(320).Must(BlockSenderHandler.IsValid).WithErrorCode(ValidationCodes.InvalidFormat);
}

public sealed class BlockSenderHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<BlockSenderCommand, Guid>
{
    public static string Normalize(string v) => MailboxRules.ListForm(v) is var s && s.StartsWith('@') ? s[1..] : s; // BUG-379

    public static bool IsValid(string v)
    {
        var s = Normalize(v);
        return s.Contains('@', StringComparison.Ordinal) ? BlueMail.Domain.Common.EmailAddress.TryParse(s, out _) : s.Contains('.', StringComparison.Ordinal) && s.All(c => char.IsLetterOrDigit(c) || c is '.' or '-');
    }

    public async Task<Guid> Handle(BlockSenderCommand c, CancellationToken ct)
    {
        var value = Normalize(c.AddressOrDomain);
        await using var tx = await Common.PersonLock.BeginAsync(db, "blocked-senders", me.UserId, ct); // the bound holds for requests at once (BUG-312)
        var existing = await db.BlockedSenders.FirstOrDefaultAsync(b => b.UserId == me.UserId && b.AddressOrDomain == value, ct);
        if (existing is not null)
        {
            return existing.Id;
        }

        if (await db.BlockedSenders.CountAsync(b => b.UserId == me.UserId, ct) >= AddSafeSenderHandler.Max) // as the safe list (BUG-176)
        {
            throw AppException.BadRequest(ValidationCodes.TooMany);
        }

        await db.SafeSenders.Where(b => b.UserId == me.UserId && b.AddressOrDomain == value)
            .ExecuteUpdateAsync(b => b.SetProperty(x => x.DeletedAt, DateTimeOffset.UtcNow), ct);
        var row = new BlockedSender { TenantId = me.TenantId, UserId = me.UserId, AddressOrDomain = value };
        db.BlockedSenders.Add(row);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return row.Id;
    }
}

public sealed record UnblockSenderCommand(Guid Id) : IRequest<Unit>;

public sealed class UnblockSenderHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<UnblockSenderCommand, Unit>
{
    public async Task<Unit> Handle(UnblockSenderCommand c, CancellationToken ct)
    {
        var n = await db.BlockedSenders.Where(b => b.Id == c.Id && b.UserId == me.UserId).ExecuteUpdateAsync(b => b.SetProperty(x => x.DeletedAt, DateTimeOffset.UtcNow), ct);
        return n == 0 ? throw AppException.NotFound("not_found") : Unit.Value;
    }
}

// ---------- safe senders (Outlook Junk options) ----------

public sealed record ListSafeQuery : IRequest<IReadOnlyList<BlockedSenderDto>>;

public sealed class ListSafeHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<ListSafeQuery, IReadOnlyList<BlockedSenderDto>>
{
    public async Task<IReadOnlyList<BlockedSenderDto>> Handle(ListSafeQuery q, CancellationToken ct) =>
        await db.SafeSenders.AsNoTracking().Where(b => b.UserId == me.UserId).OrderBy(b => b.AddressOrDomain)
            .Select(b => new BlockedSenderDto(b.Id, b.AddressOrDomain, b.CreatedAt)).ToListAsync(ct);
}

public sealed record AddSafeSenderCommand(string AddressOrDomain) : IRequest<Guid>;

public sealed class AddSafeSenderValidator : AbstractValidator<AddSafeSenderCommand>
{
    public AddSafeSenderValidator() =>
        RuleFor(x => x.AddressOrDomain).NotEmpty().MaximumLength(320).Must(BlockSenderHandler.IsValid).WithErrorCode(ValidationCodes.InvalidFormat);
}

public sealed class AddSafeSenderHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<AddSafeSenderCommand, Guid>
{
    public const int Max = 1000;

    public async Task<Guid> Handle(AddSafeSenderCommand c, CancellationToken ct)
    {
        var value = BlockSenderHandler.Normalize(c.AddressOrDomain);
        var existing = await db.SafeSenders.FirstOrDefaultAsync(b => b.UserId == me.UserId && b.AddressOrDomain == value, ct);
        if (existing is not null)
        {
            return existing.Id;
        }

        await using var tx = await Common.PersonLock.BeginAsync(db, "safe-senders", me.UserId, ct); // the bound holds for requests at once (BUG-307)
        if (await db.SafeSenders.CountAsync(b => b.UserId == me.UserId, ct) >= Max)
        {
            throw AppException.BadRequest(ValidationCodes.TooMany);
        }

        // Trusting someone takes them off the blocked list (one or the other, as Outlook keeps it).
        await db.BlockedSenders.Where(b => b.UserId == me.UserId && b.AddressOrDomain == value)
            .ExecuteUpdateAsync(b => b.SetProperty(x => x.DeletedAt, DateTimeOffset.UtcNow), ct);
        var row = new SafeSender { TenantId = me.TenantId, UserId = me.UserId, AddressOrDomain = value };
        db.SafeSenders.Add(row);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return row.Id;
    }
}

public sealed record RemoveSafeSenderCommand(Guid Id) : IRequest<Unit>;

public sealed class RemoveSafeSenderHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<RemoveSafeSenderCommand, Unit>
{
    public async Task<Unit> Handle(RemoveSafeSenderCommand c, CancellationToken ct)
    {
        var n = await db.SafeSenders.Where(b => b.Id == c.Id && b.UserId == me.UserId).ExecuteUpdateAsync(b => b.SetProperty(x => x.DeletedAt, DateTimeOffset.UtcNow), ct);
        return n == 0 ? throw AppException.NotFound("not_found") : Unit.Value;
    }
}

// ---------- vacation ----------

public sealed record VacationDto(bool Enabled, DateTimeOffset? StartAt, DateTimeOffset? EndAt, string Subject, string Html, bool OnlyContacts, bool OnlyOrganization,
    string? ExternalHtml = null, bool BlockCalendar = false, bool DeclineInvitations = false);

public sealed record GetVacationQuery : IRequest<VacationDto>;

public sealed class GetVacationHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<GetVacationQuery, VacationDto>
{
    public async Task<VacationDto> Handle(GetVacationQuery q, CancellationToken ct)
    {
        var v = await db.Vacations.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == me.UserId, ct);
        return v is null ? new VacationDto(false, null, null, "", "", false, false)
            : new VacationDto(v.Enabled, v.StartAt, v.EndAt, v.Subject, v.Html, v.OnlyContacts, v.OnlyOrganization, v.ExternalHtml, v.BlockCalendar, v.DeclineInvitations);
    }
}

public sealed record SaveVacationCommand(bool Enabled, DateTimeOffset? StartAt, DateTimeOffset? EndAt, string Subject, string Html, bool OnlyContacts, bool OnlyOrganization,
    string? ExternalHtml = null, bool BlockCalendar = false, bool DeclineInvitations = false)
    : IRequest<Unit>;

public sealed class SaveVacationValidator : AbstractValidator<SaveVacationCommand>
{
    public SaveVacationValidator()
    {
        RuleFor(x => x.Subject).MaximumLength(500).WithErrorCode(ValidationCodes.TooLong);
        RuleFor(x => x.Html).MaximumLength(100_000).WithErrorCode(ValidationCodes.TooLong);
        RuleFor(x => x.ExternalHtml).MaximumLength(100_000).WithErrorCode(ValidationCodes.TooLong);
        RuleFor(x => x).Must(x => x.StartAt is not null && x.EndAt is not null).When(x => x.Enabled && (x.BlockCalendar || x.DeclineInvitations))
            .WithErrorCode("vacation_block_needs_dates");
        RuleFor(x => x.Html).Must(SaysSomething).When(x => x.Enabled).WithErrorCode("vacation_no_message");
        RuleFor(x => x.ExternalHtml).Must(h => SaysSomething(h!)).When(x => x.Enabled && !x.OnlyOrganization && !string.IsNullOrEmpty(x.ExternalHtml)).WithErrorCode("vacation_no_message");
        RuleFor(x => x.EndAt).GreaterThan(x => x.StartAt).When(x => x.StartAt is not null && x.EndAt is not null).WithErrorCode("date_range_reversed");
    }

    /// <summary>Words or a picture: an empty editor sends "&lt;p&gt;&lt;/p&gt;", and people got an empty answer (BUG-637).</summary>
    private static bool SaysSomething(string html) =>
        !string.IsNullOrWhiteSpace(html) && (html.Contains("<img", StringComparison.OrdinalIgnoreCase) || !string.IsNullOrWhiteSpace(BlueMail.Mime.HtmlToText.Convert(html)));
}

public sealed class SaveVacationHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<SaveVacationCommand, Unit>
{
    public async Task<Unit> Handle(SaveVacationCommand c, CancellationToken ct)
    {
        await using var tx = await Common.PersonLock.BeginAsync(db, "vacation", me.UserId, ct); // two saves at once made the row twice (BUG-553)
        var v = await db.Vacations.FirstOrDefaultAsync(x => x.UserId == me.UserId, ct);
        if (v is null)
        {
            v = new Vacation { UserId = me.UserId, TenantId = me.TenantId };
            db.Vacations.Add(v);
        }

        v.Enabled = c.Enabled;
        v.StartAt = c.StartAt?.ToUniversalTime(); // BUG-590
        v.EndAt = c.EndAt?.ToUniversalTime();
        v.Subject = c.Subject.Trim();
        v.Html = MailHtml.Sanitize(c.Html, _ => null, u => u, showRemote: true).Html;
        v.OnlyContacts = c.OnlyContacts;
        v.OnlyOrganization = c.OnlyOrganization;
        v.ExternalHtml = string.IsNullOrWhiteSpace(c.ExternalHtml) ? null : MailHtml.Sanitize(c.ExternalHtml, _ => null, u => u, showRemote: true).Html;
        v.BlockCalendar = c.BlockCalendar;
        v.DeclineInvitations = c.DeclineInvitations;
        v.UpdatedAt = DateTimeOffset.UtcNow;
        v.AdminSetAt = null; // the person's own answer now (docs/00 D43)
        await db.SaveChangesAsync(ct);
        await BlockCalendarAsync(v, ct);
        // A changed or restarted auto reply answers everyone again once (as Gmail).
        await db.VacationReplies.Where(r => r.UserId == me.UserId).ExecuteDeleteAsync(ct);
        await tx.CommitAsync(ct);
        return Unit.Value;
    }

    /// <summary>The user's one current Out of Office item (fixed UID) follows the auto reply's dates, or goes away.</summary>
    private async Task BlockCalendarAsync(Vacation v, CancellationToken ct)
    {
        var uid = $"oof-{me.UserId:N}@bluemail";
        var item = await db.CalendarItems.FirstOrDefaultAsync(e => e.UserId == me.UserId && e.Uid == uid, ct);
        var blocks = v.Enabled && v.BlockCalendar && v.StartAt is not null && v.EndAt is not null;
        if (item is not null && item.EndAt <= DateTimeOffset.UtcNow && !(blocks && item.StartAt == v.StartAt))
        {
            // An absence that is over stays in the calendar as it was: the next one took its place, or it went with the auto reply (BUG-725).
            item.Uid = $"oof-{Guid.NewGuid():N}@bluemail";
            await db.SaveChangesAsync(ct);
            item = null;
        }

        if (!(v.Enabled && v.BlockCalendar && v.StartAt is { } start && v.EndAt is { } end))
        {
            if (item is not null)
            {
                item.DeletedAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync(ct);
            }

            return;
        }

        var user = await db.Users.AsNoTracking().FirstAsync(u => u.Id == me.UserId, ct);
        if (item is null)
        {
            item = new Domain.Calendar.CalendarItem
            {
                Id = Guid.NewGuid(), TenantId = me.TenantId, UserId = me.UserId, Uid = uid, IsOrganizer = true,
                OrganizerEmail = user.PrimaryEmail, OrganizerName = user.DisplayName, Attendees = "[]",
            };
            db.CalendarItems.Add(item);
        }

        var culture = System.Globalization.CultureInfo.GetCultureInfo(user.Locale ?? "en");
        item.Summary = string.IsNullOrWhiteSpace(v.Subject) ? Infrastructure.Localization.JsonStringLocalizerFactory.Get("calendar.out_of_office", culture) : v.Subject;
        item.StartAt = start.ToUniversalTime();
        item.EndAt = end.ToUniversalTime();
        item.AllDay = false;
        item.TimeZone = user.TimeZone ?? "UTC";
        item.ShowAs = Calendar.ShowAs.OutOfOffice;
        item.Status = "CONFIRMED";
        item.ReminderMinutes = null;
        await db.SaveChangesAsync(ct);
    }
}

// ---------- forwarding ----------

public sealed record ForwardingDto(Guid Id, string TargetEmail, bool Verified, bool IsActive, bool KeepCopy);

public sealed record ForwardingListDto(IReadOnlyList<ForwardingDto> Addresses, bool ExternalAllowed);

public sealed record ListForwardingQuery : IRequest<ForwardingListDto>;

public sealed class ListForwardingHandler(BlueMailDbContext db, ICurrentUser me, Admin.Policies.PolicyService policies) : IRequestHandler<ListForwardingQuery, ForwardingListDto>
{
    public async Task<ForwardingListDto> Handle(ListForwardingQuery q, CancellationToken ct)
    {
        var list = await db.ForwardingAddresses.AsNoTracking().Where(f => f.UserId == me.UserId).OrderBy(f => f.TargetEmail)
            .Select(f => new ForwardingDto(f.Id, f.TargetEmail, f.VerifiedAt != null, f.IsActive, f.KeepCopy)).ToListAsync(ct);
        var allowed = await policies.BoolAsync(me.TenantId, await policies.OrgUnitOfAsync(me.UserId, ct), Admin.Policies.PolicyKeys.AllowExternalForwarding, ct);
        return new ForwardingListDto(list, allowed);
    }
}

public sealed record AddForwardingCommand(string TargetEmail) : IRequest<Guid>;

public sealed class AddForwardingValidator : AbstractValidator<AddForwardingCommand>
{
    public AddForwardingValidator() =>
        RuleFor(x => x.TargetEmail).NotEmpty().MaximumLength(320).Must(e => BlueMail.Domain.Common.EmailAddress.TryParse(e?.Trim(), out _)).WithErrorCode(ValidationCodes.InvalidFormat);
}

/// <summary>Adds an address and mails it a verification code (valid 24 hours, 5 attempts). Nothing is forwarded before.</summary>
public sealed class AddForwardingHandler(BlueMailDbContext db, ICurrentUser me, SystemMail mail, BmSettings settings, AuditWriter audit,
    Admin.Policies.PolicyService policies) : IRequestHandler<AddForwardingCommand, Guid>
{
    public const int MaxAddresses = 20;
    public const int MaxNewPerDay = 10;

    /// <summary>Codes mailed for one address a day, the first included (BUG-189).</summary>
    public const int MaxCodesPerDay = 5;
    private static readonly TimeSpan CodeLifetime = TimeSpan.FromHours(24);

    public async Task<Guid> Handle(AddForwardingCommand c, CancellationToken ct)
    {
        var target = c.TargetEmail.Trim().ToLowerInvariant();
        var user = await db.Users.AsNoTracking().FirstAsync(u => u.Id == me.UserId, ct);
        if ((await MailboxIdentity.PersonalAddressesAsync(db, user, ct)).Contains(target)) // an alias comes back here as well (BUG-688)
        {
            throw AppException.BadRequest("forward_to_self");
        }

        var domain = target[(target.LastIndexOf('@') + 1)..];
        var internalDomain = await db.Domains.AnyAsync(d => d.Domain == domain && d.VerifiedAt != null, ct); // BUG-401
        var allowed = await policies.BoolAsync(me.TenantId, await policies.OrgUnitOfAsync(me.UserId, ct), Admin.Policies.PolicyKeys.AllowExternalForwarding, ct);
        if (!internalDomain && !allowed)
        {
            throw AppException.Forbidden("external_forwarding_disabled");
        }

        // Every code is a mail to an outside address: at most one a minute per address, and a few new addresses a day, also
        // when they are deleted and added again; claimed in the database, as requests may arrive all at once (BUG-182).
        var now = DateTimeOffset.UtcNow;
        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
        var row = await db.ForwardingAddresses.AsNoTracking().FirstOrDefaultAsync(f => f.UserId == me.UserId && f.TargetEmail == target, ct);
        if (row is null)
        {
            // Each new address is a mail to it: the bounds hold for requests at once, to as many addresses (BUG-307).
            await using var tx = await Common.PersonLock.BeginAsync(db, "forwarding", me.UserId, ct);
            if (await db.ForwardingAddresses.CountAsync(f => f.UserId == me.UserId, ct) >= MaxAddresses
                || await db.ForwardingAddresses.IgnoreQueryFilters().CountAsync(f => f.TenantId == me.TenantId && f.UserId == me.UserId && f.CreatedAt > now.AddDays(-1), ct) >= MaxNewPerDay)
            {
                throw AppException.BadRequest("too_many_forwarding_addresses");
            }

            row = new ForwardingAddress
            {
                Id = Guid.NewGuid(), TenantId = me.TenantId, UserId = me.UserId, TargetEmail = target, CodeExpiresAt = now + CodeLifetime, CodesSent = 1, CodesWindowStart = now,
            };
            row.VerificationCodeHash = CodeHash(row.Id, code);
            db.ForwardingAddresses.Add(row);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
            {
                throw AppException.Conflict("forwarding_code_wait"); // the same address, added at the same moment
            }

            await tx.CommitAsync(ct);
        }
        else if (row.VerifiedAt is not null)
        {
            return row.Id;
        }
        else
        {
            var id = row.Id;
            var codeHash = CodeHash(id, code);
            var replaceable = now + CodeLifetime - TimeSpan.FromMinutes(1);
            // A new code resets the guesses: at most MaxCodesPerDay a day, claimed with the code (BUG-189).
            var dayAgo = now.AddDays(-1);
            if (await db.ForwardingAddresses.Where(f => f.Id == id && f.VerifiedAt == null && (f.CodeExpiresAt == null || f.CodeExpiresAt <= replaceable)
                                                    && (f.CodesWindowStart == null || f.CodesWindowStart <= dayAgo || f.CodesSent < MaxCodesPerDay))
                    .ExecuteUpdateAsync(s => s.SetProperty(f => f.VerificationCodeHash, codeHash).SetProperty(f => f.CodeExpiresAt, now + CodeLifetime)
                        .SetProperty(f => f.FailedAttempts, 0)
                        .SetProperty(f => f.CodesSent, f => f.CodesWindowStart == null || f.CodesWindowStart <= dayAgo ? 1 : f.CodesSent + 1)
                        .SetProperty(f => f.CodesWindowStart, f => f.CodesWindowStart == null || f.CodesWindowStart <= dayAgo ? now : f.CodesWindowStart), ct) == 0)
            {
                var limited = await db.ForwardingAddresses.AnyAsync(f => f.Id == id && f.CodesWindowStart > dayAgo && f.CodesSent >= MaxCodesPerDay, ct);
                throw AppException.Conflict(limited ? "forwarding_code_limit" : "forwarding_code_wait");
            }
        }

        var culture = CultureInfo.GetCultureInfo(user.Locale ?? "en");
        var args = new Dictionary<string, object?> { ["user"] = user.PrimaryEmail, ["code"] = code };
        var body = JsonStringLocalizerFactory.Format(JsonStringLocalizerFactory.Get("forwarding.verify.body", culture), culture, args);
        var userDomain = user.PrimaryEmail[(user.PrimaryEmail.LastIndexOf('@') + 1)..];
        var message = new MessageBuilder
        {
            From = new MailboxAddress("BlueMail", "no-reply@" + userDomain),
            To = [new MailboxAddress(null, target)],
            Subject = JsonStringLocalizerFactory.Format(JsonStringLocalizerFactory.Get("forwarding.verify.subject", culture), culture, args),
            MessageId = MessageBuilder.NewMessageId(settings.MailHostname),
            Date = DateTimeOffset.UtcNow,
            TextBody = body,
            ExtraHeaders = [("Auto-Submitted", "auto-generated")],
        }.ToBytes();
        if (!await mail.SendAsync(me.TenantId, me.UserId, "", target, await mail.SignAsync(me.TenantId, userDomain, message, ct), notification: true, user.Locale, null, ct))
        {
            // An address of our own domains nobody has: no code arrives, so it does not stay in the list. Deleted ones count for the day.
            await db.ForwardingAddresses.Where(f => f.Id == row.Id && f.VerifiedAt == null).ExecuteUpdateAsync(f => f.SetProperty(x => x.DeletedAt, DateTimeOffset.UtcNow), ct);
            throw AppException.BadRequest("forwarding_unreachable");
        }

        await audit.WriteAsync(new AuditEntry("forwarding.add", AuditResult.Success, me.TenantId, me.UserId, me.Email, me.Ip, me.UserAgent, "forwarding", target), ct);
        return row.Id;
    }

    public static byte[] CodeHash(Guid id, string code) => SHA256.HashData(Encoding.UTF8.GetBytes(id.ToString("N") + ":" + code));
}

public sealed record VerifyForwardingCommand(Guid Id, string Code) : IRequest<Unit>;

public sealed class VerifyForwardingHandler(BlueMailDbContext db, ICurrentUser me, AuditWriter audit) : IRequestHandler<VerifyForwardingCommand, Unit>
{
    public const int MaxAttempts = 5;

    public async Task<Unit> Handle(VerifyForwardingCommand c, CancellationToken ct)
    {
        var row = await db.ForwardingAddresses.FirstOrDefaultAsync(f => f.Id == c.Id && f.UserId == me.UserId, ct) ?? throw AppException.NotFound("not_found");
        if (row.VerifiedAt is not null)
        {
            return Unit.Value;
        }

        if (row.VerificationCodeHash is null || row.CodeExpiresAt < DateTimeOffset.UtcNow || row.FailedAttempts >= MaxAttempts)
        {
            throw AppException.BadRequest("code_expired");
        }

        // Take one attempt in the database before comparing: read-compare-save let parallel guesses all see the same count
        // (35 of 40 were checked, BUG-167).
        var taken = await db.ForwardingAddresses.Where(f => f.Id == row.Id && f.VerifiedAt == null && f.FailedAttempts < MaxAttempts)
            .ExecuteUpdateAsync(s => s.SetProperty(f => f.FailedAttempts, f => f.FailedAttempts + 1), ct);
        if (taken == 0)
        {
            throw AppException.BadRequest("code_expired");
        }

        if (!CryptographicOperations.FixedTimeEquals(row.VerificationCodeHash, AddForwardingHandler.CodeHash(row.Id, c.Code.Trim())))
        {
            throw AppException.BadRequest("code_invalid");
        }

        row.VerifiedAt = DateTimeOffset.UtcNow;
        row.VerificationCodeHash = null;
        await db.SaveChangesAsync(ct);
        await audit.WriteAsync(new AuditEntry("forwarding.verify", AuditResult.Success, me.TenantId, me.UserId, me.Email, me.Ip, me.UserAgent, "forwarding", row.TargetEmail), ct);
        return Unit.Value;
    }
}

/// <summary>Turns automatic forwarding on for one verified address (off for the others) or off entirely (Id null).</summary>
public sealed record SetActiveForwardingCommand(Guid? Id, bool KeepCopy) : IRequest<Unit>;

public sealed class SetActiveForwardingHandler(BlueMailDbContext db, ICurrentUser me, AuditWriter audit) : IRequestHandler<SetActiveForwardingCommand, Unit>
{
    public async Task<Unit> Handle(SetActiveForwardingCommand c, CancellationToken ct)
    {
        await using var tx = await Common.PersonLock.BeginAsync(db, "forwarding", me.UserId, ct); // one after the other: two were on at once (BUG-553)
        await db.ForwardingAddresses.Where(f => f.UserId == me.UserId && f.IsActive).ExecuteUpdateAsync(f => f.SetProperty(x => x.IsActive, false).SetProperty(x => x.AdminSetAt, (DateTimeOffset?)null), ct);
        string? target = null;
        if (c.Id is { } id)
        {
            var row = await db.ForwardingAddresses.FirstOrDefaultAsync(f => f.Id == id && f.UserId == me.UserId, ct) ?? throw AppException.NotFound("not_found");
            if (row.VerifiedAt is null)
            {
                throw AppException.BadRequest("forward_not_verified");
            }

            row.IsActive = true;
            row.KeepCopy = c.KeepCopy;
            row.AdminSetAt = null; // the person's own forward now (docs/00 D43)
            target = row.TargetEmail;
            await db.SaveChangesAsync(ct);
        }

        await tx.CommitAsync(ct);
        await audit.WriteAsync(new AuditEntry(target is null ? "forwarding.disable" : "forwarding.enable", AuditResult.Success, me.TenantId, me.UserId, me.Email, me.Ip,
            me.UserAgent, "forwarding", target), ct);
        return Unit.Value;
    }
}

public sealed record DeleteForwardingCommand(Guid Id) : IRequest<Unit>;

public sealed class DeleteForwardingHandler(BlueMailDbContext db, ICurrentUser me, AuditWriter audit) : IRequestHandler<DeleteForwardingCommand, Unit>
{
    public async Task<Unit> Handle(DeleteForwardingCommand c, CancellationToken ct)
    {
        var row = await db.ForwardingAddresses.AsNoTracking().Where(f => f.Id == c.Id && f.UserId == me.UserId).Select(f => new { f.TargetEmail, f.IsActive }).FirstOrDefaultAsync(ct);
        var n = await db.ForwardingAddresses.Where(f => f.Id == c.Id && f.UserId == me.UserId)
            .ExecuteUpdateAsync(f => f.SetProperty(x => x.DeletedAt, DateTimeOffset.UtcNow).SetProperty(x => x.IsActive, false), ct);
        if (row is null || n == 0)
        {
            throw AppException.NotFound("not_found");
        }

        // It also ends a forward that was on: recorded, as its start was (BUG-523).
        await audit.WriteAsync(new AuditEntry("forwarding.delete", AuditResult.Success, me.TenantId, me.UserId, me.Email, me.Ip, me.UserAgent, "forwarding", row.TargetEmail,
            NewValueJson: JsonSerializer.Serialize(new { active = row.IsActive })), ct);
        return Unit.Value;
    }
}
