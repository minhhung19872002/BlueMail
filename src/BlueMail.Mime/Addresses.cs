using System.Globalization;
using System.Text;

namespace BlueMail.Mime;

/// <summary>A mailbox: optional display name and the address (addr-spec).</summary>
public sealed record MailboxAddress(string? Name, string Address)
{
    public override string ToString() => string.IsNullOrEmpty(Name) ? Address : $"{Name} <{Address}>";

    /// <summary>
    /// An addr-spec that every reader takes the same way (RFC 5322 3.4.1, RFC 6532 UTF-8): a local part (dot-atom or a quoted
    /// string without control characters), one "@", a domain of letters, digits, hyphens, underscores and dots or an address literal. The
    /// parser keeps what it can of broken input ("a@x\0@y", "a@x>b@y", an encoded-word); where the domain DMARC checks could
    /// differ from what a program shows, the address is not well-formed (BUG-179).
    /// </summary>
    public static bool IsWellFormed(string address)
    {
        if (address.Length is 0 or > 320 || address.Any(char.IsControl))
        {
            return false;
        }

        string local, domain;
        if (address[0] == '"')
        {
            var close = address.IndexOf("\"@", 1, StringComparison.Ordinal);
            if (close < 1 || address.AsSpan(1, close - 1).ContainsAny(['"', '\\']))
            {
                return false;
            }

            local = address[..(close + 1)];
            domain = address[(close + 2)..];
        }
        else
        {
            var at = address.IndexOf('@', StringComparison.Ordinal);
            if (at <= 0 || address.IndexOf('@', at + 1) >= 0)
            {
                return false;
            }

            local = address[..at];
            domain = address[(at + 1)..];
            if (local.StartsWith('.') || local.EndsWith('.') || local.Contains("..", StringComparison.Ordinal) || local.Contains("=?", StringComparison.Ordinal)
                || !local.All(c => char.IsLetterOrDigit(c) || c > 127 || "!#$%&'*+-/=?^_`{|}~.".Contains(c, StringComparison.Ordinal)))
            {
                return false;
            }
        }

        if (domain.Length > 2 && domain[0] == '[' && domain[^1] == ']')
        {
            return domain[1..^1].All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or ':');
        }

        return domain.Length > 0 && !domain.StartsWith('.') && !domain.EndsWith('.') && !domain.Contains("..", StringComparison.Ordinal)
               && domain.All(c => char.IsLetterOrDigit(c) || c is '-' or '.' or '_' || c > 127);
    }
}

/// <summary>
/// RFC 5322 3.4 address-list parser (plus obsolete syntax of 4.4 and RFC 6532 UTF-8). Groups are flattened
/// into their members ("Team: a@x, b@y;" gives a@x and b@y; an empty group gives nothing). Display names may
/// be quoted, contain comments or RFC 2047 encoded-words (also, non-standard but common, inside quotes).
/// Never throws: unparseable fragments are skipped.
/// </summary>
public static class AddressParser
{
    public static IReadOnlyList<MailboxAddress> Parse(string? value)
    {
        var result = new List<MailboxAddress>();
        if (string.IsNullOrWhiteSpace(value))
        {
            return result;
        }

        var tokens = Tokenize(value);
        var i = 0;
        while (i < tokens.Count)
        {
            ParseAddress(tokens, ref i, result);
            while (i < tokens.Count && tokens[i].Kind == T.Special && tokens[i].Text is "," or ";")
            {
                i++;
            }
        }

        return result;
    }

    public static MailboxAddress? ParseSingle(string? value) => Parse(value).FirstOrDefault();

    /// <summary>
    /// The display name of a group when it is the first item of the list ("Team: a@x, b@y;" gives "Team", also for an empty
    /// group), else null. IMAP shows it in the envelope and sorts by it (RFC 3501 7.4.2, RFC 5256 3, RFC 5957).
    /// </summary>
    public static string? FirstGroupName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var tokens = Tokenize(value);
        var phrase = new List<Token>();
        foreach (var t in tokens)
        {
            if (t.Kind == T.Comment)
            {
                continue;
            }

            if (t.Kind == T.Special && t.Text is "<" or ":" or "," or ";" || t.Text == "@")
            {
                return t.Text == ":" && PhraseText(phrase) is { Length: > 0 } name ? name : null;
            }

            phrase.Add(t);
        }

