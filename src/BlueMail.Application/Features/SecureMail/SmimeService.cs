using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BlueMail.Application.Common;
using BlueMail.Application.Features.Admin.Policies;
using BlueMail.Domain.Common;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Net;
using BlueMail.Infrastructure.Persistence;
using BlueMail.Infrastructure.Security;
using BlueMail.MailStore;
using BlueMail.Smime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace BlueMail.Application.Features.SecureMail;

/// <summary>A certificate to encrypt to: from the organisation (a colleague's own S/MIME certificate) or collected from signed mail.</summary>
public sealed record RecipientCertificate(string Address, X509Certificate2 Certificate, bool ReadsGcm);

/// <summary>
/// S/MIME for one person (docs/00 D44): their certificates and keys (keys encrypted with the tenant key), the organisation's
/// trust (policy smime_trusted_roots plus the platform roots), the certificates to encrypt to, and the policy switch.
/// </summary>
public sealed class SmimeService(BlueMailDbContext db, TenantKeyProvider tenantKeys, PolicyService policies, SmimeRevocation revocation)
{
    public const string KeyPurpose = "smime";
    public const int MaxFileBytes = 256 * 1024;

    /// <summary>Digital IDs a person keeps: an import does not check the issuer, so anyone can make one for their address (BUG-363).</summary>
    public const int MaxIdentities = 20;

    public async Task<bool> EnabledAsync(Guid tenant, Guid user, CancellationToken ct) =>
        await policies.BoolAsync(tenant, await policies.OrgUnitOfAsync(user, ct), PolicyKeys.Smime, ct);

    public async Task RequireEnabledAsync(Guid tenant, Guid user, CancellationToken ct)
    {
        if (!await EnabledAsync(tenant, user, ct))
        {
            throw AppException.Forbidden("smime_disabled");
        }
    }

    /// <summary>What verification trusts: the platform's roots and the organisation's own (policy, a PEM bundle).</summary>
    public async Task<SmimeTrust> TrustAsync(Guid tenant, Guid user, bool checkRevocation, CancellationToken ct)
    {
        var pem = await policies.TextAsync(tenant, await policies.OrgUnitOfAsync(user, ct), PolicyKeys.SmimeTrustedRoots, ct);
        return new SmimeTrust
        {
            UseSystemRoots = true,
            OrganisationRoots = OrganisationRoots(pem),
            Revocation = checkRevocation ? revocation.CheckAsync : null,
        };
    }

    /// <summary>The certificates of a PEM bundle (bad blocks are skipped; saving the policy checks them, ValidOrganisationRoots).</summary>
    public static X509Certificate2Collection OrganisationRoots(string? pem)
    {
        var roots = new X509Certificate2Collection();
        if (string.IsNullOrWhiteSpace(pem))
        {
            return roots;
        }

        var rest = pem.AsSpan();
        while (PemEncoding.TryFind(rest, out var fields))
        {
            if (rest[fields.Label].SequenceEqual("CERTIFICATE"))
            {
                try
                {
                    roots.Add(X509CertificateLoader.LoadCertificate(Convert.FromBase64String(rest[fields.Base64Data].ToString())));
                }
                catch (CryptographicException)
                {
                    // not a certificate
                }
            }

            rest = rest[fields.Location.End..];
        }

        return roots;
    }

    /// <summary>
    /// Whether a value of the trusted-roots policy holds only certificates of certification authorities (PEM), at least one;
    /// an empty value (no organisation roots) is valid too.
    /// </summary>
    public static bool ValidOrganisationRoots(string pem)
    {
        if (string.IsNullOrWhiteSpace(pem))
        {
            return true;
        }

        var blocks = 0;
        var rest = pem.AsSpan();
        while (PemEncoding.TryFind(rest, out var fields))
        {
            blocks++;
            rest = rest[fields.Location.End..];
        }

        var roots = OrganisationRoots(pem);
        return blocks > 0 && roots.Count == blocks && rest.Trim().IsEmpty
               && roots.All(c => SmimeCms.ExtensionsOf(c)?.OfType<X509BasicConstraintsExtension>().Any(b => b.CertificateAuthority) == true);
    }

    /// <summary>Every certificate of the person with its private key (old ones too: they still open old mail).</summary>
    public async Task<X509Certificate2Collection> KeysAsync(Guid tenant, Guid user, CancellationToken ct)
    {
        var rows = await db.SmimeIdentities.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenant && x.UserId == user && x.DeletedAt == null).ToListAsync(ct);
        var result = new X509Certificate2Collection();
        foreach (var row in rows)
        {
            result.Add(await WithKeyAsync(row, ct));
        }

