using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BlueMail.Application.Common;
using BlueMail.Domain.Audit;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Audit;
using BlueMail.Infrastructure.Persistence;
using BlueMail.Infrastructure.Security;
using BlueMail.Smime;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.SecureMail;

public sealed record SmimeIdentityDto(Guid Id, string Subject, string Issuer, IReadOnlyList<string> Addresses, DateTimeOffset NotBefore, DateTimeOffset NotAfter,
    string Thumbprint, bool IsDefault);

public sealed record SmimeCertificateDto(Guid Id, string Address, string Subject, string Issuer, DateTimeOffset NotAfter, string Thumbprint, DateTimeOffset SeenAt);

public sealed record SmimeStateDto(bool Enabled, IReadOnlyList<SmimeIdentityDto> Identities, IReadOnlyList<SmimeCertificateDto> Certificates);

public sealed record SmimeRecipientDto(string Address, bool CanEncrypt);

internal static class SmimeDtos
{
    public static SmimeIdentityDto Of(SmimeIdentity x) => new(x.Id, x.Subject, x.Issuer, x.Addresses, x.NotBefore, x.NotAfter, x.Thumbprint, x.IsDefault);
}

// ---------- state ----------

public sealed record GetSmimeQuery : IRequest<SmimeStateDto>;

public sealed class GetSmimeHandler(BlueMailDbContext db, ICurrentUser me, SmimeService smime) : IRequestHandler<GetSmimeQuery, SmimeStateDto>
{
    public async Task<SmimeStateDto> Handle(GetSmimeQuery q, CancellationToken ct)
    {
        var enabled = await smime.EnabledAsync(me.TenantId, me.UserId, ct);
        var identities = await db.SmimeIdentities.AsNoTracking().Where(x => x.UserId == me.UserId).OrderByDescending(x => x.IsDefault)
            .ThenByDescending(x => x.NotAfter).ToListAsync(ct);
        var certificates = await db.SmimeCertificates.AsNoTracking().Where(x => x.UserId == me.UserId).OrderBy(x => x.Address).ThenByDescending(x => x.NotAfter)
            .Select(x => new SmimeCertificateDto(x.Id, x.Address, x.Subject, x.Issuer, x.NotAfter, x.Thumbprint, x.SeenAt)).ToListAsync(ct);
        return new SmimeStateDto(enabled, [.. identities.Select(SmimeDtos.Of)], certificates);
    }
}

// ---------- import ----------

/// <summary>Imports a .pfx/.p12 (Outlook "Import/Export digital ID"): RSA key, for email, valid now, naming one of the person's addresses.</summary>
public sealed record ImportSmimeIdentityCommand(byte[] File, string? Password) : IRequest<SmimeIdentityDto>;

