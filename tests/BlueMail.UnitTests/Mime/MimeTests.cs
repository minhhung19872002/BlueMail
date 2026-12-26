using System.Text;
using BlueMail.Mime;

namespace BlueMail.UnitTests.Mime;

public class EncodedWordTests
{
    [Theory]
    [InlineData("=?utf-8?B?VGnhur9uZyBWaeG7h3Q=?=", "Tiếng Việt")]
    [InlineData("=?ISO-8859-1?Q?R=E9union_=E0_Z=FCrich?=", "Réunion à Zürich")]
    [InlineData("=?utf-8?Q?a?= =?utf-8?Q?b?=", "ab")]                          // whitespace between words dropped (RFC 2047 6.2)
    [InlineData("Hello =?utf-8?Q?W=C3=B6rld?= !", "Hello Wörld !")]
    [InlineData("=?utf-8*vi?B?VGnhur9uZw==?=", "Tiếng")]                      // RFC 2231 language suffix
    [InlineData("=?utf-8?B?broken", "=?utf-8?B?broken")]                      // malformed stays as text
    [InlineData("=?x-unknown?Q?abc?=", "abc")]                                // unknown charset: ASCII still readable
    [InlineData("plain text", "plain text")]
    public void Decodes(string input, string expected) => EncodedWords.Decode(input).Should().Be(expected);

    [Theory]
    [InlineData("From: a@x.test\r\n", "a@x.test")]
    [InlineData("From: A <a@x.test>\r\nSender: b@x.test\r\n", "a@x.test")]
    [InlineData("From: a@x.test\r\nFrom: boss@y.test\r\n", null)]
    [InlineData("from: a@x.test\r\nFROM: boss@y.test\r\n", null)]
    [InlineData("From: a@x.test, b@x.test\r\n", null)]
    [InlineData("", null)]
    [InlineData("From: boss@bank.test\0@attacker.test\r\n", null)]
    [InlineData("From: boss@bank.test>x@attacker.test\r\n", null)]
    [InlineData("From: =?utf-8?b?Ym9zc0BiYW5rLnRlc3Q=?=\r\n", null)]
    [InlineData("From: =?utf-8?b?Ym9zcw==?=@attacker.test\r\n", null)]
    [InlineData("From: Boss <boss@bank..test>\r\n", null)]
    [InlineData("From: \"a@attacker.test\"@bank.test\r\n", "\"a@attacker.test\"@bank.test")]
    [InlineData("From: Nguyễn <nguyễn@công-ty.việt>\r\n", "nguyễn@công-ty.việt")]
    [InlineData("From: a+tag@[192.0.2.1]\r\n", "a+tag@[192.0.2.1]")]
    [InlineData("From: root@db_1.x.test\r\n", "root@db_1.x.test")]
    public void The_author_is_known_only_with_exactly_one_from_line_of_one_address(string from, string? author)
    {
        // BUG-179: From reads the first field; a second one went unchecked by DMARC and submission.
        var m = MimeMessage.Parse(new MemoryStream(Encoding.UTF8.GetBytes(from + "To: c@x.test\r\nSubject: s\r\n\r\nbody\r\n")));
        (m.SingleFrom?.Address).Should().Be(author);
    }

    [Fact]
    public void Joins_bytes_split_inside_a_multibyte_character()
    {
        var bytes = Encoding.UTF8.GetBytes("khẩn");
        var w1 = "=?utf-8?B?" + Convert.ToBase64String(bytes[..3]) + "?=";
        var w2 = "=?utf-8?B?" + Convert.ToBase64String(bytes[3..]) + "?=";
        EncodedWords.Decode(w1 + " " + w2).Should().Be("khẩn");
    }

    [Fact]
    public void Encoding_round_trips_and_keeps_words_short_and_graphemes_whole()
    {
        var text = "Trả lời: 👨‍👩‍👧‍👦 báo giá mới nhất 合作愉快 " + new string('x', 100);
        var encoded = EncodedWords.Encode(text);
        encoded.Split(' ').Should().OnlyContain(w => w.Length <= 75);
        EncodedWords.Decode(encoded).Should().Be(text);
        EncodedWords.Encode("plain ascii").Should().Be("plain ascii");
    }
}

public class ParameterTests
{
    [Fact]
    public void Rfc2231_continuations_with_charset_are_joined_and_decoded()
    {
        var v = HeaderValueWithParameters.Parse("attachment; filename*0*=utf-8''H%E1%BB%A3p%20%C4%91; filename*1*=%E1%BB%93ng.pdf; filename=old.pdf");
        v.Value.Should().Be("attachment");
        v["filename"].Should().Be("Hợp đồng.pdf", "extended parameter wins over the plain one");
    }

    [Fact]
    public void Quoted_values_comments_and_unterminated_quotes()
    {
        var v = HeaderValueWithParameters.Parse("multipart/mixed (comment); boundary=\"a;b \\\"c\\\"\"; charset=UTF-8");
        v.Value.Should().Be("multipart/mixed");
        v["boundary"].Should().Be("a;b \"c\"");
        v["charset"].Should().Be("UTF-8");
        HeaderValueWithParameters.Parse("text/plain; name=\"unterminated")["name"].Should().Be("unterminated");
    }

    [Fact]
    public void Encoded_word_inside_quoted_parameter_is_decoded()
    {
        HeaderValueWithParameters.Parse("application/pdf; name=\"=?utf-8?B?QsOhbyBnacOhLnBkZg==?=\"")["name"].Should().Be("Báo giá.pdf");
    }
}

