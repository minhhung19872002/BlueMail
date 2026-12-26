using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueMail.Application.Common;
using BlueMail.Domain.Audit;
using BlueMail.Domain.Compliance;
using BlueMail.Domain.Migration;
using BlueMail.Infrastructure.Audit;
using BlueMail.Infrastructure.Persistence;
using BlueMail.Infrastructure.Security;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BlueMail.Application.Features.Migration.Cloud;

// Moving an organisation from Microsoft 365 or Google Workspace (docs/00 D45, BlueAdmin P-MAIL-13). Handlers do not check
// permissions: the controllers do (mail.admin.migration.edit in BlueMail's console, mail.admin.center.* under /blueadmin).

public sealed record ConnectionCheckDto(bool SignedIn, string? SignInError, bool? CanReadUsers, bool? CanReadMail, bool? CanReadCalendar, bool? CanReadContacts,
    bool? CanReadRules, string? TestedAddress, string? Detail);

public sealed record MigrationConnectionDto(Guid Id, string Kind, string Name, string? DirectoryId, string? ClientId, string? ClientEmail, bool HasSecret,
    DateTimeOffset? SecretExpiresAt, DateTimeOffset CreatedAt, DateTimeOffset? CheckedAt, ConnectionCheckDto? Check, string Etag);

public sealed record MigrationUserInput(string Source, string Target);

public sealed record MigrationCountsDto(int Users, int Queued, int Running, int Done, int Failed, int Cancelled, int NotStarted);

public sealed record MigrationBatchDto(Guid Id, string Name, Guid ConnectionId, string Kind, IReadOnlyList<string> Workloads, string Status, MigrationCountsDto Counts,
    int Runs, DateTimeOffset? LastRunAt, DateTimeOffset CreatedAt, DateTimeOffset? MailSince = null);

public sealed record MigrationUserDto(string SourceAddress, Guid UserId, string? TargetEmail, Guid? JobId, string Status, int Total, int Imported, int Skipped,
    int Failed, string? Error, string? Current, CloudReport Report, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt);

public sealed record MigrationBatchDetailDto(MigrationBatchDto Batch, IReadOnlyList<MigrationUserDto> Users);

public sealed record MigrationRunResultDto(int Started, IReadOnlyList<string> Busy);

internal static class MigrationRules
{
    public const int MaxUsers = 2000;

    public static string Kind(MigrationKind k) => k == MigrationKind.M365 ? "M365" : "GOOGLE";

    public static MigrationConnectionDto Dto(MigrationConnection c)
    {
        ConnectionCheckDto? check = null;
        if (c.CheckResult is { Length: > 0 } json)
        {
            try
            {
                check = JsonSerializer.Deserialize<ConnectionCheckDto>(json, CloudReport.Json);
            }
            catch (JsonException)
            {
                check = null;
            }
        }

        return new MigrationConnectionDto(c.Id, Kind(c.Kind), c.Name, c.DirectoryId, c.ClientId, c.ClientEmail, c.SecretCipher is not null, c.SecretExpiresAt,
            c.CreatedAt, c.CheckedAt, check, Etag(c));
    }

    public static string Etag(MigrationConnection c)
    {
        var text = string.Join('\u001f', c.Name, c.DirectoryId, c.ClientId, c.ClientEmail, c.SecretCipher is null ? "0" : Convert.ToHexString(SHA256.HashData(c.SecretCipher))[..16],
            c.SecretExpiresAt?.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return "\"" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..24] + "\"";
    }

    public static string Status(IReadOnlyCollection<JobStatus?> jobs)
    {
        if (jobs.Count == 0 || jobs.All(j => j is null))
        {
            return "NOT_STARTED";
        }

        if (jobs.Any(j => j is JobStatus.Queued or JobStatus.Running))
        {
            return "RUNNING";
        }

        if (jobs.All(j => j == JobStatus.Done))
        {
            return "DONE";
        }

        if (jobs.All(j => j == JobStatus.Cancelled))
        {
            return "CANCELLED";
        }

        return jobs.Any(j => j == JobStatus.Done) ? "PARTIAL" : "FAILED";
    }

    public static async Task WriteAuditAsync(AuditWriter audit, ICurrentUser me, string action, string entity, Guid id, object? newValue, CancellationToken ct) =>
        await audit.WriteAsync(new AuditEntry(action, AuditResult.Success, me.TenantId, me.UserId == Guid.Empty ? null : me.UserId, me.Email, me.Ip, me.UserAgent,
            entity, id.ToString(), null, newValue is null ? null : JsonSerializer.Serialize(newValue, CloudReport.Json)), ct);

