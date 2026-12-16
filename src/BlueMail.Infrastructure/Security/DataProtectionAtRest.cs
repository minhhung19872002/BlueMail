using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using BlueMail.Infrastructure.Configuration;
using BlueMail.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BlueMail.Infrastructure.Security;

/// <summary>
/// The ASP.NET Data Protection key ring lives in the database (identity.data_protection_keys). Stored as it comes, a copy of the
/// database alone (a leaked backup) held the keys that sign the jobs dashboard ticket, so it was enough to make one for the running
/// system. Keys are sealed with AES-256-GCM under a key derived from BM_MASTER_KEY, like stored mail: the database without the
/// master key opens nothing (BUG-239).
/// </summary>
public static class DataProtectionAtRest
{
    private const string Info = "BlueMail.DataProtection.v1";

    public static IDataProtectionBuilder ProtectKeysWithMasterKey(this IDataProtectionBuilder builder, BmSettings settings)
    {
        var key = Derive(settings.MasterKeyBase64);
        builder.Services.Configure<Microsoft.AspNetCore.DataProtection.KeyManagement.KeyManagementOptions>(o => o.XmlEncryptor = new MasterKeyXmlEncryptor(key));
        return builder;
    }

    /// <summary>
    /// Removes keys stored before they were sealed. Run at start, before the key ring is first read: cookies protected with them stop
    /// working (people sign in again once), and a new, sealed key is made on first use.
    /// </summary>
    public static async Task<int> DropUnsealedKeysAsync(BlueMailDbContext db, CancellationToken ct)
    {
        var rows = await db.DataProtectionKeys.ToListAsync(ct);
        var unsealed = rows.Where(r => r.Xml is { } xml && IsUnsealedKey(xml)).ToList();
        db.DataProtectionKeys.RemoveRange(unsealed);
        await db.SaveChangesAsync(ct);
        return unsealed.Count;
    }

    /// <summary>A key element whose secret is in the clear (a revocation element has no secret and is left alone).</summary>
    public static bool IsUnsealedKey(string xml)
    {
        try
        {
            var root = XElement.Parse(xml);
            return root.Name.LocalName == "key" && root.Descendants("masterKey").Any();
        }
        catch (System.Xml.XmlException)
        {
            return false;
        }
    }

    internal static byte[] Derive(string masterKeyBase64) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, Convert.FromBase64String(masterKeyBase64), 32, info: Encoding.ASCII.GetBytes(Info));

    internal static XElement Seal(byte[] key, XElement plaintext)
    {
        var plain = Encoding.UTF8.GetBytes(plaintext.ToString(SaveOptions.DisableFormatting));
        var nonce = RandomNumberGenerator.GetBytes(AesGcm.NonceByteSizes.MaxSize);
        var tag = new byte[AesGcm.TagByteSizes.MaxSize];
        var cipher = new byte[plain.Length];
        using (var aes = new AesGcm(key, tag.Length))
        {
            aes.Encrypt(nonce, plain, cipher, tag);
        }

        return new XElement("sealedKey",
            new XComment(" AES-256-GCM, key derived from BM_MASTER_KEY (BlueMail DataProtectionAtRest) "),
            new XElement("value", Convert.ToBase64String([.. nonce, .. tag, .. cipher])));
    }

    internal static XElement Open(byte[] key, XElement sealedKey)
    {
        var data = Convert.FromBase64String((string?)sealedKey.Element("value") ?? throw new CryptographicException("sealed key without value"));
        var nonceSize = AesGcm.NonceByteSizes.MaxSize;
        var tagSize = AesGcm.TagByteSizes.MaxSize;
        if (data.Length < nonceSize + tagSize)
        {
            throw new CryptographicException("sealed key too short");
        }

        var plain = new byte[data.Length - nonceSize - tagSize];
        using (var aes = new AesGcm(key, tagSize))
        {
            aes.Decrypt(data.AsSpan(0, nonceSize), data.AsSpan(nonceSize + tagSize), data.AsSpan(nonceSize, tagSize), plain);
        }

        return XElement.Parse(Encoding.UTF8.GetString(plain));
    }
}

public sealed class MasterKeyXmlEncryptor(byte[] key) : IXmlEncryptor
{
    public EncryptedXmlInfo Encrypt(XElement plaintextElement) =>
        new(DataProtectionAtRest.Seal(key, plaintextElement), typeof(MasterKeyXmlDecryptor));
}

/// <summary>Made by Data Protection itself (activator, service provider constructor) when it reads a sealed key.</summary>
public sealed class MasterKeyXmlDecryptor(IServiceProvider services) : IXmlDecryptor
{
    public XElement Decrypt(XElement encryptedElement) =>
        DataProtectionAtRest.Open(DataProtectionAtRest.Derive(services.GetRequiredService<BmSettings>().MasterKeyBase64), encryptedElement);
}
