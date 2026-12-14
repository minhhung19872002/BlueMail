using BlueMail.Application.Common;
using BlueMail.Infrastructure.Persistence;
using BlueMail.Domain.Mail;
using BlueMail.MailStore;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.Mail;

public sealed record FolderUsageDto(Guid LabelId, string Name, string? SystemKey, long Bytes, int Messages);

public sealed record LargeMessageDto(Guid MessageId, Guid ThreadId, string? Subject, string? From, long Size, DateTimeOffset ReceivedAt);

public sealed record StorageDto(long UsedBytes, long QuotaBytes, IReadOnlyList<FolderUsageDto> Folders, IReadOnlyList<LargeMessageDto> Largest);

/// <summary>
/// Outlook "Storage" (Settings › General › Storage): which folders take the space and the largest messages, so the user
/// knows what to clean up. A message in several labels counts in each of them.
/// </summary>
public sealed record GetStorageQuery(Guid? MailboxId) : IRequest<StorageDto>;

public sealed class GetStorageHandler(MailboxOpener opener, PgMailStore store, BlueMailDbContext db) : IRequestHandler<GetStorageQuery, StorageDto>
{
    public const int LargestCount = 20;

    public async Task<StorageDto> Handle(GetStorageQuery q, CancellationToken ct)
    {
        var access = await opener.OpenAsync(q.MailboxId, ct);
        var live = db.Messages.IgnoreQueryFilters().AsNoTracking()
            .Where(m => m.TenantId == access.TenantId && m.MailboxId == access.MailboxId && m.DeletedAt == null && m.ExpungedAt == null);
        var labels = await store.GetLabelsAsync(access, ct);
        var sizes = await (from ml in db.MessageLabels.IgnoreQueryFilters()
                           join m in live on ml.MessageId equals m.Id
                           where ml.TenantId == access.TenantId
                           group m by ml.LabelId into g
                           select new { LabelId = g.Key, Bytes = g.Sum(x => x.Size), Count = g.Count() }).ToListAsync(ct);
        var folders = labels.Where(l => l.SystemKey != SystemLabels.AllMail).Select(l => (Label: l, Size: sizes.FirstOrDefault(s => s.LabelId == l.Id)))
            .Where(x => x.Size is not null)
            .Select(x => new FolderUsageDto(x.Label.Id, x.Label.Name, x.Label.SystemKey, x.Size!.Bytes, x.Size.Count))
            .OrderByDescending(f => f.Bytes).ToList();
        var largest = await live.OrderByDescending(m => m.Size).Take(LargestCount)
            .Select(m => new LargeMessageDto(m.Id, m.ThreadId, m.Subject, m.FromName ?? m.FromAddr, m.Size, m.ReceivedAt)).ToListAsync(ct);
        var used = await store.GetUsedBytesAsync(access, ct);
        var quota = await db.Mailboxes.IgnoreQueryFilters().Where(m => m.Id == access.MailboxId).Select(m => m.QuotaBytes).FirstOrDefaultAsync(ct);
        return new StorageDto(used, quota, folders, largest);
    }
}