public sealed class ImportSmimeIdentityHandler(BlueMailDbContext db, ICurrentUser me, SmimeService smime, TenantKeyProvider tenantKeys, AuditWriter audit)
    : IRequestHandler<ImportSmimeIdentityCommand, SmimeIdentityDto>
{
    public async Task<SmimeIdentityDto> Handle(ImportSmimeIdentityCommand c, CancellationToken ct)
    {
        await smime.RequireEnabledAsync(me.TenantId, me.UserId, ct);
        if (c.File.Length is 0 or > SmimeService.MaxFileBytes)
        {
            throw AppException.BadRequest("smime_file_unreadable");
        }

        X509Certificate2Collection all;
        try
        {
            all = X509CertificateLoader.LoadPkcs12Collection(c.File, c.Password,
                OperatingSystem.IsMacOS() ? X509KeyStorageFlags.Exportable : X509KeyStorageFlags.Exportable | X509KeyStorageFlags.EphemeralKeySet);
        }
        catch (CryptographicException)
        {
            throw AppException.BadRequest("smime_file_unreadable"); // a wrong password reads the same
        }

        var cert = all.FirstOrDefault(x => x.HasPrivateKey) ?? throw AppException.BadRequest("smime_no_private_key");
        // RSA, or an EC key on a curve mail can be encrypted to (P-256/384/521): the one key signs (ECDSA) and decrypts (ECDH).
        using AsymmetricAlgorithm key = (AsymmetricAlgorithm?)cert.GetRSAPrivateKey()
                                        ?? (Recipients.IsSupportedKey(cert) ? cert.GetECDsaPrivateKey() : null)
                                        ?? throw AppException.BadRequest("smime_key_unsupported");
        var now = DateTimeOffset.UtcNow;
        if (now < cert.NotBefore.ToUniversalTime() || now > cert.NotAfter.ToUniversalTime())
        {
            throw AppException.BadRequest("smime_expired");
        }

        if (SmimeCms.ExtensionsOf(cert) is not { } extensions)
        {
            throw AppException.BadRequest("smime_not_for_email");
        }

        var eku = extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault();
        if (eku is not null && !eku.EnhancedKeyUsages.Cast<Oid>().Any(o => o.Value is SmimeCms.OidEmailProtection or "2.5.29.37.0"))
        {
            throw AppException.BadRequest("smime_not_for_email");
        }

        var addresses = SmimeCms.Addresses(cert);
        var mine = await db.Users.AsNoTracking().Where(u => u.Id == me.UserId).Select(u => u.PrimaryEmail).ToListAsync(ct);
        mine.AddRange(await db.UserAliases.AsNoTracking().Where(a => a.UserId == me.UserId).Select(a => a.Email).ToListAsync(ct));
        addresses = [.. addresses.Intersect(mine.Select(m => m.ToLowerInvariant()))]; // the others it names are not the person's to answer for (BUG-426)
        if (addresses.Count == 0)
        {
            throw AppException.BadRequest("smime_address_mismatch");
        }

        // Counted and added under the person's lock (as BUG-307): imports at once each saw room for one more.
        await using var tx = await Common.PersonLock.BeginAsync(db, "smime-identities", me.UserId, ct);
        if (await db.SmimeIdentities.AnyAsync(x => x.UserId == me.UserId && x.Thumbprint == cert.Thumbprint, ct))
        {
            throw AppException.Conflict("smime_already_imported");
        }

        if (await db.SmimeIdentities.CountAsync(x => x.UserId == me.UserId, ct) >= SmimeService.MaxIdentities)
        {
            throw AppException.BadRequest("too_many_smime_identities");
        }

        // A renewed certificate takes the place of a default one that expired (BUG-729); one that is still valid stays the default.
        await db.SmimeIdentities.Where(x => x.UserId == me.UserId && x.IsDefault && x.NotAfter <= now).ExecuteUpdateAsync(s => s.SetProperty(x => x.IsDefault, false), ct);

        byte[] pkcs8;
        try
        {
            pkcs8 = key.ExportPkcs8PrivateKey();
        }
        catch (CryptographicException)
        {
            throw AppException.BadRequest("smime_key_unsupported"); // a key marked not exportable
        }

        var chain = string.Concat(all.Where(x => x.Thumbprint != cert.Thumbprint && !x.SubjectName.RawData.AsSpan().SequenceEqual(x.IssuerName.RawData))
            .Select(x => x.ExportCertificatePem() + "\n"));
        var row = new SmimeIdentity
        {
            Id = Guid.NewGuid(), TenantId = me.TenantId, UserId = me.UserId, Thumbprint = cert.Thumbprint, Subject = SmimeService.Cut(cert.Subject),
            Issuer = SmimeService.Cut(cert.Issuer), Addresses = [.. addresses], NotBefore = cert.NotBefore.ToUniversalTime(), NotAfter = cert.NotAfter.ToUniversalTime(),
            Certificate = cert.RawData, ChainPem = chain,
            IsDefault = !await db.SmimeIdentities.AnyAsync(x => x.UserId == me.UserId && x.IsDefault, ct),
        };
        row.PrivateKeyEncrypted = await tenantKeys.EncryptAsync(me.TenantId, SmimeService.KeyPurpose, row.Id, pkcs8, ct);
        CryptographicOperations.ZeroMemory(pkcs8);
        db.SmimeIdentities.Add(row);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await audit.WriteAsync(new AuditEntry("smime.import", AuditResult.Success, me.TenantId, me.UserId, me.Email, me.Ip, me.UserAgent, "smime_identity",
            row.Thumbprint), ct);
        return SmimeDtos.Of(row);
    }
}

