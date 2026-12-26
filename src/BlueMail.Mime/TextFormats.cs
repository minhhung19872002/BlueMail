using System.Net;
using System.Text;

namespace BlueMail.Mime;

/// <summary>RFC 3676 format=flowed: joins soft-broken lines (ending in a space), keeps quote depth, handles space-stuffing.</summary>
public static class FormatFlowed
{
    /// <summary>Longest line written (RFC 3676 4.2: SHOULD be no more than 78 characters, 72 recommended).</summary>
    private const int Width = 72;

    /// <summary>
    /// Writes LF-separated <paramref name="text"/> as format=flowed (delsp=no, RFC 3676 4.2): lines longer than 78 characters
    /// are broken after a space (a soft break: the line ends in the space), quoted lines keep their depth on every piece,
    /// lines starting with a space or "From " are space-stuffed (4.4) and spaces before a hard break are removed. Decoding
    /// gives the text back (less those trailing spaces). Null when no line is longer than 78 characters: the text then
    /// goes as it is, without the parameter.
    /// </summary>
    public static string? Encode(string text)
    {
        var lines = text.Split('\n');
        if (lines.All(l => l.Length <= 78))
        {
            return null;
        }

        var sb = new StringBuilder(text.Length + text.Length / Width * 4);
        for (var n = 0; n < lines.Length; n++)
        {
            var raw = lines[n];
            var depth = 0;
            while (depth < raw.Length && raw[depth] == '>')
            {
                depth++;
            }

            var content = raw[depth..];
            if (depth > 0 && content.StartsWith(' '))
            {
                content = content[1..]; // "> text": the space belongs to the quote marks
            }

            if (content != "-- ")
            {
                content = content.TrimEnd(' ');
            }

            var prefix = new string('>', depth);
            var room = Math.Max(Width - depth - 1, 20);
            var start = 0;
            do
            {
                var end = content.Length;
                if (content.Length - start > room)
                {
                    // Break after the last space that fits, else after the first space past the room (a long word stays whole).
                    var at = content.LastIndexOf(' ', start + room - 1, room);
                    at = at > start ? at : content.IndexOf(' ', start + room);
                    end = at < 0 ? content.Length : at + 1;
                }

                var piece = content[start..end];
                sb.Append(prefix);
                if ((depth > 0 && piece.Length > 0) || piece.StartsWith(' ') || piece.StartsWith("From ", StringComparison.Ordinal))
                {
                    sb.Append(' '); // stuffing (4.4); after quote marks it keeps them apart from the text
                }

                sb.Append(piece);
                start = end;
                if (start < content.Length)
                {
                    sb.Append('\n');
                }
            }
            while (start < content.Length);

            if (n < lines.Length - 1)
            {
                sb.Append('\n');
            }
        }

        return sb.ToString();
    }

    public static string Decode(string text, bool delSp)
    {
        var lines = text.Split('\n');
        var sb = new StringBuilder(text.Length);
        var paragraph = new StringBuilder();
        var currentDepth = -1;

        void EndParagraph()
        {
            if (currentDepth < 0)
            {
                return;
            }

            sb.Append(new string('>', currentDepth));
            if (currentDepth > 0 && paragraph.Length > 0)
            {
                sb.Append(' ');
            }

            sb.Append(paragraph).Append('\n');
            paragraph.Clear();
            currentDepth = -1;
        }

        foreach (var raw in lines)
        {
            var depth = 0;
            while (depth < raw.Length && raw[depth] == '>')
            {
                depth++;
            }

            var line = raw[depth..];
            if (line.StartsWith(' '))
            {
                line = line[1..]; // space-stuffing (4.4)
            }

            var isSignature = line == "-- ";
            var flowed = !isSignature && line.EndsWith(' ');
            if (currentDepth >= 0 && (isSignature || depth != currentDepth))
            {
                EndParagraph(); // quote depth changed, or the signature begins: the paragraph ends (4.5, 4.3)
            }

            currentDepth = depth;
            paragraph.Append(flowed && delSp ? line[..^1] : line);
            if (!flowed)
            {
                EndParagraph();
            }
        }

        EndParagraph();
        var result = sb.ToString();
        return text.EndsWith('\n') ? result : result.TrimEnd('\n');
    }
}

