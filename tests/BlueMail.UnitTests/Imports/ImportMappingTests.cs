using System.Text;
using BlueMail.Application.Features.Migration;
using BlueMail.Domain.Mail;
using BlueMail.Mime;
using BlueMail.Protocols.Imap;

namespace BlueMail.UnitTests.Imports;

public class ImportMappingTests
{
    private static ImapFolder F(string name, params string[] attrs) => new(name, name, "/", attrs);

    [Fact]
    public void Folders_become_system_or_user_labels()
    {
        ImportMapping.Folder(F("INBOX")).Should().Be((SystemLabels.Inbox, (IReadOnlyList<string>?)null));
        ImportMapping.Folder(F("Elementos enviados", "\\Sent")).System.Should().Be(SystemLabels.Sent, "special-use wins over the name");
        ImportMapping.Folder(F("Sent Items")).System.Should().Be(SystemLabels.Sent, "Outlook's name without special-use");
        ImportMapping.Folder(F("Thùng rác")).System.Should().Be(SystemLabels.Trash);
        ImportMapping.Folder(F("[Gmail]/All Mail", "\\All")).Should().Be(((string?)null, (IReadOnlyList<string>?)null));
        ImportMapping.Folder(F("INBOX/Trash")).Should().Be((SystemLabels.Trash, (IReadOnlyList<string>?)null), "Courier and cPanel nest every folder under INBOX (BUG-589)");
        ImportMapping.Folder(F("INBOX/Sent")).System.Should().Be(SystemLabels.Sent);
        ImportMapping.Folder(F("INBOX/Trash/2024")).UserPath.Should().Equal("Trash", "2024");
        ImportMapping.Folder(F("INBOX/Dự án/Q4")).UserPath.Should().Equal("Dự án", "Q4");
        ImportMapping.Folder(F("Khách hàng")).UserPath.Should().Equal("Khách hàng");
    }

    [Fact]
    public void Gmail_labels_and_takeout_states()
    {
        var (system, user) = ImportMapping.GmailLabels(["\\Inbox", "\\Important", "\\Starred", "Dự án/Q4", "Opened", "Category Updates", "\\Muted"]);
        system.Should().Equal(SystemLabels.Inbox, SystemLabels.Important, SystemLabels.Starred);
        user.Should().ContainSingle().Which.Should().Equal("Dự án", "Q4");
        ImportMapping.SplitLabels("Inbox,\"Khách hàng, VIP\",Unread").Should().Equal("Inbox", "Khách hàng, VIP", "Unread");
    }

    [Theory]
    [InlineData("Hộp thư đến,Quan trọng,Chưa đọc,Danh mục Cập nhật,Khách hàng/VIP", false)]
    [InlineData("Hộp thư đến,Quan trọng,Đã mở,Khách hàng/VIP", true)]
    public void Takeout_labels_in_vietnamese(string labels, bool seen)
    {
        // BUG-707: mail of the Inbox came under a label "Hộp thư đến", and unread mail came as read.
        var header = "=?UTF-8?B?" + Convert.ToBase64String(Encoding.UTF8.GetBytes(labels)) + "?=";
        var s = ImportMapping.MboxState(MimeMessage.Parse(Encoding.ASCII.GetBytes("X-Gmail-Labels: " + header + "\r\nSubject: x\r\n\r\nbody\r\n")));
        s.Seen.Should().Be(seen);
        s.System.Should().Equal(SystemLabels.Inbox, SystemLabels.Important);
        s.User.Should().ContainSingle().Which.Should().Equal("Khách hàng", "VIP");
        ImportMapping.GmailLabels(["Quan trọng"]).User.Should().ContainSingle("over IMAP it is the person's own label");
    }

    [Fact]
    public void Imap_flags()
    {
        var f = ImportMapping.Flags(["\\Seen", "\\Answered", "$Forwarded", "\\Recent", "$Label1", "\\Deleted"]);
        (f.Seen, f.Flagged, f.Answered, f.Forwarded, f.Deleted).Should().Be((true, false, true, true, true));
        f.Keywords.Should().Equal("$Label1");
    }

    [Theory]
    [InlineData("X-Mozilla-Status: 0005\r\n", true, true, false)]   // read + flagged (Thunderbird)
    [InlineData("X-Mozilla-Status: 0000\r\n", false, false, false)]
    [InlineData("Status: RO\r\nX-Status: AF\r\n", true, true, true)] // mutt: read, answered, flagged
    [InlineData("Status: O\r\n", false, false, false)]
    [InlineData("", true, false, false)]                              // no state: treated as read
    public void Mbox_state_headers(string headers, bool seen, bool flagged, bool answered)
    {
        var m = MimeMessage.Parse(Encoding.ASCII.GetBytes(headers + "Subject: x\r\n\r\nbody\r\n"));
        var s = ImportMapping.MboxState(m);
        (s.Seen, s.Flagged, s.Answered).Should().Be((seen, flagged, answered));
    }

