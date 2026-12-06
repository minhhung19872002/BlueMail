using System.Globalization;
using System.Text.Json;
using BlueMail.Application.Common;
using BlueMail.Application.Features.Compliance;
using BlueMail.Domain.Admin;
using BlueMail.Domain.Audit;
using BlueMail.Domain.Compliance;
using BlueMail.Domain.Identity;
using BlueMail.Infrastructure.Audit;
using BlueMail.Infrastructure.Persistence;
using BlueMail.Infrastructure.Security;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BlueMail.Application.Features.AdminCenter;

// BlueAdmin's product admin contract 6 and 8 (docs/00 D42): BlueMail's steps when a person leaves, and the operation a long step runs as.
// Only steps BlueMail does entirely on its own are offered; convertToShared, forwardTo and autoReply wait for decisions (docs/15).

public sealed record CenterStepDto(string Id, string TitleKey, string Title, string DescriptionKey, string Description, bool DefaultSelected, bool Destructive,
    IReadOnlyList<string> Requires, IReadOnlyList<string> Conflicts, IReadOnlyList<CenterFieldDto> Parameters);

public sealed record CenterStepsDto(IReadOnlyList<CenterStepDto> Steps);

public sealed record CenterStepResultDto(string Id, string Status, string? MessageKey, string? Message);

public sealed record CenterOperationDto(string Id, string Kind, string Status, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, int? Progress,
    IReadOnlyList<CenterStepResultDto> Results);

public sealed record CenterOffboardingResultDto(IReadOnlyList<CenterStepResultDto> Results, CenterOperationDto? Operation);

public static class CenterOperations
{
    public static readonly TimeSpan Keep = TimeSpan.FromDays(7);
    public static readonly TimeSpan Replay = TimeSpan.FromHours(24);

    public static readonly IReadOnlyList<(string Id, bool DefaultSelected)> Steps =
    [
        ("signOutEverywhere", true),
        ("removeFromSharedAccess", true),
        ("exportMailbox", false),
    ];

    public static string IdOf(CenterRequest r) => "op_" + r.Id.ToString("N");

    public static Guid? Parse(string id) => id.StartsWith("op_", StringComparison.Ordinal) && Guid.TryParseExact(id[3..], "N", out var g) ? g : null;

    public static CenterStepResultDto Result(string id, string status, string? key, CultureInfo c) =>
        new(id, status, key, key is null ? null : CenterText.Of(key, c));

    /// <summary>The stored results with the running export's state now; null operation when nothing ran on.</summary>
    public static async Task<CenterOperationDto?> OperationAsync(BlueMailDbContext db, CenterRequest r, CultureInfo c, CancellationToken ct)
    {
        if (r.ExportId is not { } exportId)
        {
            return null;
        }

        var stored = JsonSerializer.Deserialize<List<CenterStepResultDto>>(r.Results, JsonSerializerOptions.Web) ?? [];
        var export = await db.DataExports.AsNoTracking().FirstOrDefaultAsync(e => e.Id == exportId, ct);
        var (status, progress, updated) = export switch
        {
            null => ("FAILED", (int?)null, r.CreatedAt),
            { Status: JobStatus.Done } => ("SUCCEEDED", 100, export.FinishedAt ?? r.CreatedAt),
            { Status: JobStatus.Failed or JobStatus.Cancelled } => ("FAILED", null, export.FinishedAt ?? r.CreatedAt),
            _ => ("RUNNING", export.Total > 0 ? Math.Clamp(export.Done * 100 / export.Total, 0, 99) : 0, export.StartedAt ?? r.CreatedAt),
        };
        var key = status switch { "SUCCEEDED" => "mail.off.result.exportReady", "FAILED" => "mail.off.result.exportFailed", _ => "mail.off.result.exportRunning" };
        var results = stored.Select(s => s.Id == "exportMailbox" && s.Status == "RUNNING" ? Result(s.Id, status, key, c) : s with
        {
            Message = s.MessageKey is null ? null : CenterText.Of(s.MessageKey, c),
        }).ToList();
        var overall = results.Any(x => x.Status == "RUNNING") ? "RUNNING"
            : results.All(x => x.Status is "SUCCEEDED" or "SKIPPED") ? "SUCCEEDED"
            : results.All(x => x.Status == "FAILED") ? "FAILED" : "PARTIAL";
        return new CenterOperationDto(IdOf(r), r.Kind, overall, r.CreatedAt, updated, progress, results);
    }
}

public sealed record GetCenterOffboardingQuery(string Sub, CultureInfo Culture) : IRequest<CenterStepsDto>;