public class AddressTests
{
    [Fact]
    public void Parses_names_groups_comments_and_encoded_words()
    {
        var list = AddressParser.Parse("\"Le, Minh (Sales)\" <minh@doitac.test> (team), Team: a@x.test, \"B. Tran\" <b@x.test>;, =?utf-8?B?TMOibg==?= <lan@y.test>, plain@z.test (Plain Name)");
        list.Should().Equal(
            new MailboxAddress("Le, Minh (Sales)", "minh@doitac.test"),
            new MailboxAddress(null, "a@x.test"),
            new MailboxAddress("B. Tran", "b@x.test"),
            new MailboxAddress("Lân", "lan@y.test"),
            new MailboxAddress("Plain Name", "plain@z.test"));
    }

    [Theory]
    [InlineData("undisclosed-recipients:;", 0)]
    [InlineData("", 0)]
    [InlineData("<@route.example:user@host.test>", 1)]
    [InlineData("Đặng Thị Hoa <hoa@đốitác.test>", 1)]
    [InlineData("a@b.test, , c@d.test", 2)]
    public void Edge_cases(string input, int count) => AddressParser.Parse(input).Should().HaveCount(count);

    [Fact]
    public void Obsolete_route_is_dropped() => AddressParser.ParseSingle("<@route.example:user@host.test>")!.Address.Should().Be("user@host.test");
}

public class DateTests
{
    [Theory]
    [InlineData("Mon, 2 Nov 2026 09:15:00 +0700", "2026-11-02T02:15:00Z")]
    [InlineData("2 Nov 2026 09:15 +0700", "2026-11-02T02:15:00Z")]                 // no day name, no seconds
    [InlineData("5 Nov 26 14:00 GMT", "2026-11-05T14:00:00Z")]                     // 2-digit year, zone name
    [InlineData("Sat, 7 Nov 99 07:07:07 EST", "1999-11-07T12:07:07Z")]             // 99 -> 1999
    [InlineData("Tue, 3 Nov 2026 10:00:00 +0000 (UTC)", "2026-11-03T10:00:00Z")]   // trailing comment
    [InlineData("Nov 5 2026 08:00:00 -0800", "2026-11-05T16:00:00Z")]              // month first (seen in the wild)
    public void Parses(string input, string utc) =>
        DateParser.Parse(input)!.Value.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture).Should().Be(utc);

    [Theory]
    [InlineData("31/12/2026 25:61")]
    [InlineData("Mon, 31 Feb 2026 10:00:00 +0000")]
    [InlineData("")]
    public void Rejects(string input) => DateParser.Parse(input).Should().BeNull();

    [Fact]
    public void Formats_rfc5322() =>
        DateParser.Format(new DateTimeOffset(2026, 11, 23, 13, 5, 0, TimeSpan.FromHours(7))).Should().Be("Mon, 23 Nov 2026 13:05:00 +0700");
}

public class TransferEncodingTests
{
    [Fact]
    public void Base64_skips_garbage_and_stops_at_padding()
    {
        var clean = Convert.ToBase64String("Nội dung có rác"u8.ToArray());
        var noisy = clean[..5] + "!*\t" + clean[5..12] + "\r\n" + clean[12..] + "===trailing";
        Encoding.UTF8.GetString(TransferDecoding.DecodeBase64Lenient(Encoding.ASCII.GetBytes(noisy))).Should().Be("Nội dung có rác");
    }

    [Theory]
    [InlineData("Soft=\r\nbreak", "Softbreak")]
    [InlineData("Soft=\nbreak", "Softbreak")]                  // soft break with bare LF
    [InlineData("a=3Db =ZZ end=", "a=b =ZZ end")]               // invalid escape kept, final '=' dropped
    [InlineData("trailing   \r\nnext", "trailing\r\nnext")]     // transport padding removed
    [InlineData("caf=C3=A9", "café")]
    [InlineData("foo = \t\r\nbar", "foo bar")]                  // "=" + padding + line break is a soft break
    [InlineData("foo\t \t= \r\n=62", "foo\t \tb")]
    [InlineData("a= \nb", "ab")]
    [InlineData("end= ", "end")]
    public void Quoted_printable(string input, string expected) =>
        Encoding.UTF8.GetString(TransferDecoding.DecodeQuotedPrintable(Encoding.ASCII.GetBytes(input))).Should().Be(expected);

    [Theory]
    [InlineData("base64")]
    [InlineData("quoted-printable")]
    public void Streaming_decode_equals_whole_buffer_decode_at_any_chunk_size(string cte)
    {
        var payload = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("Tiếng Việt = 100% \t \r\n", 3000)));
        var encoded = Encoding.ASCII.GetBytes(cte == "base64" ? TransferDecoding.EncodeBase64Lines(payload) : TransferDecoding.EncodeQuotedPrintable(payload));
        foreach (var chunk in new[] { 1, 2, 3, 7, 64, 16384 })
        {
            using var s = TransferDecoding.Decode(new ChunkedStream(encoded, chunk), cte);
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            ms.ToArray().Should().Equal(payload, $"chunk {chunk}");
        }
    }

    [Fact]
    public void Quoted_printable_encoder_keeps_lines_under_77()
    {
        var qp = TransferDecoding.EncodeQuotedPrintable(Encoding.UTF8.GetBytes(new string('é', 500) + " \r\nend  "));
        qp.Split("\r\n").Should().OnlyContain(l => l.Length <= 76);
        Encoding.UTF8.GetString(TransferDecoding.DecodeQuotedPrintable(Encoding.ASCII.GetBytes(qp))).Should().Be(new string('é', 500) + " \r\nend  ");
    }

    private sealed class ChunkedStream(byte[] data, int chunk) : MemoryStream(data)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, chunk));

        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, chunk)]);
    }
}

