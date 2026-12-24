using System.Text;
using System.Text.Json;
using BlueMail.MailStore;

namespace BlueMail.Imap;

/// <summary>SORT order (RFC 5256 3, RFC 5957): keys compared with i;ascii-casemap, ties by sequence number.</summary>
internal static class ImapSort
{
    public sealed record Item(int Seq, ImapMessageRow Row, ImapSortMeta? Meta);

    public static List<Item> Order(List<Item> items, IReadOnlyList<(string Key, bool Reverse)> keys)
    {
        var keyed = items.Select(i => (Item: i, Keys: keys.Select(k => Key(i, k.Key)).ToArray())).ToList();
        keyed.Sort((a, b) =>
        {
            for (var k = 0; k < keys.Count; k++)
            {
                var c = Compare(a.Keys[k], b.Keys[k]);
                if (c != 0)
                {
                    return keys[k].Reverse ? -c : c;
                }
            }

            return a.Item.Seq.CompareTo(b.Item.Seq);
        });
        return [.. keyed.Select(x => x.Item)];
    }

    private static object Key(Item i, string key) => key switch
    {
        "ARRIVAL" => i.Row.ReceivedAt.UtcTicks,
        "SIZE" => i.Row.Size,
        "DATE" => (i.Meta?.SentAt ?? i.Row.ReceivedAt).UtcTicks,
        "SUBJECT" => CaseMap(BaseSubject(i.Meta?.Subject ?? "")),
        "FROM" => CaseMap(Mailbox(i.Meta?.FromAddr)),
        // A group first: its name is the envelope's first "mailbox" (RFC 3501 7.4.2), so it is the key.
        "TO" => CaseMap(i.Meta?.ToGroup ?? Mailbox(i.Meta?.ToAddr)),
        "CC" => CaseMap(i.Meta?.CcGroup ?? Mailbox(i.Meta?.CcAddr)),
        "DISPLAYFROM" => CaseMap(Display(i.Meta?.FromName, i.Meta?.FromAddr)),
        "DISPLAYTO" => CaseMap(i.Meta?.ToGroup ?? Display(i.Meta?.ToName, i.Meta?.ToAddr)),
        _ => 0L,
    };

    private static int Compare(object a, object b) => a is long x && b is long y ? x.CompareTo(y) : string.CompareOrdinal((string)a, (string)b);

    /// <summary>i;ascii-casemap (RFC 4790 9.2): a-z become A-Z, everything else compares as it is.</summary>
    internal static string CaseMap(string s) => string.Create(s.Length, s, (span, src) =>
    {
        for (var i = 0; i < src.Length; i++)
        {
            span[i] = src[i] is >= 'a' and <= 'z' ? (char)(src[i] - 32) : src[i];
        }
    });

    /// <summary>addr-mailbox (RFC 5256 3: the local part of the first address), empty when there is none.</summary>
    internal static string Mailbox(string? address)
    {
        if (string.IsNullOrEmpty(address))
        {
            return "";
        }

        var at = address.LastIndexOf('@');
        return at < 0 ? address : address[..at];
    }

    /// <summary>RFC 5957: the display name of the first address when it has one, else its addr-spec.</summary>
    internal static string Display(string? name, string? address) => !string.IsNullOrWhiteSpace(name) ? name.Trim() : address ?? "";

    /// <summary>
    /// Characters of a subject that count: a header may be 256 KB, and "[a]re:[a]re:…" of that length took five seconds for each message (BUG-591).
    /// </summary>
    internal const int MaxSubject = 2000;

    /// <summary>Base subject (RFC 5256 2.1) of an already decoded subject.</summary>
    internal static string BaseSubject(string subject) => BaseSubject(subject, out _);

