using System.Globalization;
using System.Text;

namespace BlueMail.Application.Features.Contacts;

public sealed record LabeledValue(string Value, string? Label);

/// <summary>A contact as exchanged in files (vCard, CSV).</summary>
public sealed record ContactCard
{
    public string DisplayName { get; init; } = "";
    public IReadOnlyList<LabeledValue> Emails { get; init; } = [];
    public IReadOnlyList<LabeledValue> Phones { get; init; } = [];
    public string? Org { get; init; }
    public string? Title { get; init; }
    public string? Notes { get; init; }
    public byte[]? Photo { get; init; }
    public string? PhotoType { get; init; }
    public string? Department { get; init; }
    public string? Website { get; init; }
    public IReadOnlyList<LabeledValue> Addresses { get; init; } = [];
    public string? Birthday { get; init; }
    public string? Nickname { get; init; }
    public string? Manager { get; init; }
    public string? Anniversary { get; init; }

    /// <summary>Group names (vCard CATEGORIES, RFC 6350 6.7.1): import puts the contact in groups of these names, export writes its groups.</summary>
    public IReadOnlyList<string> Categories { get; init; } = [];

    /// <summary>Google's "starred" label: a favourite. Export writes it back the same way.</summary>
    public bool Favorite { get; init; }
}

/// <summary>Contact birthdays: "YYYY-MM-DD" or "--MM-DD" (year unknown), as vCard writes them.</summary>
public static class Birthdays
{
    /// <summary>The stored form of a birthday written as vCard or a form does ("19850412", "1985-04-12", "--0412", "--04-12"); null when not a real date.</summary>
    public static string? Normalize(string? value)
    {
        var v = value?.Trim();
        if (string.IsNullOrEmpty(v))
        {
            return null;
        }

        var time = v.IndexOf('T', StringComparison.Ordinal);
        if (time is 8 or 10)
        {
            v = v[..time]; // a date-time ("19850412T000000", "1985-04-12T00:00:00Z"): the date part
        }

        var noYear = v.StartsWith("--", StringComparison.Ordinal);
        var digits = new string(v.Where(char.IsAsciiDigit).ToArray());
        if (noYear && digits.Length == 4 && int.TryParse(digits[..2], out var m1) && int.TryParse(digits[2..], out var d1) && Valid(2000, m1, d1))
        {
            return $"--{m1:00}-{d1:00}";
        }

        if (!noYear && digits.Length == 8 && int.TryParse(digits[..4], out var y) && int.TryParse(digits[4..6], out var m) && int.TryParse(digits[6..], out var d)
            && y is >= 1800 and <= 2200 && Valid(y, m, d))
        {
            return $"{y:0000}-{m:00}-{d:00}";
        }

        return null;
    }

    private static bool Valid(int year, int month, int day) => month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month);

    /// <summary>Month and day of a stored birthday.</summary>
    public static (int Month, int Day)? MonthDay(string? stored)
    {
        // "YYYY-MM-DD" or "--MM-DD": month and day are the last five characters.
        if (stored is not { Length: 7 or 10 } s)
        {
            return null;
        }

        var md = s[^5..];
        return int.TryParse(md.AsSpan(0, 2), out var m) && int.TryParse(md.AsSpan(3, 2), out var d) ? (m, d) : null;
    }

    /// <summary>The birthday in <paramref name="year"/> (29 February falls on the 28th in other years).</summary>
    public static DateOnly? In(string? stored, int year) =>
        MonthDay(stored) is { } md ? new DateOnly(year, md.Month, Math.Min(md.Day, DateTime.DaysInMonth(year, md.Month))) : null;
}

/// <summary>
/// vCard 4.0 (RFC 6350) writer and a tolerant reader that also takes 3.0 and 2.1 (Outlook, older phones):
/// line unfolding, escapes, TYPE/PREF parameters, QUOTED-PRINTABLE and CHARSET of 2.1, base64 or data: photos.
/// </summary>
public static class VCard
{
    public const int MaxPhotoBytes = 1024 * 1024;