    public static async Task<MigrationBatchDto> BatchDtoAsync(BlueMailDbContext db, MigrationBatch b, CancellationToken ct) =>
        (await BatchDtosAsync(db, [b], ct))[0];

    public static async Task<List<MigrationBatchDto>> BatchDtosAsync(BlueMailDbContext db, IReadOnlyList<MigrationBatch> batches, CancellationToken ct)
    {
        var ids = batches.Select(b => b.Id).ToList();
        var connections = batches.Select(b => b.ConnectionId).Distinct().ToList();
        var kinds = await db.MigrationConnections.IgnoreQueryFilters().AsNoTracking().Where(c => connections.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => c.Kind, ct);
        var users = await (from u in db.MigrationBatchUsers.AsNoTracking()
                           where ids.Contains(u.BatchId)
                           join j in db.ImportJobs.AsNoTracking() on u.LastJobId equals j.Id into jj
                           from j in jj.DefaultIfEmpty()
                           select new { u.BatchId, Status = j == null ? (JobStatus?)null : j.Status }).ToListAsync(ct);
        return batches.Select(b =>
        {
            var s = users.Where(u => u.BatchId == b.Id).Select(u => u.Status).ToList();
            var counts = new MigrationCountsDto(s.Count, s.Count(x => x == JobStatus.Queued), s.Count(x => x == JobStatus.Running), s.Count(x => x == JobStatus.Done),
                s.Count(x => x == JobStatus.Failed), s.Count(x => x == JobStatus.Cancelled), s.Count(x => x is null));
            return new MigrationBatchDto(b.Id, b.Name, b.ConnectionId, kinds.TryGetValue(b.ConnectionId, out var k) ? Kind(k) : "M365", b.Workloads, Status(s), counts, b.Runs,
                b.LastRunAt, b.CreatedAt, b.MailSince);
        }).ToList();
    }
}

// ---------------------------------------------------------------- connections

public sealed record ListMigrationConnectionsQuery : IRequest<IReadOnlyList<MigrationConnectionDto>>;

public sealed class ListMigrationConnectionsHandler(BlueMailDbContext db) : IRequestHandler<ListMigrationConnectionsQuery, IReadOnlyList<MigrationConnectionDto>>
{
    public async Task<IReadOnlyList<MigrationConnectionDto>> Handle(ListMigrationConnectionsQuery q, CancellationToken ct) =>
        (await db.MigrationConnections.AsNoTracking().Where(c => c.DeletedAt == null).OrderBy(c => EF.Functions.Collate(c.Name, NameOrder.Collation)).ToListAsync(ct)).Select(MigrationRules.Dto).ToList();
}

public sealed record GetMigrationConnectionQuery(Guid Id) : IRequest<MigrationConnectionDto>;

public sealed class GetMigrationConnectionHandler(BlueMailDbContext db) : IRequestHandler<GetMigrationConnectionQuery, MigrationConnectionDto>
{
    public async Task<MigrationConnectionDto> Handle(GetMigrationConnectionQuery q, CancellationToken ct) =>
        MigrationRules.Dto(await db.MigrationConnections.AsNoTracking().FirstOrDefaultAsync(c => c.Id == q.Id && c.DeletedAt == null, ct)
                           ?? throw AppException.NotFound("migration_connection_not_found"));
}

/// <summary>
/// Create (Id null) or change a connection. Microsoft 365: directoryId, clientId, secret; Google: serviceAccountKey (the
/// JSON key file, kept: client_email, client_id and the private key). An empty secret/key on change keeps the stored one.
/// A change without a date for the secret's end keeps the stored one; <see cref="SecretExpiresAtGiven"/> tells a null that clears it.
/// <see cref="IfMatch"/> is required when <see cref="RequireIfMatch"/> (BlueAdmin, contract 3.4).
/// </summary>
public sealed record SaveMigrationConnectionCommand(Guid? Id, string? Kind, string? Name, string? DirectoryId, string? ClientId, string? Secret,
    string? ServiceAccountKey, DateTimeOffset? SecretExpiresAt, string? IfMatch = null, bool RequireIfMatch = false,
    bool SecretExpiresAtGiven = false) : IRequest<MigrationConnectionDto>;