public class ParserTests
{
    private static byte[] Msg(string s) => Encoding.UTF8.GetBytes(s.Replace("\n", "\r\n", StringComparison.Ordinal));

    [Fact]
    public void Offsets_let_a_part_be_read_alone_and_exclude_the_boundary_line_break()
    {
        var data = Msg("Subject: t\nContent-Type: multipart/mixed; boundary=XX\n\npreamble\n--XX\nContent-Type: text/plain\n\nfirst\n--XX\nContent-Type: application/octet-stream\nContent-Transfer-Encoding: base64\n\nAAEC\n--XX--\nepilogue\n");
        using var s = new MemoryStream(data);
        var m = MimeMessage.Parse(s);
        m.Defects.Should().BeEmpty();
        var parts = m.Root.Children;
        parts.Should().HaveCount(2);
        parts[0].PartPath.Should().Be("1");
        parts[0].ReadText(s).Should().Be("first");
        parts[1].ReadDecodedBody(s).Should().Equal(0, 1, 2);
        Encoding.ASCII.GetString(data, (int)parts[1].BodyOffset, (int)parts[1].BodyLength).Should().Be("AAEC");
    }

    [Fact]
    public void Nested_boundary_that_extends_the_outer_one_is_not_confused()
    {
        var data = Msg("Content-Type: multipart/mixed; boundary=A\n\n--A\nContent-Type: multipart/alternative; boundary=A2\n\n--A2\n\ninner\n--A2--\n--A\n\nsecond\n--A--\n");
        var m = MimeMessage.Parse(data);
        m.Root.Children.Should().HaveCount(2);
        m.Root.Children[0].Children.Should().HaveCount(1);
        m.Root.Children[0].Children[0].PartPath.Should().Be("1.1");
    }

    [Fact]
    public void Header_without_colon_starts_the_body_and_is_recorded()
    {
        var m = MimeMessage.Parse(Msg("Subject: x\nNot A Header\nContent-Type: text/html\n\nbody"));
        m.Defects.Should().Contain(d => d.Kind == MimeDefectKind.HeaderWithoutColon);
        m.Root.MediaType.Should().Be("text/plain");
    }

    [Fact]
    public void Depth_limit_turns_deep_nesting_into_a_leaf()
    {
        var sb = new StringBuilder();
        for (var i = 0; i < 10; i++)
        {
            sb.Append($"Content-Type: multipart/mixed; boundary=B{i}\n\n--B{i}\n");
        }

        sb.Append("\nleaf\n");
        var m = MimeMessage.Parse(Msg(sb.ToString()), MimeLimits.Default with { MaxDepth = 3 });
        m.Defects.Should().Contain(d => d.Kind == MimeDefectKind.DepthLimitReached);
        m.Root.Walk().Max(e => e.Depth).Should().Be(3);
    }

    [Fact]
    public void Header_block_and_line_limits_are_enforced_without_throwing()
    {
        var huge = "Subject: x\nX-Big: " + new string('a', 300_000) + "\n\nbody";
        var m = MimeMessage.Parse(Encoding.ASCII.GetBytes(huge), MimeLimits.Default with { MaxHeaderBlockBytes = 1000, MaxLineBytes = 5000 });
        m.Defects.Select(d => d.Kind).Should().Contain([MimeDefectKind.LineTooLong, MimeDefectKind.HeaderBlockTooLarge]);
    }

    [Fact]
    public void Message_rfc822_children_and_digest_default_type()
    {
        var data = Msg("Content-Type: multipart/digest; boundary=D\n\n--D\n\nSubject: inner\n\nhello\n--D--\n");
        var m = MimeMessage.Parse(data);
        var part = m.Root.Children[0];
        part.MediaType.Should().Be("message/rfc822");
        part.Children.Should().ContainSingle();
        part.Children[0].Headers.Text("Subject").Should().Be("inner");
    }

    [Fact]
    public void Undeclared_8bit_header_uses_declared_charset()
    {
        var head = Encoding.ASCII.GetBytes("Content-Type: text/plain; charset=windows-1251\r\nSubject: ");
        var subject = Charsets.GetEncoding("windows-1251")!.GetBytes("Договор");
        var data = head.Concat(subject).Concat("\r\n\r\nx"u8.ToArray()).ToArray();
        MimeMessage.Parse(data).Subject.Should().Be("Договор");
    }

    [Fact]
    public void File_names_lose_paths_and_control_characters()
    {
        var m = MimeMessage.Parse(Msg("Content-Type: application/pdf\nContent-Disposition: attachment; filename=\"..\\\\..\\\\evil\u0007.pdf\"\n\nx"));
        m.Root.FileName.Should().Be("evil.pdf");
    }
}

public class TextFormatTests
{
    [Fact]
    public void Format_flowed_joins_soft_breaks_and_keeps_quotes_and_signature()
    {
        var text = "Đồng ý, hẹn gặp anh \nlúc 9 giờ.\n> Anh xem \n> giúp em.\n-- \nBinh";
        FormatFlowed.Decode(text, delSp: false).Should().Be("Đồng ý, hẹn gặp anh lúc 9 giờ.\n> Anh xem giúp em.\n-- \nBinh");
    }

    [Fact]
    public void Short_lines_are_not_flowed() => FormatFlowed.Encode("Xin chào\n> trích\n-- \nBinh").Should().BeNull();