    [Fact]
    public async Task Mbox_separator_dates_and_too_large_entries()
    {
        Mbox.Separator("a@b.test", new DateTimeOffset(2026, 2, 7, 9, 5, 3, TimeSpan.FromHours(7))).Should().Be("From a@b.test Sat Feb 7 02:05:03 2026");
        Mbox.Separator("has space@x", DateTimeOffset.UnixEpoch).Should().StartWith("From MAILER-DAEMON ");
        var text = "preamble ignored\n\nFrom a@b Sat Feb  7 02:05:03 2026\nSubject: one\n\nbody\n\nFrom b@c Sun Feb  8 10:00:00 2026\nSubject: two\n\n" + new string('x', 5000) + "\n";
        var list = new List<MboxEntry>();
        await foreach (var e in Mbox.ReadAsync(new MemoryStream(Encoding.ASCII.GetBytes(text)), 1000))
        {
            list.Add(e);
        }

        list.Should().HaveCount(2);
        Encoding.ASCII.GetString(list[0].Content).Should().Be("Subject: one\r\n\r\nbody\r\n");
        list[0].SeparatorDate.Should().Be(new DateTimeOffset(2026, 2, 7, 2, 5, 3, TimeSpan.Zero));
        list[1].TooLarge.Should().BeTrue();
    }

