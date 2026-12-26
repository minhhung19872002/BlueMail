using System.Text;

namespace BlueMail.Mime;

/// <summary>
/// One node of the MIME tree. Bodies are not held in memory: the entity records byte offsets into the
/// original message (headers start, body start, body end), so a single part can be read later from a
/// file or from S3 with a range request.
/// </summary>
public sealed class MimeEntity
{
    public HeaderList Headers { get; } = [];
    public HeaderValueWithParameters ContentType { get; internal set; } = HeaderValueWithParameters.Parse("text/plain; charset=us-ascii");
    public HeaderValueWithParameters? ContentDisposition { get; internal set; }
    public string? TransferEncoding { get; internal set; }

    /// <summary>IMAP-style part path: "" for the message, "1", "1.2"... (RFC 3501 6.4.5).</summary>
    public string PartPath { get; internal set; } = "";

    public int Depth { get; internal set; }
    public long HeaderOffset { get; internal set; }
    public long BodyOffset { get; internal set; }
    public long BodyEndOffset { get; internal set; }
    public List<MimeEntity> Children { get; } = [];

    /// <summary>The charset used for raw 8-bit header bytes of this entity (its own declared charset).</summary>
    internal string? HeaderFallbackCharset { get; set; }

    public string MediaType => ContentType.Value;
    public bool IsMultipart => MediaType.StartsWith("multipart/", StringComparison.Ordinal) && Children.Count > 0;
    public bool IsMessage => MediaType is "message/rfc822" or "message/global" && Children.Count == 1;
    public bool IsLeaf => Children.Count == 0;
    public string? Charset => ContentType["charset"];
    public long BodyLength => BodyEndOffset - BodyOffset;

    /// <summary>File name: Content-Disposition filename (RFC 2183/2231), else Content-Type name.</summary>
    public string? FileName
    {
        get
        {
            var n = ContentDisposition?["filename"] ?? ContentType["name"];
            return string.IsNullOrWhiteSpace(n) ? null : MimeText.SanitizeFileName(n);
        }
    }

    public string? ContentId => MessageIds.ParseSingle(Headers.Text("Content-ID")) ?? Headers.Text("Content-ID")?.Trim('<', '>', ' ');

    public bool IsAttachment =>
        IsLeaf && (ContentDisposition?.Value == "attachment" || (FileName is not null && ContentDisposition?.Value != "inline" && !MediaType.StartsWith("text/", StringComparison.Ordinal)));

    public bool IsInline => ContentDisposition?.Value == "inline";

    /// <summary>A whole message carried as a file (forward as attachment, .eml), marked inline or not.</summary>
    public bool IsAttachedMessage => IsMessage;

    /// <summary>Like <see cref="Walk"/> but an attached message is one entity: its own body and files are not this message's.</summary>
    public IEnumerable<MimeEntity> WalkOwn() => WalkOwn(true);

    private IEnumerable<MimeEntity> WalkOwn(bool top)
    {
        yield return this;
        if (IsAttachedMessage && !top)
        {
            yield break;
        }

        foreach (var c in Children)
        {
            foreach (var d in c.WalkOwn(false))
            {
                yield return d;
            }
        }
    }

    public IEnumerable<MimeEntity> Walk()
    {
        yield return this;
        foreach (var c in Children)
        {
            foreach (var d in c.Walk())
            {
                yield return d;
            }
        }
    }

    /// <summary>The raw (still transfer-encoded) body bytes from a seekable source.</summary>
    public Stream OpenRawBody(Stream source) => new SliceStream(source, BodyOffset, BodyLength);

    /// <summary>The transfer-decoded body.</summary>
    public Stream OpenDecodedBody(Stream source) => TransferDecoding.Decode(OpenRawBody(source), TransferEncoding);

    public byte[] ReadDecodedBody(Stream source)
    {
        using var s = OpenDecodedBody(source);
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    /// <summary>
    /// Text of a text/* part: transfer-decoded, charset-decoded with controlled guessing, format=flowed
    /// (RFC 3676) reflowed, line endings normalised to LF.
    /// </summary>
    public string ReadText(Stream source) => ReadText(source, long.MaxValue);

    /// <summary>
    /// Like <see cref="ReadText(Stream)"/>, from at most <paramref name="maxBytes"/> of the decoded body: what only needs the
    /// beginning (search, spam checks, what is shown) does not hold a body of 40 MB a few times over.
    /// </summary>
    public string ReadText(Stream source, long maxBytes)
    {
        byte[] bytes;
        using (var s = OpenDecodedBody(source))
        using (var ms = new MemoryStream())
        {
            var buffer = new byte[81920];
            int n;
            while (ms.Length < maxBytes && (n = s.Read(buffer, 0, (int)Math.Min(buffer.Length, maxBytes - ms.Length))) > 0)
            {
                ms.Write(buffer, 0, n);
            }

            bytes = ms.ToArray();
        }

        // Text under a missing or wrong label is known as UTF-8 by being valid: a character cut at the limit made it all windows-1252.
        ReadOnlySpan<byte> whole = bytes;
        if (bytes.Length >= maxBytes && WithoutCutCharacter(bytes) is var kept && Charsets.IsValidUtf8(kept))
        {
            whole = kept;
        }

        var text = Charsets.Decode(whole, Charset);
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (string.Equals(ContentType["format"], "flowed", StringComparison.OrdinalIgnoreCase))
        {
            text = FormatFlowed.Decode(text, string.Equals(ContentType["delsp"], "yes", StringComparison.OrdinalIgnoreCase));
        }

        return text;
    }

    /// <summary>The bytes without the beginning of a UTF-8 character whose rest is missing at the end.</summary>
    private static ReadOnlySpan<byte> WithoutCutCharacter(ReadOnlySpan<byte> bytes)
    {
        for (var back = 1; back <= 3 && back <= bytes.Length; back++)
        {
            var b = bytes[^back];
            if (b >= 0xC0)
            {
                return back < (b >= 0xF0 ? 4 : b >= 0xE0 ? 3 : 2) ? bytes[..^back] : bytes;
            }

            if (b < 0x80)
            {
                break;
            }
        }

        return bytes;
    }
}

/// <summary>A parsed message: the root entity plus convenience accessors and the defects found.</summary>
public sealed class MimeMessage
{
    internal MimeMessage(MimeEntity root, List<MimeDefect> defects, long length)
    {
        Root = root;
        Defects = defects;
        Length = length;
    }

