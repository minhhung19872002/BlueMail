using System.Text;
using BlueMail.Imap;
using BlueMail.Protocols.Imap;

namespace BlueMail.UnitTests.Imap;

public class ImapServerUnitTests
{
    [Theory]
    [InlineData("1:4,7", 3, 10, true)]
    [InlineData("1:4,7", 7, 10, true)]
    [InlineData("1:4,7", 5, 10, false)]
    [InlineData("5:*", 9, 9, true)]
    [InlineData("*:5", 7, 9, true)]
    [InlineData("*", 9, 9, true)]
    [InlineData("*", 8, 9, false)]
    public void Sequence_sets(string text, long n, long max, bool expected)
    {
        ImapSequenceSet.TryParse(text, out var set).Should().BeTrue();
        set.Contains(n, max).Should().Be(expected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("1:")]
    [InlineData("a")]
    [InlineData("1,,2")]
    public void Invalid_sequence_sets(string text) => ImapSequenceSet.TryParse(text, out _).Should().BeFalse();

    [Theory]
    [InlineData("*", "Dự án/Q4", true)]
    [InlineData("%", "Dự án/Q4", false)]
    [InlineData("Dự án/%", "Dự án/Q4", true)]
    [InlineData("inbox", "INBOX", true)]
    [InlineData("*Q4", "Dự án/Q4", true)]
    [InlineData("a.b", "aXb", false)]
    public void List_patterns(string pattern, string name, bool expected) => ImapSession.Matches(pattern, name).Should().Be(expected);

    private static readonly string Nested = string.Join("\r\n",
        "From: Lan <lan@bluemail.test>",
        "To: team: a@x.test, b@x.test;, c@y.test",
        "Subject: =?utf-8?B?VGjGsCBt4bubaQ==?=",
        "Message-ID: <n1@t>",
        "MIME-Version: 1.0",
        "Content-Type: multipart/mixed; boundary=\"o\"",
        "",
        "preamble",
        "--o",
        "Content-Type: text/plain; charset=utf-8",
        "",
        "body one",
        "--o",
        "Content-Type: message/rfc822",
        "",
        "From: inner@x.test",
        "Subject: inner",
        "Content-Type: multipart/alternative; boundary=\"i\"",
        "",
        "--i",
        "Content-Type: text/plain",
        "",
        "inner text",
        "--i--",
        "inner epilogue",
        "--o--",
        "outer epilogue",
        "");

    [Fact]
    public void Sections_include_epilogues_and_nested_messages()
    {
        var f = new ImapMessageFormat(Encoding.UTF8.GetBytes(Nested));
        Encoding.UTF8.GetString(f.Section("1")!).Should().Be("body one");
        Encoding.UTF8.GetString(f.Section("TEXT")!).Should().StartWith("preamble").And.EndWith("outer epilogue\r\n");
        Encoding.UTF8.GetString(f.Section("2.TEXT")!).Should().EndWith("inner epilogue", "a part runs to the next boundary of its parent");
        Encoding.UTF8.GetString(f.Section("2.1")!).Should().Be("inner text");
        Encoding.UTF8.GetString(f.Section("2.HEADER")!).Should().StartWith("From: inner@x.test").And.EndWith("\r\n\r\n");
        Encoding.UTF8.GetString(f.Section("1.MIME")!).Should().StartWith("Content-Type: text/plain");
        Encoding.UTF8.GetString(f.Section("HEADER.FIELDS (SUBJECT message-id)")!).Should().Be("Subject: =?utf-8?B?VGjGsCBt4bubaQ==?=\r\nMessage-ID: <n1@t>\r\n\r\n");
        f.Section("9").Should().BeNull();
    }

    [Fact]
    public async Task Envelope_keeps_groups_and_encoded_words()
    {
        var f = new ImapMessageFormat(Encoding.UTF8.GetBytes(Nested));
        using var ms = new MemoryStream();
        using var w = new ImapResponseWriter(ms);
        f.Envelope(w);
        await w.FlushAsync(default);
        var text = Encoding.UTF8.GetString(ms.ToArray());
        text.Should().Contain("\"=?utf-8?B?VGjGsCBt4bubaQ==?=\"", "the subject stays as written");
        text.Should().Contain("((NIL NIL \"team\" NIL)(NIL NIL \"a\" \"x.test\")(NIL NIL \"b\" \"x.test\")(NIL NIL NIL NIL)(NIL NIL \"c\" \"y.test\"))");
        text.Should().Contain("((\"Lan\" NIL \"lan\" \"bluemail.test\"))");
    }

    [Fact]
    public async Task A_client_that_stops_reading_ends_the_session_instead_of_holding_it()
    {
        // BUG-278: a FETCH to a client that never reads waited for ever, keeping the session and its share of the memory budget.
        new ImapServerOptions { Hostname = "imap.test" }.WriteTimeout.Should().BeLessThan(TimeSpan.FromMinutes(10));
        await using var stalled = new StalledStream(acceptBytes: 100_000);
        using var w = new ImapResponseWriter(stalled) { WriteTimeout = TimeSpan.FromMilliseconds(300) };
        w.Literal(new byte[1_000_000]);
        var flush = w.FlushAsync(default);
        var ended = await Task.WhenAny(flush, Task.Delay(TimeSpan.FromSeconds(10)));
        ended.Should().BeSameAs(flush, "the flush gives up when the client accepts nothing more");
        await flush.Invoking(f => f).Should().ThrowAsync<IOException>();
        stalled.Accepted.Should().BeGreaterThan(0, "what the client took before stalling went out");
    }

    [Fact]
    public async Task A_slow_client_that_keeps_reading_gets_the_whole_response()
    {
        await using var slow = new StalledStream(acceptBytes: long.MaxValue, delayPerWrite: TimeSpan.FromMilliseconds(40));
        using var w = new ImapResponseWriter(slow) { WriteTimeout = TimeSpan.FromMilliseconds(300) };
        w.Literal(new byte[1_000_000]);
        await w.FlushAsync(default);
        slow.Accepted.Should().BeGreaterThan(1_000_000, "timed per piece: the whole response takes longer than the timeout");
    }

    /// <summary>A peer that accepts some bytes and then nothing (each write waits until cancelled), or a slow one.</summary>
    private sealed class StalledStream(long acceptBytes, TimeSpan delayPerWrite = default) : Stream
    {
        public long Accepted { get; private set; }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Accepted + buffer.Length > acceptBytes)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }

            if (delayPerWrite > TimeSpan.Zero)
            {
                await Task.Delay(delayPerWrite, cancellationToken);
            }

            Accepted += buffer.Length;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Flush() { }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
