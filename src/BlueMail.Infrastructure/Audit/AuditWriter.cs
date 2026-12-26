using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BlueMail.Domain.Audit;
using BlueMail.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace BlueMail.Infrastructure.Audit;

public sealed record AuditEntry(
    string Action,
    AuditResult Result,
    Guid? TenantId = null,
    Guid? UserId = null,
    string? ActorEmail = null,
    string? Ip = null,
    string? UserAgent = null,
    string? Entity = null,
    string? EntityId = null,
    string? OldValueJson = null,
    string? NewValueJson = null);

/// <summary>
/// Appends to audit.audit_logs keeping a single hash chain. Writers are serialised with a transaction
/// level advisory lock, so two concurrent writers can never link to the same previous row. When the
/// caller already has a transaction open on the context, the audit row commits (or rolls back) with it.
/// </summary>
public sealed class AuditWriter(BlueMailDbContext db)
{
    private const long ChainLockKey = 0x426C75654D61696C; // "BlueMail"

    public async Task WriteAsync(AuditEntry e, CancellationToken ct = default)
    {
        var own = db.Database.CurrentTransaction is null;
        if (own)
        {
            ct = CancellationToken.None; // what it records is stored already: a caller who goes away now does not go unrecorded (BUG-522)
        }

        var tx = own ? await db.Database.BeginTransactionAsync(ct) : null;
        try
        {
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0})", [ChainLockKey], ct);
            var prev = await LastHashAsync(ct);
            var row = new AuditLog
            {
                TenantId = e.TenantId,
                UserId = e.UserId,
                ActorEmail = e.ActorEmail,
                Ip = e.Ip,
                UserAgent = e.UserAgent,
                Action = e.Action,
                Entity = e.Entity,
                EntityId = e.EntityId,
                OldValue = e.OldValueJson,
                NewValue = e.NewValueJson,
                Result = e.Result,
                // PostgreSQL keeps microseconds; hash exactly what is stored.
                OccurredAt = TruncateToMicroseconds(DateTimeOffset.UtcNow),
                PrevHash = prev,
            };
            row.Hash = ComputeHash(row);
            db.AuditLogs.Add(row);
            await db.SaveChangesAsync(ct);
            if (tx is not null)
            {
                await tx.CommitAsync(ct);
            }
        }
        finally
        {
            if (tx is not null)
            {
                await tx.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// The hash of the newest row, asked while the chain is locked. A serializable (or repeatable read) transaction sees the table as it
    /// was at its start, before it had the lock: rows others added since are asked over a connection of their own. Linking to the older
    /// row forked the chain, and the verification reported it as tampered with (BUG-758). That connection is not one of the pool: those
    /// may all be with writers that wait for the chain. There is one at a time, as it is opened under the lock.
    /// </summary>
    private async Task<byte[]> LastHashAsync(CancellationToken ct)
    {
        var seen = await db.AuditLogs.OrderByDescending(x => x.Id).Select(x => new { x.Id, x.Hash }).FirstOrDefaultAsync(ct);
        if (db.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel is not (IsolationLevel.Serializable or IsolationLevel.RepeatableRead or IsolationLevel.Snapshot))
        {
            return seen?.Hash ?? [];
        }

        // A row this transaction wrote itself is newer than every committed one (ids are given out under the lock).
        var own = (NpgsqlConnection)db.Database.GetDbConnection();
        await using var other = own.CloneWith(new NpgsqlConnectionStringBuilder(own.ConnectionString) { Pooling = false }.ConnectionString);
        await other.OpenAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT hash FROM audit.audit_logs WHERE id > @seen ORDER BY id DESC LIMIT 1", other);
        cmd.Parameters.AddWithValue("seen", seen?.Id ?? 0L);
        return await cmd.ExecuteScalarAsync(ct) as byte[] ?? seen?.Hash ?? [];
    }

    public static DateTimeOffset TruncateToMicroseconds(DateTimeOffset t) =>
        new(t.UtcTicks - (t.UtcTicks % 10), TimeSpan.Zero);

    /// <summary>SHA-256 over prev_hash and a canonical, unambiguous encoding of every column.</summary>
    public static byte[] ComputeHash(AuditLog r)
    {
        var sb = new StringBuilder();
        void Field(string? v) => sb.Append(v is null ? "␀" : v.Replace("\u001f", "\u001f\u001f", StringComparison.Ordinal)).Append('\u001f');
        Field(r.TenantId?.ToString("D"));
        Field(r.UserId?.ToString("D"));
        Field(r.ActorEmail);
        Field(r.Ip);
        Field(r.UserAgent);
        Field(r.Action);
        Field(r.Entity);
        Field(r.EntityId);
        Field(CanonicalJson(r.OldValue));
        Field(CanonicalJson(r.NewValue));
        Field(r.Result.ToString());
        Field(r.OccurredAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.ffffffZ", CultureInfo.InvariantCulture));
        var body = Encoding.UTF8.GetBytes(sb.ToString());
        var input = new byte[r.PrevHash.Length + body.Length];
        r.PrevHash.CopyTo(input, 0);
        body.CopyTo(input, r.PrevHash.Length);
        return SHA256.HashData(input);
    }

    /// <summary>
    /// jsonb does not keep the original text (key order, whitespace), so the hash covers a canonical form:
    /// object keys sorted ordinally, no whitespace, strings re-escaped, numbers as written.
    /// </summary>
    public static string? CanonicalJson(string? json)
    {
        if (json is null)
        {
            return null;
        }

        using var doc = JsonDocument.Parse(json);
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            Write(doc.RootElement, w);
        }

        return Encoding.UTF8.GetString(ms.ToArray());

        static void Write(JsonElement e, Utf8JsonWriter w)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    w.WriteStartObject();
                    foreach (var p in e.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                    {
                        w.WritePropertyName(p.Name);
                        Write(p.Value, w);
                    }

                    w.WriteEndObject();
                    break;
                case JsonValueKind.Array:
                    w.WriteStartArray();
                    foreach (var item in e.EnumerateArray())
                    {
                        Write(item, w);
                    }

                    w.WriteEndArray();
                    break;
                default:
                    e.WriteTo(w);
                    break;
            }
        }
    }
}

