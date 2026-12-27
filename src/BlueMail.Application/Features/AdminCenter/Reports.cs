using System.Globalization;
using System.Text;
using BlueMail.Application.Common;
using BlueMail.Domain.Admin;
using BlueMail.Domain.Identity;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Persistence;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.AdminCenter;

// BlueAdmin's product admin contract 10 (docs/00 D42): usage reports BlueAdmin merges across products.

public sealed record CenterReportColumnDto(string Key, string Type, string LabelKey, string Label, bool? Chart);

public sealed record CenterReportInfoDto(string Name, string TitleKey, string Title, string DescriptionKey, string Description, string Kind,
    IReadOnlyList<string> Periods, IReadOnlyList<CenterReportColumnDto> Columns);

public sealed record CenterReportListDto(IReadOnlyList<CenterReportInfoDto> Items);

public sealed record CenterReportDto(string Name, string Period, string From, string To, DateTimeOffset GeneratedAt, IReadOnlyList<CenterReportColumnDto> Columns,
    IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows, string? NextCursor);

public static class CenterReports
{
    public static readonly IReadOnlyList<string> Periods = ["D7", "D30", "D90", "D180"];

    /// <summary>Contract 10.3: the adoption score asks for the last 7 or 30 days only.</summary>
    public static readonly IReadOnlyList<string> AdoptionPeriods = ["D7", "D30"];

    /// <summary>Contract 10.5.</summary>
    public static readonly IReadOnlyList<string> SurveyPeriods = ["D7", "D30", "D90"];

    /// <summary>Name, kind, periods and columns (key, type, chart) of each report BlueMail offers.</summary>
    public static readonly IReadOnlyList<(string Name, string Kind, IReadOnlyList<string> Periods, (string Key, string Type, bool Chart)[] Columns)> All =
    [
        ("activeUsers", "DAILY", Periods, [("date", "date", false), ("activeUsers", "int", true)]),
        ("mailActivity", "DAILY", Periods, [("date", "date", false), ("sent", "int", true), ("received", "int", true)]),
        ("mailboxUsage", "PER_USER", Periods, [("user", "user", false), ("storageUsed", "bytes", true), ("quota", "bytes", false), ("messages", "int", false),
            ("lastActivity", "date", false)]),
        // P-MAIL-24: people per day and way in; one person may count in several. No mobile column: BlueMail has no mobile app.
        ("emailApps", "DAILY", Periods, [("date", "date", false), ("web", "int", true), ("imap", "int", true), ("smtp", "int", true)]),
        // Contract 10.3 (P-MAIL-15): days in the period the person sent mail. BlueMail has no mobile app, so no `mobility` column.
        ("adoption", "PER_USER", AdoptionPeriods, [("user", "user", false), ("communication", "int", true),
            ("lastActivityDate", "date", false)]), // the last of those days (P-MAIL-26)
        // Contract 10.6 (P-MAIL-27): mail to each collaboration group, a row also for one that got none.
        ("groupActivity", "PER_GROUP", Periods, [("group", "group", false), ("lastActivityDate", "date", false), ("mailReceived", "int", true)]),
        // Contract 10.5 (P-MAIL-28): answers to "would you recommend BlueMail?", without names. BlueMail asks about no single part, so no topic.
        ("nps", "DAILY", SurveyPeriods, [("date", "date", false), ("topic", "string", false), ("promoters", "int", true), ("passives", "int", true), ("detractors", "int", true)]),
    ];

    public static IReadOnlyList<CenterReportColumnDto> Columns(string name, CultureInfo c) =>
        [.. All.Single(r => r.Name == name).Columns.Select(col => new CenterReportColumnDto(col.Key, col.Type, $"mail.center.report.{name}.{col.Key}",
            CenterText.Of($"mail.center.report.{name}.{col.Key}", c), col.Chart ? true : null))];
}

public sealed record ListCenterReportsQuery(CultureInfo Culture) : IRequest<CenterReportListDto>;

public sealed class ListCenterReportsHandler : IRequestHandler<ListCenterReportsQuery, CenterReportListDto>
{
    public Task<CenterReportListDto> Handle(ListCenterReportsQuery q, CancellationToken ct) =>
        Task.FromResult(new CenterReportListDto([.. CenterReports.All.Select(r => new CenterReportInfoDto(r.Name,
            $"mail.center.report.{r.Name}", CenterText.Of($"mail.center.report.{r.Name}", q.Culture),
            $"mail.center.report.{r.Name}.help", CenterText.Of($"mail.center.report.{r.Name}.help", q.Culture),
            r.Kind, r.Periods, CenterReports.Columns(r.Name, q.Culture)))]));
}