    public static IReadOnlyList<ContactCard> Read(string text)
    {
        var cards = new List<ContactCard>();
        List<(string Name, Dictionary<string, string> Params, string Value)>? props = null;
        // A file does not pass the JSON reader that drops U+0000, which PostgreSQL cannot store: the import failed (BUG-486).
        foreach (var line in Unfold(text.Replace("\0", "", StringComparison.Ordinal)))
        {
            if (line.Length == 0)
            {
                continue;
            }

            var colon = IndexOfUnquoted(line, ':');
            if (colon < 0)
            {
                continue;
            }

            var head = line[..colon].Split(';');
            var name = head[0];
            var dot = name.LastIndexOf('.');
            name = (dot >= 0 ? name[(dot + 1)..] : name).ToUpperInvariant(); // drop "item1." groups
            var ps = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in head.Skip(1))
            {
                var eq = p.IndexOf('=', StringComparison.Ordinal);
                var (k, v) = eq < 0 ? ("TYPE", p) : (p[..eq], p[(eq + 1)..].Trim('"'));
                ps[k] = ps.TryGetValue(k, out var prev) ? prev + "," + v : v;
            }

            var value = line[(colon + 1)..];
            if (name == "BEGIN" && value.Equals("VCARD", StringComparison.OrdinalIgnoreCase))
            {
                props = [];
            }
            else if (name == "END" && value.Equals("VCARD", StringComparison.OrdinalIgnoreCase) && props is not null)
            {
                cards.Add(Build(props));
                props = null;
            }
            else
            {
                props?.Add((name, ps, Decode(value, ps)));
            }
        }