    [Fact]
    public void Long_lines_are_written_flowed_and_read_back_as_they_were_rfc_3676()
    {
        var para = string.Join(' ', Enumerable.Range(1, 40).Select(i => "Đồng" + i));
        var url = "https://example.test/" + new string('a', 120);
        var text = string.Join('\n',
            para,
            "> " + para,
            ">",
            ">> ngắn",
            "From " + para,
            "  thụt lề hai cách " + para,
            "dòng có cách cuối   ",
            "xem " + url + " nhé",
            "",
            "-- ",
            "Binh");
        var encoded = FormatFlowed.Encode(text)!;
        var lines = encoded.Split('\n');
        lines.Where(l => !l.Contains(url, StringComparison.Ordinal)).Should().OnlyContain(l => l.Length <= 78);
        lines.Should().Contain(l => l.StartsWith(" From ", StringComparison.Ordinal), "a line starting with From is stuffed");
        lines.Should().Contain(">", "an empty quoted line has no trailing space (it would join the next line)");
        lines.Where(l => l.StartsWith(">> ", StringComparison.Ordinal)).Should().Equal(">> ngắn");
        lines.Count(l => l.StartsWith("> Đồng", StringComparison.Ordinal)).Should().BeGreaterThan(1, "every piece of a quoted line keeps its quote marks");
        lines.Should().Contain("-- ", "the signature separator keeps its space");

        var expected = text.Replace("dòng có cách cuối   ", "dòng có cách cuối", StringComparison.Ordinal);
        FormatFlowed.Decode(encoded, delSp: false).Should().Be(expected);

        var bytes = new MessageBuilder
        {
            From = new MailboxAddress(null, "minh@bluemail.test"), MessageId = "f1@bluemail.test", Subject = "flowed", TextBody = "Hello " + string.Join(' ', Enumerable.Repeat("word", 40)),
        }.ToBytes();
        var raw = Encoding.ASCII.GetString(bytes);
        raw.Should().Contain("format=flowed").And.Contain("Content-Transfer-Encoding: quoted-printable", "soft-break spaces must not be lost in transport");
        var root = MimeMessage.Parse(bytes).Root;
        root.ReadText(new MemoryStream(bytes)).TrimEnd('\n').Should().Be("Hello " + string.Join(' ', Enumerable.Repeat("word", 40)));
    }

    [Theory]
    [InlineData("See you \n-- \nAn", "See you \n-- \nAn")]
    [InlineData("> See you \n> -- \n> An", "> See you \n> -- \n> An")]
    public void A_signature_is_not_joined_to_a_paragraph_that_ends_in_a_space(string flowed, string text) =>
        FormatFlowed.Decode(flowed, delSp: false).Should().Be(text); // RFC 3676 4.3

    [Fact]
    public void Html_to_text_drops_scripts_and_decodes_entities()
    {
        HtmlToText.Convert("<html><head><style>p{}</style><script>alert(1)</script></head><body><p>Xin&nbsp;chào &amp; <b>tạm biệt</b></p><p>Dòng 2</p><!-- secret --></body></html>")
            .Should().Be("Xin chào & tạm biệt\n\nDòng 2", "paragraphs are separated by one blank line");
    }

    [Fact]
    public void Calendar_invite_is_read()
    {
        var ics = "BEGIN:VCALENDAR\r\nMETHOD:REQUEST\r\nBEGIN:VEVENT\r\nUID:e1\r\nSUMMARY:Họp tổng kết\\, quý 4\r\nDTSTART:20261120T020000Z\r\nDTEND;TZID=Asia/Ho_Chi_Minh:20261120T100000\r\nORGANIZER;CN=An:mailto:an@doitac.test\r\nATTENDEE;RSVP=TRUE:mailto:lan@bluemail.test\r\nEND:VEVENT\r\nEND:VCALENDAR";
        var inv = CalendarInvite.Parse(ics)!;
        inv.Method.Should().Be("REQUEST");
        inv.Summary.Should().Be("Họp tổng kết, quý 4");
        inv.Start.Should().Be(new DateTimeOffset(2026, 11, 20, 2, 0, 0, TimeSpan.Zero));
        inv.End!.Value.UtcDateTime.Should().Be(new DateTime(2026, 11, 20, 3, 0, 0, DateTimeKind.Utc));
        inv.Attendees.Should().Equal("lan@bluemail.test");
    }

    [Fact]
    public void Delivery_status_is_read()
    {
        var r = DeliveryStatus.Parse("Reporting-MTA: dns; mx.test\n\nFinal-Recipient: rfc822; reject@doitac.test\nAction: failed\nStatus: 5.1.1\nDiagnostic-Code: smtp; 550 5.1.1 No such\n user\n");
        r.Should().ContainSingle();
        r[0].FinalRecipient.Should().Be("reject@doitac.test");
        r[0].Status.Should().Be("5.1.1");
        r[0].DiagnosticCode.Should().Be("550 5.1.1 No such user");
    }
}

public class BuilderTests
{
    [Fact]
    public void Rfc2231_segments_never_split_an_escape()
    {
        var p = MessageBuilder.Rfc2231FileName(new string('đ', 80) + ".pdf");
        var values = p.Split("; ").Select(s => s[(s.IndexOf('=') + 1)..]).ToList();
        values.Should().HaveCountGreaterThan(1);
        foreach (var v in values)
        {
            var body = v.StartsWith("utf-8''", StringComparison.Ordinal) ? v[7..] : v;
            for (var i = 0; i < body.Length; i++)
            {
                if (body[i] == '%')
                {
                    (i + 2 < body.Length).Should().BeTrue($"escape at end of segment '{body}'");
                }
            }
        }

        HeaderValueWithParameters.Parse("attachment; " + p)["filename"].Should().Be(new string('đ', 80) + ".pdf");
    }