/// <param name="Mark">What stands there now: the same row changed again is another break.</param>
public sealed record AuditBreak(long Id, long RowsBefore, string Mark);

/// <param name="New">Rows that do not fit and were not reported yet, at most <see cref="AuditChainVerifier.MaxNew"/> of them.</param>
/// <param name="Known">Rows that do not fit and were reported by an earlier check.</param>
public sealed record AuditVerification(long Checked, IReadOnlyList<AuditBreak> New, int Known)
{
    public bool Valid => New.Count == 0 && Known == 0;
}

public sealed class AuditChainVerifier(BlueMailDbContext db)
{
    /// <summary>The audit row that lists breaks already reported: a row of the chain itself, so nothing has to be changed or stored elsewhere.</summary>
    public const string BreakAction = "audit.chain_break";

    public const int MaxNew = 1000;

    /// <summary>
    /// Walks the whole chain in id order. A row that does not fit (its link or its content) does not end the walk: the next one is held
    /// against it as it stands, so that every change is found, also after an old one.
    /// </summary>
    public async Task<AuditVerification> VerifyAsync(CancellationToken ct = default)
    {
        var reported = new HashSet<string>(StringComparer.Ordinal);
        foreach (var json in await db.AuditLogs.IgnoreQueryFilters().AsNoTracking().Where(x => x.Action == BreakAction && x.NewValue != null).Select(x => x.NewValue!).ToListAsync(ct))
        {
            reported.UnionWith(JsonSerializer.Deserialize<List<AuditBreak>>(json)!.Select(b => b.Mark));
        }

        byte[] prev = [];
        long count = 0, lastId = 0;
        var known = 0;
        var fresh = new List<AuditBreak>();
        while (true)
        {
            var batch = await db.AuditLogs.AsNoTracking().Where(x => x.Id > lastId).OrderBy(x => x.Id).Take(1000).ToListAsync(ct);
            if (batch.Count == 0)
            {
                return new AuditVerification(count, fresh, known);
            }

            foreach (var row in batch)
            {
                var content = AuditWriter.ComputeHash(row);
                if (!CryptographicOperations.FixedTimeEquals(row.PrevHash, prev) || !CryptographicOperations.FixedTimeEquals(content, row.Hash))
                {
                    var mark = row.Id.ToString(CultureInfo.InvariantCulture) + ":" + Convert.ToHexStringLower(SHA256.HashData([.. prev, .. content, .. row.Hash]));
                    if (reported.Contains(mark))
                    {
                        known++;
                    }
                    else if (fresh.Count < MaxNew)
                    {
                        fresh.Add(new AuditBreak(row.Id, count, mark));
                    }
                }

                prev = row.Hash;
                lastId = row.Id;
                count++;
            }
        }
    }
}
