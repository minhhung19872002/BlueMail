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

            // Only the owner signs, only URLs of the owner's own mail, and only for access identifiers this server grants. Checking
            // that the data is there reads the whole message: within the budget for large messages, as FETCH (BUG-297).
            using var memory = await BlueMail.Application.Scanning.MessageMemory.ReserveAsync(UrlMessageBytes, ct);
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

    /// <summary>Memory a URL's message may need (its size is known only once it is read): read, section, written.</summary>
    private long UrlMessageBytes => 3 * options.MaxAppendBytes;

    private static bool Grantable(string access) =>
        access.Equals("authuser", StringComparison.OrdinalIgnoreCase) || (access.StartsWith("user+", StringComparison.OrdinalIgnoreCase) && access.Length > 5);

    private async Task UrlFetchCommandAsync(string tag, ImapParser p, CancellationToken ct)
    {
        p.SkipSpaces();
        var values = p.ReadAll();
        if (values.Count == 0)
        {
            throw new ImapBadException("URLFETCH url [url ...]");
        }

        // A plain URL, or (url params) of URLAUTH=BINARY (RFC 5524): BODYPARTSTRUCTURE, and BODY or BINARY.
        var requests = new List<(string Url, bool Plain, bool Structure, string? Data)>();
        foreach (var v in values)
        {
            if (v is not ImapList list)
            {
                requests.Add((v.AsText() ?? throw new ImapBadException("URL expected"), true, false, null));
                continue;
            }

            if (list.Items.Count == 0 || list.Items[0].AsText() is not { } url)
            {
                throw new ImapBadException("URL expected");
            }

            bool structure = false;
            string? data = null;
            foreach (var item in list.Items.Skip(1))
            {
                switch (item.AsText()?.ToUpperInvariant())
                {
                    case "BODYPARTSTRUCTURE" when !structure:
                        structure = true;
                        break;
                    case "BODY" or "BINARY" when data is null:
                        data = item.AsText()!.ToUpperInvariant();
                        break;
                    default:
                        throw new ImapBadException("Unknown or repeated URLFETCH parameter");
                }
            }

            requests.Add((url, false, structure, data));
        }

        foreach (var (text, plain, structure, wanted) in requests)
        {
            // The whole message is read for each URL, and its data written from memory: unbounded, ten connections fetching a 50 MB
            // message each ran the container out of memory, which ends every IMAP session (BUG-297).
            using var memory = await BlueMail.Application.Scanning.MessageMemory.ReserveAsync(UrlMessageBytes, ct);
            var url = ImapUrl.TryParse(text);
            var raw = url is null ? null : await UrlMessageAsync(url, ct);
            _w.Raw("* URLFETCH ").Str(text);
            if (url is null || raw is null)
            {
                _w.Raw(" NIL\r\n"); // anything wrong with the URL looks the same: no hint of what exists (RFC 4467 7)
                continue;
            }

            var format = new ImapMessageFormat(raw);
            if (plain)
            {
                if (UrlData(format, url) is { } data)
                {
                    _w.Raw(" ").Literal(data).Raw("\r\n");
                }
                else
                {
                    _w.Raw(" NIL\r\n");
                }

                continue;
            }

            // With BINARY the structure describes the decoded part (RFC 5524 3), unless it cannot be decoded.
            var binary = wanted == "BINARY" ? format.Binary(url.Section ?? "", out _) : null;
            if (structure)
            {
                _w.Raw(" (BODYPARTSTRUCTURE ");
                if (!format.PartStructure(_w, url.Section ?? "", string.IsNullOrEmpty(url.Section) ? null : binary))
                {
                    _w.Raw("NIL");
                }

                _w.Raw(")");
            }

            if (wanted is not null)
            {
                var data = wanted == "BODY" ? UrlData(format, url)
                    : binary is { } decoded ? UrlPartial(decoded, url) : null;
                _w.Raw(" (" + wanted + " ");
                if (data is null)
                {
                    _w.Raw("NIL");
                }
                else if (wanted == "BINARY" && data.AsSpan().Contains((byte)0))
                {
                    _w.Literal8(data); // NUL needs literal8 (RFC 5524 3, RFC 3516)
                }
                else
                {
                    _w.Literal(data);
                }

                _w.Raw(")");
            }

            _w.Raw("\r\n");
        }

        Ok(tag, "URLFETCH completed");
    }

    /// <summary>The section of a message an URL names, then its partial range; null when the section is not there.</summary>
    private static byte[]? UrlData(ImapMessageFormat format, ImapUrl url) => format.Section(url.Section) is { } data ? UrlPartial(data, url) : null;

    private static byte[] UrlPartial(byte[] data, ImapUrl url)
    {
        var from = (int)Math.Min(url.PartialFrom, data.LongLength);
        var len = (int)Math.Min(url.PartialLength ?? long.MaxValue, data.LongLength - from);
        return data.AsSpan(from, len).ToArray();
    }

    /// <summary>The section data a URLAUTH-authorized URL names when this session may have it; null otherwise.</summary>
    private async Task<byte[]?> UrlFetchAsync(ImapUrl url, CancellationToken ct) =>
        await UrlMessageAsync(url, ct) is { } raw ? UrlData(new ImapMessageFormat(raw), url) : null;

    /// <summary>The whole message a URLAUTH-authorized URL is in when this session may have it; null otherwise.</summary>
    private async Task<byte[]?> UrlMessageAsync(ImapUrl url, CancellationToken ct)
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

        return await ReadUrlMessageAsync(ownerAccess!, folder, url, ct);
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
    private async Task<byte[]?> ReadUrlAsync(MailboxAccess access, Folder folder, ImapUrl url, CancellationToken ct) =>
        await ReadUrlMessageAsync(access, folder, url, ct) is { } raw ? UrlData(new ImapMessageFormat(raw), url) : null;

    /// <summary>The whole message an IMAP URL is in (folder, UIDVALIDITY, UID), or null.</summary>
    private async Task<byte[]?> ReadUrlMessageAsync(MailboxAccess access, Folder folder, ImapUrl url, CancellationToken ct) =>
        await WithStoreAsync(async s =>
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
}