public sealed class SaveMigrationConnectionHandler(BlueMailDbContext db, ICurrentUser me, TenantKeyProvider keys, AuditWriter audit)
    : IRequestHandler<SaveMigrationConnectionCommand, MigrationConnectionDto>
{
    /// <summary>Two administrators with the same ETag: one saves, the other reads again (BUG-757).</summary>
    public Task<MigrationConnectionDto> Handle(SaveMigrationConnectionCommand c, CancellationToken ct) =>
        c.Id is null ? SaveAsync(c, ct) : AdminCenter.EtagRace.GuardAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
            var saved = await SaveAsync(c, ct);
            await tx.CommitAsync(ct);
            return saved;
        });

    private async Task<MigrationConnectionDto> SaveAsync(SaveMigrationConnectionCommand c, CancellationToken ct)
    {
        MigrationConnection conn;
        var errors = new List<FieldError>();
        if (c.Id is { } id)
        {
            conn = await db.MigrationConnections.FirstOrDefaultAsync(x => x.Id == id && x.DeletedAt == null, ct) ?? throw AppException.NotFound("migration_connection_not_found");
            if (c.RequireIfMatch && string.IsNullOrWhiteSpace(c.IfMatch))
            {
                throw new AppException("if_match_required", System.Net.HttpStatusCode.PreconditionFailed);
            }

            if (!string.IsNullOrWhiteSpace(c.IfMatch) && c.IfMatch.Trim() != MigrationRules.Etag(conn))
            {
                throw new AppException("etag_mismatch", System.Net.HttpStatusCode.PreconditionFailed);
            }

            if (c.Kind is { } k && !string.Equals(k, MigrationRules.Kind(conn.Kind), StringComparison.OrdinalIgnoreCase))
            {
                errors.Add(new FieldError("kind", "field_invalid")); // a connection keeps its kind
            }
        }
        else
        {
            var kind = c.Kind?.Trim().ToUpperInvariant() switch { "M365" => (MigrationKind?)MigrationKind.M365, "GOOGLE" => MigrationKind.Google, _ => null };
            if (kind is null)
            {
                errors.Add(new FieldError("kind", c.Kind is null ? "field_required" : "field_invalid"));
            }

            conn = new MigrationConnection { Id = Guid.NewGuid(), TenantId = me.TenantId, Kind = kind ?? MigrationKind.M365, CreatedAt = DateTimeOffset.UtcNow };
        }

        var creating = c.Id is null;
        var (oldDirectory, oldClient) = (conn.DirectoryId, conn.ClientId);
        if (c.Name is not null || creating)
        {
            var name = c.Name?.Trim() ?? "";
            if (name.Length is 0 or > 200)
            {
                errors.Add(new FieldError("name", name.Length == 0 ? "field_required" : "field_invalid"));
            }

            conn.Name = name;
        }

        byte[]? secret = null;
        if (conn.Kind == MigrationKind.M365)
        {
            if (c.DirectoryId is not null || creating)
            {
                if (!Guid.TryParse(c.DirectoryId?.Trim(), out var dir))
                {
                    errors.Add(new FieldError("directoryId", c.DirectoryId is null ? "field_required" : "field_invalid"));
                }

                conn.DirectoryId = dir.ToString();
            }

            if (c.ClientId is not null || creating)
            {
                if (!Guid.TryParse(c.ClientId?.Trim(), out var client))
                {
                    errors.Add(new FieldError("clientId", c.ClientId is null ? "field_required" : "field_invalid"));
                }

                conn.ClientId = client.ToString();
            }

            if (!string.IsNullOrEmpty(c.Secret))
            {
                if (c.Secret.Length > 1000)
                {
                    errors.Add(new FieldError("secret", "field_invalid"));
                }

                secret = Encoding.UTF8.GetBytes(c.Secret.Trim());
            }
            else if (creating)
            {
                errors.Add(new FieldError("secret", "field_required"));
            }
        }
        else if (!string.IsNullOrEmpty(c.ServiceAccountKey))
        {
            if (ReadServiceAccount(c.ServiceAccountKey) is { } key)
            {
                conn.ClientEmail = key.ClientEmail;
                conn.ClientId = key.ClientId;
                secret = Encoding.UTF8.GetBytes(key.PrivateKey);
            }
            else
            {
                errors.Add(new FieldError("serviceAccountKey", "field_invalid"));
            }
        }
        else if (creating)
        {
            errors.Add(new FieldError("serviceAccountKey", "field_required"));
        }

        if (errors.Count > 0)
        {
            throw new ValidationFailedException(errors);
        }

        if (c.SecretExpiresAt is not null || c.SecretExpiresAtGiven || creating)
        {
            conn.SecretExpiresAt = c.SecretExpiresAt?.ToUniversalTime();
        }

        if (secret is not null)
        {
            conn.SecretCipher = await keys.EncryptAsync(me.TenantId, MigrationSecrets.Purpose, conn.Id, secret, ct);
            CryptographicOperations.ZeroMemory(secret);
        }

        if (secret is not null || conn.DirectoryId != oldDirectory || conn.ClientId != oldClient)
        {
            conn.CheckedAt = null; // the check was of another application
            conn.CheckResult = null;
        }

        if (creating)
        {
            db.MigrationConnections.Add(conn);
        }

        conn.UpdatedAt = DateTimeOffset.UtcNow;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            throw AppException.Conflict("migration_connection_name_taken");
        }

        // The audit row names what changed, never the secret.
        await MigrationRules.WriteAuditAsync(audit, me, creating ? "migration.connection.create" : "migration.connection.update", "migration_connection", conn.Id,
            new { kind = MigrationRules.Kind(conn.Kind), conn.Name, conn.DirectoryId, conn.ClientId, conn.ClientEmail, conn.SecretExpiresAt, secretChanged = secret is not null }, ct);
        return MigrationRules.Dto(conn);
    }

    internal sealed record ServiceAccount(string ClientEmail, string ClientId, string PrivateKey);

    /// <summary>A Google service account key file: type service_account, client_email, client_id and an RSA private key that loads.</summary>
    internal static ServiceAccount? ReadServiceAccount(string json)
    {
        if (json.Length > 20_000)
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (CloudMapping.Str(r, "type") != "service_account" || CloudMapping.Str(r, "client_email") is not { Length: > 3 and <= 320 } email || !email.Contains('@', StringComparison.Ordinal)
                || CloudMapping.Str(r, "private_key") is not { Length: > 0 } key)
            {
                return null;
            }

            using var rsa = RSA.Create();
            rsa.ImportFromPem(key);
            return new ServiceAccount(email.ToLowerInvariant(), CloudMapping.Str(r, "client_id") is { Length: <= 128 } id ? id : "", key);
        }
        catch (Exception e) when (e is JsonException or CryptographicException or ArgumentException)
        {
            return null;
        }
    }
}

