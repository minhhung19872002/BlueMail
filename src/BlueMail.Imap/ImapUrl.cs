using System.Globalization;

namespace BlueMail.Imap;

/// <summary>
/// An IMAP URL naming a message or a part of one (RFC 5092), relative ("/folder/;UID=1") or absolute ("imap://user@host/..."),
/// optionally URLAUTH-authorized (RFC 4467): "...[;EXPIRE=datetime];URLAUTH=access[:mechanism:token]".
/// </summary>
/// <param name="User">The owner named in an absolute URL, or null.</param>
/// <param name="Rump">The URL up to and including the access identifier: what the URLAUTH token signs.</param>
internal sealed record ImapUrl(string? User, string? Host, string Mailbox, long? UidValidity, long Uid, string Section, long PartialFrom, long? PartialLength,
    DateTimeOffset? Expire, string? Access, string? Mechanism, string? Token, string Rump)
{
    /// <summary>
    /// Whether a user name of the URL (its owner, or the name in a "user+" access identifier) is this address: the login name is
    /// the address, written whole ("tuan%40x.test@host") or as the part before "@" with the host as domain ("tuan@x.test/...").
    /// </summary>
    public bool Names(string name, string address) =>
        name.Equals(address, StringComparison.OrdinalIgnoreCase)
        || (!name.Contains('@', StringComparison.Ordinal) && Host is { Length: > 0 } h && (name + "@" + h).Equals(address, StringComparison.OrdinalIgnoreCase));

    /// <summary>The owner's address: the user name, completed with the host when it has no domain.</summary>
    public string? OwnerAddress => User is null ? null : User.Contains('@', StringComparison.Ordinal) || Host is not { Length: > 0 } ? User : User + "@" + Host;

    public static ImapUrl? TryParse(string url)
    {
        string? user = null, host = null;
        var path = url;
        if (url.StartsWith("imap://", StringComparison.OrdinalIgnoreCase))
        {
            var rest = url[7..];
            var slash = rest.IndexOf('/', StringComparison.Ordinal);
            if (slash < 0)
            {
                return null;
            }

            var authority = rest[..slash];
            var at = authority.LastIndexOf('@');
            if (at > 0)
            {
                var who = authority[..at];
                var semi = who.IndexOf(';', StringComparison.Ordinal); // ";AUTH=..."
                user = Uri.UnescapeDataString(semi < 0 ? who : who[..semi]);
            }

            host = authority[(at + 1)..].Split(':')[0];

            path = rest[slash..];
        }

        if (!path.StartsWith('/'))
        {
            return null;
        }

        string? access = null, mechanism = null, token = null;
        DateTimeOffset? expire = null;
        var rump = url;
        var ua = path.IndexOf(";urlauth=", StringComparison.OrdinalIgnoreCase);
        if (ua >= 0)
        {
            var bits = path[(ua + 9)..].Split(':');
            if (bits[0].Length == 0 || bits.Length is not (1 or 3))
            {
                return null;
            }

            access = bits[0];
            if (bits.Length == 3)
            {
                (mechanism, token) = (bits[1], bits[2]);
            }

            rump = url[..(url.Length - path.Length + ua + 9 + access.Length)];
            path = path[..ua];
            var ex = path.IndexOf(";expire=", StringComparison.OrdinalIgnoreCase);
            if (ex >= 0)
            {
                if (!DateTimeOffset.TryParse(Uri.UnescapeDataString(path[(ex + 8)..]), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var e))
                {
                    return null;
                }

                expire = e;
                path = path[..ex];
            }
        }

        var segments = path[1..].Split("/;");
        var box = segments[0].TrimEnd('/');
        long? validity = null;
        var uv = box.IndexOf(";uidvalidity=", StringComparison.OrdinalIgnoreCase);
        if (uv >= 0)
        {
            if (!long.TryParse(box[(uv + 13)..], NumberStyles.None, CultureInfo.InvariantCulture, out var v))
            {
                return null;
            }

            validity = v;
            box = box[..uv];
        }

        long uid = 0;
        var section = "";
        long partialFrom = 0;
        long? partialLength = null;
        foreach (var seg in segments.Skip(1).Select(x => x.TrimEnd('/')))
        {
            var eq = seg.IndexOf('=', StringComparison.Ordinal);
            var (key, value) = eq < 0 ? (seg, "") : (seg[..eq].ToUpperInvariant(), Uri.UnescapeDataString(seg[(eq + 1)..]));
            switch (key)
            {
                case "UID" when long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var u) && u > 0:
                    uid = u;
                    break;
                case "SECTION":
                    section = value;
                    break;
                case "PARTIAL":
                    var range = value.Split('.');
                    if (range.Length > 2 || !long.TryParse(range[0], NumberStyles.None, CultureInfo.InvariantCulture, out partialFrom))
                    {
                        return null;
                    }

                    if (range.Length == 2)
                    {
                        if (!long.TryParse(range[1], NumberStyles.None, CultureInfo.InvariantCulture, out var l) || l < 1)
                        {
                            return null;
                        }

                        partialLength = l;
                    }

                    break;
                default:
                    return null;
            }
        }

        if (uid == 0)
        {
            return null;
        }

        var name = Uri.UnescapeDataString(box);
        name = name.Equals("INBOX", StringComparison.OrdinalIgnoreCase) ? "INBOX" : name;
        return new ImapUrl(user, host, name, validity, uid, section, partialFrom, partialLength, expire, access, mechanism, token, rump);
    }
}
