using System.Security.Cryptography.X509Certificates;
using BlueMail.Application.Features.Sending;
using BlueMail.Infrastructure.Persistence;
using BlueMail.MailStore;
using BlueMail.Smime;
using Microsoft.EntityFrameworkCore;

namespace BlueMail.Application.Features.SecureMail;

/// <summary>What one send does with S/MIME: the signer (with intermediates), and the recipients' certificates (the sender's own included).</summary>
public sealed record SmimeSendPlan(X509Certificate2? Signer, IReadOnlyList<X509Certificate2> Chain, IReadOnlyList<X509Certificate2>? EncryptTo, bool Gcm);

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

        var identity = await smime.SigningIdentityAsync(access.TenantId, access.ActorUserId, ct) ?? throw new ComposeException("smime_no_certificate");
        var from = (s.From ?? "").Trim().ToLowerInvariant();
        if (sign && !SmimeCms.Addresses(identity.Certificate).Contains(from))
        {
            throw new ComposeException("smime_certificate_address:" + from);
        }

        List<X509Certificate2>? encryptTo = null;
        var gcm = true;
        if (encrypt)
        {
            encryptTo = [identity.Certificate];
            foreach (var address in s.AllRecipients.Select(r => r.Address.Trim().ToLowerInvariant()).Distinct())
            {
                var r = await smime.RecipientAsync(access.TenantId, access.ActorUserId, address, ct)
                        ?? throw new ComposeException("smime_recipient_without_certificate:" + address);
                encryptTo.Add(r.Certificate);
                gcm &= r.ReadsGcm;
            }
        }

        return new SmimeSendPlan(sign ? identity.Certificate : null, identity.Chain, encryptTo, gcm && encryptTo is not null);
    }

    /// <summary>The protected message: signed (clear-signed, readable without S/MIME), then encrypted.</summary>
    public static byte[] Apply(SmimeSendPlan plan, byte[] message) =>
        MimeEntity.Protect(message, entity =>
        {
            if (plan.Signer is { } signer)
            {
                entity = SmimeCms.Sign(entity, signer, plan.Chain);
            }

            return plan.EncryptTo is { } recipients ? SmimeCms.Encrypt(entity, recipients, plan.Gcm) : entity;
        });
}