    public MimeEntity Root { get; }
    public IReadOnlyList<MimeDefect> Defects { get; }
    public long Length { get; }
    public HeaderList Headers => Root.Headers;

    private string? Fallback => Root.HeaderFallbackCharset;

    public string? Subject => Headers.Text("Subject", Fallback);
    public IReadOnlyList<MailboxAddress> From => AddressParser.Parse(Headers["From"]?.Value(Fallback));
    public IReadOnlyList<MailboxAddress> Sender => AddressParser.Parse(Headers["Sender"]?.Value(Fallback));

    /// <summary>
    /// The author when the header has exactly one From field holding exactly one well-formed address (RFC 5322 3.6); null otherwise.
    /// <see cref="From"/> reads the first field only, and some programs show a later one (BUG-179).
    /// </summary>
    public MailboxAddress? SingleFrom =>
        Headers.All("From").Take(2).Count() == 1 && From is [var only] && MailboxAddress.IsWellFormed(only.Address) ? only : null;
    public IReadOnlyList<MailboxAddress> ReplyTo => AddressParser.Parse(Headers["Reply-To"]?.Value(Fallback));
    public IReadOnlyList<MailboxAddress> To => Addresses("To");
    public IReadOnlyList<MailboxAddress> Cc => Addresses("Cc");
    public IReadOnlyList<MailboxAddress> Bcc => Addresses("Bcc");

    /// <summary>The group name when the first To (or Cc) item is a group (<see cref="AddressParser.FirstGroupName"/>).</summary>
    public string? FirstGroup(string field) => AddressParser.FirstGroupName(Headers[field]?.Value(Fallback));
    public DateTimeOffset? Date => DateParser.Parse(Headers["Date"]?.Value(Fallback));
    public string? MessageId => MessageIds.ParseSingle(Headers["Message-ID"]?.Value(Fallback));
    public string? InReplyTo => MessageIds.ParseList(Headers["In-Reply-To"]?.Value(Fallback)).LastOrDefault();
    public IReadOnlyList<string> References => MessageIds.ParseList(Headers["References"]?.Value(Fallback));

    /// <summary>Every To (or Cc...) field of the message, in order (duplicated fields happen).</summary>
    private IReadOnlyList<MailboxAddress> Addresses(string name) =>
        Headers.All(name).SelectMany(h => AddressParser.Parse(h.Value(Fallback))).ToList();

    public static MimeMessage Parse(Stream stream, MimeLimits? limits = null) => new MimeParser(stream, limits ?? MimeLimits.Default).Parse();

    public static MimeMessage Parse(byte[] data, MimeLimits? limits = null) => Parse(new MemoryStream(data, writable: false), limits);

    /// <summary>What is text and what is a file.</summary>
    public MessageLayout Layout => field ??= new MessageLayout(this);

    /// <summary>
    /// Whether the message carries a file the reader gets as a file (the organisation's rules "has an attachment"). One marked inline
    /// was not counted, so such a rule was passed by marking it so (BUG-669).
    /// </summary>
    public bool HasFiles(Stream source) => Layout.Files(source, 2L * 1024 * 1024).Any(f => !f.Embedded);

    /// <summary>Best body text: the text/plain parts, or text/html converted to text where there is none.</summary>
    public string BodyText(Stream source) => BodyText(source, long.MaxValue);

    /// <summary>The body as text, from at most <paramref name="maxBytes"/> of its decoded part.</summary>
    public string BodyText(Stream source, long maxBytes)
    {
        return Layout.BodyText(source, maxBytes);
    }
}

internal static class MimeText
{
    /// <summary>Removes path parts and control characters from attachment names (never trust a filename).</summary>
    public static string SanitizeFileName(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            if (!char.IsControl(c))
            {
                sb.Append(c);
            }
        }

        var s = sb.ToString().Trim();
        var slash = s.LastIndexOfAny(['/', '\\']);
        return slash >= 0 && slash < s.Length - 1 ? s[(slash + 1)..] : s;
    }
}

/// <summary>Read-only window [offset, offset+length) of a seekable stream.</summary>
internal sealed class SliceStream : Stream
{
    private readonly Stream _inner;
    private readonly long _start;
    private readonly long _length;
    private long _pos;

    public SliceStream(Stream inner, long start, long length)
    {
        _inner = inner;
        _start = start;
        _length = Math.Max(0, length);
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var remaining = _length - _pos;
        if (remaining <= 0)
        {
            return 0;
        }

        _inner.Position = _start + _pos;
        var n = _inner.Read(buffer[..(int)Math.Min(buffer.Length, remaining)]);
        _pos += n;
        return n;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _length;
    public override long Position { get => _pos; set => _pos = Math.Clamp(value, 0, _length); }
    public override void Flush() { }

    public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
    {
        SeekOrigin.Begin => offset,
        SeekOrigin.Current => _pos + offset,
        _ => _length + offset,
    };

    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    // The slice does not own the source stream.
    protected override void Dispose(bool disposing) => base.Dispose(disposing);
}