public sealed class GetCenterOffboardingHandler(BlueMailDbContext db) : IRequestHandler<GetCenterOffboardingQuery, CenterStepsDto>
{
    public async Task<CenterStepsDto> Handle(GetCenterOffboardingQuery q, CancellationToken ct)
    {
        var subject = await CardData.FindAsync(db, q.Sub, ct);
        if (subject?.User is null)
        {
            throw AppException.NotFound("user_not_found");
        }

        return new CenterStepsDto([.. CenterOperations.Steps.Select(s => new CenterStepDto(s.Id, $"mail.off.{s.Id}", CenterText.Of($"mail.off.{s.Id}", q.Culture),
            $"mail.off.{s.Id}.help", CenterText.Of($"mail.off.{s.Id}.help", q.Culture), s.DefaultSelected, false, [], [], []))]);
    }
}

public sealed record RunCenterOffboardingCommand(string Sub, JsonElement Body, CultureInfo Culture) : IRequest<CenterOffboardingResultDto>;

/// <summary>Contract 6.2: checks only with dryRun; otherwise runs each chosen step once per requestId (a database rule), audited.</summary>
public sealed class RunCenterOffboardingHandler(BlueMailDbContext db, ICurrentUser me, AuditWriter audit, ISessionValidator sessions)
    : IRequestHandler<RunCenterOffboardingCommand, CenterOffboardingResultDto>
{
    public async Task<CenterOffboardingResultDto> Handle(RunCenterOffboardingCommand c, CancellationToken ct)
    {
        var subject = await CardData.FindAsync(db, c.Sub, ct);
        if (subject?.User is not { } user)
        {
            throw AppException.NotFound("user_not_found");
        }

        var (steps, dryRun, requestId) = Read(c.Body);
        var culture = c.Culture;
        if (dryRun)
        {
            var preview = new List<CenterStepResultDto>();
            foreach (var step in steps)
            {
                preview.Add(step switch
                {
                    "removeFromSharedAccess" when !await db.SharedMailboxMembers.AnyAsync(m => m.UserId == user.Id, ct) =>
                        CenterOperations.Result(step, "SKIPPED", "mail.off.result.noSharedAccess", culture),
                    "exportMailbox" when await ExportBlockerAsync(user, ct) is { } why => CenterOperations.Result(step, "WOULD_FAIL", why, culture),
                    _ => CenterOperations.Result(step, "WOULD_SUCCEED", null, culture),
                });
            }

            return new CenterOffboardingResultDto(preview, null);
        }

        // The same requestId again within 24 hours: the earlier answer, nothing runs again.
        var earlier = await db.CenterRequests.AsNoTracking().FirstOrDefaultAsync(r => r.RequestId == requestId!.Value, ct);
        if (earlier is not null)
        {
            return await ReplayAsync(earlier, culture, ct);
        }

        var row = new CenterRequest
        {
            Id = Guid.NewGuid(), TenantId = me.TenantId, RequestId = requestId!.Value, Kind = "offboarding", SubjectUserId = user.Id,
            RequestedBy = me.UserId == Guid.Empty ? null : me.UserId, CreatedAt = DateTimeOffset.UtcNow,
        };
        db.CenterRequests.Add(row);
        try
        {
            await db.SaveChangesAsync(ct); // claims the requestId before anything runs
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            db.ChangeTracker.Clear();
            return await ReplayAsync(await db.CenterRequests.AsNoTracking().FirstAsync(r => r.RequestId == requestId.Value, ct), culture, ct);
        }

        var results = new List<CenterStepResultDto>();
        foreach (var step in steps)
        {
            results.Add(await RunAsync(step, user, row, culture, ct));
        }

        row.Results = JsonSerializer.Serialize(results, JsonSerializerOptions.Web);
        await db.SaveChangesAsync(ct);
        await audit.WriteAsync(new AuditEntry("offboarding.run", results.All(r => r.Status != "FAILED") ? AuditResult.Success : AuditResult.Failure, me.TenantId,
            row.RequestedBy, me.Email, me.Ip, me.UserAgent, "user", user.Id.ToString(),
            NewValueJson: JsonSerializer.Serialize(results.ToDictionary(r => r.Id, r => r.Status))), ct);
        return new CenterOffboardingResultDto(results, await CenterOperations.OperationAsync(db, row, culture, ct));
    }

    private async Task<CenterOffboardingResultDto> ReplayAsync(CenterRequest r, CultureInfo c, CancellationToken ct)
    {
        if (r.Kind != "offboarding" || DateTimeOffset.UtcNow - r.CreatedAt > CenterOperations.Replay)
        {
            throw new ValidationFailedException([new FieldError("requestId", "field_invalid")]); // an old key is not used again
        }

        var stored = JsonSerializer.Deserialize<List<CenterStepResultDto>>(r.Results, JsonSerializerOptions.Web) ?? [];
        var operation = await CenterOperations.OperationAsync(db, r, c, ct);
        return new CenterOffboardingResultDto(operation?.Results ?? [.. stored.Select(s => CenterOperations.Result(s.Id, s.Status, s.MessageKey, c))], operation);
    }

    private static (List<string> Steps, bool DryRun, Guid? RequestId) Read(JsonElement body)
    {
        var errors = new List<FieldError>();
        var steps = new List<string>();
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("steps", out var list) || list.ValueKind != JsonValueKind.Array || list.GetArrayLength() == 0)
        {
            throw new ValidationFailedException([new FieldError("steps", "field_required")]);
        }

        foreach (var s in list.EnumerateArray())
        {
            var id = s.ValueKind == JsonValueKind.Object && s.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString()! : "";
            if (CenterOperations.Steps.All(x => x.Id != id))
            {
                throw AppException.BadRequest("step_not_found");
            }

            if (steps.Contains(id))
            {
                errors.Add(new FieldError("steps", "field_invalid"));
            }

            steps.Add(id);
        }

        var dryRun = body.TryGetProperty("dryRun", out var d) && d.ValueKind == JsonValueKind.True;
        Guid? requestId = null;
        if (body.TryGetProperty("requestId", out var r) && r.ValueKind == JsonValueKind.String)
        {
            requestId = Guid.TryParse(r.GetString(), out var g) ? g : null;
            if (requestId is null)
            {
                errors.Add(new FieldError("requestId", "field_invalid"));
            }
        }
        else if (!dryRun)
        {
            errors.Add(new FieldError("requestId", "field_required"));
        }

        if (errors.Count > 0)
        {
            throw new ValidationFailedException(errors);
        }

        // Steps run in the order BlueMail declares them, whatever order they were sent in.
        return ([.. CenterOperations.Steps.Select(x => x.Id).Where(steps.Contains)], dryRun, requestId);
    }

    private async Task<string?> ExportBlockerAsync(User user, CancellationToken ct)
    {
        if (!await db.Mailboxes.AnyAsync(m => m.OwnerId == user.Id && m.DeletedAt == null, ct))
        {
            return "mail.off.result.noMailbox";
        }

        return await db.DataExports.AnyAsync(x => x.Kind == ExportKind.UserData && x.SubjectUserId == user.Id
                                                  && (x.Status == JobStatus.Queued || x.Status == JobStatus.Running), ct)
            ? "mail.off.result.exportAlreadyRunning"
            : null;
    }

    private async Task<CenterStepResultDto> RunAsync(string step, User user, CenterRequest row, CultureInfo c, CancellationToken ct)
    {
        switch (step)
        {
            case "signOutEverywhere":
            {
                // A new stamp ends web sessions and open IMAP/SMTP connections (MailLoginService.StillValidAsync).
                await db.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.SecurityStamp, Guid.NewGuid().ToString("N")), ct);
                await sessions.InvalidateUserAsync(user.Id);
                return CenterOperations.Result(step, "SUCCEEDED", "mail.off.result.signedOut", c);
            }

            case "removeFromSharedAccess":
            {
                var rows = await db.SharedMailboxMembers.Where(m => m.UserId == user.Id).ToListAsync(ct);
                if (rows.Count == 0)
                {
                    return CenterOperations.Result(step, "SKIPPED", "mail.off.result.noSharedAccess", c);
                }

                db.SharedMailboxMembers.RemoveRange(rows);
                await db.SaveChangesAsync(ct);
                await sessions.InvalidateUserAsync(user.Id);
                return CenterOperations.Result(step, "SUCCEEDED", "mail.off.result.sharedAccessRemoved", c);
            }

            default: // exportMailbox: runs on in the export worker; the operation follows it
            {
                if (await ExportBlockerAsync(user, ct) is { } why)
                {
                    return CenterOperations.Result(step, "FAILED", why, c);
                }

                var export = new DataExport
                {
                    Id = Guid.NewGuid(), TenantId = user.TenantId, Kind = ExportKind.UserData, RequestedBy = row.RequestedBy ?? user.Id, SubjectUserId = user.Id,
                    Format = "MBOX", Status = JobStatus.Queued, CreatedAt = DateTimeOffset.UtcNow,
                };
                db.DataExports.Add(export);
                row.ExportId = export.Id;
                await db.SaveChangesAsync(ct);
                await audit.WriteAsync(new AuditEntry("export.user.request", AuditResult.Success, me.TenantId, row.RequestedBy, me.Email, me.Ip, me.UserAgent, "user",
                    user.Id.ToString()), ct);
                return CenterOperations.Result(step, "RUNNING", "mail.off.result.exportRunning", c);
            }
        }
    }
}

public sealed record GetCenterOperationQuery(string Id, CultureInfo Culture) : IRequest<CenterOperationDto>;

public sealed class GetCenterOperationHandler(BlueMailDbContext db) : IRequestHandler<GetCenterOperationQuery, CenterOperationDto>
{
    public async Task<CenterOperationDto> Handle(GetCenterOperationQuery q, CancellationToken ct)
    {
        var id = CenterOperations.Parse(q.Id) ?? throw AppException.NotFound("operation_not_found");
        var row = await db.CenterRequests.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, ct); // the tenant filter keeps others out
        return row is null ? throw AppException.NotFound("operation_not_found")
            : await CenterOperations.OperationAsync(db, row, q.Culture, ct) ?? throw AppException.NotFound("operation_not_found");
    }
}