    [Theory]
    [InlineData("hello\r\nworld", "7bit")]
    [InlineData("Bonjour à tous, voici le rapport de la réunion de lundi dernier.", "quoted-printable")]
    [InlineData("Xin chào các bạn, đây là một đoạn văn bản dài bằng tiếng Việt có dấu.", "base64")] // > 20 % non-ASCII bytes
    [InlineData("中文内容中文内容中文内容", "base64")]
    public void Chooses_transfer_encoding(string text, string expected) =>
        MessageBuilder.ChooseTextEncoding(Encoding.UTF8.GetBytes(text)).Should().Be(expected);

    [Theory]
    [InlineData("Subject: a\r\n\r\nhello\r\n", "7bit")]
    [InlineData("Subject: Chào\r\n\r\nxin chào\r\n", "8bit")]
    [InlineData("Subject: a\n\nbare LF\n", null)]
    [InlineData("Subject: a\r\n\r\nNUL\0\r\n", null)]
    public void Embedded_message_encoding(string raw, string? expected) =>
        MessageBuilder.EmbeddedMessageEncoding(Encoding.UTF8.GetBytes(raw)).Should().Be(expected);

    [Fact]
    public void A_long_line_makes_an_embedded_message_need_base64() =>
        MessageBuilder.EmbeddedMessageEncoding(Encoding.ASCII.GetBytes("Subject: a\r\n\r\n" + new string('x', 999) + "\r\n")).Should().BeNull();

    [Fact]
    public void Line_breaks_in_header_values_cannot_add_headers_or_end_the_header_block()
    {
        // BUG-162: the recipient flag text (X-Message-Flag), voting options, an ASCII subject or display name went into the
        // header raw: "Follow up\r\nBcc: x" added a Bcc, and "Yes\r\n\r\n" ended the headers and started a body.
        const string Evil = "Follow up\r\nBcc: evil@attacker.test\r\n\r\nInjected body";
        var bytes = new MessageBuilder
        {
            From = new MailboxAddress("Minh\r\nBcc: evil@attacker.test", "minh@bluemail.test"), To = [new MailboxAddress(null, "lan@bluemail.test")],
            MessageId = "inj@bluemail.test", InReplyTo = "a@b\r\nBcc: evil@attacker.test", Subject = Evil, TextBody = "Real body",
            ExtraHeaders = [("X-Message-Flag", Evil), ("X-BlueMail-Voting", "Yes;No\n\nInjected")],
            Attachments = [new BuilderAttachment { FileName = "a\r\nBcc: evil@attacker.test.txt", ContentType = "text/plain", Open = () => new MemoryStream("x"u8.ToArray()) }],
        }.ToBytes();

        var raw = Encoding.UTF8.GetString(bytes);
        raw.Should().NotContain("\r\nBcc:").And.NotContain("\nBcc:");
        var msg = MimeMessage.Parse(bytes);
        msg.Headers.Text("Bcc").Should().BeNull();
        msg.Headers.Text("X-Message-Flag").Should().Contain("Injected body", "the text stays in its own header");
        msg.Headers.Text("MIME-Version").Should().Be("1.0", "the header block was not ended early");
        msg.Root.Walk().First(p => p.IsLeaf).ReadText(new MemoryStream(bytes)).Should().Contain("Real body");
    }

    [Fact]
    public void Forward_as_attachment_writes_the_original_as_message_rfc822_unencoded()
    {
        var original = "From: An <an@doitac.test>\r\nSubject: Báo giá\r\nMessage-ID: <o1@doitac.test>\r\n\r\nNội dung gốc\r\n";
        var bytes = new MessageBuilder
        {
            From = new MailboxAddress("Minh", "minh@bluemail.test"), To = [new MailboxAddress(null, "lan@bluemail.test")], MessageId = "f1@bluemail.test",
            Subject = "Fwd: Báo giá", HtmlBody = "<p>FYI</p>",
            Attachments = [new BuilderAttachment { FileName = "Báo giá.eml", ContentType = "message/rfc822", Open = () => new MemoryStream(Encoding.UTF8.GetBytes(original)) }],
        }.ToBytes();

        var msg = MimeMessage.Parse(bytes);
        var part = msg.Root.Walk().Single(p => p.MediaType == "message/rfc822");
        part.FileName.Should().Be("Báo giá.eml");
        Encoding.UTF8.GetString(part.ReadDecodedBody(new MemoryStream(bytes))).Should().Be(original);
        Encoding.UTF8.GetString(bytes).Should().Contain("Content-Transfer-Encoding: 8bit");
    }

    [Fact]
    public void Attachments_carry_their_size_when_it_is_known_rfc_2183()
    {
        var unseekable = new NonSeekable("%PDF-1.4"u8.ToArray());
        var bytes = new MessageBuilder
        {
            From = new MailboxAddress(null, "minh@bluemail.test"), MessageId = "s1@bluemail.test", TextBody = "x",
            Attachments =
            [
                new BuilderAttachment { FileName = "a.pdf", ContentType = "application/pdf", Open = () => new MemoryStream(new byte[1234]) },
                new BuilderAttachment { FileName = "b.pdf", ContentType = "application/pdf", Open = () => unseekable },
                new BuilderAttachment { FileName = "c.eml", ContentType = "message/rfc822", Open = () => new MemoryStream("Subject: c\r\n\r\nbody\r\n"u8.ToArray()) },
            ],
        }.ToBytes();
        var parts = MimeMessage.Parse(bytes).Root.Walk().Where(p => p.FileName is not null).ToDictionary(p => p.FileName!);
        parts["a.pdf"].ContentDisposition!["size"].Should().Be("1234", "the size of the file, not of its base64 form");
        parts["b.pdf"].ContentDisposition!["size"].Should().BeNull("a stream that cannot say its length is not read twice");
        parts["c.eml"].ContentDisposition!["size"].Should().Be("20");
    }