        return null;
    }

    private enum T { Atom, Quoted, Special, Comment, Domain }

    /// <param name="Joined">It stands right after the token before, with no space: "john" "@" "x.test".</param>
    private readonly record struct Token(T Kind, string Text, bool Joined = false);

    private static void ParseAddress(List<Token> tokens, ref int i, List<MailboxAddress> output)
    {
        // Collect a phrase until '<', ':' (group), '@' (bare addr-spec) or ',' / ';'.
        var phrase = new List<Token>();
        string? lastComment = null;
        while (i < tokens.Count)
        {
            var t = tokens[i];
            if (t.Kind == T.Comment)
            {
                lastComment = t.Text;
                i++;
                continue;
            }

            if (t.Kind == T.Special && t.Text is "<" or ":" or "," or ";")
            {
                break;
            }

            phrase.Add(t);
            i++;
        }

        if (i < tokens.Count && tokens[i].Text == ":")
        {
            // A group: its name goes, its members follow as items of the flat list, and the caller skips the ';'. Reading them here
            // called this method again for each ':': 3 KB of "a:a:a:…" in a To field ended the process that read it (BUG-459).
            i++;
            return;
        }

        if (i < tokens.Count && tokens[i].Text == "<")
        {
            i++;
            var addr = new StringBuilder();
            while (i < tokens.Count && tokens[i].Text != ">")
            {
                var t = tokens[i];
                if (t.Kind == T.Special && t.Text == ":" && addr.Length > 0 && addr[0] == '@')
                {
                    addr.Clear(); // obsolete source route "<@a,@b:user@c>"
                }
                else if (t.Kind != T.Comment)
                {
                    addr.Append(t.Kind == T.Quoted ? Quote(t.Text) : t.Text);
                }

                i++;
            }

            if (i < tokens.Count)
            {
                i++; // '>'
            }

            var name = PhraseText(phrase);
            if (addr.Length > 0)
            {
                output.Add(new MailboxAddress(string.IsNullOrEmpty(name) ? null : name, Normalize(addr.ToString())));
            }

            return;
        }

        // Bare addr-spec: tokens of the phrase form the address; a trailing comment is the name ("a@b (Name)").
        var bare = string.Concat(phrase.Select(t => t.Kind == T.Quoted ? Quote(t.Text) : t.Text));
        if (bare.Length > 0)
        {
            output.Add(new MailboxAddress(lastComment is null ? null : EncodedWords.Decode(lastComment).Trim(), Normalize(bare)));
        }
    }

    private static string Normalize(string addr) => addr.Trim();

    private static string Quote(string s) =>
        s.All(c => char.IsAsciiLetterOrDigit(c) || "!#$%&'*+-/=?^_`{|}~.".Contains(c) || c > 127) ? s : "\"" + s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    /// <summary>Display name: runs of atoms are joined with spaces and encoded-words decoded across the run.</summary>
    private static string PhraseText(List<Token> phrase)
    {
        var sb = new StringBuilder();
        var atoms = new StringBuilder();
        void FlushAtoms()
        {
            if (atoms.Length == 0)
            {
                return;
            }

            if (sb.Length > 0)
            {
                sb.Append(' ');
            }

            sb.Append(EncodedWords.Decode(atoms.ToString()));
            atoms.Clear();
        }

        foreach (var t in phrase)
        {
            if (t.Kind == T.Quoted)
            {
                FlushAtoms();
                if (sb.Length > 0)
                {
                    sb.Append(' ');
                }

                sb.Append(EncodedWords.Decode(t.Text));
            }
            else
            {
                atoms.Append(atoms.Length > 0 && !t.Joined ? " " : "").Append(t.Text);
            }
        }

        FlushAtoms();
        return sb.ToString().Trim();
    }

    private static List<Token> Tokenize(string s)
    {
        var tokens = new List<Token>();
        var i = 0;
        var inBrackets = false;
        while (i < s.Length)
        {
            var c = s[i];
            if (c is ' ' or '\t' or '\r' or '\n')
            {
                i++;
                continue;
            }

            var joined = i > 0 && s[i - 1] is not (' ' or '\t' or '\r' or '\n' or ')') && tokens.Count > 0;
            if (c == '"')
            {
                var sb = new StringBuilder();
                i++;
                while (i < s.Length && s[i] != '"')
                {
                    if (s[i] == '\\' && i + 1 < s.Length)
                    {
                        i++;
                    }

                    sb.Append(s[i]);
                    i++;
                }

                i++; // closing quote (or end of input: unterminated quote tolerated)
                tokens.Add(new Token(T.Quoted, sb.ToString()));
                continue;
            }

            if (c == '(')
            {
                var depth = 1;
                var sb = new StringBuilder();
                i++;
                while (i < s.Length && depth > 0)
                {
                    if (s[i] == '\\' && i + 1 < s.Length)
                    {
                        sb.Append(s[i + 1]);
                        i += 2;
                        continue;
                    }

                    if (s[i] == '(')
                    {
                        depth++;
                    }
                    else if (s[i] == ')')
                    {
                        depth--;
                        if (depth == 0)
                        {
                            i++;
                            break;
                        }
                    }

                    sb.Append(s[i]);
                    i++;
                }

                tokens.Add(new Token(T.Comment, sb.ToString()));
                continue;
            }

            if (c == '[')
            {
                var end = s.IndexOf(']', i);
                end = end < 0 ? s.Length - 1 : end;
                tokens.Add(new Token(T.Domain, s[i..(end + 1)], joined));
                i = end + 1;
                continue;
            }

            if ("<>:;,@".Contains(c))
            {
                tokens.Add(c == '@' ? new Token(T.Atom, "@", joined) : new Token(T.Special, c.ToString()));
                inBrackets = c == '<' || (inBrackets && c != '>');
                i++;
                continue;
            }

            if (c == '=' && !inBrackets && EncodedWordLength(s.AsSpan(i)) is > 0 and var length)
            {
                tokens.Add(new Token(T.Atom, s.Substring(i, length), joined));
                i += length;
                continue;
            }

            var startAtom = i;
            while (i < s.Length && !" \t\r\n\"()<>:;,@[".Contains(s[i]))
            {
                i++;
            }

            if (i == startAtom)
            {
                // A delimiter with no meaning here (stray ')' or ']'): skip it. Every iteration must consume input.
                i++;
                continue;
            }

            tokens.Add(new Token(T.Atom, s[startAtom..i], joined));
        }

        // Atoms around '@' and '.' form one address token sequence; join "a" "@" "b" without spaces later.
        return tokens;
    }

    private static readonly System.Buffers.SearchValues<char> EndOfEncodedText = System.Buffers.SearchValues.Create("? \t\r\n<>\"");

    /// <summary>
    /// The length of an encoded-word at the start, 0 when there is none. Many senders leave signs in it that have a meaning in an
    /// address list ("=?utf-8?Q?Nguy=E1=BB=85n,_An?="), against RFC 2047 5(3): it is one word of the name all the same. Not with
    /// brackets or quotes in it: which address the header names must not depend on how those are read.
    /// </summary>
    private static int EncodedWordLength(ReadOnlySpan<char> s)
    {
        if (!s.StartsWith("=?", StringComparison.Ordinal))
        {
            return 0;
        }

        var mark = s[2..].IndexOfAny('?', ' ', '\t') + 2;
        if (mark < 3 || mark + 3 > s.Length || s[mark] != '?' || s[mark + 1] is not ('B' or 'b' or 'Q' or 'q') || s[mark + 2] != '?')
        {
            return 0;
        }

        var end = s[(mark + 3)..].IndexOfAny(EndOfEncodedText) + mark + 3;
        return end >= mark + 3 && end + 1 < s.Length && s[end] == '?' && s[end + 1] == '=' ? end + 2 : 0;
    }
}

