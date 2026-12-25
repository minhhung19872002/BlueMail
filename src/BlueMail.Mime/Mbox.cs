using System.Globalization;
using System.Text;

namespace BlueMail.Mime;

/// <summary>
/// mbox files (RFC 4155, "mboxrd" quoting): messages separated by a "From " line; body lines matching <c>^&gt;*From </c>
/// get one more '&gt;' when written and lose one when read. Files are LF-separated; messages inside BlueMail use CRLF.
/// Reading also accepts mboxo files (Gmail Takeout, Thunderbird) - the only difference is quoting depth - and mboxcl/mboxcl2
/// (a Content-Length header gives the body's size, as mutt and Solaris mail write them).
/// </summary>
public static class Mbox
{
    /// <summary>The "From " separator line: envelope sender (or MAILER-DAEMON) and the date in asctime format, UTC.</summary>
    public static string Separator(string? envelopeFrom, DateTimeOffset date)
    {
        var from = string.IsNullOrWhiteSpace(envelopeFrom) || envelopeFrom.Any(char.IsWhiteSpace) ? "MAILER-DAEMON" : envelopeFrom;
        return "From " + from + " " + date.UtcDateTime.ToString("ddd MMM d HH:mm:ss yyyy", CultureInfo.InvariantCulture).Replace("  ", " ", StringComparison.Ordinal);
    }

    /// <summary>Writes one message (CRLF or LF input) as an mboxrd entry, followed by an empty line. <paramref name="state"/>: header lines
    /// written before its own (Status, X-Status), CRLF ended.</summary>
    public static async Task WriteMessageAsync(Stream output, string? envelopeFrom, DateTimeOffset date, Stream message, CancellationToken ct, byte[]? state = null)
    {
        await output.WriteAsync(Encoding.ASCII.GetBytes(Separator(envelopeFrom, date) + "\n"), ct);
        if (state is not null)
        {
            await output.WriteAsync(Encoding.ASCII.GetBytes(Encoding.ASCII.GetString(state).Replace("\r\n", "\n", StringComparison.Ordinal)), ct);
        }

        await foreach (var line in Lines(message, long.MaxValue, ct))
        {
            if (IsQuotedFrom(line.Text.Span))
            {
                await output.WriteAsync(">"u8.ToArray(), ct);
            }

            await output.WriteAsync(line.Text, ct);
            await output.WriteAsync("\n"u8.ToArray(), ct);
        }

        // An empty line ends the entry (RFC 4155 appendix A); the reader drops it again.
        await output.WriteAsync("\n"u8.ToArray(), ct);
    }

    /// <summary>
    /// Reads the messages of an mbox file one by one, with their separator line. Each message is returned with CRLF
    /// line ends and quoting removed. A message larger than <paramref name="maxMessageBytes"/> is returned as too large
    /// (Content empty) so the caller can report it and go on. With <paramref name="newBody"/> each message is written to a
    /// stream it gives (a temporary file) and returned as <see cref="MboxEntry.Body"/>, which the caller disposes: a message is
    /// then never held in memory (BUG-281).
    /// </summary>
    public static IAsyncEnumerable<MboxEntry> ReadAsync(Stream input, long maxMessageBytes, CancellationToken ct = default) =>
        ReadAsync(input, maxMessageBytes, null, ct);