public sealed record DeleteMigrationSecretCommand(Guid Id) : IRequest<MigrationConnectionDto>;

/// <summary>Forget only the secret (the connection and its reports stay; no run can start until a new secret is given).</summary>
public sealed class DeleteMigrationSecretHandler(BlueMailDbContext db, ICurrentUser me, AuditWriter audit) : IRequestHandler<DeleteMigrationSecretCommand, MigrationConnectionDto>
{
    public async Task<MigrationConnectionDto> Handle(DeleteMigrationSecretCommand c, CancellationToken ct)
    {
        var conn = await db.MigrationConnections.FirstOrDefaultAsync(x => x.Id == c.Id && x.DeletedAt == null, ct) ?? throw AppException.NotFound("migration_connection_not_found");
        conn.SecretCipher = null;
        conn.CheckResult = null;
        conn.CheckedAt = null;
        conn.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        await MigrationRules.WriteAuditAsync(audit, me, "migration.connection.secret_delete", "migration_connection", conn.Id, null, ct);
        return MigrationRules.Dto(conn);
    }
}

public sealed record DeleteMigrationConnectionCommand(Guid Id) : IRequest<Unit>;

public sealed class DeleteMigrationConnectionHandler(BlueMailDbContext db, ICurrentUser me, AuditWriter audit) : IRequestHandler<DeleteMigrationConnectionCommand, Unit>
{
    public async Task<Unit> Handle(DeleteMigrationConnectionCommand c, CancellationToken ct)
    {
        var conn = await db.MigrationConnections.FirstOrDefaultAsync(x => x.Id == c.Id && x.DeletedAt == null, ct) ?? throw AppException.NotFound("migration_connection_not_found");
        if (await db.MigrationBatches.AnyAsync(b => b.ConnectionId == conn.Id && b.DeletedAt == null, ct))
        {
            throw AppException.Conflict("migration_connection_in_use"); // its batches' reports still name it
        }

        conn.DeletedAt = DateTimeOffset.UtcNow;
        conn.SecretCipher = null;
        await db.SaveChangesAsync(ct);
        await MigrationRules.WriteAuditAsync(audit, me, "migration.connection.delete", "migration_connection", conn.Id, null, ct);
        return Unit.Value;
    }
}

public sealed record CheckMigrationConnectionCommand(Guid Id, string? TestAddress) : IRequest<MigrationConnectionDto>;

