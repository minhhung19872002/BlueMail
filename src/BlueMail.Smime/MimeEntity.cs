using System.Text;

namespace BlueMail.Smime;

/// <summary>
/// The few raw-MIME operations S/MIME needs, on bytes (a signature covers bytes, not a parsed tree): split an entity into its
/// header and body, read one header with its parameters (RFC 2045 5.1, RFC 2231 continuations are not needed for the S/MIME
/// parameters), split a multipart body at its boundary keeping each part's bytes exactly (RFC 2046 5.1.1: the CRLF before a
/// delimiter belongs to the delimiter), and decode the transfer encodings a CMS part arrives in.
/// </summary>
public static class MimeEntity
{
    private static readonly byte[] CrLfCrLf = "\r\n\r\n"u8.ToArray();
    private static readonly byte[] LfLf = "\n\n"u8.ToArray();

    /// <summary>Header block (without the blank line) and body of an entity.</summary>
    public static (ReadOnlyMemory<byte> Header, ReadOnlyMemory<byte> Body) Split(ReadOnlyMemory<byte> entity)
    {
        var span = entity.Span;
        if (span.Length >= 2 && span[0] == '\r' && span[1] == '\n')
        {
            return (ReadOnlyMemory<byte>.Empty, entity[2..]); // no header fields at all
        }

        var crlf = span.IndexOf(CrLfCrLf);
        var lf = span.IndexOf(LfLf);
        if (crlf >= 0 && (lf < 0 || crlf <= lf))
        {
            return (entity[..crlf], entity[(crlf + 4)..]);
        }

        return lf >= 0 ? (entity[..lf], entity[(lf + 2)..]) : (entity, ReadOnlyMemory<byte>.Empty);
    }

    /// <summary>The unfolded value of a header field, or null.</summary>
    public static string? Header(ReadOnlyMemory<byte> header, string name)
    {
        var text = Encoding.Latin1.GetString(header.Span).Replace("\r\n", "\n", StringComparison.Ordinal);
        string? found = null;
        foreach (var line in Unfold(text))
        {
            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon > 0 && line.AsSpan(0, colon).Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                found ??= line[(colon + 1)..].Trim();
            }
        }