    [Fact]
    public async Task Mbox_messages_can_be_written_to_streams_of_the_caller()
    {
        var text = "From a@b Sat Feb  7 02:05:03 2026\nSubject: one\n\nbody\n\nFrom b@c Sun Feb  8 10:00:00 2026\nSubject: two\n\n" + new string('x', 5000) + "\n";
        var inMemory = await ReadAll(text, 1000);
        var streams = new List<MemoryStream>();
        var streamed = new List<MboxEntry>();
        await foreach (var e in Mbox.ReadAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), 1000, () => { var m = new MemoryStream(); streams.Add(m); return m; }))
        {
            streamed.Add(e);
        }

        streamed.Select(e => (e.Offset, e.TooLarge, e.Separator)).Should().Equal(inMemory.Select(e => (e.Offset, e.TooLarge, e.Separator)));
        streamed[0].Content.Should().BeEmpty();
        streamed[0].Body!.Position.Should().Be(0);
        ((MemoryStream)streamed[0].Body!).ToArray().Should().Equal(inMemory[0].Content);
        streamed[1].Body.Should().BeNull("too large: nothing to read");
        streams.Where(m => m != streamed[0].Body).Should().OnlyContain(m => !m.CanRead, "the reader disposed every stream it did not hand over");
    }

    [Fact]
    public async Task Spooled_import_messages_stop_at_the_limit_and_get_crlf()
    {
        // BUG-281: a zip entry's declared size and a single .eml upload were not limits: both were copied into memory whole.
        await using (var huge = new Generated([], MailImporter.MaxMessageBytes + 1, []))
        {
            (await ImportRun.SpoolAsync(huge, leaveOpen: false, default)).Should().BeNull();
        }

        await using var lf = await ImportRun.SpoolAsync(new MemoryStream("Subject: x\n\nline\n"u8.ToArray()), leaveOpen: false, default);
        using (var r = new StreamReader(lf!))
        {
            (await r.ReadToEndAsync()).Should().Be("Subject: x\r\n\r\nline\r\n");
        }

        await using var mixed = await ImportRun.SpoolAsync(new MemoryStream("Subject: x\r\n\r\nbare\nlf\r\n"u8.ToArray()), leaveOpen: false, default);
        using (var r = new StreamReader(mixed!))
        {
            (await r.ReadToEndAsync()).Should().Be("Subject: x\r\n\r\nbare\nlf\r\n", "a message with CRLF is kept as it is");
        }
    }

    /// <summary>head, then <c>fill</c> bytes of 'x' without a line end, then tail: generated, never held.</summary>
    internal sealed class Generated(byte[] head, long fill, byte[] tail) : Stream
    {
        private long _at;
        private long Total => head.Length + fill + tail.Length;

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = 0;
            while (n < count && _at < Total)
            {
                if (_at < head.Length)
                {
                    buffer[offset + n] = head[_at];
                    n++;
                    _at++;
                }
                else if (_at < head.Length + fill)
                {
                    var run = (int)Math.Min(count - n, head.Length + fill - _at);
                    buffer.AsSpan(offset + n, run).Fill((byte)'x');
                    n += run;
                    _at += run;
                }
                else
                {
                    buffer[offset + n] = tail[_at - head.Length - fill];
                    n++;
                    _at++;
                }
            }

            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => Total;
        public override long Position { get => _at; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static async Task<List<MboxEntry>> ReadAll(string text, long max = 1_000_000)
    {
        var list = new List<MboxEntry>();
        await foreach (var e in Mbox.ReadAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), max))
        {
            list.Add(e);
        }

        return list;
    }

    [Fact]
    public async Task Mboxcl2_bodies_follow_content_length_so_unquoted_from_lines_stay_inside()
    {
        // mutt's mboxcl2: no quoting; "From " in the body after a blank line would split the message without the count.
        const string body = "Hi,\n\nFrom here on we agree.\n>From quoted stays as written.\n";
        var text = $"From a@b Sat Feb  7 02:05:03 2026\nSubject: one\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\n\n{body}\n"
                   + "From b@c Sun Feb  8 10:00:00 2026\nSubject: two\n\nsecond\n";
        var list = await ReadAll(text);
        list.Should().HaveCount(2);
        Encoding.UTF8.GetString(list[0].Content).Should().Be(
            $"Subject: one\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\nHi,\r\n\r\nFrom here on we agree.\r\n>From quoted stays as written.\r\n");
        Encoding.UTF8.GetString(list[1].Content).Should().Be("Subject: two\r\n\r\nsecond\r\n");

        // The same with CRLF line ends: the count is of the bytes in the file.
        var crlfBody = body.Replace("\n", "\r\n");
        var crlf = $"From a@b Sat Feb  7 02:05:03 2026\r\nContent-Length: {crlfBody.Length}\r\n\r\n{crlfBody}\r\nFrom b@c Sun Feb  8 10:00:00 2026\r\n\r\nx\r\n";
        (await ReadAll(crlf)).Should().HaveCount(2);
    }

    [Fact]
    public async Task A_wrong_content_length_falls_back_to_the_separators()
    {
        // Too long: it would swallow the next message; too short: it ends inside a line. Both are ignored.
        foreach (var length in new[] { 500, 3 })
        {
            var text = $"From a@b Sat Feb  7 02:05:03 2026\nSubject: one\nContent-Length: {length}\n\nbody one\n\n"
                       + "From b@c Sun Feb  8 10:00:00 2026\nSubject: two\n\nbody two\n";
            var list = await ReadAll(text);
            list.Should().HaveCount(2, $"Content-Length {length} is wrong");
            Encoding.ASCII.GetString(list[0].Content).Should().EndWith("\r\n\r\nbody one\r\n");
            Encoding.ASCII.GetString(list[1].Content).Should().Be("Subject: two\r\n\r\nbody two\r\n");
            list[1].Offset.Should().Be(text.IndexOf("From b@c", StringComparison.Ordinal), "offsets are the import's keys and must not move");
        }
    }
}

/// <summary>Measures allocations: with no other test running at the same time.</summary>
[Collection(BlueMail.UnitTests.Security.TimingCollection.Name)]
public class MboxMemoryTests
{
    [Fact]
    public async Task An_mbox_line_longer_than_a_message_is_not_held_in_memory()
    {
        // BUG-281: lines were collected whatever their length: one line of a few hundred MB without LF ran the worker out of memory.
        var head = Encoding.ASCII.GetBytes("From a@b Sat Feb  7 02:05:03 2026\nSubject: one\n\n");
        var tail = Encoding.ASCII.GetBytes("\n\nFrom b@c Sun Feb  8 10:00:00 2026\nSubject: two\n\nsecond\n");
        await using var input = new ImportMappingTests.Generated(head, 100L * 1024 * 1024, tail);
        var before = GC.GetTotalAllocatedBytes(precise: true);
        var list = new List<MboxEntry>();
        await foreach (var e in Mbox.ReadAsync(input, 1_000_000))
        {
            list.Add(e);
        }

        (GC.GetTotalAllocatedBytes(precise: true) - before).Should().BeLessThan(20L * 1024 * 1024);
        list.Should().HaveCount(2);
        list[0].TooLarge.Should().BeTrue();
        Encoding.ASCII.GetString(list[1].Content).Should().Be("Subject: two\r\n\r\nsecond\r\n");
        list[1].Offset.Should().Be(head.Length + 100L * 1024 * 1024 + 2, "offsets count every byte of the long line");
    }
}
