using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace BlueMail.Protocols.Imap;

/// <summary>Message flags (RFC 3501 2.3.2).</summary>
public static class ImapFlags
{
    public const int MaxKeywordLength = 64;

    /// <summary>Keywords one message may carry.</summary>
    public const int MaxKeywordsPerMessage = 50;

    /// <summary>
    /// A keyword is an atom (flag-keyword, RFC 3501 9): ASCII without "(){ %*\"]", controls or spaces. Keywords are written back
    /// unquoted in FLAGS and FETCH responses, so anything else could add lines or break other clients' parsing (BUG-181).
    /// </summary>
    public static bool IsKeyword(string flag) =>
        flag.Length is > 0 and <= MaxKeywordLength && flag[0] != '\\' && flag.All(c => c is > ' ' and < (char)127 && "(){%*\"\\]".IndexOf(c) < 0);
}

/// <summary>
/// sequence-set (RFC 3501 9): "1:4,7,9:*". '*' is the largest number in use; ranges may be written backwards ("5:2").
/// Also the RFC 5182 "$" (last search result) is not supported (SEARCHRES is not advertised).
/// </summary>
public sealed class ImapSequenceSet
{
    private readonly List<(long From, long To)> _ranges;

    private ImapSequenceSet(List<(long, long)> ranges) => _ranges = ranges;

    /// <summary>A set of exactly these numbers (the saved search result "$", RFC 5182).</summary>
    public static ImapSequenceSet Of(IEnumerable<long> numbers) => new([.. numbers.Distinct().Order().Select(n => (n, n))]);

    /// <summary>Ranges with '*' stored as long.MaxValue.</summary>
    public IReadOnlyList<(long From, long To)> Ranges => _ranges;

    public static bool TryParse(string text, out ImapSequenceSet set)
    {
        set = new ImapSequenceSet([]);
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        foreach (var part in text.Split(','))
        {
            var bits = part.Split(':');
            if (bits.Length is < 1 or > 2 || !Num(bits[0], out var a))
            {
                return false;
            }

            var b = a;
            if (bits.Length == 2 && !Num(bits[1], out b))
            {
                return false;
            }

            set._ranges.Add(a <= b ? (a, b) : (b, a));
        }

        return true;

        static bool Num(string s, out long v)
        {
            if (s == "*")
            {
                v = long.MaxValue;
                return true;
            }

            return long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out v) && v is > 0 and <= uint.MaxValue;
        }
    }

    /// <summary>Whether <paramref name="n"/> is in the set, '*' meaning <paramref name="max"/>.</summary>
    public bool Contains(long n, long max)
    {
        foreach (var (from, to) in _ranges)
        {
            var f = from == long.MaxValue ? max : from;
            var t = to == long.MaxValue ? max : to;
            if (f > t)
            {
                (f, t) = (t, f);
            }

            if (n >= f && n <= t)
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// Writes server responses: atoms, quoted strings or literals chosen by content, NIL, lists; COMPRESS=DEFLATE (RFC 4978)
/// by swapping the stream. Buffered: call <see cref="FlushAsync"/> after each response batch.
/// </summary>
public sealed class ImapResponseWriter(Stream stream) : IDisposable
{
    private readonly MemoryStream _buffer = new();
    private Stream _stream = stream;
    private DeflateStream? _deflate;

    public Stream BaseStream => _stream;

    public ImapResponseWriter Raw(string text)
    {
        var b = Encoding.UTF8.GetBytes(text);
        _buffer.Write(b);
        return this;
    }

    public ImapResponseWriter Bytes(ReadOnlySpan<byte> bytes)
    {
        _buffer.Write(bytes);
        return this;
    }

    public ImapResponseWriter Line(string text) => Raw(text).Raw("\r\n");

    /// <summary>A string: quoted when printable ASCII without quotes problems, otherwise a literal.</summary>
    public ImapResponseWriter Str(string? value)
    {
        if (value is null)
        {
            return Raw("NIL");
        }

        if (ImapArgs.TryQuote(value) is { } q && value.Length < 1024)
        {
            return Raw(q);
        }

        var bytes = Encoding.UTF8.GetBytes(value);
        return Raw("{" + bytes.Length.ToString(CultureInfo.InvariantCulture) + "}\r\n").Bytes(bytes);
    }

    public ImapResponseWriter Literal(ReadOnlySpan<byte> bytes) =>
        Raw("{" + bytes.Length.ToString(CultureInfo.InvariantCulture) + "}\r\n").Bytes(bytes);

    /// <summary>literal8 "~{n}" (RFC 3516): binary data that may hold NUL.</summary>
    public ImapResponseWriter Literal8(ReadOnlySpan<byte> bytes) =>
        Raw("~{" + bytes.Length.ToString(CultureInfo.InvariantCulture) + "}\r\n").Bytes(bytes);

    public int Pending => (int)_buffer.Length;

    /// <summary>
    /// How long the peer may take to accept the next 64 KB (infinite by default). A client that stops reading in the middle
    /// of a large response would otherwise keep its session, and what the session holds, for ever (BUG-278): the flush then
    /// fails with an <see cref="IOException"/>, like a lost connection.
    /// </summary>
    public TimeSpan WriteTimeout { get; set; } = Timeout.InfiniteTimeSpan;

    private const int WriteChunk = 64 * 1024;

    public async Task FlushAsync(CancellationToken ct)
    {
        if (_buffer.Length == 0)
        {
            return;
        }

        var target = (Stream?)_deflate ?? _stream;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var data = _buffer.GetBuffer();
            var length = (int)_buffer.Length;
            for (var at = 0; at < length; at += WriteChunk)
            {
                limit.CancelAfter(WriteTimeout); // restarts for every piece: progress, not the whole response, is timed
                await target.WriteAsync(data.AsMemory(at, Math.Min(WriteChunk, length - at)), limit.Token);
            }

            limit.CancelAfter(WriteTimeout);
            await target.FlushAsync(limit.Token); // DeflateStream.Flush is a sync flush: the client can decode everything sent
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new IOException("The client did not accept data for " + WriteTimeout, e);
        }

        _buffer.SetLength(0);
    }

    /// <summary>After "OK DEFLATE active": everything written from now on is compressed (RFC 4978).</summary>
    public void StartDeflate() => _deflate = new DeflateStream(_stream, CompressionLevel.Fastest, leaveOpen: true);

    public bool Compressed => _deflate is not null;

    public void ReplaceStream(Stream s) => _stream = s;

    public void Dispose()
    {
        _deflate?.Dispose();
        _buffer.Dispose();
    }
}