        return result;
    }

    /// <summary>
    /// The certificate to sign with, its key and intermediates: the default one, or when that is not valid (any more) the one that lasts
    /// longest, so mail goes on when a certificate was renewed (BUG-729). Null when the person has none that is valid.
    /// </summary>
    public async Task<(X509Certificate2 Certificate, IReadOnlyList<X509Certificate2> Chain)?> SigningIdentityAsync(Guid tenant, Guid user, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var row = await db.SmimeIdentities.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenant && x.UserId == user && x.DeletedAt == null && x.NotBefore <= now && x.NotAfter > now)
            .OrderByDescending(x => x.IsDefault).ThenByDescending(x => x.NotAfter).FirstOrDefaultAsync(ct);
        if (row is null)
        {
            return null;
        }

        return (await WithKeyAsync(row, ct), OrganisationRoots(row.ChainPem).Cast<X509Certificate2>().ToList());
    }

    private static X509Certificate2 WithRsa(X509Certificate2 cert, byte[] pkcs8)
    {
        using var rsa = RSA.Create();
        rsa.ImportPkcs8PrivateKey(pkcs8, out _);
        return cert.CopyWithPrivateKey(rsa);
    }

    private static X509Certificate2 WithEc(X509Certificate2 cert, byte[] pkcs8)
    {
        using var ec = ECDsa.Create();
        ec.ImportPkcs8PrivateKey(pkcs8, out _);
        return cert.CopyWithPrivateKey(ec);
    }

    private async Task<X509Certificate2> WithKeyAsync(SmimeIdentity row, CancellationToken ct)
    {
        var pkcs8 = await tenantKeys.DecryptAsync(row.TenantId, KeyPurpose, row.Id, row.PrivateKeyEncrypted, ct);
        try
        {
            using var cert = X509CertificateLoader.LoadCertificate(row.Certificate);
            var ec = Recipients.IsEc(cert);
            using var withKey = ec ? WithEc(cert, pkcs8) : WithRsa(cert, pkcs8);
            // Through PKCS#12 with an ephemeral key: a key CMS can use on every platform, never written to a key store. An EC key
            // stays exportable: where the platform keeps it as a signing key, ECDH takes its parameters (Recipients.PrivateKey).
            var pfx = withKey.Export(X509ContentType.Pkcs12, (string?)null);
            var flags = OperatingSystem.IsMacOS() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet;
            return X509CertificateLoader.LoadPkcs12(pfx, null, ec ? flags | X509KeyStorageFlags.Exportable : flags);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pkcs8);
        }
    }

    /// <summary>
    /// The certificate to encrypt to an address: a colleague's own certificate first (the organisation's directory, as Exchange's address
    /// list): their default one, or another valid one when that expired or does not name the address; else the newest usable one collected from their signed mail.
    /// </summary>
    public async Task<RecipientCertificate?> RecipientAsync(Guid tenant, Guid user, string address, CancellationToken ct)
    {
        var a = address.Trim().ToLowerInvariant();
        var now = DateTimeOffset.UtcNow;
        var own = await db.SmimeIdentities.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenant && x.DeletedAt == null && x.Addresses.Contains(a) && x.NotAfter > now)
            // The certificate of the person whose address it is: a certificate names whatever addresses its maker wrote, so a colleague's
            // own one also naming the director's address took the director's encrypted mail (BUG-426).
            .Where(x => db.Users.IgnoreQueryFilters().Any(u => u.Id == x.UserId && u.TenantId == tenant && u.DeletedAt == null && u.PrimaryEmail.ToLower() == a)
                        || db.UserAliases.IgnoreQueryFilters().Any(l => l.UserId == x.UserId && l.TenantId == tenant && l.DeletedAt == null && l.Email.ToLower() == a))
            .OrderByDescending(x => x.IsDefault).ThenByDescending(x => x.NotAfter).Select(x => x.Certificate).ToListAsync(ct);
        foreach (var colleague in own)
        {
            var cert = X509CertificateLoader.LoadCertificate(colleague);
            if (SmimeCms.CanEncryptTo(cert, now))
            {
                return new RecipientCertificate(a, cert, ReadsGcm: true); // BlueMail itself reads AES-GCM
            }
        }

        var collected = await db.SmimeCertificates.IgnoreQueryFilters().AsNoTracking()
            .Where(x => x.TenantId == tenant && x.UserId == user && x.DeletedAt == null && x.Address == a && x.NotAfter > now)
            .OrderByDescending(x => x.NotAfter).ToListAsync(ct);
        foreach (var row in collected)
        {
            var cert = X509CertificateLoader.LoadCertificate(row.Certificate);
            if (SmimeCms.CanEncryptTo(cert, now))
            {
                return new RecipientCertificate(a, cert, SmimeCms.ReadsGcm(row.Capabilities));
            }
        }

        return null;
    }

    /// <summary>Keeps the sender's certificate from a good signature on their mail, to encrypt replies to them (Outlook does the same).</summary>
    public async Task CollectAsync(Guid tenant, Guid user, string from, SmimeSignature signature, CancellationToken ct)
    {
        var a = from.Trim().ToLowerInvariant();
        if (signature.Signer is not { } cert || signature.Status is not (SmimeSignatureStatus.Valid or SmimeSignatureStatus.RevocationUnknown)
            || !signature.SignerAddresses.Contains(a) || !SmimeCms.CanEncryptTo(cert, DateTimeOffset.UtcNow))
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var row = await db.SmimeCertificates.IgnoreQueryFilters()
            .FirstOrDefaultAsync(x => x.TenantId == tenant && x.UserId == user && x.Address == a && x.Thumbprint == cert.Thumbprint && x.DeletedAt == null, ct);
        if (row is null)
        {
            db.SmimeCertificates.Add(new SmimeCertificate
            {
                TenantId = tenant, UserId = user, Address = a, Thumbprint = cert.Thumbprint, Subject = Cut(cert.Subject), Issuer = Cut(cert.Issuer),
                NotAfter = cert.NotAfter.ToUniversalTime(), Certificate = cert.RawData, Capabilities = [.. signature.Capabilities ?? []], SeenAt = now,
            });
        }
        else
        {
            row.SeenAt = now;
            row.Capabilities = [.. signature.Capabilities ?? []];
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear(); // the same certificate collected by a parallel read
        }
    }

    internal static string Cut(string s) => TextCut.At(s, 1000);
}