/// <param name="All">CSV: every row of the period, no pages (contract 10.2).</param>
public sealed record GetCenterReportQuery(string Name, string? Period, int Top, string? Cursor, bool All, CultureInfo Culture) : IRequest<CenterReportDto>;

public sealed class GetCenterReportHandler(BlueMailDbContext db) : IRequestHandler<GetCenterReportQuery, CenterReportDto>
{
    public const int MaxTop = 500;
    public const int MaxCsvRows = 1_000_000;

    public async Task<CenterReportDto> Handle(GetCenterReportQuery q, CancellationToken ct)
    {
        var info = CenterReports.All.FirstOrDefault(r => r.Name == q.Name);
        if (info.Name is null)
        {
            throw AppException.NotFound("report_not_found");
        }

        var period = q.Period ?? "D30";
        if (!info.Periods.Contains(period))
        {
            throw AppException.BadRequest("period_unsupported");
        }

        if (q.Top is < 1 or > MaxTop)
        {
            throw new ValidationFailedException([new FieldError("top", "field_invalid")]);
        }

        // Days in UTC; the last one is yesterday, the last full day (contract 10.2).
        var days = int.Parse(period[1..], CultureInfo.InvariantCulture);
        var to = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1);
        var from = to.AddDays(-(days - 1));
        var start = new DateTimeOffset(from.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var end = new DateTimeOffset(to.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);

        IReadOnlyList<IReadOnlyDictionary<string, object?>> rows;
        string? next = null;
        switch (q.Name)
        {
            case "activeUsers":
            {
                var counts = await db.UserActivityDays.AsNoTracking().Where(a => a.Day >= from && a.Day <= to)
                    .GroupBy(a => a.Day).Select(g => new { Day = g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Day, x => x.Count, ct);
                rows = EveryDay(from, to, d => new Dictionary<string, object?> { ["date"] = Date(d), ["activeUsers"] = counts.GetValueOrDefault(d) });
                break;
            }

            case "emailApps":
            {
                var counts = await db.UserActivityDays.AsNoTracking().Where(a => a.Day >= from && a.Day <= to)
                    .GroupBy(a => a.Day).Select(g => new { Day = g.Key, Web = g.Count(a => a.Web), Imap = g.Count(a => a.Imap), Smtp = g.Count(a => a.Smtp), Known = g.Any(a => a.Web || a.Imap || a.Smtp) })
                    .ToDictionaryAsync(x => x.Day, ct);
                rows = EveryDay(from, to, d =>
                {
                    // People used their mail but not with what: a day from before this was kept. Unknown, not nobody.
                    var day = counts.GetValueOrDefault(d);
                    var unknown = day is { Known: false };
                    return new Dictionary<string, object?>
                    {
                        ["date"] = Date(d), ["web"] = unknown ? null : day?.Web ?? 0, ["imap"] = unknown ? null : day?.Imap ?? 0, ["smtp"] = unknown ? null : day?.Smtp ?? 0,
                    };
                });
                break;
            }

            case "mailActivity":
            {
                // One mail log row per recipient: a message to three people counts three (as delivery reports do).
                var log = await db.MailLog.AsNoTracking().Where(l => l.OccurredAt >= start && l.OccurredAt < end && l.Status == MailLogStatus.Delivered)
                    .GroupBy(l => l.OccurredAt.Date).Select(g => new
                    {
                        Day = g.Key,
                        Sent = g.Count(l => l.Direction == MailDirection.Outbound || l.Direction == MailDirection.Internal),
                        Received = g.Count(l => l.Direction == MailDirection.Inbound || l.Direction == MailDirection.Internal),
                    }).ToListAsync(ct);
                var byDay = log.ToDictionary(x => DateOnly.FromDateTime(x.Day));
                rows = EveryDay(from, to, d => new Dictionary<string, object?>
                {
                    ["date"] = Date(d), ["sent"] = byDay.GetValueOrDefault(d)?.Sent ?? 0, ["received"] = byDay.GetValueOrDefault(d)?.Received ?? 0,
                });
                break;
            }

            case "adoption":
            {
                // A day counts when the person's own mailbox got a Sent copy that day (web, mail programs, scheduled sends);
                // migrated mail does not count. Only people with at least one day (contract 10.3); most days first.
                var offset = Offset(q);
                var take = q.All ? MaxCsvRows : q.Top;
                var sentDays = from m in db.Messages.AsNoTracking()
                               join ml in db.MessageLabels.AsNoTracking() on m.Id equals ml.MessageId
                               join l in db.Labels.AsNoTracking() on ml.LabelId equals l.Id
                               join mb in db.Mailboxes.AsNoTracking() on m.MailboxId equals mb.Id
                               where l.SystemKey == SystemLabels.Sent && !m.Draft && mb.OwnerKind == MailboxOwnerKind.User
                                     && m.ReceivedAt >= start && m.ReceivedAt < end
                                     && !db.ImportedMessages.Any(i => i.MessageId == m.Id)
                               select new { mb.OwnerId, Day = m.ReceivedAt.Date };
                var perUser = sentDays.GroupBy(x => x.OwnerId).Select(g => new { UserId = g.Key, Days = g.Select(x => x.Day).Distinct().Count(), Last = g.Max(x => x.Day) });
                var page = await (from a in perUser
                                  join u in db.Users.AsNoTracking() on a.UserId equals u.Id
                                  where u.DeletedAt == null
                                  orderby a.Days descending, u.Id
                                  select new { u.Id, u.BlueIdSub, u.DisplayName, u.PrimaryEmail, a.Days, a.Last }).Skip(offset).Take(take + 1).ToListAsync(ct);
                if (page.Count > take)
                {
                    page.RemoveAt(page.Count - 1);
                    next = q.All ? null : WriteCursor(offset + take);
                }

                rows = [.. page.Select(r => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
                {
                    ["user"] = new CenterUserRefDto(r.BlueIdSub ?? r.Id.ToString(), r.DisplayName.Length > 0 ? r.DisplayName : r.PrimaryEmail, r.PrimaryEmail),
                    ["communication"] = r.Days, ["lastActivityDate"] = Date(DateOnly.FromDateTime(r.Last)),
                })];
                break;
            }

            case "nps":
            {
                // Days nobody answered are left out (contract 10.5).
                rows = [.. (await db.SurveyAnswers.AsNoTracking().Where(a => a.Day >= from && a.Day <= to).GroupBy(a => a.Day).OrderBy(g => g.Key)
                        .Select(g => new { Day = g.Key, Promoters = g.Count(a => a.Score >= 9), Passives = g.Count(a => a.Score == 7 || a.Score == 8), Detractors = g.Count(a => a.Score <= 6) })
                        .ToListAsync(ct))
                    .Select(d => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
                    {
                        ["date"] = Date(d.Day), ["topic"] = null, ["promoters"] = d.Promoters, ["passives"] = d.Passives, ["detractors"] = d.Detractors,
                    })];
                break;
            }

            case "groupActivity":
            {
                var groups = await db.Groups.AsNoTracking().Where(g => g.Type == GroupType.Collaboration && g.BlueIdGroupId != null)
                    .Select(g => new { g.BlueIdGroupId, g.Name, g.Email, g.BlueIdAliases }).ToListAsync(ct);
                var addresses = groups.SelectMany(g => g.BlueIdAliases.Append(g.Email)).Distinct().ToList();
                var got = await db.MailLog.AsNoTracking()
                    .Where(l => addresses.Contains(l.Rcpt) && l.OccurredAt >= start && l.OccurredAt < end && l.Status == MailLogStatus.Delivered && l.Direction != MailDirection.Outbound)
                    .GroupBy(l => l.Rcpt).Select(g => new { Rcpt = g.Key, Count = g.Count(), Last = g.Max(l => l.OccurredAt) }).ToDictionaryAsync(x => x.Rcpt, ct);
                var offset = Offset(q);
                var take = q.All ? MaxCsvRows : q.Top;
                var page = groups.Select(g =>
                    {
                        var mine = g.BlueIdAliases.Append(g.Email).Distinct().Where(got.ContainsKey).Select(a => got[a]).ToList();
                        return new { g.BlueIdGroupId, g.Name, Count = mine.Sum(x => x.Count), Last = mine.Count == 0 ? (DateTimeOffset?)null : mine.Max(x => x.Last) };
                    })
                    .OrderByDescending(g => g.Count).ThenBy(g => g.BlueIdGroupId, StringComparer.Ordinal).Skip(offset).Take(take + 1).ToList();
                if (page.Count > take)
                {
                    page.RemoveAt(page.Count - 1);
                    next = q.All ? null : WriteCursor(offset + take);
                }

                rows = [.. page.Select(g => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
                {
                    ["group"] = new CenterGroupRefDto(g.BlueIdGroupId!, g.Name),
                    ["lastActivityDate"] = g.Last is { } l ? Date(DateOnly.FromDateTime(l.UtcDateTime)) : null, ["mailReceived"] = g.Count,
                })];
                break;
            }

            default: // mailboxUsage: now, whatever the period; people with the most mail first
            {
                var offset = Offset(q);
                var take = q.All ? MaxCsvRows : q.Top;
                var page = await (from u in db.Users.AsNoTracking()
                                  join m in db.Mailboxes.AsNoTracking() on u.Id equals m.OwnerId
                                  where u.DeletedAt == null && m.OwnerKind == MailboxOwnerKind.User && m.DeletedAt == null
                                  let used = db.Messages.Where(x => x.MailboxId == m.Id && x.ExpungedAt == null && x.DeletedAt == null).Sum(x => (long?)x.Size) ?? 0
                                  orderby used descending, u.Id
                                  select new
                                  {
                                      u.Id, u.BlueIdSub, u.DisplayName, u.PrimaryEmail, UsedBytes = used, m.QuotaBytes,
                                      Messages = db.Messages.Count(x => x.MailboxId == m.Id && x.ExpungedAt == null && x.DeletedAt == null),
                                      Last = db.UserActivityDays.Where(a => a.UserId == u.Id).Max(a => (DateOnly?)a.Day),
                                  }).Skip(offset).Take(take + 1).ToListAsync(ct);
                if (page.Count > take)
                {
                    page.RemoveAt(page.Count - 1);
                    next = q.All ? null : WriteCursor(offset + take);
                }

                rows = [.. page.Select(r => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?>
                {
                    ["user"] = new CenterUserRefDto(r.BlueIdSub ?? r.Id.ToString(), r.DisplayName.Length > 0 ? r.DisplayName : r.PrimaryEmail, r.PrimaryEmail),
                    ["storageUsed"] = r.UsedBytes, ["quota"] = r.QuotaBytes > 0 ? r.QuotaBytes : null, ["messages"] = r.Messages,
                    ["lastActivity"] = r.Last is { } l ? Date(l) : null,
                })];
                break;
            }
        }

        return new CenterReportDto(q.Name, period, Date(from), Date(to), DateTimeOffset.UtcNow, CenterReports.Columns(q.Name, q.Culture), rows, next);
    }

    private static int Offset(GetCenterReportQuery q) =>
        q.Cursor is { Length: > 0 } && !q.All ? ReadCursor(q.Cursor) ?? throw AppException.BadRequest("cursor_invalid") : 0;

    private static string Date(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static List<IReadOnlyDictionary<string, object?>> EveryDay(DateOnly from, DateOnly to, Func<DateOnly, Dictionary<string, object?>> row)
    {
        var list = new List<IReadOnlyDictionary<string, object?>>();
        for (var d = from; d <= to; d = d.AddDays(1))
        {
            list.Add(row(d));
        }

        return list;
    }

    private static string WriteCursor(int offset) => Convert.ToBase64String(Encoding.ASCII.GetBytes("o:" + offset.ToString(CultureInfo.InvariantCulture))).TrimEnd('=');

    private static int? ReadCursor(string cursor)
    {
        try
        {
            var text = Encoding.ASCII.GetString(Convert.FromBase64String(cursor + new string('=', (4 - cursor.Length % 4) % 4)));
            return text.StartsWith("o:", StringComparison.Ordinal) && int.TryParse(text[2..], NumberStyles.None, CultureInfo.InvariantCulture, out var o) ? o : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}

/// <summary>A person in a report (contract 10.2): BlueID's sub, the name, and the address that stands for them in CSV.</summary>
public sealed record CenterUserRefDto(string Id, string DisplayName, string UserPrincipalName);

/// <summary>A group in a report (contract 10.6): BlueID's id and the name, which stands for it in CSV.</summary>
public sealed record CenterGroupRefDto(string Id, string DisplayName);

/// <summary>Contract 10.2 CSV: UTF-8 with BOM, the first line the columns' labels, a person as their address.</summary>
public static class CenterReportCsv
{
    public static byte[] Write(CenterReportDto report)
    {
        var sb = new StringBuilder();
        sb.AppendJoin(',', report.Columns.Select(c => Field(c.Label))).Append("\r\n");
        foreach (var row in report.Rows)
        {
            sb.AppendJoin(',', report.Columns.Select(c => Field(row.GetValueOrDefault(c.Key) switch
            {
                null => "",
                CenterUserRefDto u => u.UserPrincipalName,
                CenterGroupRefDto g => g.DisplayName,
                IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                var v => v.ToString() ?? "",
            }))).Append("\r\n");
        }

        return [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(sb.ToString())];
    }

    /// <summary>RFC 4180 quoting; a text starting like a formula is prefixed so a spreadsheet does not run it.</summary>
    private static string Field(string value)
    {
        if (value.Length > 0 && "=+-@\t\r".Contains(value[0], StringComparison.Ordinal) && !double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
        {
            value = "'" + value;
        }

        return value.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : value;
    }
}