    private sealed class NonSeekable(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }

    [Fact]
    public void An_attached_message_is_one_file_and_its_insides_are_not_this_messages_files()
    {
        var inner = new MessageBuilder
        {
            From = new MailboxAddress(null, "an@doitac.test"), MessageId = "o2@doitac.test", Subject = "Hoá đơn", TextBody = "inner body",
            Attachments = [new BuilderAttachment { FileName = "hoá-đơn.pdf", ContentType = "application/pdf", Open = () => new MemoryStream("%PDF-1.4"u8.ToArray()) }],
        }.ToBytes();
        var outer = new MessageBuilder
        {
            From = new MailboxAddress(null, "minh@bluemail.test"), MessageId = "f3@bluemail.test", TextBody = "outer body",
            Attachments = [new BuilderAttachment { FileName = "Hoá đơn.eml", ContentType = "message/rfc822", Open = () => new MemoryStream(inner) }],
        }.ToBytes();

        var parsed = MimeMessage.Parse(outer);
        var facts = BlueMail.MailStore.MessageFacts.Extract(parsed, new MemoryStream(outer));
        facts.Attachments.Should().ContainSingle().Which.FileName.Should().Be("Hoá đơn.eml");
        facts.HasAttachments.Should().BeTrue();
        parsed.Root.WalkOwn().Should().NotContain(e => e.FileName == "hoá-đơn.pdf");
        parsed.Root.Walk().Should().Contain(e => e.FileName == "hoá-đơn.pdf", "the full walk still sees inside (scanning)");
    }

    [Fact]
    public void An_original_that_is_not_valid_8bit_goes_as_an_eml_file_in_base64()
    {
        var original = "Subject: a\n\nbare LF\n";
        var bytes = new MessageBuilder
        {
            From = new MailboxAddress(null, "minh@bluemail.test"), MessageId = "f2@bluemail.test", TextBody = "x",
            Attachments = [new BuilderAttachment { FileName = "a.eml", ContentType = "message/rfc822", Open = () => new MemoryStream(Encoding.ASCII.GetBytes(original)) }],
        }.ToBytes();

        var msg = MimeMessage.Parse(bytes);
        var part = msg.Root.Walk().Single(p => p.FileName == "a.eml");
        part.MediaType.Should().Be("application/octet-stream");
        Encoding.ASCII.GetString(part.ReadDecodedBody(new MemoryStream(bytes))).Should().Be(original);
    }

    [Fact]
    public void Smtputf8_needed_only_for_international_addresses()
    {
        new MessageBuilder { From = new MailboxAddress("Ân", "an@x.test"), MessageId = "a@x" }.RequiresSmtpUtf8.Should().BeFalse();
        new MessageBuilder { From = new MailboxAddress(null, "ân@x.test"), MessageId = "a@x" }.RequiresSmtpUtf8.Should().BeTrue();
    }
}

public class AddressParserRegressionTests
{
    [Theory]
    [InlineData("=?utf-8?Q?john@x.test?= <john@x.test>", "john@x.test", "john@x.test")]
    [InlineData("=?utf-8?Q?Nguy=E1=BB=85n,_An?= <an@x.test>", "Nguyễn, An", "an@x.test")]
    [InlineData("=?iso-8859-1?Q?M=FCller_(Einkauf)?= <m@x.test>", "Müller (Einkauf)", "m@x.test")]
    [InlineData("=?utf-8?q?B=C3=A1n_h=C3=A0ng:_mi=E1=BB=81n_B=E1=BA=AFc;?= <s@x.test>", "Bán hàng: miền Bắc;", "s@x.test")]
    [InlineData("=?utf-8?Q?[H=E1=BB=87_th=E1=BB=91ng]?= IT <s@x.test>", "[Hệ thống] IT", "s@x.test")]
    public void Signs_left_plain_in_an_encoded_name_do_not_take_it_apart(string input, string name, string address)
    {
        // RFC 2047 5(3) wants them encoded, many senders do not; programs show the decoded name.
        AddressParser.Parse(input).Should().Equal(new MailboxAddress(name, address));
        AddressParser.Parse(input + ", b@y.test").Should().HaveCount(2);
    }

    [Theory]
    [InlineData("john@x.test <john@x.test>", "john@x.test")]
    [InlineData("John Doe john@x.test <john@x.test>", "John Doe john@x.test")]
    [InlineData("Sales @ ACME <john@x.test>", "Sales @ ACME")]
    [InlineData("[JIRA] An Le[2] <john@x.test>", "[JIRA] An Le[2]")]
    [InlineData("An (home)Le <john@x.test>", "An Le")]
    public void An_unquoted_name_is_kept_as_it_was_written(string input, string name) =>
        AddressParser.Parse(input).Should().Equal(new MailboxAddress(name, "john@x.test"));

    [Theory]
    [InlineData("<=?utf-8?Q?a@bank.test>,b?=@evil.test>")]
    [InlineData("=?utf-8?Q?a<a@bank.test>?= <x@evil.test>")]
    public void An_encoded_word_does_not_hide_the_brackets_of_an_address(string input) =>
        AddressParser.Parse(input)[0].Address.Should().Contain("bank.test", "the first address in brackets is read, as before");