    /// <summary>
    /// Base subject; <paramref name="replyOrForward"/> tells whether a reply/forward marker was removed on the way ("Re:", "Fwd:",
    /// "(fwd)", "[fwd: …]"), which THREAD=REFERENCES uses when it gathers threads by subject (RFC 5256 4, step 5).
    /// </summary>
    internal static string BaseSubject(string subject, out bool replyOrForward)
    {
        replyOrForward = false;
        subject = subject.Length > MaxSubject ? subject[..MaxSubject] : subject;
        // (1) runs of white space become one space.
        var sb = new StringBuilder(subject.Length);
        foreach (var c in subject)
        {
            var ws = c is ' ' or '\t' or '\r' or '\n';
            if (ws && sb.Length > 0 && sb[^1] == ' ')
            {
                continue;
            }

            sb.Append(ws ? ' ' : c);
        }

        var s = sb.ToString();
        while (true)
        {
            // (2) trailing subj-trailer: "(fwd)" and white space.
            while (true)
            {
                var t = s.TrimEnd(' ');
                if (t.EndsWith("(fwd)", StringComparison.OrdinalIgnoreCase))
                {
                    t = t[..^5];
                    replyOrForward = true;
                }

                if (t == s)
                {
                    break;
                }

                s = t;
            }

            // (3)-(5) leading subj-leader ("[blob] Re:", "Fwd:", white space), then one subj-blob if something stays after it.
            while (true)
            {
                var before = s;
                s = StripLeaders(s, ref replyOrForward);
                var blob = BlobLength(s, 0);
                if (blob > 0 && s.Length > blob)
                {
                    s = s[blob..];
                }

                if (s == before)
                {
                    break;
                }
            }

            // (6) "[fwd: ...]" around the whole subject.
            if (s.StartsWith("[fwd:", StringComparison.OrdinalIgnoreCase) && s.EndsWith(']'))
            {
                s = s[5..^1];
                replyOrForward = true;
                continue;
            }

            return s;
        }
    }

    private static string StripLeaders(string s, ref bool replyOrForward)
    {
        while (true)
        {
            if (s.StartsWith(' '))
            {
                s = s[1..];
                continue;
            }

            // *subj-blob subj-refwd
            var i = 0;
            int blob;
            while ((blob = BlobLength(s, i)) > 0)
            {
                i += blob;
            }

            var refwd = RefwdLength(s, i);
            if (refwd == 0)
            {
                return s;
            }

            s = s[(i + refwd)..];
            replyOrForward = true;
        }
    }

    /// <summary>subj-blob = "[" *BLOBCHAR "]" *WSP at <paramref name="at"/>; 0 if there is none.</summary>
    private static int BlobLength(string s, int at)
    {
        if (at >= s.Length || s[at] != '[')
        {
            return 0;
        }

        var close = at + 1;
        while (close < s.Length && s[close] is not ('[' or ']'))
        {
            close++;
        }

        if (close >= s.Length || s[close] != ']')
        {
            return 0;
        }

        var end = close + 1;
        while (end < s.Length && s[end] == ' ')
        {
            end++;
        }

        return end - at;
    }

    /// <summary>subj-refwd = ("re" / ("fw" ["d"])) *WSP [subj-blob] ":" at <paramref name="at"/>; 0 if there is none.</summary>
    private static int RefwdLength(string s, int at)
    {
        int i;
        if (Starts(s, at, "re"))
        {
            i = at + 2;
        }
        else if (Starts(s, at, "fwd"))
        {
            i = at + 3;
        }
        else if (Starts(s, at, "fw"))
        {
            i = at + 2;
        }
        else
        {
            return 0;
        }

        while (i < s.Length && s[i] == ' ')
        {
            i++;
        }

        i += BlobLength(s, i);
        return i < s.Length && s[i] == ':' ? i + 1 - at : 0;
    }

    private static bool Starts(string s, int at, string word) =>
        at + word.Length <= s.Length && string.Compare(s, at, word, 0, word.Length, StringComparison.OrdinalIgnoreCase) == 0;
}