        return cards;
    }

    private static string Decode(string value, Dictionary<string, string> ps)
    {
        if (ps.TryGetValue("ENCODING", out var enc) && enc.Equals("QUOTED-PRINTABLE", StringComparison.OrdinalIgnoreCase))
        {
            var bytes = new List<byte>();
            for (var i = 0; i < value.Length; i++)
            {
                if (value[i] == '=' && i + 2 < value.Length && Uri.IsHexDigit(value[i + 1]) && Uri.IsHexDigit(value[i + 2]))
                {
                    bytes.Add(byte.Parse(value.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                    i += 2;
                }
                else
                {
                    bytes.Add((byte)value[i]);
                }
            }

            Encoding e;
            try
            {
                e = ps.TryGetValue("CHARSET", out var cs) ? Encoding.GetEncoding(cs) : Encoding.UTF8;
            }
            catch (Exception x) when (x is ArgumentException or NotSupportedException)
            {
                e = Encoding.UTF8; // unknown, or refused by .NET (UTF-7): read as UTF-8 rather than fail the whole file
            }

            return e.GetString(bytes.ToArray()).Replace("\0", "", StringComparison.Ordinal);
        }

        return value;
    }

    private static ContactCard Build(List<(string Name, Dictionary<string, string> Params, string Value)> props)
    {
        string? Text(string n) => props.FirstOrDefault(p => p.Name == n) is { Value: { } v } ? Unescape(v) : null;
        static string? Label(Dictionary<string, string> ps) =>
            ps.TryGetValue("TYPE", out var t)
                ? t.Split(',').Select(x => x.Trim().ToLowerInvariant()).FirstOrDefault(x => x is not ("pref" or "internet" or "voice" or "x400" or ""))
                : null;

        var fn = Text("FN");
        if (string.IsNullOrWhiteSpace(fn) && Text("N") is { } n)
        {
            // N: family;given;additional;prefix;suffix
            var parts = SplitUnescaped(n, ';');
            fn = string.Join(' ', new[] { parts.ElementAtOrDefault(3), parts.ElementAtOrDefault(1), parts.ElementAtOrDefault(2), parts.ElementAtOrDefault(0) }
                .Where(x => !string.IsNullOrWhiteSpace(x)));
        }

        var emails = props.Where(p => p.Name == "EMAIL").Select(p => new LabeledValue(Unescape(p.Value).Trim(), Label(p.Params)))
            .Where(e => e.Value.Contains('@', StringComparison.Ordinal)).ToList();
        var phones = props.Where(p => p.Name == "TEL")
            .Select(p => new LabeledValue(Unescape(p.Value).Replace("tel:", "", StringComparison.OrdinalIgnoreCase).Trim(), Label(p.Params)))
            .Where(t => t.Value.Length > 0).ToList();
        byte[]? photo = null;
        string? photoType = null;
        if (props.FirstOrDefault(p => p.Name == "PHOTO") is { Value: { } pv } photoProp)
        {
            try
            {
                if (pv.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && pv.Contains(";base64,", StringComparison.OrdinalIgnoreCase))
                {
                    photoType = pv[5..pv.IndexOf(';', StringComparison.Ordinal)].ToLowerInvariant();
                    photo = Convert.FromBase64String(pv[(pv.IndexOf(',', StringComparison.Ordinal) + 1)..]);
                }
                else if (photoProp.Params.TryGetValue("ENCODING", out var e) && e is "b" or "B" or "BASE64" or "base64")
                {
                    photo = Convert.FromBase64String(pv);
                    photoType = photoProp.Params.TryGetValue("TYPE", out var t) && t.Equals("PNG", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg";
                }
            }
            catch (FormatException)
            {
                photo = null;
            }

            if (photo is { Length: > MaxPhotoBytes } || photoType is not ("image/jpeg" or "image/png"))
            {
                (photo, photoType) = (null, null);
            }
        }

        // ORG: organisation;unit - split before unescaping, so "\;" inside a name stays part of it.
        var orgParts = props.FirstOrDefault(p => p.Name == "ORG") is { Value: { } o } ? SplitUnescaped(o, ';') : [];
        var org = orgParts.ElementAtOrDefault(0);
        var department = orgParts.ElementAtOrDefault(1);
        // ADR: post office box;extended;street;locality;region;postal code;country - shown as one line per address.
        var addresses = props.Where(p => p.Name == "ADR")
            .Select(p => new LabeledValue(string.Join(", ", SplitUnescaped(p.Value.Replace("\\n", ", ", StringComparison.OrdinalIgnoreCase), ';')
                    .Select(x => x.Trim(' ', ',')).Where(x => x.Length > 0)), Label(p.Params)))
            .Where(a => a.Value.Length > 0).ToList();
        return new ContactCard
        {
            DisplayName = (fn ?? emails.FirstOrDefault()?.Value ?? "").Trim(),
            Emails = emails,
            Phones = phones,
            Org = string.IsNullOrWhiteSpace(org) ? null : org,
            Department = string.IsNullOrWhiteSpace(department) ? null : department,
            Title = Text("TITLE"),
            Notes = Text("NOTE"),
            Photo = photo,
            PhotoType = photoType,
            Website = Text("URL"),
            Addresses = addresses,
            Birthday = Birthdays.Normalize(Text("BDAY")),
            Nickname = Text("NICKNAME"),
            Manager = Text("X-MS-MANAGER") ?? Text("X-MANAGER"),
            Anniversary = Birthdays.Normalize(Text("ANNIVERSARY") ?? Text("X-ANNIVERSARY")),
            Categories = Categories(props.Where(p => p.Name == "CATEGORIES").SelectMany(p => SplitUnescaped(p.Value, ','))),
            Favorite = IsStarred(props.Where(p => p.Name == "CATEGORIES").SelectMany(p => SplitUnescaped(p.Value, ','))),
        };
    }

    /// <summary>Group names a card may bring: trimmed, at most 200 characters, 20 per card; Google's "myContacts"/"starred" are not groups.</summary>
    public static IReadOnlyList<string> Categories(IEnumerable<string> names) =>
        names.Select(x => x.Replace('\n', ' ').Trim()).Where(x => x.Length is > 0 and <= 200 && !x.Equals("myContacts", StringComparison.OrdinalIgnoreCase)
                                                && !x.Equals("starred", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.Ordinal).Take(20).ToList();

    public static bool IsStarred(IEnumerable<string> names) => names.Any(x => x.Trim().TrimStart('*').Trim().Equals("starred", StringComparison.OrdinalIgnoreCase));

    /// <summary>The group names written out, with Google's "starred" for a favourite.</summary>
    public static IEnumerable<string> Written(ContactCard c) => c.Favorite ? c.Categories.Append("starred") : c.Categories;

    /// <summary>
    /// Writes cards one at a time, each read only when it is written: a card holds its photo (up to <see cref="MaxPhotoBytes"/>),
    /// and every card in one string ran the API out of memory for a few hundred contacts with photos (BUG-298).
    /// </summary>
    public static async Task WriteAsync(TextWriter output, IAsyncEnumerable<ContactCard> cards, CancellationToken ct)
    {
        await foreach (var c in cards.WithCancellation(ct))
        {
            await output.WriteAsync(Write([c]).AsMemory(), ct);
        }

        await output.FlushAsync(ct);
    }

    public static string Write(IEnumerable<ContactCard> cards)
    {
        var sb = new StringBuilder();
        foreach (var c in cards)
        {
            Line(sb, "BEGIN:VCARD");
            Line(sb, "VERSION:4.0");
            Line(sb, "FN:" + Escape(c.DisplayName));
            Line(sb, "N:" + Escape(c.DisplayName) + ";;;;");
            foreach (var e in c.Emails)
            {
                Line(sb, "EMAIL" + (e.Label is null ? "" : ";TYPE=" + Param(e.Label)) + ":" + Escape(e.Value));
            }

            foreach (var t in c.Phones)
            {
                Line(sb, "TEL;VALUE=uri" + (t.Label is null ? "" : ";TYPE=" + Param(t.Label)) + ":tel:" + Escape(t.Value.Replace(" ", "", StringComparison.Ordinal)));
            }

            if (c.Org is not null || c.Department is not null)
            {
                Line(sb, "ORG:" + Escape(c.Org ?? "") + (c.Department is null ? "" : ";" + Escape(c.Department)));
            }

            foreach (var a in c.Addresses)
            {
                // The whole address as the street component: no guessing which part is the city.
                Line(sb, "ADR" + (a.Label is null ? "" : ";TYPE=" + Param(a.Label)) + ":;;" + Escape(a.Value) + ";;;;");
            }

            if (c.Website is not null)
            {
                Line(sb, "URL:" + Escape(c.Website));
            }

            if (c.Birthday is not null)
            {
                // vCard 4.0 basic format: 19850412, or --0412 without a year (RFC 6350 4.3.1).
                var noYear = c.Birthday.StartsWith("--", StringComparison.Ordinal);
                Line(sb, "BDAY:" + (noYear ? "--" : "") + c.Birthday.Replace("-", "", StringComparison.Ordinal));
            }

            if (c.Anniversary is not null)
            {
                var noYear = c.Anniversary.StartsWith("--", StringComparison.Ordinal);
                Line(sb, "ANNIVERSARY:" + (noYear ? "--" : "") + c.Anniversary.Replace("-", "", StringComparison.Ordinal));
            }

            if (c.Nickname is not null)
            {
                Line(sb, "NICKNAME:" + Escape(c.Nickname));
            }

            if (c.Manager is not null)
            {
                // Outlook's own property for the manager's name (vCard has no standard one).
                Line(sb, "X-MS-MANAGER:" + Escape(c.Manager));
            }

            if (c.Title is not null)
            {
                Line(sb, "TITLE:" + Escape(c.Title));
            }

            if (c.Notes is not null)
            {
                Line(sb, "NOTE:" + Escape(c.Notes));
            }

            if (Written(c).Any())
            {
                Line(sb, "CATEGORIES:" + string.Join(',', Written(c).Select(Escape)));
            }

            if (c.Photo is not null && c.PhotoType is not null)
            {
                Line(sb, "PHOTO:data:" + c.PhotoType + ";base64," + Convert.ToBase64String(c.Photo));
            }

            Line(sb, "END:VCARD");
        }

        return sb.ToString();
    }

    private static string Param(string v) => new(v.Where(ch => char.IsLetterOrDigit(ch) || ch is '-').ToArray());

    /// <summary>Content lines folded at 75 octets without splitting a UTF-8 sequence (RFC 6350 3.2).</summary>
    private static void Line(StringBuilder sb, string line)
    {
        var bytes = 0;
        var first = true;
        Span<char> chars = stackalloc char[2];
        foreach (var rune in line.EnumerateRunes())
        {
            var n = rune.Utf8SequenceLength;
            if (bytes + n > (first ? 75 : 74))
            {
                sb.Append("\r\n ");
                bytes = 0;
                first = false;
            }

            sb.Append(chars[..rune.EncodeToUtf16(chars)]); // not a string per character: a photo line has a million (BUG-298)
            bytes += n;
        }

        sb.Append("\r\n");
    }

    public static string Escape(string s) => s.Replace("\\", "\\\\", StringComparison.Ordinal).Replace(",", "\\,", StringComparison.Ordinal)
        .Replace(";", "\\;", StringComparison.Ordinal).Replace("\r\n", "\\n", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal)
        .Replace("\r", "\\n", StringComparison.Ordinal); // a lone CR ends a line for some readers (BUG-173)

    public static string Unescape(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                var c = s[++i];
                sb.Append(c is 'n' or 'N' ? '\n' : c);
            }
            else
            {
                sb.Append(s[i]);
            }
        }

        return sb.ToString();
    }

    private static List<string> SplitUnescaped(string s, char sep)
    {
        var parts = new List<string>();
        var sb = new StringBuilder();
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                sb.Append(s[++i]);
            }
            else if (s[i] == sep)
            {
                parts.Add(sb.ToString());
                sb.Clear();
            }
            else
            {
                sb.Append(s[i]);
            }
        }

        parts.Add(sb.ToString());
        return parts;
    }

    private static int IndexOfUnquoted(string s, char c)
    {
        var quoted = false;
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '"')
            {
                quoted = !quoted;
            }
            else if (s[i] == c && !quoted)
            {
                return i;
            }
        }

        return -1;
    }

    private static IEnumerable<string> Unfold(string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var current = new StringBuilder();
        var qpSoftBreak = false;
        foreach (var raw in lines)
        {
            if (qpSoftBreak)
            {
                // vCard 2.1 quoted-printable continues with "=" at the end of a line
                current.Length--;
                current.Append(raw);
                qpSoftBreak = raw.EndsWith('=');
                continue;
            }

            if ((raw.StartsWith(' ') || raw.StartsWith('\t')) && current.Length > 0)
            {
                current.Append(raw, 1, raw.Length - 1);
                continue;
            }

            if (current.Length > 0)
            {
                yield return current.ToString();
            }

            current.Clear().Append(raw);
            qpSoftBreak = raw.EndsWith('=') && raw.Contains("QUOTED-PRINTABLE", StringComparison.OrdinalIgnoreCase);
        }

        if (current.Length > 0)
        {
            yield return current.ToString();
        }
    }
}