    // docs/08 BUG-011: found by fuzzing (mime-36). A stray ')' or ']' produced an empty atom and an endless loop.
    [Theory]
    [InlineData("An)Nguyen <an@doitac.test>", "an@doitac.test")]
    [InlineData("]x <b@y.test>", "b@y.test")]
    [InlineData(")))) c@z.test", "c@z.test")]
    public async Task Stray_closing_brackets_do_not_hang(string input, string address)
    {
        // Its own thread, not the pool: a busy machine (other suites running) must not delay the start past the limit.
        var parse = Task.Factory.StartNew(() => AddressParser.Parse(input), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        (await Task.WhenAny(parse, Task.Delay(TimeSpan.FromSeconds(30)))).Should().BeSameAs(parse, "parsing must terminate");
        (await parse).Select(a => a.Address).Should().Contain(a => a.EndsWith(address, StringComparison.Ordinal));
    }
}

public class DateParserRegressionTests
{
    [Theory]
    [InlineData("Tue, 5 Nov 2026 10:00:00 +07:00", 7 * 60)]
    [InlineData("Tue, 5 Nov 2026 10:00:00 -03:30", -(3 * 60 + 30))]
    [InlineData("Tue, 5 Nov 2026 10:00:00 GMT+0700", 7 * 60)]
    [InlineData("Tue, 5 Nov 2026 10:00:00 UTC-05:00 (EST)", -5 * 60)]
    [InlineData("Tue, 5 Nov 2026 10:00:00 +07", 7 * 60)]
    [InlineData("Tue, 5 Nov 2026 10:00:00 +0700", 7 * 60)]
    [InlineData("Tue, 5 Nov 2026 10:00:00 -0000", 0)]
    [InlineData("Tue, 5 Nov 2026 10:00:00 GMT", 0)]
    [InlineData("Tue, 5 Nov 2026 10:00:00 +7x", 0)]
    [InlineData("Tue, 5 Nov 2026 10:00:00 +", 0)]
    public void Zones_written_with_a_colon_or_after_gmt_are_read(string input, int minutes) =>
        DateParser.Parse(input).Should().Be(new DateTimeOffset(2026, 11, 5, 10, 0, 0, TimeSpan.FromMinutes(minutes)));

    /// <summary>Scripts and devices write these in Date: read as no date, the mail had no sent time and counted as spam-like.</summary>
    [Theory]
    [InlineData("2026-11-05T10:00:00+07:00", 7 * 60)]
    [InlineData("2026-11-05T10:00:00.123Z", 0)]
    [InlineData("2026-11-05T10:00-0330", -(3 * 60 + 30))]
    [InlineData("2026-11-05 10:00:00 +0700", 7 * 60)]
    [InlineData("2026-11-05 10:00:00+07", 7 * 60)]
    [InlineData("2026-11-05 10:00:00", 0)]
    [InlineData("Thu, 5-Nov-2026 10:00:00 +0700", 7 * 60)]
    [InlineData("05-Nov-26 10:00:00 GMT", 0)]
    [InlineData("Thu Nov  5 10:00:00 2026", 0)]
    [InlineData("Thu Nov 5 10:00:00 +07 2026", 7 * 60)]
    [InlineData("Thu Nov  5 10:00:00 EST 2026", -5 * 60)]
    [InlineData("Thu Nov  5 10:00:00 2026 +0700", 7 * 60)]
    public void Dates_of_iso_8601_and_of_unix_programs_are_read(string input, int minutes) =>
        DateParser.Parse(input).Should().Be(new DateTimeOffset(2026, 11, 5, 10, 0, 0, TimeSpan.FromMinutes(minutes)));

    [Theory]
    [InlineData("2026-11-05")]
    [InlineData("2026-13-05T10:00:00Z")]
    [InlineData("2026-00-05T10:00:00Z")]
    [InlineData("2026-11-31T10:00:00Z")]
    [InlineData("2026-11-05T")]
    [InlineData("2026-11-05TT Z Z")]
    [InlineData("5-Nov 10:00:00 +0700")]
    [InlineData("--- 10:00:00 +0700")]
    [InlineData("Nov 5 10:00:00")]
    public void Half_dates_are_none(string input) => DateParser.Parse(input).Should().BeNull();

    // docs/08 BUG-012: found by fuzzing (mime-9531). Out-of-range years threw ArgumentOutOfRangeException.
    [Theory]
    [InlineData("1 Jan 0000 00:00 +0000")]
    [InlineData("31 Dec 99999 23:59 -0000")]
    [InlineData("1 Jan 0001 00:00 +1400")]   // would be before 0001-01-01 in UTC
    [InlineData("31 Dec 9999 23:59 -1400")]  // would be after 9999-12-31 in UTC
    public void Unrepresentable_dates_are_null_not_exceptions(string input) => DateParser.Parse(input).Should().BeNull();
}

public class HtmlToTextRegressionTests
{
    [Theory]
    [InlineData("<p>I <3 you, 5 < 6 and 7 > 2</p><p>next</p>", "I <3 you, 5 < 6 and 7 > 2\n\nnext")]
    [InlineData("<p>price < 100</p>", "price < 100")]
    [InlineData("<html><head><title>a < b</title></head><body>text</body></html>", "text")]
    [InlineData("<style>/* a < b */ p{}</style><p>text</p>", "text")]
    [InlineData("<script>for (i = 0; i<n; i++) { x = '<!--'; }</script>text", "text")]
    [InlineData("<html><head><meta charset=utf-8><title>t</title><body><p>text</p></body></html>", "text")]
    [InlineData("<a href=\"x\" title=\"1 > 0\">link</a> <img alt='a>b' src=x>end", "link end")]
    [InlineData("<a title=\"open>link</a> end", "link end")]
    [InlineData("<STYLE>p{}</STYLE >text<script>never closed <p>x</p>", "text")]
    public void Text_beside_signs_that_are_no_tags_is_kept(string html, string text) => HtmlToText.Convert(html).Should().Be(text);
}

public class CharsetRegressionTests
{
    // docs/08 BUG-013: found by fuzzing (mime-headers-7177). "utf-7" threw NotSupportedException.
    [Fact]
    public void Utf7_is_treated_as_unknown_charset()
    {
        Charsets.GetEncoding("utf-7").Should().BeNull("UTF-7 is disabled in .NET and is a known XSS vector");
        EncodedWords.Decode("=?utf-7?Q?abc?=").Should().Be("abc");
        Charsets.Decode("Grüße"u8.ToArray(), "UTF-7").Should().Be("Grüße");
    }