/// <summary>
/// Signs in and tries to read: users (Microsoft 365), then, for <see cref="CheckMigrationConnectionCommand.TestAddress"/>,
/// mail, calendar, contacts and rules. Reads only; the result is kept on the connection.
/// </summary>
public sealed class CheckMigrationConnectionHandler(BlueMailDbContext db, TenantKeyProvider keys, CloudHttp http)
    : IRequestHandler<CheckMigrationConnectionCommand, MigrationConnectionDto>
{
    public async Task<MigrationConnectionDto> Handle(CheckMigrationConnectionCommand c, CancellationToken ct)
    {
        var conn = await db.MigrationConnections.AsNoTracking().FirstOrDefaultAsync(x => x.Id == c.Id && x.DeletedAt == null, ct) ?? throw AppException.NotFound("migration_connection_not_found");
        var address = c.TestAddress?.Trim().ToLowerInvariant();
        if (address is not null && !BlueMail.Domain.Common.EmailAddress.TryParse(address, out _))
        {
            throw new ValidationFailedException([new FieldError("testAddress", "field_invalid")]);
        }

        ConnectionCheckDto result;
        if (conn.SecretCipher is null)
        {
            result = new ConnectionCheckDto(false, "migration_secret_missing", null, null, null, null, null, address, null);
        }
        else
        {
            var secret = Encoding.UTF8.GetString(await keys.DecryptAsync(conn.TenantId, MigrationSecrets.Purpose, conn.Id, conn.SecretCipher, ct));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            try
            {
                result = conn.Kind == MigrationKind.M365 ? await M365Async(conn, secret, address, timeout.Token) : await GoogleAsync(conn, secret, address, timeout.Token);
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or JsonException)
            {
                result = new ConnectionCheckDto(false, "migration_connection_failed", null, null, null, null, null, address, null);
            }
            catch (ImportFailedException e)
            {
                // The first token was given, the next one refused (the secret was removed at the source in that moment).
                result = new ConnectionCheckDto(false, e.Code, null, null, null, null, null, address, null);
            }
        }

        // A check takes up to a minute: its result is not stored over a secret or application changed meanwhile.
        var json = JsonSerializer.Serialize(result, CloudReport.Json);
        await db.MigrationConnections.Where(x => x.Id == conn.Id && x.SecretCipher == conn.SecretCipher && x.DirectoryId == conn.DirectoryId && x.ClientId == conn.ClientId)
            .ExecuteUpdateAsync(x => x.SetProperty(y => y.CheckedAt, DateTimeOffset.UtcNow).SetProperty(y => y.CheckResult, json), ct);
        return MigrationRules.Dto(await db.MigrationConnections.AsNoTracking().FirstOrDefaultAsync(x => x.Id == c.Id && x.DeletedAt == null, ct)
                                  ?? throw AppException.NotFound("migration_connection_not_found"));
    }

    private static async Task<bool> CanAsync(CloudApi api, string url, CancellationToken ct)
    {
        try
        {
            using var r = await api.SendAsync(url, ct);
            return r is not null;
        }
        catch (CloudAccessDeniedException)
        {
            return false;
        }
    }

    private async Task<ConnectionCheckDto> M365Async(MigrationConnection conn, string secret, string? address, CancellationToken ct)
    {
        if (await http.GraphTokenAsync(conn.DirectoryId ?? "", conn.ClientId ?? "", secret, ct) is null)
        {
            return new ConnectionCheckDto(false, "migration_app_refused", null, null, null, null, null, address, null);
        }

        using var api = new CloudApi(http, t => http.GraphTokenAsync(conn.DirectoryId ?? "", conn.ClientId ?? "", secret, t), http.GraphBase);
        var users = await CanAsync(api, http.GraphBase + "/users?$top=1&$select=id", ct);
        if (address is null)
        {
            return new ConnectionCheckDto(true, null, users, null, null, null, null, null, null);
        }

        var u = http.GraphBase + "/users/" + Uri.EscapeDataString(address);
        using (var who = await SafeAsync(api, u + "?$select=id", ct))
        {
            if (who is null)
            {
                return new ConnectionCheckDto(true, null, users, null, null, null, null, address, "migration_source_user_not_found");
            }
        }

        return new ConnectionCheckDto(true, null, users, await CanAsync(api, u + "/mailFolders/inbox?$select=id", ct), await CanAsync(api, u + "/calendar?$select=id", ct),
            await CanAsync(api, u + "/contacts?$top=1&$select=id", ct), await CanAsync(api, u + "/mailFolders/inbox/messageRules", ct), address, null);
    }

    private static async Task<HttpResponseMessage?> SafeAsync(CloudApi api, string url, CancellationToken ct)
    {
        try
        {
            return await api.SendAsync(url, ct);
        }
        catch (CloudAccessDeniedException)
        {
            return null;
        }
    }

    private async Task<ConnectionCheckDto> GoogleAsync(MigrationConnection conn, string key, string? address, CancellationToken ct)
    {
        if (await http.GoogleTokenAsync(conn.ClientEmail ?? "", key, null, ct) is null)
        {
            return new ConnectionCheckDto(false, "migration_app_refused", null, null, null, null, null, address, null);
        }

        if (address is null)
        {
            return new ConnectionCheckDto(true, null, null, null, null, null, null, null, null);
        }

        if (await http.GoogleTokenAsync(conn.ClientEmail ?? "", key, address, ct) is null)
        {
            // The account signs in but cannot act as this person: not in the Workspace, or domain-wide delegation not granted.
            return new ConnectionCheckDto(true, null, null, null, null, null, null, address, "migration_delegation_refused");
        }

        using var api = new CloudApi(http, t => http.GoogleTokenAsync(conn.ClientEmail ?? "", key, address, t), http.GmailBase, http.CalendarBase, http.PeopleBase);
        var mail = await CanAsync(api, http.GmailBase + "/users/me/profile", ct);
        return new ConnectionCheckDto(true, null, null, mail, await CanAsync(api, http.CalendarBase + "/calendars/primary", ct),
            await CanAsync(api, http.PeopleBase + "/people/me/connections?pageSize=1&personFields=names", ct), mail && await CanAsync(api, http.GmailBase + "/users/me/settings/filters", ct),
            address, null);
    }
}

