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