/// <summary>
/// Plain text from HTML for snippets, the search index and the text/plain alternative when composing.
/// A small tag stripper, not a renderer: drops script/style/title, turns block elements into line breaks,
/// decodes entities, collapses whitespace. Safe HTML for display uses HtmlSanitizer, not this.
/// </summary>
public static class HtmlToText
{
    private static readonly HashSet<string> Block = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "br", "tr", "li", "h1", "h2", "h3", "h4", "h5", "h6", "blockquote", "table", "ul", "ol", "hr", "pre", "section", "article", "header", "footer",
    };

    /// <summary>Elements whose content is not text of the page; tags inside are not read, their end tag alone ends them.</summary>
    private static readonly HashSet<string> Skip = new(StringComparer.OrdinalIgnoreCase) { "script", "style", "title", "noscript", "template" };

    public static string Convert(string html, int maxChars = 1_000_000)
    {
        var sb = new StringBuilder(Math.Min(html.Length, maxChars));
        var i = 0;
        var quotes = new Quotes();
        while (i < html.Length && sb.Length < maxChars)
        {
            var c = html[i];
            if (c != '<' || i + 1 >= html.Length || !(char.IsAsciiLetter(html[i + 1]) || html[i + 1] is '/' or '!' or '?'))
            {
                sb.Append(c); // "<" before anything else is a sign of the text ("I <3 you", "5 < 6"), as browsers read it
                i++;
                continue;
            }

            if (html.AsSpan(i).StartsWith("<!--"))
            {
                var endComment = html.IndexOf("-->", i + 2, StringComparison.Ordinal);
                i = endComment < 0 ? html.Length : endComment + 3;
                continue;
            }

            var end = TagEnd(html, i + 1, ref quotes);
            if (end < 0)
            {
                break;
            }

            var tag = html.AsSpan(i + 1, end - i - 1).Trim();
            var closing = tag.StartsWith('/');
            var letters = tag.TrimStart('/');
            var length = 0;
            while (length < letters.Length && char.IsAsciiLetterOrDigit(letters[length]))
            {
                length++;
            }

            var name = letters[..length].ToString();
            i = end + 1;
            if (!closing && Skip.Contains(name) && !tag.EndsWith('/'))
            {
                i = EndOfSkipped(html, i, name);
            }
            else if (Block.Contains(name))
            {
                sb.Append('\n');
            }
            else if (string.Equals(name, "td", StringComparison.OrdinalIgnoreCase) || string.Equals(name, "th", StringComparison.OrdinalIgnoreCase))
            {
                sb.Append(' ');
            }
        }

        var decoded = WebUtility.HtmlDecode(sb.ToString());
        return Collapse(decoded);
    }

    /// <summary>Quote marks known not to come any more: looked for once, not again for every tag of a stranger's page.</summary>
    private struct Quotes
    {
        public bool NoDouble, NoSingle;
    }

    /// <summary>The "&gt;" that ends a tag: not one inside a quoted value (title="1 &gt; 0"), unless that value never ends. -1 when there is none.</summary>
    private static int TagEnd(string html, int from, ref Quotes quotes)
    {
        var value = false; // right after "="
        for (var i = from; i < html.Length; i++)
        {
            var c = html[i];
            if (c == '>')
            {
                return i;
            }

            if (value && c is '"' or '\'' && !(c == '"' ? quotes.NoDouble : quotes.NoSingle))
            {
                var close = html.IndexOf(c, i + 1);
                if (close >= 0)
                {
                    i = close;
                }
                else if (c == '"')
                {
                    quotes.NoDouble = true;
                }
                else
                {
                    quotes.NoSingle = true;
                }

                value = false;
                continue;
            }

            value = c == '=' || (value && char.IsWhiteSpace(c));
        }

        return -1;
    }

    /// <summary>The place after the end tag of a skipped element, or the end of the page.</summary>
    private static int EndOfSkipped(string html, int from, string name)
    {
        var tag = "</" + name;
        for (var at = html.IndexOf(tag, from, StringComparison.OrdinalIgnoreCase); at >= 0; at = html.IndexOf(tag, at + 2, StringComparison.OrdinalIgnoreCase))
        {
            var after = at + tag.Length;
            if (after < html.Length && !char.IsAsciiLetterOrDigit(html[after]))
            {
                var end = html.IndexOf('>', after);
                return end < 0 ? html.Length : end + 1;
            }
        }

        return html.Length;
    }

    private static string Collapse(string s)
    {
        var sb = new StringBuilder(s.Length);
        var lastSpace = false;
        var newlines = 0;
        foreach (var raw in s)
        {
            var c = raw == ' ' ? ' ' : raw;
            if (c == '\n')
            {
                if (newlines < 2 && sb.Length > 0)
                {
                    while (sb.Length > 0 && sb[^1] == ' ')
                    {
                        sb.Length--;
                    }

                    sb.Append('\n');
                }

                newlines++;
                lastSpace = true;
                continue;
            }

            if (char.IsWhiteSpace(c))
            {
                if (!lastSpace)
                {
                    sb.Append(' ');
                }

                lastSpace = true;
                continue;
            }

            sb.Append(c);
            lastSpace = false;
            newlines = 0;
        }

        return sb.ToString().Trim();
    }
}

