using System.Text;
using BlueMail.Imap;
using FluentAssertions;

namespace BlueMail.UnitTests.Imap;

/// <summary>FETCH BINARY[section] (RFC 3516): part bodies with the Content-Transfer-Encoding undone.</summary>
public class ImapBinaryTests
{
    private static readonly byte[] Message = Encoding.ASCII.GetBytes(string.Join("\r\n",
        "From: a@x.test",
        "Subject: parts",
        "MIME-Version: 1.0",
        "Content-Type: multipart/mixed; boundary=b",
        "",
        "--b",
        "Content-Type: text/plain",
        "",
        "hello world",
        "--b",
        "Content-Type: application/octet-stream",
        "Content-Transfer-Encoding: base64",
        "",
        "AGFiYwBkZWY=", // NUL a b c NUL d e f
        "--b",
        "Content-Type: text/plain",
        "Content-Transfer-Encoding: quoted-printable",
        "",
        "caf=C3=A9 =3D soft=",
        "break",
        "--b",
        "Content-Type: text/plain",
        "Content-Transfer-Encoding: x-uuencode",
        "",
        "begin 644 x",
        "--b--",
        ""));

    [Theory]
    [InlineData("2", "(\"APPLICATION\" \"OCTET-STREAM\" NIL NIL NIL \"BASE64\" 12 NIL NIL NIL NIL)")]
    [InlineData("1", "(\"TEXT\" \"PLAIN\" NIL NIL NIL \"7BIT\" 11 0 NIL NIL NIL NIL)")]
    [InlineData("9", null)]
    [InlineData("1.TEXT", null)]
    public async Task Bodypartstructure_describes_one_part(string section, string? expected)
    {
        // URLFETCH BODYPARTSTRUCTURE (RFC 5524).
        using var ms = new MemoryStream();
        var w = new BlueMail.Protocols.Imap.ImapResponseWriter(ms);
        var found = new ImapMessageFormat(Message).PartStructure(w, section);
        await w.FlushAsync(CancellationToken.None);
        found.Should().Be(expected is not null);
        if (expected is not null)
        {
            Encoding.ASCII.GetString(ms.ToArray()).Should().Be(expected);
        }
    }

    private static byte[]? Binary(string section, out bool unknown) => new ImapMessageFormat(Message).Binary(section, out unknown);

    [Fact]
    public void Plain_parts_come_as_they_are_and_encoded_parts_decoded()
    {
        Encoding.ASCII.GetString(Binary("1", out _)!).Should().Be("hello world");
        Binary("2", out _).Should().Equal([0, (byte)'a', (byte)'b', (byte)'c', 0, (byte)'d', (byte)'e', (byte)'f']);
        Encoding.UTF8.GetString(Binary("3", out _)!).Should().Be("café = softbreak");
    }

    [Fact]
    public void Appended_parts_with_nul_are_stored_as_base64_and_binary_gives_them_back()
    {
        byte[] data = [(byte)' ', (byte)'-', 0xFF, 0, (byte)'\r', (byte)'\n', (byte)'x'];
        byte[] raw = [.. Encoding.ASCII.GetBytes("From: a@x.test\r\nContent-Type: application/octet-stream\r\nContent-Transfer-Encoding: binary\r\n\r\n"), .. data];
        var stored = ImapSession.WithoutNul(raw);
        stored.Should().NotContain(0);
        Encoding.Latin1.GetString(stored).Should().Contain("Content-Transfer-Encoding: base64\r\n\r\n").And.NotContain("binary");
        new ImapMessageFormat(stored).Binary("1", out _).Should().Equal(data);
        ImapSession.WithoutNul(Message).Should().BeSameAs(Message, "messages without NUL stay as they are");
    }

