using BlueMail.Domain.Common;

namespace BlueMail.Domain.Mail;

/// <summary>
/// A person's own S/MIME certificate with its private key (imported from .pfx/.p12; docs/00 D44). The key is PKCS#8 encrypted
/// with the tenant key (purpose "smime", owner = this row's id). The default one signs; every one decrypts.
/// </summary>
public class SmimeIdentity : TenantEntity
{
    public Guid UserId { get; set; }

    /// <summary>SHA-1 thumbprint (hex, upper case), as certificate tools show it.</summary>
    public string Thumbprint { get; set; } = "";

    public string Subject { get; set; } = "";
    public string Issuer { get; set; } = "";

    /// <summary>Addresses the certificate is for (lower case).</summary>
    public List<string> Addresses { get; set; } = [];

    public DateTimeOffset NotBefore { get; set; }
    public DateTimeOffset NotAfter { get; set; }

    /// <summary>The certificate (DER).</summary>
    public byte[] Certificate { get; set; } = [];

    /// <summary>The intermediates that came with it (PEM), sent along with signatures.</summary>
    public string ChainPem { get; set; } = "";

    public byte[] PrivateKeyEncrypted { get; set; } = [];
    public bool IsDefault { get; set; }
}

/// <summary>
/// Another person's certificate, collected from a signed message the user opened (Outlook adds it to the contact), used to
/// encrypt mail to them. Capabilities: what their mail program said it decrypts (SMIMECapabilities OIDs).
/// </summary>
public class SmimeCertificate : TenantEntity
{
    public Guid UserId { get; set; }
    public string Address { get; set; } = "";
    public string Thumbprint { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Issuer { get; set; } = "";
    public DateTimeOffset NotAfter { get; set; }
    public byte[] Certificate { get; set; } = [];
    public List<string> Capabilities { get; set; } = [];
    public DateTimeOffset SeenAt { get; set; }
}