        return found;
    }

    private static IEnumerable<string> Unfold(string text)
    {
        var current = new StringBuilder();
        foreach (var line in text.Split('\n'))
        {
            if (line.Length > 0 && (line[0] == ' ' || line[0] == '\t'))
            {
                current.Append(' ').Append(line.TrimStart());
                continue;
            }

            if (current.Length > 0)
            {
                yield return current.ToString();
            }

            current.Clear().Append(line);
        }

        if (current.Length > 0)
        {
            yield return current.ToString();
        }
    }

    /// <summary>A content type value as (lower-case type/subtype, parameters with lower-case names).</summary>
    public static (string MediaType, Dictionary<string, string> Parameters) ContentType(string? value)
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(value))
        {
            return ("text/plain", parameters);
        }

        var parts = SplitParameters(value);
        var media = parts[0].Trim().ToLowerInvariant();
        foreach (var p in parts.Skip(1))
        {
            var eq = p.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0)
            {
                continue;
            }

            var key = p[..eq].Trim().ToLowerInvariant();
            var v = p[(eq + 1)..].Trim();
            if (v.Length >= 2 && v[0] == '"' && v[^1] == '"')
            {
                v = v[1..^1].Replace("\\\"", "\"", StringComparison.Ordinal).Replace("\\\\", "\\", StringComparison.Ordinal);
            }

            parameters.TryAdd(key, v);
        }

        return (media, parameters);
    }

    private static List<string> SplitParameters(string value)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == '"' && (i == 0 || value[i - 1] != '\\'))
            {
                quoted = !quoted;
            }

            if (c == ';' && !quoted)
            {
                result.Add(current.ToString());
                current.Clear();
                continue;
            }

            current.Append(c);
        }

        result.Add(current.ToString());
        return result;
    }

    /// <summary>
    /// The body parts of a multipart body, each exactly as transmitted (header and body, without the CRLF that precedes the
    /// next delimiter). Null when the boundary is never found.
    /// </summary>
    public static List<ReadOnlyMemory<byte>>? Parts(ReadOnlyMemory<byte> body, string boundary)
    {
        var delimiter = Encoding.ASCII.GetBytes("--" + boundary);
        var span = body.Span;
        var starts = new List<(int LineStart, int AfterLine, bool Close)>();
        var pos = 0;
        while (pos <= span.Length)
        {
            var end = span[pos..].IndexOf((byte)'\n');
            var lineEnd = end < 0 ? span.Length : pos + end;
            var line = span[pos..lineEnd];
            if (line.Length > 0 && line[^1] == '\r')
            {
                line = line[..^1];
            }

            if (line.StartsWith(delimiter))
            {
                var rest = line[delimiter.Length..];
                var close = rest.StartsWith("--"u8);
                if (close)
                {
                    rest = rest[2..];
                }

                if (rest.TrimEnd(" \t"u8).IsEmpty)
                {
                    starts.Add((pos, end < 0 ? span.Length : lineEnd + 1, close));
                    if (close)
                    {
                        break;
                    }
                }
            }

            if (end < 0)
            {
                break;
            }

            pos = lineEnd + 1;
        }

        if (starts.Count < 2)
        {
            return null;
        }

        var parts = new List<ReadOnlyMemory<byte>>();
        for (var i = 0; i + 1 < starts.Count; i++)
        {
            var from = starts[i].AfterLine;
            var to = starts[i + 1].LineStart;
            // The line break before the next delimiter belongs to the delimiter (RFC 2046 5.1.1).
            if (to > from && span[to - 1] == '\n')
            {
                to--;
                if (to > from && span[to - 1] == '\r')
                {
                    to--;
                }
            }

            parts.Add(body[from..Math.Max(from, to)]);
        }

        return parts;
    }

    /// <summary>The decoded body of an entity (base64, quoted-printable or as is).</summary>
    public static byte[] DecodedBody(ReadOnlyMemory<byte> entity)
    {
        var (header, body) = Split(entity);
        var encoding = Header(header, "Content-Transfer-Encoding")?.Trim().ToLowerInvariant();
        return encoding switch
        {
            "base64" => FromBase64(body.Span),
            "quoted-printable" => FromQuotedPrintable(body.Span),
            _ => body.ToArray(),
        };
    }

    internal static byte[] FromBase64(ReadOnlySpan<byte> text)
    {
        var clean = new byte[text.Length];
        var n = 0;
        foreach (var b in text)
        {
            if (b is >= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z' or >= (byte)'0' and <= (byte)'9' or (byte)'+' or (byte)'/' or (byte)'=')
            {
                clean[n++] = b;
            }
        }

        // Drop anything after the first padding run and pad a truncated tail, as mail readers do.
        var s = Encoding.ASCII.GetString(clean, 0, n);
        var pad = s.IndexOf('=', StringComparison.Ordinal);
        if (pad >= 0)
        {
            s = s[..pad];
        }

        s = (s.Length % 4) switch { 2 => s + "==", 3 => s + "=", 1 => s[..^1], _ => s };
        return Convert.FromBase64String(s);
    }

    private static byte[] FromQuotedPrintable(ReadOnlySpan<byte> text)
    {
        var output = new List<byte>(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var b = text[i];
            if (b != '=')
            {
                output.Add(b);
                continue;
            }

            if (i + 1 < text.Length && text[i + 1] == '\n')
            {
                i++;
                continue;
            }

            if (i + 2 < text.Length && text[i + 1] == '\r' && text[i + 2] == '\n')
            {
                i += 2;
                continue;
            }

            if (i + 2 < text.Length && Uri.IsHexDigit((char)text[i + 1]) && Uri.IsHexDigit((char)text[i + 2]))
            {
                output.Add(Convert.ToByte(Encoding.ASCII.GetString(text.Slice(i + 1, 2)), 16));
                i += 2;
                continue;
            }

            output.Add(b);
        }

        return [.. output];
    }

    /// <summary>Bare LF and lone CR become CRLF: what is signed must be canonical (RFC 8551 3.1.1).</summary>
    public static byte[] Canonical(ReadOnlySpan<byte> entity)
    {
        var output = new List<byte>(entity.Length + entity.Length / 32);
        for (var i = 0; i < entity.Length; i++)
        {
            var b = entity[i];
            if (b == '\r')
            {
                output.Add((byte)'\r');
                output.Add((byte)'\n');
                if (i + 1 < entity.Length && entity[i + 1] == '\n')
                {
                    i++;
                }
            }
            else if (b == '\n')
            {
                output.Add((byte)'\r');
                output.Add((byte)'\n');
            }
            else
            {
                output.Add(b);
            }
        }

        return [.. output];
    }

    /// <summary>
    /// Protects a whole message (RFC 5322, CRLF lines): its Content-* header fields and body form the entity the transform
    /// signs or encrypts; the other header fields (From, To, Subject, MIME-Version, …) stay outside, in order (RFC 8551 3.1).
    /// </summary>
    public static byte[] Protect(ReadOnlySpan<byte> message, Func<byte[], byte[]> transform)
    {
        var (header, body) = Split(message.ToArray());
        var outer = new StringBuilder();
        var content = new StringBuilder();
        var text = Encoding.Latin1.GetString(header.Span).Replace("\r\n", "\n", StringComparison.Ordinal);
        StringBuilder? current = null;
        foreach (var line in text.Split('\n'))
        {
            if (line.Length > 0 && (line[0] == ' ' || line[0] == '\t') && current is not null)
            {
                current.Append(line).Append("\r\n"); // a folded continuation stays with its field
                continue;
            }

            if (line.Length == 0)
            {
                continue;
            }

            current = line.StartsWith("Content-", StringComparison.OrdinalIgnoreCase) ? content : outer;
            current.Append(line).Append("\r\n");
        }

        if (content.Length == 0)
        {
            content.Append("Content-Type: text/plain; charset=us-ascii\r\n");
        }

        var entity = (byte[])[.. Encoding.Latin1.GetBytes(content.Append("\r\n").ToString()), .. body.Span];
        return [.. Encoding.Latin1.GetBytes(outer.ToString()), .. transform(entity)];
    }

    /// <summary>Base64 in lines of 76 characters with CRLF (RFC 2045 6.8).</summary>
    public static string Base64Lines(ReadOnlySpan<byte> data)
    {
        var b64 = Convert.ToBase64String(data);
        var sb = new StringBuilder(b64.Length + b64.Length / 38 + 2);
        for (var i = 0; i < b64.Length; i += 76)
        {
            sb.Append(b64.AsSpan(i, Math.Min(76, b64.Length - i))).Append("\r\n");
        }

        return sb.ToString();
    }
}
