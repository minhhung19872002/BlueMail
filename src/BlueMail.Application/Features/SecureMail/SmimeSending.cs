using System.Security.Cryptography.X509Certificates;
using BlueMail.Application.Features.Sending;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using BlueMail.Smime;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.SecureMail;

/// <summary>What one send does with S/MIME: the signer (with intermediates), and the certificates of To and Cc (the sender's own included).</summary>
/// <param name="Hidden">
/// Certificates of people in Bcc by address. An encrypted message names every certificate it is encrypted to, so each of them gets a
/// copy of their own and nobody else's copy names them (BUG-579).
/// </param>
public sealed record SmimeSendPlan(X509Certificate2? Signer, IReadOnlyList<X509Certificate2> Chain, IReadOnlyList<X509Certificate2>? EncryptTo, bool Gcm,
    IReadOnlyDictionary<string, X509Certificate2> Hidden);

/// <summary>
/// Signing and encrypting outgoing mail (docs/00 D44), as Outlook: the draft's choice or the person's "always" settings; the
/// person's default certificate signs and must name the From address; encryption needs a certificate for every recipient and
/// the sender's own (to read the Sent copy); AES-GCM only when every recipient reads it, AES-256-CBC otherwise.
/// </summary>
public sealed class SmimeSending(SmimeService smime, BlueMailDbContext db)
{
    /// <summary>The plan, or null when the message is sent as it is. Throws ComposeException when the wanted protection cannot be had.</summary>
    public async Task<SmimeSendPlan?> PlanAsync(MailboxAccess access, DraftState s, CancellationToken ct)
    {
        var json = await db.UserSettings.IgnoreQueryFilters().AsNoTracking().Where(x => x.UserId == access.ActorUserId).Select(x => x.Settings).FirstOrDefaultAsync(ct);
        var settings = Me.MailSettings.Parse(json);
        var enabled = await smime.EnabledAsync(access.TenantId, access.ActorUserId, ct);
        if (!enabled)
        {
            // The person's "always" settings stop with the policy; a choice made on this message is refused.
            return s.SmimeSign == true || s.SmimeEncrypt == true ? throw new ComposeException("smime_disabled") : null;
        }

        var sign = s.SmimeSign ?? settings.SmimeSignAll;
        var encrypt = s.SmimeEncrypt ?? settings.SmimeEncryptAll;
        if (!sign && !encrypt)
        {
            return null;
        }

        if (encrypt && s.Confidential is not null)
        {
            throw new ComposeException("smime_confidential"); // the page behind the link could show only a file nobody opens (BUG-581)
        }

        var identity = await smime.SigningIdentityAsync(access.TenantId, access.ActorUserId, ct) ?? throw new ComposeException("smime_no_certificate");
        var from = (s.From ?? "").Trim().ToLowerInvariant();
        if (sign && !SmimeCms.Addresses(identity.Certificate).Contains(from))
        {
            throw new ComposeException("smime_certificate_address:" + from);
        }

        List<X509Certificate2>? encryptTo = null;
        var hidden = new Dictionary<string, X509Certificate2>(StringComparer.OrdinalIgnoreCase);
        var gcm = true;
        if (encrypt)
        {
            encryptTo = [identity.Certificate];
            var open = s.To.Concat(s.Cc).Select(r => r.Address.Trim().ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
            foreach (var address in s.AllRecipients.Select(r => r.Address.Trim().ToLowerInvariant()).Distinct())
            {
                var r = await smime.RecipientAsync(access.TenantId, access.ActorUserId, address, ct)
                        ?? throw new ComposeException("smime_recipient_without_certificate:" + address);
                if (open.Contains(address))
                {
                    encryptTo.Add(r.Certificate);
                }
                else
                {
                    hidden[address] = r.Certificate;
                }

                gcm &= r.ReadsGcm;
            }
        }

        return new SmimeSendPlan(sign ? identity.Certificate : null, identity.Chain, encryptTo, gcm && encryptTo is not null, hidden);
    }

    /// <summary>The protected message: signed (clear-signed, readable without S/MIME), then encrypted: to To, Cc and the sender, or to one person in Bcc.</summary>
    public static byte[] Apply(SmimeSendPlan plan, byte[] message, string? hidden = null) =>
        MimeEntity.Protect(message, entity =>
        {
            if (plan.Signer is { } signer)
            {
                entity = SmimeCms.Sign(entity, signer, plan.Chain);
            }

            return (hidden is null ? plan.EncryptTo : [plan.Hidden[hidden]]) is { } recipients ? SmimeCms.Encrypt(entity, recipients, plan.Gcm) : entity;
        });
}
