using System.Text;
using BlueMail.Auth;
using FluentAssertions;

namespace BlueMail.UnitTests.Auth;

/// <summary>RFC 8601 section 5: Authentication-Results fields that claim our authserv-id are removed on arrival.</summary>
public class AuthenticationResultsTests
{
    private const string Us = "mx.bluemail.test";

    private static async Task<(string Text, int Removed)> CopyAsync(string message, int chunk = 8192)
    {
        var source = new ChunkedStream(Encoding.Latin1.GetBytes(message), chunk);
        var target = new MemoryStream();
        var removed = await AuthenticationResults.CopyWithoutForgedAsync(source, target, Us, CancellationToken.None);
        return (Encoding.Latin1.GetString(target.ToArray()), removed);
    }

    [Theory]
    [InlineData("Received: x\r\nAuthentication-Results: (c (nes\\")] // fuzz auth-results #17901994: the message ends on a backslash inside a comment
    [InlineData("Authentication-Results: (\\")]
    [InlineData("Authentication-Results: (\\\r\n\r\nbody\r\n")]
    public async Task A_field_that_ends_inside_a_comment_is_kept_not_a_crash(string message)
    {
        // BUG-159: the quoted-pair skip jumped past the end, and value[p..q] threw out of MX (451, retried forever).
        var (text, removed) = await CopyAsync(message);
        removed.Should().Be(0);
        text.Should().Be(message);
    }

    [Fact]
    public async Task Fields_only_the_receiving_mta_writes_are_removed_on_request()
    {
        var message = "Original-Recipient: rfc822;boss@bluemail.test\r\nFrom: a@x.test\r\noriginal-recipient :\r\n rfc822;x@y\r\nSubject: Original-Recipient: stays\r\n\r\nOriginal-Recipient: body stays\r\n";
        var target = new MemoryStream();
        var removed = await AuthenticationResults.CopyWithoutForgedAsync(new MemoryStream(Encoding.ASCII.GetBytes(message)), target, Us, CancellationToken.None,
            ["Original-Recipient"]);
        removed.Should().Be(2);
        Encoding.ASCII.GetString(target.ToArray()).Should().Be("From: a@x.test\r\nSubject: Original-Recipient: stays\r\n\r\nOriginal-Recipient: body stays\r\n");
    }

    [Fact]
    public async Task Forged_fields_with_our_id_go_others_stay_byte_for_byte()
    {
        var message =
            "Received: from x by y; Mon, 1 Dec 2026 10:00:00 +0000\r\n" +
            "Authentication-Results: mx.bluemail.test;\r\n\tspf=pass smtp.mailfrom=evil.test;\r\n\tdkim=pass header.d=bank.test\r\n" +
            "Authentication-Results: mx.google.com; dkim=pass header.d=friend.test\r\n" +
            "authentication-results : (forged) MX.BlueMail.Test ; dmarc=pass\r\n" +
            "Authentication-Results: \"mx.bluemail.test\"; arc=pass\r\n" +
            "Authentication-Results: mx.bluemail.test.evil.test; spf=pass\r\n" +
            "Subject: Authentication-Results: mx.bluemail.test\r\n" +
            "\r\n" +
            "Authentication-Results: mx.bluemail.test; this is the body\r\n";
        var (text, removed) = await CopyAsync(message);
        removed.Should().Be(3);
        text.Should().Be(
            "Received: from x by y; Mon, 1 Dec 2026 10:00:00 +0000\r\n" +
            "Authentication-Results: mx.google.com; dkim=pass header.d=friend.test\r\n" +
            "Authentication-Results: mx.bluemail.test.evil.test; spf=pass\r\n" +
            "Subject: Authentication-Results: mx.bluemail.test\r\n" +
            "\r\n" +
            "Authentication-Results: mx.bluemail.test; this is the body\r\n");
    }

    /// <summary>"mx.bluemail\.test" in quotes is our name too (RFC 5322 3.2.4): read the same way.</summary>
    [Theory]
    [InlineData("\"mx.bluemail\\.test\"")]
    [InlineData("\"\\m\\x.bluemail.test\"")]
    public async Task Our_name_in_quotes_with_escaped_letters_is_forged_too(string id)
    {
        var (text, removed) = await CopyAsync($"Authentication-Results: {id}; dmarc=pass\r\nFrom: a@b.test\r\n\r\nbody\r\n");
        removed.Should().Be(1);
        text.Should().Be("From: a@b.test\r\n\r\nbody\r\n");
    }

    [Theory]
    [InlineData("\"mx.bluemail.test\\\"\"")]
    [InlineData("\"mx.bluemail.test\\")]
    [InlineData("\"other.test")]
    public async Task Another_name_in_quotes_stays(string id) =>
        (await CopyAsync($"Authentication-Results: {id}")).Removed.Should().Be(0);

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(8192)]
    public async Task The_header_end_is_found_across_reads(int chunk)
    {
        var body = new string('b', 20_000);
        var message = "From: a@b.test\r\nAuthentication-Results: mx.bluemail.test; spf=pass\r\nTo: c@d.test\r\n\r\n" + body;
        var (text, removed) = await CopyAsync(message, chunk);
        removed.Should().Be(1);
        text.Should().Be("From: a@b.test\r\nTo: c@d.test\r\n\r\n" + body);
    }

    [Fact]
    public async Task Without_forged_fields_the_copy_is_identical()
    {
        foreach (var message in new[]
                 {
                     "From: a@b.test\r\nSubject: hi\r\n\r\nbody\r\n",
                     "From: a@b.test\nAuthentication-Results: other.test; spf=pass\n\nbody\n",
                     "\r\nno header at all\r\n",
                     "From: a@b.test\r\nSubject: only a header, no body",
                     "",
                 })
        {
            var (text, removed) = await CopyAsync(message, 3);
            removed.Should().Be(0);
            text.Should().Be(message);
        }
    }

    [Fact]
    public async Task Bare_line_feeds_and_a_message_that_is_only_a_header_are_handled()
    {
        var (lf, a) = await CopyAsync("Authentication-Results: mx.bluemail.test; spf=pass\nFrom: a@b.test\n\nbody\n");
        a.Should().Be(1);
        lf.Should().Be("From: a@b.test\n\nbody\n");

        var (only, b) = await CopyAsync("From: a@b.test\r\nAuthentication-Results: mx.bluemail.test;\r\n spf=pass\r\n");
        b.Should().Be(1);
        only.Should().Be("From: a@b.test\r\n");
    }

    [Fact]
    public async Task A_header_block_past_the_limit_is_copied_unchanged()
    {
        var huge = "Authentication-Results: mx.bluemail.test; spf=pass\r\n" + string.Concat(Enumerable.Repeat("X-Pad: " + new string('p', 990) + "\r\n", 1100)) +
                   "\r\nbody";
        var (text, removed) = await CopyAsync(huge);
        removed.Should().Be(0);
        text.Should().Be(huge);
    }

    /// <summary>Returns at most <c>chunk</c> bytes per read, as a network or file stream may.</summary>
    private sealed class ChunkedStream(byte[] data, int chunk) : MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, chunk));

        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, chunk)]);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, chunk)], cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            base.ReadAsync(buffer, offset, Math.Min(count, chunk), cancellationToken);
    }
}
