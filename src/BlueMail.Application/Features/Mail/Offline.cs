using System.Security.Cryptography;
using System.Text;
using BlueMail.Application.Common;
using BlueMail.Application.Features.Admin.Policies;
using BlueMail.Infrastructure.Security;
using BlueMail.MailStore;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.Logging;

namespace BlueMail.Application.Features.Mail;

// Offline mail (docs/00 D32, like Outlook on the web / Gmail offline): the browser keeps the last N days of mail in IndexedDB,
// encrypted with a key that only this sign-in session gets. The server stores nothing for it: the key is derived, the copy
// is built from the same reads the web app makes when online.

/// <summary>
/// Whether the organisation allows offline mail for the caller and, when it does, the AES-256 key for this session's copy.
/// <see cref="Session"/> names the session (not secret): the browser wipes a copy that belongs to another one.
/// </summary>
public sealed record OfflineAccessDto(bool Allowed, string? Key, string Session);

public sealed record GetOfflineAccessQuery : IRequest<OfflineAccessDto>;

public sealed class GetOfflineAccessHandler(ICurrentUser me, PolicyService policies, KeyService keys) : IRequestHandler<GetOfflineAccessQuery, OfflineAccessDto>
{
    public async Task<OfflineAccessDto> Handle(GetOfflineAccessQuery q, CancellationToken ct)
    {
        var session = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(me.TenantId + ":" + me.UserId + ":" + me.SessionId)))[..32];
        if (!await OfflineMail.AllowedAsync(me, policies, ct))
        {
            return new OfflineAccessDto(false, null, session);
        }

        var key = HMACSHA256.HashData(keys.DeriveKey("offline-mail"), Encoding.UTF8.GetBytes(me.TenantId + ":" + me.UserId + ":" + me.SessionId));
        return new OfflineAccessDto(true, Convert.ToBase64String(key), session);
    }
}

public static class OfflineMail
{
    public static readonly IReadOnlyList<int> Days = [7, 30, 90];

    /// <summary>Threads per package page: each brings every message's body, so pages stay small.</summary>
    public const int MaxPage = 25;

    /// <summary>
    /// The bodies of one thread in a package, in characters (the newest messages first). Threads have no size limit and anyone
    /// can add to one (same subject, a reference): 25 threads of hundreds of large HTML messages were built in the API's memory
    /// at once (BUG-279). A share per thread keeps one huge thread from taking the bodies of the others; what does not fit is
    /// read online.
    /// </summary>
    public const long MaxThreadBodyChars = 640 * 1024;

    /// <summary>
    /// Bodies of one thread in a package, newest first. Each body is read from storage, decrypted and parsed: 25 threads of 100
    /// short messages made one request read 2500 messages, and a person could send many such requests at once (BUG-320).
    /// </summary>
    public const int MaxThreadBodies = 10;

    /// <summary>Packages one person builds at once in a process; the others wait (BUG-320).</summary>
    public static readonly MailStore.PersonGate Packages = new(1);

    public static async Task<bool> AllowedAsync(ICurrentUser me, PolicyService policies, CancellationToken ct) =>
        await policies.BoolAsync(me.TenantId, await policies.OrgUnitOfAsync(me.UserId, ct), PolicyKeys.OfflineMail, ct);
}

/// <summary>One conversation for the offline copy: the thread as the web app shows it and each message's body (remote images off).</summary>
public sealed record OfflineThreadDto(ConversationSummary Summary, ThreadDto Thread, IReadOnlyDictionary<Guid, MessageBodyDto> Bodies);

/// <summary>
/// A page of the offline copy. <see cref="HighestModseq"/> is read before the page, so changes made while the copy was built
/// still come through the changes feed afterwards.
/// </summary>
public sealed record OfflinePackageDto(IReadOnlyList<OfflineThreadDto> Items, string? NextCursor, long HighestModseq);