// ---------- default / delete ----------

public sealed record SetDefaultSmimeIdentityCommand(Guid Id) : IRequest<Unit>;

public sealed class SetDefaultSmimeIdentityHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<SetDefaultSmimeIdentityCommand, Unit>
{
    public async Task<Unit> Handle(SetDefaultSmimeIdentityCommand c, CancellationToken ct)
    {
        var row = await db.SmimeIdentities.FirstOrDefaultAsync(x => x.Id == c.Id && x.UserId == me.UserId, ct) ?? throw AppException.NotFound("smime_identity_not_found");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.SmimeIdentities.Where(x => x.UserId == me.UserId && x.IsDefault && x.Id != row.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.IsDefault, false), ct);
        row.IsDefault = true;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Unit.Value;
    }
}

public sealed record DeleteSmimeIdentityCommand(Guid Id) : IRequest<Unit>;

/// <summary>Removes the certificate and its key for good: mail encrypted to it can no longer be opened here (the form says so).</summary>
public sealed class DeleteSmimeIdentityHandler(BlueMailDbContext db, ICurrentUser me, AuditWriter audit) : IRequestHandler<DeleteSmimeIdentityCommand, Unit>
{
    public async Task<Unit> Handle(DeleteSmimeIdentityCommand c, CancellationToken ct)
    {
        var row = await db.SmimeIdentities.FirstOrDefaultAsync(x => x.Id == c.Id && x.UserId == me.UserId, ct) ?? throw AppException.NotFound("smime_identity_not_found");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.SmimeIdentities.Where(x => x.Id == row.Id).ExecuteDeleteAsync(ct);
        if (row.IsDefault)
        {
            var next = await db.SmimeIdentities.Where(x => x.UserId == me.UserId).OrderByDescending(x => x.NotAfter).FirstOrDefaultAsync(ct);
            if (next is not null)
            {
                next.IsDefault = true;
                await db.SaveChangesAsync(ct);
            }
        }

        await tx.CommitAsync(ct);
        await audit.WriteAsync(new AuditEntry("smime.delete", AuditResult.Success, me.TenantId, me.UserId, me.Email, me.Ip, me.UserAgent, "smime_identity",
            row.Thumbprint), ct);
        return Unit.Value;
    }
}

public sealed record DeleteSmimeCertificateCommand(Guid Id) : IRequest<Unit>;

public sealed class DeleteSmimeCertificateHandler(BlueMailDbContext db, ICurrentUser me) : IRequestHandler<DeleteSmimeCertificateCommand, Unit>
{
    public async Task<Unit> Handle(DeleteSmimeCertificateCommand c, CancellationToken ct)
    {
        if (await db.SmimeCertificates.Where(x => x.Id == c.Id && x.UserId == me.UserId).ExecuteDeleteAsync(ct) == 0)
        {
            throw AppException.NotFound("smime_certificate_not_found");
        }

        return Unit.Value;
    }
}

// ---------- recipients (compose) ----------

/// <summary>Which recipients mail can be encrypted to (Outlook warns before sending to those it cannot).</summary>
public sealed record SmimeRecipientsQuery(IReadOnlyList<string> Addresses) : IRequest<IReadOnlyList<SmimeRecipientDto>>;

public sealed class SmimeRecipientsHandler(ICurrentUser me, SmimeService smime) : IRequestHandler<SmimeRecipientsQuery, IReadOnlyList<SmimeRecipientDto>>
{
    public async Task<IReadOnlyList<SmimeRecipientDto>> Handle(SmimeRecipientsQuery q, CancellationToken ct)
    {
        var result = new List<SmimeRecipientDto>();
        foreach (var a in q.Addresses.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim().ToLowerInvariant()).Distinct().Take(500))
        {
            result.Add(new SmimeRecipientDto(a, await smime.RecipientAsync(me.TenantId, me.UserId, a, ct) is not null));
        }

        return result;
    }
}
