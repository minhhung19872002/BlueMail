using System.Security.Cryptography;
using System.Text;
using BlueMail.Domain.Mail;
using BlueMail.MailStore;
using BlueMail.Protocols.Imap;

namespace BlueMail.Imap;

/// <summary>
/// URLAUTH (RFC 4467): GENURLAUTH signs an IMAP URL of the user's own mail with the folder's secret key (mechanism INTERNAL =
/// HMAC-SHA256), URLFETCH gives the named data to whoever the URL's access identifier allows, RESETKEY makes the old URLs
/// worthless. Access identifiers: "user+name" (that user) and "authuser" (any signed-in user of the same organisation);
/// "submit+" and "anonymous" are not granted here.
/// </summary>
internal sealed partial class ImapSession
{
    private const string UrlMechanism = "INTERNAL";

    private static string UrlToken(byte[] key, string rump) => Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(rump)));

    private async Task GenUrlAuthAsync(string tag, ImapParser p, CancellationToken ct)
    {
        p.SkipSpaces();
        var values = p.ReadAll();
        if (values.Count == 0 || values.Count % 2 != 0)
        {
            throw new ImapBadException("GENURLAUTH url mechanism [url mechanism ...]");
        }

        var signed = new List<string>();
        for (var i = 0; i < values.Count; i += 2)
        {
            var text = values[i].AsText() ?? throw new ImapBadException("URL expected");
            var bad = () => new ImapNoException("Bad URL", "BADURL " + text);
            if (!string.Equals(values[i + 1].AsText(), UrlMechanism, StringComparison.OrdinalIgnoreCase))
            {
                throw new ImapNoException("Mechanism not supported", "BADURL " + text);
            }

            // Only the owner signs, only URLs of the owner's own mail, and only for access identifiers this server grants.
            if (ImapUrl.TryParse(text) is not { Access: { } access, Token: null, User: { } owner } url
                || !url.Names(owner, _login!.Email) || !Grantable(access)
                || url.Expire is { } e && e <= DateTimeOffset.UtcNow
                || await UrlFolderAsync(_access!, url, ct) is not { } folder
                || await ReadUrlAsync(_access!, folder, url, ct) is null)
            {
                throw bad();
            }

            var key = await WithStoreAsync(s => s.ImapUrlKeyAsync(_access!, folder.LabelId, create: true, ct)) ?? throw bad();
            signed.Add(url.Rump + ":" + UrlMechanism.ToLowerInvariant() + ":" + UrlToken(key, url.Rump));
        }

        _w.Raw("* GENURLAUTH");
        foreach (var s in signed)
        {
            _w.Raw(" ").Str(s);
        }

        _w.Raw("\r\n");
        Ok(tag, "GENURLAUTH completed");
    }

    private static bool Grantable(string access) =>
        access.Equals("authuser", StringComparison.OrdinalIgnoreCase) || (access.StartsWith("user+", StringComparison.OrdinalIgnoreCase) && access.Length > 5);

    private async Task UrlFetchCommandAsync(string tag, ImapParser p, CancellationToken ct)
    {
        p.SkipSpaces();
        var values = p.ReadAll();
        if (values.Count == 0 || values.Any(v => v is ImapList))
        {
            throw new ImapBadException("URLFETCH url [url ...]"); // URLFETCH parameters are URLAUTH=BINARY (RFC 5524), not offered
        }

        foreach (var v in values)
        {
            var text = v.AsText() ?? "";
            var data = ImapUrl.TryParse(text) is { } url ? await UrlFetchAsync(url, ct) : null;
            _w.Raw("* URLFETCH ").Str(text);
            if (data is null)
            {
                _w.Raw(" NIL\r\n"); // anything wrong with the URL looks the same: no hint of what exists (RFC 4467 7)
            }
            else
            {
                _w.Raw(" ").Literal(data).Raw("\r\n");
            }
        }

        Ok(tag, "URLFETCH completed");
    }

    /// <summary>The data a URLAUTH-authorized URL names when this session may have it; null otherwise.</summary>
    private async Task<byte[]?> UrlFetchAsync(ImapUrl url, CancellationToken ct)
    {
        if (url is not { Access: { } access, Mechanism: { } mechanism, Token: { } token, User: { } owner }
            || !mechanism.Equals(UrlMechanism, StringComparison.OrdinalIgnoreCase)
            || url.Expire is { } e && e <= DateTimeOffset.UtcNow)
        {
            return null;
        }

        var allowed = access.Equals("authuser", StringComparison.OrdinalIgnoreCase)
            || (access.StartsWith("user+", StringComparison.OrdinalIgnoreCase) && url.Names(Uri.UnescapeDataString(access[5..]), _login!.Email));
        if (!allowed)
        {
            return null;
        }

        // The owner's mailbox, in the same organisation only.
        MailboxAccess? ownerAccess = _access;
        if (!url.Names(owner, _login!.Email))
        {
            var ownerId = await WithStoreAsync(s => s.ImapUserByEmailAsync(_login.TenantId, url.OwnerAddress!, ct));
            if (ownerId is null)
            {
                return null;
            }

            try
            {
                ownerAccess = await WithStoreAsync(s => s.OpenAsync(_login.TenantId, ownerId.Value, null, ct));
            }
            catch (MailboxAccessDeniedException)
            {
                return null;
            }
        }

        if (await UrlFolderAsync(ownerAccess!, url, ct) is not { } folder
            || await WithStoreAsync(s => s.ImapUrlKeyAsync(ownerAccess!, folder.LabelId, create: false, ct)) is not { } key
            || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(token.ToLowerInvariant()), Encoding.ASCII.GetBytes(UrlToken(key, url.Rump))))
        {
            return null;
        }

        return await ReadUrlAsync(ownerAccess!, folder, url, ct);
    }

    private async Task ResetKeyAsync(string tag, ImapParser p, CancellationToken ct)
    {
        p.SkipSpaces();
        var values = p.ReadAll();
        Guid? label = null;
        if (values.Count > 0)
        {
            var name = ModifiedUtf7.Decode(values[0].AsText() ?? throw new ImapBadException("Mailbox name expected"));
            label = (await FindFolderAsync(name.Equals("INBOX", StringComparison.OrdinalIgnoreCase) ? "INBOX" : name, ct)
                ?? throw new ImapNoException("No such mailbox")).LabelId;
            if (values.Skip(1).Any(m => !string.Equals(m.AsText(), UrlMechanism, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ImapNoException("Mechanism not supported");
            }
        }

        await WithStoreAsync(s => s.ImapResetUrlKeysAsync(_access!, label, ct));
        Ok(tag, "RESETKEY completed");
    }

    /// <summary>The folder an IMAP URL names in a mailbox, or null.</summary>
    private async Task<Folder?> UrlFolderAsync(MailboxAccess access, ImapUrl url, CancellationToken ct) =>
        (await FoldersAsync(ct, access)).FirstOrDefault(f => f.SystemKey == SystemLabels.Inbox ? url.Mailbox == "INBOX" : f.Name == url.Mailbox);

    /// <summary>The bytes an IMAP URL names in a folder (section, then partial), or null when they are not there.</summary>
    private async Task<byte[]?> ReadUrlAsync(MailboxAccess access, Folder folder, ImapUrl url, CancellationToken ct)
    {
        var bytes = await WithStoreAsync(async s =>
        {
            if (url.UidValidity is { } want && (await s.ImapStatusAsync(access, folder.LabelId, ct)).UidValidity != want)
            {
                return null;
            }

            var rows = await s.ImapRowsAsync(access, folder.LabelId, [url.Uid], ct);
            if (rows.Count == 0)
            {
                return null;
            }

            using var ms = new MemoryStream();
            return await s.CopyRawAsync(access, rows[0].MessageId, ms, ct) ? ms.ToArray() : null;
        });
        if (bytes is null || new ImapMessageFormat(bytes).Section(url.Section) is not { } data)
        {
            return null;
        }

        var from = (int)Math.Min(url.PartialFrom, data.LongLength);
        var len = (int)Math.Min(url.PartialLength ?? long.MaxValue, data.LongLength - from);
        return data.AsSpan(from, len).ToArray();
    }
}