    [Theory]
    [InlineData("iso-2022-kr", "\u001b$)C\u000e>H3gGO<<?d\u000f abc", "안녕하세요 abc")]
    [InlineData("hz-gb-2312", "~{<:Ky2;~} hi", "己所不 hi")]
    public void Charsets_that_write_other_scripts_in_ascii_bytes_are_decoded(string charset, string bytes, string text) =>
        Charsets.Decode(Encoding.ASCII.GetBytes(bytes), charset).Should().Be(text);

    [Theory]
    [InlineData("cp932", "shift_jis", "①高橋様")]
    [InlineData("ms932", "shift_jis", "日本語")]
    [InlineData("Windows-31J", "shift_jis", "日本語")]
    [InlineData("cp949", "ks_c_5601-1987", "안녕하세요")]
    [InlineData("ms949", "ks_c_5601-1987", "안녕하세요")]
    [InlineData("windows-949", "ks_c_5601-1987", "안녕하세요")]
    [InlineData("UHC", "ks_c_5601-1987", "안녕하세요")]
    [InlineData("ms936", "gbk", "您好")]
    [InlineData("cp950", "big5", "您好")]
    [InlineData("iso-2022-jp-ms", "iso-2022-jp", "日本語")]
    [InlineData("iso-2022-jp-2", "iso-2022-jp", "日本語")]
    [InlineData("cp50221", "iso-2022-jp", "日本語")]
    [InlineData("cp1253", "windows-1253", "Καλημέρα")]
    [InlineData("cp1254", "windows-1254", "değiştirildi")]
    [InlineData("iso8859-9", "iso-8859-9", "değiştirildi")]
    [InlineData("cp1255", "windows-1255", "שלום")]
    [InlineData("cp1257", "windows-1257", "ačiū")]
    [InlineData("iso8859-5", "iso-8859-5", "Привет")]
    [InlineData("iso8859-7", "iso-8859-7", "Καλημέρα")]
    [InlineData("iso8859-15", "iso-8859-15", "10 €")]
    [InlineData("win-1251", "windows-1251", "Привет")]
    [InlineData("koi8_r", "koi8-r", "Привет")]
    [InlineData("cp874", "windows-874", "สวัสดี")]
    public void Names_mail_programs_use_for_a_charset_are_known(string label, string charset, string text) =>
        Charsets.Decode(Charsets.GetEncoding(charset)!.GetBytes(text), label).Should().Be(text);

    [Theory]
    [InlineData("iso-8859-1")]
    [InlineData("us-ascii")]
    [InlineData("ANSI_X3.4-1968")]
    [InlineData(null)]
    public void Text_of_windows_programs_under_the_label_of_a_smaller_charset_keeps_its_signs(string? label)
    {
        // Browsers and mail programs read "iso-8859-1" as windows-1252 (WHATWG Encoding, names and labels): 0x80-0x9F are quotes,
        // dashes and the euro there, and control characters nobody writes in ISO 8859-1.
        const string text = "It’s “10 €” – café";
        var bytes = Charsets.GetEncoding("windows-1252")!.GetBytes(text);
        Charsets.Decode(bytes, label).Should().Be(text);
        var message = MimeMessage.Parse(new MemoryStream([.. Encoding.ASCII.GetBytes((label is null ? "" : $"Content-Type: text/plain; charset={label}\r\n") + "Subject: "),
            .. bytes, .. "\r\n\r\n"u8, .. bytes]));
        message.Subject.Should().Be(text);
    }

    // docs/08 BUG-157: every label a stranger wrote stayed in a process-wide cache for good.
    [Fact]
    public void Charset_labels_from_strangers_do_not_grow_the_cache_without_bound()
    {
        for (var i = 0; i < 10_000; i++)
        {
            EncodedWords.Decode($"=?x-junk-{i}-{Guid.NewGuid():N}?Q?abc?=").Should().Be("abc");
        }

        Charsets.CachedLabels.Should().BeLessThanOrEqualTo(Charsets.MaxCachedLabels);
        Charsets.GetEncoding("windows-1251")!.GetString([0xC4]).Should().Be("Д", "a known charset still resolves once the cache is full");
    }

    // docs/08 BUG-332: the count was bounded, the length was not (a Content-Type charset parameter has none).
    [Fact]
    public void Charset_labels_longer_than_any_charset_name_are_not_looked_up_or_remembered()
    {
        Charsets.GetEncoding("extended_unix_code_packed_format_for_japanese").Should().NotBeNull("the longest name .NET knows still resolves");
        var huge = "x" + new string('a', 20_000);
        var before = Charsets.CachedLabels;
        Charsets.GetEncoding(huge).Should().BeNull();
        Charsets.CachedLabels.Should().BeLessThanOrEqualTo(before, "a label no charset has is not remembered");
        Charsets.Decode("hello"u8.ToArray(), huge).Should().Be("hello", "text under such a label is still read");
    }
}