// ---------------------------------------------------------------- batches

public sealed record ListMigrationBatchesQuery : IRequest<IReadOnlyList<MigrationBatchDto>>;

public sealed class ListMigrationBatchesHandler(BlueMailDbContext db) : IRequestHandler<ListMigrationBatchesQuery, IReadOnlyList<MigrationBatchDto>>
{
    public async Task<IReadOnlyList<MigrationBatchDto>> Handle(ListMigrationBatchesQuery q, CancellationToken ct)
    {
        var batches = await db.MigrationBatches.AsNoTracking().Where(b => b.DeletedAt == null).OrderByDescending(b => b.CreatedAt).Take(500).ToListAsync(ct);
        return await MigrationRules.BatchDtosAsync(db, batches, ct);
    }
}

public sealed record CreateMigrationBatchCommand(Guid ConnectionId, string? Name, IReadOnlyList<string>? Workloads, IReadOnlyList<MigrationUserInput>? Users, bool Start = true,
    DateTimeOffset? MailSince = null) : IRequest<MigrationBatchDetailDto>;

public sealed class CreateMigrationBatchHandler(BlueMailDbContext db, ICurrentUser me, AuditWriter audit, ISender mediator)
    : IRequestHandler<CreateMigrationBatchCommand, MigrationBatchDetailDto>
{
    public async Task<MigrationBatchDetailDto> Handle(CreateMigrationBatchCommand c, CancellationToken ct)
    {
        var conn = await db.MigrationConnections.AsNoTracking().FirstOrDefaultAsync(x => x.Id == c.ConnectionId && x.DeletedAt == null, ct)
                   ?? throw AppException.NotFound("migration_connection_not_found");
        var errors = new List<FieldError>();
        var name = c.Name?.Trim() ?? "";
        if (name.Length is 0 or > 200)
        {
            errors.Add(new FieldError("name", name.Length == 0 ? "field_required" : "field_invalid"));
        }

        var workloads = (c.Workloads ?? []).Select(w => w.Trim().ToUpperInvariant()).Distinct().ToList();
        if (workloads.Count == 0 || workloads.Any(w => !ImportRun.AllWorkloads.Contains(w)))
        {
            errors.Add(new FieldError("workloads", workloads.Count == 0 ? "field_required" : "field_invalid"));
        }

        if (c.MailSince is { } since && since > DateTimeOffset.UtcNow)
        {
            errors.Add(new FieldError("mailSince", "field_invalid"));
        }

        var users = c.Users ?? [];
        if (users.Count is 0 or > MigrationRules.MaxUsers)
        {
            errors.Add(new FieldError("users", users.Count == 0 ? "field_required" : "field_invalid"));
        }

        // Each source person moves into one BlueMail person of this organisation, found by address (primary or alias).
        var rows = new List<(string Source, Guid UserId)>();
        for (var i = 0; i < users.Count && users.Count <= MigrationRules.MaxUsers; i++)
        {
            var source = users[i].Source?.Trim().ToLowerInvariant() ?? "";
            var target = users[i].Target?.Trim().ToLowerInvariant() ?? "";
            if (!BlueMail.Domain.Common.EmailAddress.TryParse(source, out _))
            {
                errors.Add(new FieldError($"users[{i}].source", "field_invalid"));
                continue;
            }

            var userId = await db.Users.Where(u => u.PrimaryEmail == target && u.DeletedAt == null).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(ct)
                         ?? await db.UserAliases.Where(a => a.Email == target && a.DeletedAt == null).Select(a => (Guid?)a.UserId).FirstOrDefaultAsync(ct);
            if (userId is null)
            {
                errors.Add(new FieldError($"users[{i}].target", "migration_target_not_found"));
                continue;
            }

            if (rows.Any(r => r.Source == source))
            {
                errors.Add(new FieldError($"users[{i}].source", "duplicate_in_batch"));
                continue;
            }

            if (rows.Any(r => r.UserId == userId))
            {
                errors.Add(new FieldError($"users[{i}].target", "duplicate_in_batch"));
                continue;
            }

            rows.Add((source, userId.Value));
        }

        if (errors.Count > 0)
        {
            throw new ValidationFailedException(errors);
        }

        var batch = new MigrationBatch
        {
            Id = Guid.NewGuid(), TenantId = me.TenantId, ConnectionId = conn.Id, Name = name, Workloads = ImportRun.AllWorkloads.Where(workloads.Contains).ToList(),
            MailSince = c.MailSince?.ToUniversalTime(), CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow, CreatedBy = me.UserId == Guid.Empty ? null : me.UserId,
        };
        db.MigrationBatches.Add(batch);
        foreach (var (source, userId) in rows)
        {
            db.MigrationBatchUsers.Add(new MigrationBatchUser { TenantId = me.TenantId, BatchId = batch.Id, SourceAddress = source, UserId = userId });
        }

        await db.SaveChangesAsync(ct);
        await MigrationRules.WriteAuditAsync(audit, me, "migration.batch.create", "migration_batch", batch.Id,
            new { batch.Name, connection = conn.Id, workloads = batch.Workloads, mailSince = batch.MailSince, users = rows.Count }, ct);
        if (c.Start)
        {
            await mediator.Send(new RunMigrationBatchCommand(batch.Id), ct);
        }

        return await mediator.Send(new GetMigrationBatchQuery(batch.Id), ct);
    }
}