/// <summary>Just enough of iCalendar (RFC 5545) to show an invitation card (RFC 6047 iMIP).</summary>
public sealed record CalendarInvite(string? Method, string? Uid, string? Summary, string? Location,
    DateTimeOffset? Start, DateTimeOffset? End, string? Organizer, IReadOnlyList<string> Attendees, int Sequence)
{
    public static CalendarInvite? Parse(string ics)
    {
        var lines = Unfold(ics);
        string? method = null, uid = null, summary = null, location = null, organizer = null;
        DateTimeOffset? start = null, end = null;
        var attendees = new List<string>();
        var sequence = 0;
        var inEvent = false;
        foreach (var line in lines)
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                continue;
            }

            var nameAndParams = line[..colon];
            var value = line[(colon + 1)..];
            var name = nameAndParams.Split(';')[0].ToUpperInvariant();
            if (name == "BEGIN" && value.Equals("VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                inEvent = true;
                continue;
            }

            if (name == "END" && value.Equals("VEVENT", StringComparison.OrdinalIgnoreCase))
            {
                break; // first event only
            }

            if (name == "METHOD")
            {
                method = value.Trim().ToUpperInvariant();
            }

            if (!inEvent)
            {
                continue;
            }

            switch (name)
            {
                case "UID": uid = value; break;
                case "SUMMARY": summary = Unescape(value); break;
                case "LOCATION": location = Unescape(value); break;
                case "DTSTART": start = ParseDate(value, nameAndParams); break;
                case "DTEND": end = ParseDate(value, nameAndParams); break;
                case "ORGANIZER": organizer = Mailto(value); break;
                case "ATTENDEE": attendees.Add(Mailto(value)); break;
                case "SEQUENCE": _ = int.TryParse(value, out sequence); break;
            }
        }

        return uid is null && summary is null ? null : new CalendarInvite(method, uid, summary, location, start, end, organizer, attendees, sequence);
    }

    private static string Mailto(string v) => v.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase) ? v[7..] : v;

    private static string Unescape(string v) =>
        v.Replace("\\n", "\n", StringComparison.OrdinalIgnoreCase).Replace("\\,", ",", StringComparison.Ordinal)
         .Replace("\\;", ";", StringComparison.Ordinal).Replace("\\\\", "\\", StringComparison.Ordinal);

    private static DateTimeOffset? ParseDate(string v, string nameAndParams)
    {
        var formats = new[] { "yyyyMMdd'T'HHmmss'Z'", "yyyyMMdd'T'HHmmss", "yyyyMMdd" };
        var utc = v.EndsWith('Z');
        if (!DateTime.TryParseExact(v, formats, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var dt) || dt.Year is < 1600 or >= 3000)
        {
            return null; // such a time cannot be moved between zones
        }

        if (utc)
        {
            return new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc));
        }

        var tzid = nameAndParams.Split(';').FirstOrDefault(p => p.StartsWith("TZID=", StringComparison.OrdinalIgnoreCase))?[5..].Trim('"');
        if (tzid is not null && TimeZoneInfo.TryFindSystemTimeZoneById(tzid, out var tz))
        {
            return new DateTimeOffset(dt, tz.GetUtcOffset(dt));
        }

        return new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)); // floating time: shown as written
    }

    private static List<string> Unfold(string ics)
    {
        var result = new List<string>();
        System.Text.StringBuilder? line = null; // one line is built once: adding to a string per folded line took minutes (BUG-482)
        foreach (var raw in ics.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (raw.Length > 0 && raw[0] is ' ' or '\t' && line is not null)
            {
                line.Append(raw, 1, raw.Length - 1);
                continue;
            }

            if (line is not null)
            {
                result.Add(line.ToString());
            }

            line = new System.Text.StringBuilder(raw);
        }

        if (line is not null)
        {
            result.Add(line.ToString());
        }

        return result;
    }
}

/// <summary>A per-recipient block of message/delivery-status (RFC 3464 2.3).</summary>
public sealed record DeliveryStatusRecipient(string? FinalRecipient, string? Action, string? Status, string? DiagnosticCode, string? RemoteMta);

public static class DeliveryStatus
{
    /// <summary>Parses the body of a message/delivery-status part.</summary>
    public static IReadOnlyList<DeliveryStatusRecipient> Parse(string body)
    {
        var blocks = body.Replace("\r\n", "\n", StringComparison.Ordinal).Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        var result = new List<DeliveryStatusRecipient>();
        foreach (var block in blocks.Skip(1)) // first block is per-message
        {
            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string? last = null;
            foreach (var line in block.Split('\n'))
            {
                if (line.Length > 0 && line[0] is ' ' or '\t' && last is not null)
                {
                    fields[last] += " " + line.Trim();
                    continue;
                }

                var colon = line.IndexOf(':', StringComparison.Ordinal);
                if (colon > 0)
                {
                    last = line[..colon].Trim();
                    fields[last] = line[(colon + 1)..].Trim();
                }
            }

            string? Get(string k) => fields.TryGetValue(k, out var v) ? v : null;
            static string? AfterType(string? v) => v is null ? null : v.Contains(';', StringComparison.Ordinal) ? v[(v.IndexOf(';', StringComparison.Ordinal) + 1)..].Trim() : v;
            if (fields.Count > 0)
            {
                result.Add(new DeliveryStatusRecipient(AfterType(Get("Final-Recipient")), Get("Action")?.ToLowerInvariant(), Get("Status"),
                    AfterType(Get("Diagnostic-Code")), AfterType(Get("Remote-MTA"))));
            }
        }

        return result;
    }
}