/// <summary>CSV (RFC 4180) in the layouts of Google Contacts and Outlook; export uses the Google layout.</summary>
public static class ContactCsv
{
    public static IReadOnlyList<IReadOnlyList<string>> Parse(string text)
    {
        text = text.Replace("\0", "", StringComparison.Ordinal); // as in a vCard file (BUG-486)
        var rows = new List<IReadOnlyList<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        var (separator, start) = Separator(text);
        for (var i = start; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        quoted = false;
                    }
                }
                else
                {
                    field.Append(c);
                }
            }
            else if (c == '"' && field.Length == 0)
            {
                quoted = true;
            }
            else if (c == separator)
            {
                row.Add(field.ToString());
                field.Clear();
            }
            else if (c is '\r' or '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                row.Add(field.ToString());
                field.Clear();
                if (row.Any(f => f.Length > 0))
                {
                    rows.Add(row);
                }

                row = [];
            }
            else
            {
                field.Append(c);
            }
        }

        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString());
            if (row.Any(f => f.Length > 0))
            {
                rows.Add(row);
            }
        }

        return rows;
    }

    /// <summary>
    /// What parts the columns, and where the text begins: Excel writes the list separator of Windows, ";" in Vietnam and most of Europe
    /// (their decimal comma), and tabs in "Unicode text"; with "," alone such a file had one column and no contacts (BUG-754). The first
    /// line tells, or Excel's own <c>sep=;</c> before it.
    /// </summary>
    private static (char Separator, int Start) Separator(string text)
    {
        var begin = 0;
        while (begin < text.Length && text[begin] is '\r' or '\n')
        {
            begin++;
        }

        if (text.Length > begin + 4 && text.AsSpan(begin).StartsWith("sep=", StringComparison.OrdinalIgnoreCase)
            && (text.Length == begin + 5 || text[begin + 5] is '\r' or '\n'))
        {
            return (text[begin + 4], begin + 5);
        }

        var (commas, semicolons, tabs, quoted) = (0, 0, 0, false);
        for (var i = begin; i < text.Length && (quoted || text[i] is not ('\r' or '\n')); i++)
        {
            switch (text[i])
            {
                case '"': quoted = !quoted; break;
                case ',' when !quoted: commas++; break;
                case ';' when !quoted: semicolons++; break;
                case '\t' when !quoted: tabs++; break;
            }
        }

        return (semicolons > commas && semicolons >= tabs ? ';' : tabs > commas ? '\t' : ',', begin);
    }

    public static IReadOnlyList<ContactCard> Read(string text)
    {
        var rows = Parse(text.TrimStart('﻿'));
        if (rows.Count < 2)
        {
            return [];
        }

        // Where each column is, once: looked for in the whole first line per cell, a file of many columns and rows took hours (BUG-436).
        var header = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < rows[0].Count; i++)
        {
            header.TryAdd(rows[0][i].Trim(), i);
        }

        string? Col(IReadOnlyList<string> r, params string[] names)
        {
            foreach (var n in names)
            {
                if (header.TryGetValue(n, out var i) && i < r.Count && !string.IsNullOrWhiteSpace(r[i]))
                {
                    return r[i].Trim();
                }
            }

            return null;
        }

        // The kind is "Type" in Google's older files, "Label" in the newer.
        IEnumerable<LabeledValue> Numbered(IReadOnlyList<string> r, string what, int n, string part) =>
            (Col(r, $"{what} {n} - {part}") ?? "").Split(Several, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(v => new LabeledValue(v, Col(r, $"{what} {n} - Type", $"{what} {n} - Label")?.Trim('*', ' ').ToLowerInvariant() is { Length: > 0 } t ? t : null));

        var cards = new List<ContactCard>();
        foreach (var r in rows.Skip(1))
        {
            var emails = new List<LabeledValue>();
            var phones = new List<LabeledValue>();
            var addresses = new List<LabeledValue>();
            for (var n = 1; n <= Columns; n++)
            {
                // Google: "E-mail 1 - Value" may hold several addresses separated by " ::: "
                emails.AddRange(Numbered(r, "E-mail", n, "Value"));
                phones.AddRange(Numbered(r, "Phone", n, "Value"));
                addresses.AddRange(Numbered(r, "Address", n, "Formatted"));
            }

            // Outlook
            foreach (var (name, label) in new[] { ("E-mail Address", (string?)null), ("E-mail 2 Address", null), ("E-mail 3 Address", null), ("Email", null), ("E-mail", null), ("Email Address", null) })
            {
                if (Col(r, name) is { } v)
                {
                    emails.Add(new LabeledValue(v, label));
                }
            }

            foreach (var (name, label) in new[] { ("Mobile Phone", "mobile"), ("Business Phone", "work"), ("Business Phone 2", "work"), ("Home Phone", "home"),
                ("Home Phone 2", "home"), ("Company Main Phone", "work"), ("Car Phone", null), ("Other Phone", null), ("Primary Phone", (string?)null), ("Phone", null), ("Phone Number", null) })
            {
                if (Col(r, name) is { } v)
                {
                    phones.Add(new LabeledValue(v, label));
                }
            }

            // Outlook writes an address in parts (BUG-704); older files had it whole.
            foreach (var (name, label) in new[] { ("Business", (string?)"work"), ("Home", "home"), ("Other", null) })
            {
                var parts = AddressParts.Select(p => Col(r, name + " " + p)).OfType<string>().ToList();
                if (Col(r, name + " Address") is { } whole)
                {
                    addresses.Add(new LabeledValue(whole, label));
                }
                else if (parts.Count > 0)
                {
                    addresses.Add(new LabeledValue(string.Join(", ", parts), label));
                }
            }

            var org = Col(r, "Organization 1 - Name", "Organization Name", "Company");
            var name0 = Col(r, "Name", "Display Name") ?? string.Join(' ', new[] { Col(r, "First Name", "Given Name"), Col(r, "Middle Name", "Additional Name"),
                Col(r, "Last Name", "Family Name") }.Where(x => x is not null));
            emails = emails.Where(e => e.Value.Contains('@', StringComparison.Ordinal)).DistinctBy(e => e.Value.ToLowerInvariant()).ToList();
            phones = phones.DistinctBy(p => p.Value).ToList();
            if (string.IsNullOrWhiteSpace(name0) && emails.Count == 0 && phones.Count == 0 && org is null)
            {
                continue;
            }

            cards.Add(new ContactCard
            {
                // A company, or a number alone, is a contact too (BUG-702).
                DisplayName = !string.IsNullOrWhiteSpace(name0) ? name0 : emails.FirstOrDefault()?.Value ?? org ?? phones[0].Value,
                Emails = emails,
                Phones = phones,
                Org = org,
                Title = Col(r, "Organization 1 - Title", "Organization Title", "Job Title"),
                Department = Col(r, "Organization 1 - Department", "Department"),
                Notes = Col(r, "Notes"),
                Website = Col(r, "Website 1 - Value", "Web Page"),
                Birthday = Birthdays.Normalize(Col(r, "Birthday")),
                Nickname = Col(r, "Nickname"),
                Manager = Col(r, "Manager's Name"),
                Anniversary = Birthdays.Normalize(Col(r, "Anniversary")),
                Addresses = addresses,
                // Groups: Google "Labels" / "Group Membership" ("* myContacts ::: Friends"), Outlook "Categories" ("Friends;Work").
                Categories = VCard.Categories((Col(r, "Labels", "Group Membership") ?? "").Split(":::").Select(x => x.Trim().TrimStart('*'))
                    .Concat((Col(r, "Categories") ?? "").Split(';'))),
                Favorite = VCard.IsStarred((Col(r, "Labels", "Group Membership") ?? "").Split(":::")),
            });
        }

        return cards;
    }

    /// <summary>Numbered columns ("Phone 1 - Value"…) read and written; the last one written holds what is left, as Google does (BUG-703).</summary>
    private const int Columns = 5;

    private const string Several = ":::";

    /// <summary>Outlook's columns of one address ("Business Street"…), in the order they are read out.</summary>
    private static readonly string[] AddressParts = ["Street", "Street 2", "Street 3", "City", "State", "Postal Code", "Country/Region", "Country"];

    private static IEnumerable<string> NumberedHeader(string what, string part) => Enumerable.Range(1, Columns).SelectMany(n => new[] { $"{what} {n} - Type", $"{what} {n} - {part}" });

    private static readonly string Header = string.Join(',', (string[])["Name", .. NumberedHeader("E-mail", "Value"), .. NumberedHeader("Phone", "Value"), "Organization Name",
        "Organization Title", "Notes", "Organization 1 - Department", "Website 1 - Value", "Birthday", .. NumberedHeader("Address", "Formatted"), "Nickname", "Manager's Name",
        "Anniversary", "Labels"]) + "\r\n";

    private static IEnumerable<string?> NumberedCells(IReadOnlyList<LabeledValue> values) => Enumerable.Range(0, Columns).SelectMany(i => new[]
    {
        values.ElementAtOrDefault(i)?.Label,
        i < Columns - 1 ? values.ElementAtOrDefault(i)?.Value : string.Join(" " + Several + " ", values.Skip(i).Select(v => v.Value)),
    });

    public static string Write(IEnumerable<ContactCard> cards)
    {
        var sb = new StringBuilder(Header);
        foreach (var c in cards)
        {
            sb.Append(Row(c));
        }

        return sb.ToString();
    }

    /// <summary>The file written card by card: a person's 50 000 contacts were one string, its bytes and a copy of them (BUG-395).</summary>
    public static async Task WriteAsync(TextWriter output, IAsyncEnumerable<ContactCard> cards, CancellationToken ct)
    {
        await output.WriteAsync(Header.AsMemory(), ct);
        await foreach (var c in cards.WithCancellation(ct))
        {
            await output.WriteAsync(Row(c).AsMemory(), ct);
        }

        await output.FlushAsync(ct);
    }

    private static string Row(ContactCard c)
    {
        {
            string?[] cells = [c.DisplayName, .. NumberedCells(c.Emails), .. NumberedCells(c.Phones), c.Org, c.Title, c.Notes, c.Department, c.Website, c.Birthday,
                .. NumberedCells(c.Addresses), c.Nickname, c.Manager, c.Anniversary, VCard.Written(c).Any() ? string.Join(" ::: ", VCard.Written(c)) : null];
            return string.Join(',', cells.Select(Quote)) + "\r\n";
        }
    }

    /// <summary>Quotes as RFC 4180; a leading = + - @ tab CR is prefixed so spreadsheets do not run it as a formula (OWASP).</summary>
    private static string Quote(string? v)
    {
        if (string.IsNullOrEmpty(v))
        {
            return "";
        }

        // "+84 (24) 3825-1234" stays a phone number; "=HYPERLINK(…)", "+cmd" or "+1+cmd|…" does not stay a formula: after a
        // leading + or - only what a phone number holds passes (BUG-207).
        if (v[0] is '=' or '@' or '\t' or '\r' || (v[0] is '+' or '-' && !v.Split(" " + Several + " ").All(PhoneLike)))
        {
            v = "'" + v;
        }

        return v.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? "\"" + v.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : v;
    }

    private static readonly System.Buffers.SearchValues<char> PhoneChars = System.Buffers.SearchValues.Create("0123456789 ().-/");

    private static bool PhoneLike(string v) =>
        v.Length > 1 && v.AsSpan(1).IndexOfAnyExcept(PhoneChars) < 0 && v.AsSpan(1).IndexOfAnyInRange('0', '9') >= 0;
}