    /// <inheritdoc cref="ReadAsync(Stream, long, CancellationToken)"/>
    public static async IAsyncEnumerable<MboxEntry> ReadAsync(Stream input, long maxMessageBytes, Func<Stream>? newBody,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        string? separator = null;
        long offset = 0;
        long entryOffset = 0;
        Stream NewBody() => newBody?.Invoke() ?? new MemoryStream();
        var body = NewBody();
        Stream? handed = null;
        try
        {
            var tooLarge = false;
            var previousBlank = true;
            var pendingBlank = 0;
            var inHeaders = false;
            long? contentLength = null;
            var replay = new Queue<Line>(); // lines read ahead for a Content-Length that turned out wrong, read again normally
            await using var lines = Lines(input, maxMessageBytes, ct).GetAsyncEnumerator(ct);

            async ValueTask<Line?> NextAsync() => replay.Count > 0 ? replay.Dequeue() : await lines.MoveNextAsync() ? lines.Current : null;

            while (await NextAsync() is { } line)
            {
                var raw = line.Text;
                var lineOffset = offset;
                offset += line.TooLong ? line.FileLength : raw.Length + 1; // the import's idempotency key: kept as it always was (LF counted once)
                if (previousBlank && raw.Span.StartsWith("From "u8))
                {
                    if (separator is not null)
                    {
                        handed = body;
                        yield return Finish(separator, entryOffset, body, tooLarge, newBody is not null);
                        body = NewBody();
                    }

                    separator = Encoding.UTF8.GetString(raw.Span);
                    entryOffset = lineOffset;
                    tooLarge = false;
                    pendingBlank = 0;
                    previousBlank = false;
                    inHeaders = true;
                    contentLength = null;
                    continue;
                }

                previousBlank = raw.Length == 0 && !line.TooLong;
                if (separator is null)
                {
                    // Text before the first "From " line is not part of any message.
                    continue;
                }

                if (line.TooLong)
                {
                    // One line longer than a whole message may be (it was read into memory whatever its length).
                    if (!tooLarge)
                    {
                        tooLarge = true;
                        body.Dispose();
                        body = NewBody();
                    }

                    pendingBlank = 0;
                    continue;
                }

                if (inHeaders && raw.Length > 0 && ContentLength(raw.Span) is { } n)
                {
                    contentLength = n;
                }

                if (raw.Length == 0)
                {
                    // Blank lines are held back: the one before the next separator belongs to the file format, not the message.
                    pendingBlank++;
                    if (inHeaders)
                    {
                        inHeaders = false;
                        // The counted lines are held until they are known to fit: only for lengths that may be held (BUG-281); a
                        // longer body is read line by line like any other.
                        if (contentLength is { } length && length <= Math.Min(maxMessageBytes, MaxCountedBytes) && !tooLarge)
                        {
                            // mboxcl/mboxcl2: the body is exactly that many bytes, "From " lines in it included. Trusted only when it ends
                            // on a line followed by a blank line, a "From " line or the end of the file; otherwise read the lines again.
                            var counted = new List<Line>();
                            long taken = 0;
                            while (taken < length && await NextAsync() is { } b)
                            {
                                counted.Add(b);
                                taken += b.FileLength;
                            }

                            var after = await NextAsync();
                            var fits = taken == length && (after is null || after.Text.Length == 0 || after.Text.Span.StartsWith("From "u8))
                                       && counted.TrueForAll(c => !c.TooLong);
                            if (fits)
                            {
                                for (; pendingBlank > 0; pendingBlank--)
                                {
                                    body.Write("\r\n"u8);
                                }

                                foreach (var b in counted)
                                {
                                    body.Write(b.Text.Span);
                                    body.Write("\r\n"u8);
                                    offset += b.Text.Length + 1;
                                }

                                previousBlank = counted.Count == 0 || counted[^1].Text.Length == 0;
                                if (body.Length > maxMessageBytes)
                                {
                                    tooLarge = true;
                                    body.Dispose();
                                    body = NewBody();
                                }

                                if (after is not null)
                                {
                                    replay.Enqueue(after);
                                }

                                continue;
                            }

                            foreach (var b in counted)
                            {
                                replay.Enqueue(b);
                            }

                            if (after is not null)
                            {
                                replay.Enqueue(after);
                            }
                        }
                    }

                    continue;
                }

                if (tooLarge)
                {
                    continue;
                }

                for (; pendingBlank > 0; pendingBlank--)
                {
                    body.Write("\r\n"u8);
                }

                body.Write(IsQuotedFrom(raw.Span) && raw.Span[0] == '>' ? raw.Span[1..] : raw.Span);
                body.Write("\r\n"u8);
                if (body.Length > maxMessageBytes)
                {
                    tooLarge = true;
                    body.Dispose();
                    body = NewBody();
                }
            }

            if (separator is not null)
            {
                handed = body;
                yield return Finish(separator, entryOffset, body, tooLarge, newBody is not null);
            }
        }
        finally
        {
            if (!ReferenceEquals(body, handed))
            {
                body.Dispose(); // not given to the caller: the reading stopped before this message was complete
            }
        }
    }

    /// <summary>The longest mboxcl body (Content-Length) held while checking that the length is right.</summary>
    public const long MaxCountedBytes = 16L * 1024 * 1024;