public sealed record RunMigrationBatchCommand(Guid Id) : IRequest<MigrationRunResultDto>;

/// <summary>
/// Starts (or starts again: an incremental pass) one job per person; people whose mailbox is still being imported are
/// listed as busy and left out.
/// </summary>
public sealed class RunMigrationBatchHandler(BlueMailDbContext db, ICurrentUser me, AuditWriter audit) : IRequestHandler<RunMigrationBatchCommand, MigrationRunResultDto>
{
    public async Task<MigrationRunResultDto> Handle(RunMigrationBatchCommand c, CancellationToken ct)
    {
        var batch = await db.MigrationBatches.FirstOrDefaultAsync(b => b.Id == c.Id && b.DeletedAt == null, ct) ?? throw AppException.NotFound("migration_batch_not_found");
        var conn = await db.MigrationConnections.AsNoTracking().FirstOrDefaultAsync(x => x.Id == batch.ConnectionId && x.DeletedAt == null, ct)
                   ?? throw AppException.Conflict("migration_connection_missing");
        if (conn.SecretCipher is null)
        {
            throw AppException.Conflict("migration_secret_missing");
        }

        var people = await db.MigrationBatchUsers.Where(u => u.BatchId == batch.Id).OrderBy(u => u.Id).ToListAsync(ct);
        var busy = new List<string>();
        var started = 0;
        foreach (var person in people)
        {
            var job = new ImportJob
            {
                Id = Guid.NewGuid(), TenantId = batch.TenantId, UserId = person.UserId, RequestedBy = me.UserId, BatchId = batch.Id,
                Source = conn.Kind == MigrationKind.M365 ? ImportSource.M365 : ImportSource.Google, ConnectionId = conn.Id, Username = person.SourceAddress,
                Host = conn.Kind == MigrationKind.M365 ? "graph.microsoft.com" : "googleapis.com", Workloads = batch.Workloads, MailSince = batch.MailSince, Status = JobStatus.Queued,
                CreatedAt = DateTimeOffset.UtcNow,
            };
            db.ImportJobs.Add(job);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                // One import at a time per mailbox (DB rule): this person waits for the running one.
                db.Entry(job).State = EntityState.Detached;
                busy.Add(person.SourceAddress);
                continue;
            }

            person.LastJobId = job.Id;
            await db.SaveChangesAsync(ct);
            started++;
        }

        batch.Runs++;
        batch.LastRunAt = DateTimeOffset.UtcNow;
        batch.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        await MigrationRules.WriteAuditAsync(audit, me, "migration.batch.run", "migration_batch", batch.Id, new { run = batch.Runs, started, busy = busy.Count }, ct);
        return new MigrationRunResultDto(started, busy);
    }
}