/// <summary>The last <see cref="Days"/> days page by page, or (incremental sync) exactly <see cref="ThreadIds"/>.</summary>
public sealed record GetOfflinePackageQuery(Guid? MailboxId, int Days, string? Cursor, int Limit = OfflineMail.MaxPage, IReadOnlyList<Guid>? ThreadIds = null)
    : IRequest<OfflinePackageDto>;

public sealed class GetOfflinePackageValidator : AbstractValidator<GetOfflinePackageQuery>
{
    public GetOfflinePackageValidator()
    {
        RuleFor(x => x.Days).Must(d => OfflineMail.Days.Contains(d)).WithErrorCode("invalid_option");
        RuleFor(x => x.Limit).InclusiveBetween(1, OfflineMail.MaxPage);
        RuleFor(x => x.Cursor).MaximumLength(200);
        RuleFor(x => x.ThreadIds).Must(t => t is null || t.Count <= OfflineMail.MaxPage).WithErrorCode(ValidationCodes.TooLong);
    }
}

public sealed class GetOfflinePackageHandler(ICurrentUser me, PolicyService policies, MailboxOpener opener, PgMailStore store, ISender mediator,
    ILogger<GetOfflinePackageHandler> log)
    : IRequestHandler<GetOfflinePackageQuery, OfflinePackageDto>
{
    public async Task<OfflinePackageDto> Handle(GetOfflinePackageQuery q, CancellationToken ct)
    {
        if (!await OfflineMail.AllowedAsync(me, policies, ct))
        {
            throw AppException.Forbidden("offline_disabled");
        }

        var access = await opener.OpenAsync(q.MailboxId, ct);
        using var place = await OfflineMail.Packages.EnterAsync(me.UserId, ct);
        var highest = (await store.GetChangesAsync(access, long.MaxValue - 1, ct)).HighestModseq;
        IReadOnlyList<ConversationSummary> summaries;
        string? next = null;
        if (q.ThreadIds is { } wanted)
        {
            var found = await store.ThreadSummariesAsync(access, wanted, ct);
            summaries = [.. wanted.Distinct().Where(found.ContainsKey).Select(t => found[t])];
        }
        else
        {
            var page = await mediator.Send(new ListConversationsQuery(q.MailboxId, null, "all", false, true, q.Cursor, q.Limit, $"newer_than:{q.Days}d"), ct);
            summaries = page.Items;
            next = page.NextCursor;
        }

        var items = new List<OfflineThreadDto>(summaries.Count);
        foreach (var summary in summaries)
        {
            ThreadDto thread;
            try
            {
                thread = await mediator.Send(new GetThreadQuery(q.MailboxId, summary.ThreadId), ct);
            }
            catch (AppException e) when (e.Status == System.Net.HttpStatusCode.NotFound)
            {
                continue; // gone since the list was read
            }

            var bodies = new Dictionary<Guid, MessageBodyDto>();
            long chars = 0;
            foreach (var m in Enumerable.Reverse(thread.Messages).Take(OfflineMail.MaxThreadBodies)) // the newest first: those are the ones read
            {
                try
                {
                    var body = await mediator.Send(new GetMessageBodyQuery(q.MailboxId, m.Message.Id, false), ct);
                    chars += (body.HtmlDocument?.Length ?? 0) + (body.Text?.Length ?? 0);
                    if (chars > OfflineMail.MaxThreadBodyChars)
                    {
                        break;
                    }

                    bodies[m.Message.Id] = body;
                }
                catch (AppException e) when (e.Status == System.Net.HttpStatusCode.NotFound)
                {
                    // gone meanwhile: the changes feed removes it from the copy
                }
                catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    log.LogError(e, "Offline copy: message {Message} could not be read", m.Message.Id); // the others come (BUG-562)
                }
            }

            items.Add(new OfflineThreadDto(summary, thread, bodies));
        }

        return new OfflinePackageDto(items, next, highest);
    }
}