    /// <summary>The value of a "Content-Length:" header line (mboxcl), or null.</summary>
    private static long? ContentLength(ReadOnlySpan<byte> line)
    {
        const string name = "Content-Length:";
        if (line.Length <= name.Length || !Encoding.ASCII.GetString(line[..name.Length]).Equals(name, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return long.TryParse(Encoding.ASCII.GetString(line[name.Length..]).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    private static MboxEntry Finish(string separator, long offset, Stream body, bool tooLarge, bool streamed)
    {
        if (!streamed)
        {
            var bytes = tooLarge ? [] : ((MemoryStream)body).ToArray();
            body.Dispose();
            return new MboxEntry(separator, offset, bytes, tooLarge);
        }

        if (tooLarge)
        {
            body.Dispose();
            return new MboxEntry(separator, offset, [], true);
        }

        body.Position = 0;
        return new MboxEntry(separator, offset, [], false) { Body = body };
    }

    /// <summary>"From " possibly preceded by '&gt;' characters (mboxrd).</summary>
    private static bool IsQuotedFrom(ReadOnlySpan<byte> line)
    {
        var i = 0;
        while (i < line.Length && line[i] == '>')
        {
            i++;
        }

        return line[i..].StartsWith("From "u8);
    }

    /// <summary>
    /// A line without its CR/LF, and how many bytes it took in the file (with them). A line longer than <c>maxLine</c> comes
    /// without its text (<see cref="TooLong"/>).
    /// </summary>
    private sealed record Line(ReadOnlyMemory<byte> Text, long FileLength, bool TooLong = false);

    /// <summary>Lines without their CR/LF; none is held longer than <paramref name="maxLine"/> bytes (BUG-281).</summary>
    private static async IAsyncEnumerable<Line> Lines(Stream input, long maxLine, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        var acc = new MemoryStream();
        long skipped = 0; // bytes of an over-long line, not kept
        int n;
        void Keep(int from, int count)
        {
            if (skipped == 0 && acc.Length + count <= maxLine)
            {
                acc.Write(buffer, from, count);
                return;
            }

            skipped += acc.Length + count;
            acc.SetLength(0);
        }

        while ((n = await input.ReadAsync(buffer, ct)) > 0)
        {
            var start = 0;
            for (var i = 0; i < n; i++)
            {
                if (buffer[i] != '\n')
                {
                    continue;
                }

                Keep(start, i - start);
                start = i + 1;
                if (skipped > 0)
                {
                    yield return new Line(ReadOnlyMemory<byte>.Empty, skipped + 1, TooLong: true);
                    skipped = 0;
                    continue;
                }

                var bytes = acc.ToArray();
                acc.SetLength(0);
                yield return bytes.Length > 0 && bytes[^1] == '\r' ? new Line(bytes.AsMemory(0, bytes.Length - 1), bytes.Length + 1) : new Line(bytes, bytes.Length + 1);
            }

            Keep(start, n - start);
        }

        if (skipped > 0)
        {
            yield return new Line(ReadOnlyMemory<byte>.Empty, skipped, TooLong: true);
        }
        else if (acc.Length > 0)
        {
            var bytes = acc.ToArray();
            yield return bytes.Length > 0 && bytes[^1] == '\r' ? new Line(bytes.AsMemory(0, bytes.Length - 1), bytes.Length) : new Line(bytes, bytes.Length);
        }
    }
}

/// <summary>One message of an mbox file: its separator line, byte offset in the file, content (CRLF).</summary>
public sealed record MboxEntry(string Separator, long Offset, byte[] Content, bool TooLarge)
{
    /// <summary>The content in the caller's stream (positioned at its start) when the reader was given one; Content is then empty.</summary>
    public Stream? Body { get; init; }

    /// <summary>The date of the separator line, if it parses (asctime, RFC 4155).</summary>
    public DateTimeOffset? SeparatorDate
    {
        get
        {
            var parts = Separator.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 7)
            {
                return null;
            }

            var text = string.Join(' ', parts[^5..]);
            return DateTime.TryParseExact(text, ["ddd MMM d HH:mm:ss yyyy", "ddd MMM dd HH:mm:ss yyyy"], CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) ? new DateTimeOffset(d, TimeSpan.Zero) : null;
        }
    }
}