public sealed record CancelMigrationBatchCommand(Guid Id) : IRequest<int>;

public sealed class CancelMigrationBatchHandler(BlueMailDbContext db, ICurrentUser me, AuditWriter audit) : IRequestHandler<CancelMigrationBatchCommand, int>
{
    public async Task<int> Handle(CancelMigrationBatchCommand c, CancellationToken ct)
    {
        var batch = await db.MigrationBatches.AsNoTracking().FirstOrDefaultAsync(b => b.Id == c.Id && b.DeletedAt == null, ct) ?? throw AppException.NotFound("migration_batch_not_found");
        var n = await db.ImportJobs.Where(j => j.BatchId == batch.Id && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running)).ExecuteUpdateAsync(j => j
            .SetProperty(x => x.Status, JobStatus.Cancelled).SetProperty(x => x.FinishedAt, DateTimeOffset.UtcNow), ct);
        await MigrationRules.WriteAuditAsync(audit, me, "migration.batch.cancel", "migration_batch", batch.Id, new { cancelled = n }, ct);
        return n;
    }
}

public sealed record DeleteMigrationBatchCommand(Guid Id) : IRequest<Unit>;

/// <summary>P-MAIL-14: removes a finished batch and its people list; what was moved stays in the mailboxes, and the import jobs stay in the
/// imports list. Once a connection has no batches left it can be deleted.</summary>
public sealed class DeleteMigrationBatchHandler(BlueMailDbContext db, ICurrentUser me, AuditWriter audit) : IRequestHandler<DeleteMigrationBatchCommand, Unit>
{
    public async Task<Unit> Handle(DeleteMigrationBatchCommand c, CancellationToken ct)
    {
        var batch = await db.MigrationBatches.FirstOrDefaultAsync(b => b.Id == c.Id && b.DeletedAt == null, ct) ?? throw AppException.NotFound("migration_batch_not_found");
        if (await db.ImportJobs.AnyAsync(j => j.BatchId == batch.Id && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running), ct))
        {
            throw AppException.Conflict("migration_batch_running");
        }

        batch.DeletedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        await db.MigrationBatchUsers.Where(u => u.BatchId == batch.Id).ExecuteDeleteAsync(ct); // the people list goes with the batch
        await MigrationRules.WriteAuditAsync(audit, me, "migration.batch.delete", "migration_batch", batch.Id, new { batch.Name, batch.Runs }, ct);
        return Unit.Value;
    }
}

public sealed record GetMigrationBatchQuery(Guid Id) : IRequest<MigrationBatchDetailDto>;

public sealed class GetMigrationBatchHandler(BlueMailDbContext db) : IRequestHandler<GetMigrationBatchQuery, MigrationBatchDetailDto>
{
    public async Task<MigrationBatchDetailDto> Handle(GetMigrationBatchQuery q, CancellationToken ct)
    {
        var batch = await db.MigrationBatches.AsNoTracking().FirstOrDefaultAsync(b => b.Id == q.Id && b.DeletedAt == null, ct) ?? throw AppException.NotFound("migration_batch_not_found");
        // The status first, the people after (BUG-146): jobs only move forward, so a finished status comes with finished counts
        // and errors; read the other way round, a job ending in between showed "FAILED" next to a person without the error.
        var summary = await MigrationRules.BatchDtoAsync(db, batch, ct);
        var rows = await (from u in db.MigrationBatchUsers.AsNoTracking()
                          where u.BatchId == batch.Id
                          join p in db.Users.IgnoreQueryFilters().AsNoTracking() on u.UserId equals p.Id
                          join j in db.ImportJobs.AsNoTracking() on u.LastJobId equals j.Id into jj
                          from j in jj.DefaultIfEmpty()
                          orderby u.Id
                          select new { u.SourceAddress, u.UserId, p.PrimaryEmail, Job = j }).ToListAsync(ct);
        var users = rows.Select(r => new MigrationUserDto(r.SourceAddress, r.UserId, r.PrimaryEmail, r.Job?.Id,
            r.Job is null ? "NOT_STARTED" : EnumNames.ToUpperSnake(r.Job.Status.ToString()), r.Job?.Total ?? 0, r.Job?.Imported ?? 0, r.Job?.Skipped ?? 0, r.Job?.Failed ?? 0,
            r.Job?.Error, r.Job?.Status == JobStatus.Running ? r.Job.CurrentFolder : null, CloudReport.Parse(r.Job?.Report), r.Job?.StartedAt, r.Job?.FinishedAt)).ToList();
        return new MigrationBatchDetailDto(summary, users);
    }
}