/// <summary>RFC 5322 3.3 date-time, with the obsolete forms of 4.3 and common real-world deviations.</summary>
public static class DateParser
{
    private static readonly Dictionary<string, int> Months = new(StringComparer.OrdinalIgnoreCase)
    {
        ["jan"] = 1, ["feb"] = 2, ["mar"] = 3, ["apr"] = 4, ["may"] = 5, ["jun"] = 6,
        ["jul"] = 7, ["aug"] = 8, ["sep"] = 9, ["oct"] = 10, ["nov"] = 11, ["dec"] = 12,
    };

    private static readonly Dictionary<string, int> Zones = new(StringComparer.OrdinalIgnoreCase)
    {
        ["UT"] = 0, ["UTC"] = 0, ["GMT"] = 0, ["Z"] = 0,
        ["EST"] = -500, ["EDT"] = -400, ["CST"] = -600, ["CDT"] = -500,
        ["MST"] = -700, ["MDT"] = -600, ["PST"] = -800, ["PDT"] = -700,
    };

    public static DateTimeOffset? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        // Drop comments and the optional day name.
        var s = StripComments(value).Replace(",", " ", StringComparison.Ordinal);
        var parts = s.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries).ToList();
        if (parts.Count > 0 && parts[0].Length >= 3 && char.IsLetter(parts[0][0]) && !Months.ContainsKey(parts[0][..3]))
        {
            parts.RemoveAt(0);
        }

        ReadOtherForms(parts);
        if (parts.Count < 4)
        {
            return null;
        }

        // Accept "5 Nov 2026" and the non-standard "Nov 5 2026".
        int day, month;
        if (int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out day) && parts[1].Length >= 3 && Months.TryGetValue(parts[1][..3], out month))
        {
        }
        else if (parts[0].Length >= 3 && Months.TryGetValue(parts[0][..3], out month) && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out day))
        {
        }
        else
        {
            return null;
        }

        if (!int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var year))
        {
            return null;
        }

        if (parts[2].Length <= 2)
        {
            year += year < 50 ? 2000 : 1900; // RFC 5322 4.3
        }
        else if (parts[2].Length == 3)
        {
            year += 1900;
        }

        var time = parts[3].Split(':');
        if (time.Length < 2 || !int.TryParse(time[0], NumberStyles.None, CultureInfo.InvariantCulture, out var hour)
            || !int.TryParse(time[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minute))
        {
            return null;
        }

        var second = 0;
        if (time.Length > 2 && !int.TryParse(time[2].Split('.')[0], NumberStyles.None, CultureInfo.InvariantCulture, out second))
        {
            return null;
        }

        var offsetMinutes = 0;
        if (parts.Count > 4)
        {
            // Some programs write "+07:00", "+07" or "GMT+0700": read as no zone, the mail was hours off.
            var z = parts[4].StartsWith("GMT", StringComparison.OrdinalIgnoreCase) || parts[4].StartsWith("UTC", StringComparison.OrdinalIgnoreCase)
                ? parts[4][3..].Replace(":", "", StringComparison.Ordinal) : parts[4].Replace(":", "", StringComparison.Ordinal);
            z = z.Length == 3 && z[0] is '+' or '-' ? z + "00" : z;
            if (z.Length >= 5 && z[0] is '+' or '-' && int.TryParse(z.AsSpan(1, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var hhmm))
            {
                offsetMinutes = ((hhmm / 100 * 60) + (hhmm % 100)) * (z[0] == '-' ? -1 : 1);
            }
            else if (Zones.TryGetValue(parts[4], out var named))
            {
                offsetMinutes = (named / 100 * 60) + (named % 100);
            }
        }

        if (year is < 1 or > 9999 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month)
            || hour > 23 || minute > 59 || second > 60 || Math.Abs(offsetMinutes) > 14 * 60)
        {
            return null;
        }

        // The UTC instant must be representable too (0001-01-01 00:00 +1400 is before DateTime.MinValue in UTC).
        var local = new DateTime(year, month, day, hour, minute, Math.Min(second, 59), DateTimeKind.Unspecified);
        var offset = TimeSpan.FromMinutes(offsetMinutes);
        if (local.Ticks - offset.Ticks < DateTime.MinValue.Ticks || local.Ticks - offset.Ticks > DateTime.MaxValue.Ticks)
        {
            return null;
        }

        return new DateTimeOffset(local, offset);
    }

    /// <summary>RFC 5322 date-time for generated headers, e.g. "Mon, 23 Nov 2026 13:05:00 +0700".</summary>
    public static string Format(DateTimeOffset t) =>
        t.ToString("ddd, d MMM yyyy HH:mm:ss ", CultureInfo.InvariantCulture) +
        (t.Offset < TimeSpan.Zero ? "-" : "+") + t.Offset.Duration().ToString("hhmm", CultureInfo.InvariantCulture);

    /// <summary>
    /// Puts what programs outside mail write (ISO 8601 "2026-11-05T10:00:00+07:00", "5-Nov-2026 10:00", the C library's
    /// "Nov 5 10:00:00 2026") in the order day, month, year, time, zone.
    /// </summary>
    private static void ReadOtherForms(List<string> parts)
    {
        if (parts.Count == 0)
        {
            return;
        }

        var date = parts[0].Split('-');
        if (date.Length >= 3 && date[0].Length == 4 && date[1].Length == 2 && parts[0].Length >= 10
            && int.TryParse(date[1], NumberStyles.None, CultureInfo.InvariantCulture, out var month) && month is >= 1 and <= 12)
        {
            var rest = parts[0][10..];
            var day = parts[0][8..10];
            parts.RemoveAt(0);
            if (rest.Length > 0 && rest[0] is 'T' or 't')
            {
                parts.Insert(0, rest[1..]);
            }

            if (parts.Count > 0 && parts[0].IndexOfAny(['+', '-', 'Z', 'z']) is > 0 and var zone)
            {
                parts.Insert(1, parts[0][zone..]);
                parts[0] = parts[0][..zone];
            }

            parts.InsertRange(0, [day, CultureInfo.InvariantCulture.DateTimeFormat.AbbreviatedMonthNames[month - 1], date[0]]);
        }
        else if (date.Length == 3 && date[1].Length >= 3 && Months.ContainsKey(date[1][..3]))
        {
            parts.RemoveAt(0);
            parts.InsertRange(0, date);
        }
        else if (parts.Count >= 4 && parts[2].Contains(':', StringComparison.Ordinal))
        {
            // The year is last ("10:00:00 2026", "10:00:00 EST 2026") or before the zone ("10:00:00 2026 +0700").
            var year = parts.FindIndex(3, p => p.Length == 4 && p.All(char.IsAsciiDigit));
            if (year > 0)
            {
                var y = parts[year];
                parts.RemoveAt(year);
                parts.Insert(2, y);
            }
        }
    }

    private static string StripComments(string s)
    {
        var sb = new StringBuilder(s.Length);
        var depth = 0;
        foreach (var c in s)
        {
            if (c == '(')
            {
                depth++;
            }
            else if (c == ')' && depth > 0)
            {
                depth--;
            }
            else if (depth == 0)
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }
}

/// <summary>Message-ID, In-Reply-To, References (RFC 5322 3.6.4): the ids without angle brackets.</summary>
public static class MessageIds
{
    public static IReadOnlyList<string> ParseList(string? value)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(value))
        {
            return result;
        }

        var i = 0;
        while (i < value.Length)
        {
            var lt = value.IndexOf('<', i);
            if (lt < 0)
            {
                break;
            }

            var gt = value.IndexOf('>', lt + 1);
            if (gt < 0)
            {
                break;
            }

            var id = value[(lt + 1)..gt].Trim();
            if (id.Length > 0 && !id.Contains(' ', StringComparison.Ordinal))
            {
                result.Add(id);
            }

            i = gt + 1;
        }

        if (result.Count == 0)
        {
            // Bracket-less ids seen from broken software: take whitespace-separated tokens containing '@'.
            result.AddRange(value.Split([' ', '\t', '\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries).Where(t => t.Contains('@', StringComparison.Ordinal)));
        }

        return result;
    }

    public static string? ParseSingle(string? value) => ParseList(value).FirstOrDefault();
}