/// <summary>Revocation answers through SafeHttpFetcher, kept an hour (not known: five minutes).</summary>
public sealed class SmimeRevocation(SafeHttpFetcher fetcher, IMemoryCache cache)
{
    /// <summary>Longest wait for all addresses of one certificate: someone is opening the mail.</summary>
    private static readonly TimeSpan MaxTime = TimeSpan.FromSeconds(45);

    private readonly RevocationChecker _checker = new((url, body, type, ct) => fetcher.FetchRevocationAsync(url, body, type, ct));

    public async Task<RevocationResult> CheckAsync(X509Certificate2 cert, X509Certificate2 issuer, CancellationToken ct)
    {
        var key = "smime-rev:" + cert.Thumbprint + ":" + issuer.Thumbprint;
        if (cache.TryGetValue(key, out RevocationResult hit))
        {
            return hit;
        }

        RevocationResult result;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(MaxTime);
        try
        {
            result = await _checker.CheckAsync(cert, issuer, limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            result = RevocationResult.Unknown;
        }

        cache.Set(key, result, result == RevocationResult.Unknown ? TimeSpan.FromMinutes(5) : TimeSpan.FromHours(1));
        return result;
    }
}

/// <summary>The store's S/MIME reader: the reader's keys, the organisation's trust, and collecting senders' certificates.</summary>
public sealed class SmimeOpener(SmimeService smime) : ISmimeOpener
{
    public async Task<SmimeOutcome?> OpenAsync(MailboxAccess access, byte[] raw, string? from, bool verify, CancellationToken ct)
    {
        if (!await smime.EnabledAsync(access.TenantId, access.ActorUserId, ct))
        {
            return null;
        }

        var keys = await smime.KeysAsync(access.TenantId, access.ActorUserId, ct);
        var trust = await smime.TrustAsync(access.TenantId, access.ActorUserId, checkRevocation: verify, ct);
        var opened = await SmimeCms.OpenAsync(raw, keys, trust, from, ct);
        var first = opened.Signatures.FirstOrDefault();
        if (verify && from is not null)
        {
            foreach (var s in opened.Signatures)
            {
                await smime.CollectAsync(access.TenantId, access.ActorUserId, from, s, ct);
            }
        }

        var summary = new SmimeSummary(first is not null, opened.Encrypted, first?.Status.ToString(), first?.Detail, first?.SignerAddresses ?? [],
            first?.Signer?.Subject, first?.Signer?.Issuer, first?.SignedAt, first?.Signer?.NotAfter.ToUniversalTime(), opened.Error)
        {
            MayBeAltered = opened.MayBeAltered,
        };
        return new SmimeOutcome(opened.Error is null ? opened.Content : null, summary, opened.ClearSigned);
    }
}