    [Theory]
    [InlineData("\0")]
    [InlineData("\r\n\0")]
    [InlineData("\n\0")]
    [InlineData("From: a@x.test\r\nno header line \0")]
    [InlineData("From: a@x.test\nno header line \0")]
    [InlineData("From: a@x.test\r\n\0")]
    [InlineData("Subject: a\0b\r\n\r\nx")]
    [InlineData("Subject: a\0b")]
    [InlineData("Content-Type: multipart/mixed; boundary=b\r\n\r\npre\0\r\n--b\r\n\r\none\0\r\n--b\r\n\0\r\n--b--\r\nend\0")]
    [InlineData("Content-Type: multipart/mixed; boundary=b\n\n--b\n\none\0\n--b\n\0\n--b--\n")]
    public void A_part_with_nul_but_no_proper_header_is_stored_too(string message)
    {
        // BUG-1039: a message of one NUL ended the connection.
        var raw = Encoding.Latin1.GetBytes(message);
        var stored = ImapSession.WithoutNul(raw);
        stored.Should().NotContain(0);
        Encoding.Latin1.GetString(raw).Should().Be(message, "the caller's bytes stay");
        static List<byte[]> Bodies(byte[] m) => [.. BlueMail.Mime.MimeMessage.Parse(m).Root.Walk().Where(e => e.IsLeaf)
            .Select(e => BlueMail.Mime.TransferDecoding.Decode(m.AsSpan((int)e.BodyOffset, (int)e.BodyLength), e.TransferEncoding))];
        var (before, after) = (Bodies(raw), Bodies(stored));
        after.Should().HaveSameCount(before);
        for (var i = 0; i < before.Count; i++)
        {
            after[i].Should().Equal(before[i]);
        }
    }

    /// <summary>A stranger's message whose inner boundary starts like the outer closing line ended the connection at every FETCH (BUG-479).</summary>
    [Theory]
    [InlineData("a", "a--x")]
    [InlineData("a", "a--")]
    [InlineData("a", "a")]
    [InlineData("a", "ab")]
    public void Boundaries_that_look_alike_keep_every_part_readable(string outer, string inner)
    {
        var raw = Encoding.ASCII.GetBytes($"From: a@x.test\r\nContent-Type: multipart/mixed; boundary=\"{outer}\"\r\n\r\n--{outer}\r\nContent-Type: multipart/mixed; boundary=\"{inner}\"\r\n\r\npreamble\r\n"
            + $"--{inner}\r\nContent-Type: multipart/mixed; boundary=\"c\"\r\n\r\n--c\r\n\r\none\r\n--c\r\n\r\ntwo\r\n--c--\r\n--{inner}--\r\n--{outer}--\r\n");
        var f = new ImapMessageFormat(raw);
        using var w = new BlueMail.Protocols.Imap.ImapResponseWriter(Stream.Null);
        f.BodyStructure(w, true);
        Encoding.ASCII.GetString(f.Section("1.1.1")!).Should().Be("one");
        Encoding.ASCII.GetString(f.Section("1.1.2")!).Should().Be("two");
    }

    /// <summary>Boundary lines after a bare LF were searched for from the start of the message for each part: minutes of CPU (BUG-479).</summary>
    [Fact]
    public void Many_parts_after_bare_line_feeds_do_not_take_minutes()
    {
        var sb = new StringBuilder("From: a@x.test\r\nContent-Type: multipart/mixed; boundary=b\r\n\r\n");
        for (var i = 0; i < 9_000; i++)
        {
            sb.Append("--b\n\n").Append('-', 4_000).Append('\n');
        }

        var raw = Encoding.ASCII.GetBytes(sb.Append("--b--\n").ToString());
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var f = new ImapMessageFormat(raw);
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
        f.Section("2")!.Length.Should().Be(4_000);
    }

    /// <summary>The lines of an attached message are counted on each level it is nested, over all its bytes (BUG-485).</summary>
    [Fact]
    public async Task The_structure_of_a_large_nested_message_is_quick()
    {
        var head = string.Concat(Enumerable.Repeat("Content-Type: message/rfc822\r\n\r\n", 45));
        var body = string.Concat(Enumerable.Repeat(new string('a', 74) + "\r\n", 200_000));
        var f = new ImapMessageFormat(Encoding.ASCII.GetBytes(head + "Subject: x\r\n\r\n" + body));
        using var ms = new MemoryStream();
        using var w = new BlueMail.Protocols.Imap.ImapResponseWriter(ms);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        f.BodyStructure(w, false);
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
        await w.FlushAsync(CancellationToken.None);
        Encoding.ASCII.GetString(ms.ToArray()).Should().Contain(" 15200000 200000)", "size and lines of the innermost text");
    }

    [Fact]
    public void Missing_parts_are_null_and_unknown_encodings_are_reported()
    {
        Binary("9", out var unknown).Should().BeNull();
        unknown.Should().BeFalse();
        Binary("4", out unknown).Should().BeNull();
        unknown.Should().BeTrue("x-uuencode cannot be undone: NO [UNKNOWN-CTE]");
        Binary("", out _).Should().Equal(Message, "BINARY[] is the whole message");
    }
}
