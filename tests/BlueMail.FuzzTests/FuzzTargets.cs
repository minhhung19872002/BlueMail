using System.Text;
using System.Net;
using BlueMail.Auth;
using BlueMail.Dkim;
using BlueMail.Dns;
using BlueMail.MailStore;
using BlueMail.Mime;
using BlueMail.Protocols.Smtp;
using BlueMail.Scanner;

namespace BlueMail.FuzzTests;

/// <summary>
/// Fuzz targets for every parser that reads data from the Internet (PROMPT 8.1). A target may throw only the
/// exception types listed in <see cref="Expected"/>; anything else, a hang or runaway memory is a bug.
/// </summary>
public static class FuzzTargets
{
    public sealed record Target(string Name, Action<byte[]> Run, Type[] Expected);

    private static readonly BlueMailScanner Scanner = new(ScannerPolicy.Default with { MaxUncompressedBytes = 64 * 1024 * 1024, MaxInspectBytes = 4 * 1024 * 1024 });

    public static readonly IReadOnlyList<Target> All =
    [
        new("mime", Mime, []),
        new("mime-headers", MimeHeaders, []),
        new("dns", d => DnsWire.Decode(d), [typeof(DnsFormatException)]),
        new("dkim", Dkim, [typeof(InvalidDataException)]),
        new("scanner", d => Scanner.ScanAsync(new MemoryStream(d), "fuzz.bin").GetAwaiter().GetResult(), []),
        new("smtp", Smtp, []),
        new("text", Text, []),
        new("imap", Imap, [typeof(BlueMail.Protocols.Imap.ImapProtocolException)]),
        new("auth-results", AuthResults, []),
        new("icalendar", ICalendarEvent, []),
        new("search", SearchQuery, [typeof(BlueMail.MailStore.Search.SearchSyntaxException)]),
        new("contacts", Contacts, []),
        new("inbound", Inbound, []),
        new("html", Html, []),
        new("records", Records, []),
        new("spam", Spam, []),
        new("smime", Smime, []),
        new("fetch", Fetch, []),
        new("mbox", MboxFile, []),
    ];

    /// <summary>
    /// What IMAP FETCH and URLFETCH build from a stored message of a stranger: envelope, body structures, and every section a
    /// program may ask for. A throw here would make the message (and the whole FETCH) unreadable in the mail program.
    /// </summary>
    private static void Fetch(byte[] data)
    {
        var f = new BlueMail.Imap.ImapMessageFormat(data);
        using var w = new BlueMail.Protocols.Imap.ImapResponseWriter(Stream.Null);
        f.Envelope(w);
        f.BodyStructure(w, false);
        f.BodyStructure(w, true);
        foreach (var part in (string[])["", "1", "2", "3", "1.1", "1.2", "2.1", "2.2", "1.1.1", "2.1.1"])
        {
            var dot = part.Length == 0 ? "" : part + ".";
            foreach (var section in (string[])[part, dot + "HEADER", dot + "TEXT", dot + "MIME", dot + "HEADER.FIELDS (FROM SUBJECT)", dot + "HEADER.FIELDS.NOT (FROM)"])
            {
                if (f.Section(section) is { } bytes && bytes.Length > data.Length + 4)
                {
                    throw new InvalidOperationException($"fetch: section '{section}' has {bytes.Length} of {data.Length} bytes");
                }
            }

            var decoded = f.Binary(part, out _);
            _ = f.PartStructure(w, part);
            _ = f.PartStructure(w, part, decoded);
        }

        if (data.Length < 4096)
        {
            var text = Encoding.UTF8.GetString(data);
            _ = BlueMail.Imap.ImapUrl.TryParse(text);
            _ = BlueMail.Imap.ImapUrl.TryParse("imap://an@bluemail.test/INBOX;UIDVALIDITY=1/;UID=7/;SECTION=1.2/;PARTIAL=0.10;EXPIRE=2026-12-31T00:00:00Z;URLAUTH=" + text);
        }
    }

    /// <summary>An uploaded mbox file: every entry stays within the limit and the reader always ends.</summary>
    private static void MboxFile(byte[] data)
    {
        const int Max = 64 * 1024;
        Read().GetAwaiter().GetResult();
        async Task Read()
        {
            long last = -1;
            await foreach (var entry in Mbox.ReadAsync(new MemoryStream(data), Max, () => new MemoryStream(), default))
            {
                await using var body = entry.Body;
                if (entry.Offset < last || (!entry.TooLarge && body is { Length: > Max + 2 }))
                {
                    throw new InvalidOperationException($"mbox: entry at {entry.Offset} after {last}, {body?.Length} bytes");
                }

                last = entry.Offset;
            }
        }
    }

    private static readonly Lazy<(BlueMail.UnitTests.SecureMail.TestPki Pki, System.Security.Cryptography.X509Certificates.X509Certificate2 Reader)> SmimePki =
        new(() =>
        {
            var pki = new BlueMail.UnitTests.SecureMail.TestPki("BlueMail Fuzz");
            return (pki, pki.Person("an@bluemail.test"));
        });

    /// <summary>Signed, encrypted (CBC and GCM), signed-then-encrypted messages and a CRL, made with a fresh test PKI.</summary>
    internal static List<byte[]> SmimeSeeds()
    {
        var (pki, an) = SmimePki.Value;
        var lan = pki.Person("lan@doitac.test");
        var entity = Encoding.UTF8.GetBytes("Content-Type: text/plain; charset=utf-8\r\n\r\nKính gửi anh An, báo giá đính kèm.\r\n");
        byte[] Message(byte[] e) => [.. "From: lan@doitac.test\r\nTo: an@bluemail.test\r\nSubject: x\r\nMIME-Version: 1.0\r\n"u8.ToArray(), .. e];
        var signed = BlueMail.Smime.SmimeCms.Sign(entity, lan, [pki.Intermediate, pki.Root]);
        return
        [
            Message(signed),
            Message(BlueMail.Smime.SmimeCms.Encrypt(entity, [an], gcm: false)),
            Message(BlueMail.Smime.SmimeCms.Encrypt(entity, [an], gcm: true)),
            Message(BlueMail.Smime.SmimeCms.Encrypt(signed, [an, lan], gcm: false)),
            pki.Crl([lan]),
        ];
    }

    /// <summary>
    /// S/MIME from outside (D44): open the message (decrypt with the reader's key, verify signatures and the chain), and read the
    /// input as a CRL and as an OCSP answer (both come from the sender's revocation servers). Errors are results, never exceptions.
    /// </summary>
    private static void Smime(byte[] data)
    {
        var (pki, an) = SmimePki.Value;
        var trust = new BlueMail.Smime.SmimeTrust
        {
            UseSystemRoots = false,
            OrganisationRoots = [pki.Root],
            Revocation = (_, _, _) => Task.FromResult(BlueMail.Smime.RevocationResult.Good),
            Now = new DateTimeOffset(2026, 12, 15, 0, 0, 0, TimeSpan.Zero),
        };
        _ = BlueMail.Smime.SmimeCms.OpenAsync(data, [an], trust, "lan@doitac.test").GetAwaiter().GetResult();
        _ = BlueMail.Smime.RevocationChecker.ReadCrl(data, an, pki.Intermediate, DateTimeOffset.UtcNow);
        _ = BlueMail.Smime.RevocationChecker.ReadOcspResponse(data, an, pki.Intermediate, DateTimeOffset.UtcNow);
    }

    private static readonly BlueMail.Antispam.InMemoryBayesModel SpamModel = TrainedModel();

    private static BlueMail.Antispam.InMemoryBayesModel TrainedModel()
    {
        var m = new BlueMail.Antispam.InMemoryBayesModel(BlueMail.Antispam.BayesScope.Global);
        for (var i = 0; i < 300; i++)
        {
            m.Learn(BlueMail.Antispam.Tokenizer.Tokens($"free money now click here winner prize {i % 7} khuyến mãi trúng thưởng"), spam: true);
            m.Learn(BlueMail.Antispam.Tokenizer.Tokens($"meeting agenda report quarter budget {i % 5} họp báo cáo ngân sách"), spam: false);
        }

        return m;
    }

    /// <summary>
    /// What MX does with every incoming message before delivery: parse, pull the HTML facts, tokenize, classify with Bayes,
    /// score with the rules. A stranger's message must never throw here (MX would answer 451 and the sender retry forever).
    /// </summary>
    private static void Spam(byte[] data)
    {
        using var s = new MemoryStream(data);
        var m = MimeMessage.Parse(s, MimeLimits.Default with { MaxDepth = 20, MaxParts = 500 });
        var facts = MessageFacts.Extract(m, s);
        var htmlPart = m.Root.Walk().FirstOrDefault(p => p.IsLeaf && !p.IsAttachment && p.MediaType == "text/html");
        var html = htmlPart is not null && htmlPart.BodyLength < 1_000_000 ? htmlPart.ReadText(s) : null;
        var (links, images) = BlueMail.Application.Features.Antispam.SpamInputs.HtmlFacts(html);
        var input = new BlueMail.Antispam.SpamInput
        {
            RemoteIp = IPAddress.Parse("192.0.2.7"),
            Helo = "mail.fuzz.test",
            Spf = "softfail",
            Dkim = [("fail", "fuzz.test")],
            FromAddress = m.From.FirstOrDefault()?.Address,
            FromName = m.From.FirstOrDefault()?.Name,
            ReplyTo = m.ReplyTo.FirstOrDefault()?.Address,
            Subject = m.Subject,
            Date = m.Date,
            HasMessageId = m.MessageId is not null,
            TextBody = facts.BodyText,
            HtmlBody = html,
            Images = images,
            Links = links,
            OurDomains = ["bluemail.test"],
            OurHostname = "mx.bluemail.test",
            SenderDomainFirstSeen = true,
            Now = new DateTimeOffset(2026, 12, 15, 0, 0, 0, TimeSpan.Zero),
        };
        var tokens = BlueMail.Antispam.SpamTokens.Of(input).ToList();
        var bayes = BlueMail.Antispam.Bayes.Classify(tokens, [SpamModel]);
        var verdict = BlueMail.Antispam.SpamRules.Score(input, bayes);
        if (double.IsNaN(verdict.Score) || double.IsInfinity(verdict.Score))
        {
            throw new InvalidOperationException("spam: score " + verdict.Score);
        }
    }

    /// <summary>
    /// DNS text a stranger publishes: SPF (evaluated through a resolver whose every TXT answer is the input, so includes,
    /// redirects, macros and the lookup limit are all reached), DMARC, a DKIM key, an MTA-STS policy, TLS-RPT and DMARC rua lists.
    /// </summary>
    private static void Records(byte[] data)
    {
        var text = Encoding.UTF8.GetString(data);
        if (DmarcRecord.Parse(text) is { } dmarc)
        {
            _ = BlueMail.Outbound.DmarcReportSender.Targets(dmarc.Rua);
        }

        _ = DkimKey.Parse(text);
        _ = BlueMail.Outbound.StsPolicy.Parse(text, "fuzz");
        _ = BlueMail.Outbound.TlsReportSender.ParseRua(text);
        var spf = text.StartsWith("v=spf1", StringComparison.OrdinalIgnoreCase) ? text : "v=spf1 " + text;
        _ = new SpfEvaluator(new EchoSpfDns(spf)).CheckAsync(IPAddress.Parse("192.0.2.7"), "an@fuzz.test", "mail.fuzz.test").GetAwaiter().GetResult();
    }

    private sealed class EchoSpfDns(string txt) : ISpfDns
    {
        public Task<(DnsStatus Status, IReadOnlyList<string> Records)> TxtAsync(string name, CancellationToken ct) =>
            Task.FromResult((DnsStatus.Ok, (IReadOnlyList<string>)[txt]));

        public Task<(DnsStatus Status, IReadOnlyList<IPAddress> Addresses)> AddressesAsync(string name, System.Net.Sockets.AddressFamily family, CancellationToken ct) =>
            Task.FromResult((DnsStatus.Ok, (IReadOnlyList<IPAddress>)[family == System.Net.Sockets.AddressFamily.InterNetworkV6 ? IPAddress.IPv6Loopback : IPAddress.Parse("192.0.2.1")]));

        public Task<(DnsStatus Status, IReadOnlyList<string> Hosts)> MxAsync(string name, CancellationToken ct) =>
            Task.FromResult((DnsStatus.Ok, (IReadOnlyList<string>)["mx." + name]));

        public Task<(DnsStatus Status, IReadOnlyList<string> Names)> PtrAsync(IPAddress address, CancellationToken ct) =>
            Task.FromResult((DnsStatus.Ok, (IReadOnlyList<string>)["mail.fuzz.test", "x." + txt.Length + ".fuzz.test"]));
    }

    /// <summary>
    /// An invitation from outside (RFC 5545): parsed, and its RRULE expanded over 50 years the way the calendar view and the
    /// free/busy check do. Never throws; expansion stays within its cap.
    /// </summary>
    private static void ICalendarEvent(byte[] data)
    {
        var e = BlueMail.Application.Features.Calendar.ICalendar.Parse(Encoding.UTF8.GetString(data));
        if (e?.Start is not { } start)
        {
            return;
        }

        var rule = BlueMail.Application.Features.Calendar.RecurrenceRule.Parse(e.RecurrenceRule);
        var duration = e.End is { } end && end > start ? end - start : TimeSpan.FromHours(1);
        var zone = BlueMail.Application.Features.Calendar.CalendarLimits.Zone(e.TimeZone);
        var to = start.Year < 9900 ? start.AddYears(50) : DateTimeOffset.MaxValue.AddDays(-2);
        var occurrences = BlueMail.Application.Features.Calendar.Recurrence.Expand(start, duration, rule, zone, start, to, e.ExceptionDates);
        if (occurrences.Count > BlueMail.Application.Features.Calendar.Recurrence.MaxOccurrences)
        {
            throw new InvalidOperationException($"icalendar: {occurrences.Count} occurrences");
        }
    }

    /// <summary>
    /// The MX's removal of forged Authentication-Results (RFC 8601 5) on arbitrary messages: never throws, never adds bytes,
    /// keeps the message unchanged when nothing was removed, and the body after the header block untouched.
    /// </summary>
    private static void AuthResults(byte[] data)
    {
        // Half the inputs get a forged field in front so the removal path is reached often.
        var input = data.Length > 0 && (data[0] & 1) == 1 ? [.. "Authentication-Results: mx.fuzz.test; spf=pass\r\n"u8.ToArray(), .. data] : data;
        var output = new MemoryStream();
        var removed = AuthenticationResults.CopyWithoutForgedAsync(new MemoryStream(input), output, "mx.fuzz.test", default).GetAwaiter().GetResult();
        var result = output.ToArray();
        if (removed == 0 ? !result.AsSpan().SequenceEqual(input) : result.Length >= input.Length)
        {
            throw new InvalidOperationException($"auth-results: {removed} removed, {input.Length} -> {result.Length} bytes");
        }
    }

    private sealed class AcceptAll : ISmtpHandler
    {
        public ValueTask<SmtpReply?> OnConnectAsync(SmtpEnvelope s, CancellationToken ct) => ValueTask.FromResult<SmtpReply?>(null);
        public ValueTask<SmtpReply?> OnMailFromAsync(SmtpEnvelope s, SmtpPath f, CancellationToken ct) => ValueTask.FromResult<SmtpReply?>(null);
        public ValueTask<SmtpReply?> OnRecipientAsync(SmtpEnvelope s, SmtpPath r, CancellationToken ct) => ValueTask.FromResult<SmtpReply?>(null);

        public ValueTask<SmtpReply> OnMessageAsync(SmtpEnvelope s, Stream m, CancellationToken ct)
        {
            m.CopyTo(Stream.Null);
            return ValueTask.FromResult(SmtpReply.Ok);
        }
    }

    /// <summary>Client bytes in, replies discarded: line framing, DATA dot handling, BDAT, state machine.</summary>
    private sealed class ScriptStream(byte[] input) : Stream
    {
        private readonly MemoryStream _in = new(input);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _in.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { }
    }

    private static readonly byte[] SmtpPrefix = "EHLO fuzz.test\r\nMAIL FROM:<a@b.test>\r\nRCPT TO:<c@d.test>\r\n"u8.ToArray();

    private static void Smtp(byte[] data)
    {
        // Half the inputs start inside a transaction so DATA/BDAT paths are reached often; the byte that says so is not sent.
        var input = data.Length > 0 && (data[0] & 1) == 1 ? [.. SmtpPrefix, .. data[1..]] : data;
        var session = new SmtpServerSession(new SmtpServerOptions { Hostname = "mx.fuzz.test", MaxMessageBytes = 1024 * 1024, MaxCommandLineBytes = 1024 },
            new AcceptAll(), new SmtpEnvelope { RemoteAddress = IPAddress.Loopback });
        new SmtpTransport(new ScriptStream(input), session, new SmtpTransportOptions { CommandTimeout = TimeSpan.FromSeconds(5), DataTimeout = TimeSpan.FromSeconds(5) },
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance).RunAsync(default).GetAwaiter().GetResult();
    }

    /// <summary>Server responses through the shared IMAP reader and parser (Phase 10); only ImapProtocolException may escape.</summary>
    private static void Imap(byte[] data)
    {
        var reader = new BlueMail.Protocols.Imap.ImapReader(new MemoryStream(data), new BlueMail.Protocols.Imap.ImapReaderOptions { SpoolThreshold = 4096 });
        while (reader.ReadLineAsync(null, default).GetAwaiter().GetResult() is { } line)
        {
            using var r = BlueMail.Protocols.Imap.ImapResponseParser.Parse(line);
            if (r.Kind == "FETCH" && r.Data.Count > 2)
            {
                _ = BlueMail.Protocols.Imap.ImapClient.ParseFetch(r.Data[2].AsList());
            }

            _ = BlueMail.Protocols.Imap.ModifiedUtf7.Decode(r.Text);
            line.Dispose();
        }
    }

    private static readonly BlueMail.MailStore.Search.SearchMatcher Matcher = new(BlueMail.MailStore.Search.LatinTextFolder.Instance, ["minh@bluemail.test"]);

    private static readonly BlueMail.MailStore.Search.SearchSubject Sample = new()
    {
        Subject = "Hợp đồng số 12 - Báo giá",
        From = new MailboxAddress("Nguyễn Văn An", "an@acme.vn"),
        To = [new MailboxAddress("Minh", "minh@bluemail.test")],
        DeliveredTo = ["minh@bluemail.test"],
        FileNames = ["BaoCao_Q4.xlsx"],
        HasAttachments = true,
        ListId = "news.acme.vn",
        RfcMessageId = "abc@acme.vn",
        ReceivedAt = new DateTimeOffset(2026, 11, 20, 3, 0, 0, TimeSpan.Zero),
        Size = 3 << 20,
        SystemLabels = ["INBOX"],
        UserLabels = ["Dự án/Q4"],
        IndexSubject = SearchText.Prepare("Hợp đồng số 12 - Báo giá"),
        IndexPeople = SearchText.Prepare("Nguyễn Văn An an@acme.vn"),
        IndexFiles = SearchText.Prepare("BaoCao_Q4.xlsx"),
        IndexBody = SearchText.Prepare("Kính gửi anh Minh, bên em gửi báo giá. 合同已经签署"),
    };

    /// <summary>A search box or filter criteria (user input, also stored filters): a query that parses must translate to
    /// SQL and evaluate against a message without any other exception (the API would answer 500).</summary>
    private static void SearchQuery(byte[] data)
    {
        var node = BlueMail.MailStore.Search.SearchParser.Parse(Encoding.UTF8.GetString(data),
            new BlueMail.MailStore.Search.SearchContext(TimeZoneInfo.Utc, new DateTimeOffset(2026, 12, 15, 0, 0, 0, TimeSpan.Zero)));
        if (node is null)
        {
            return;
        }

        _ = BlueMail.MailStore.Search.SearchSql.Translate(node, ["minh@bluemail.test"]);
        _ = Matcher.Matches(node, Sample);
    }

    /// <summary>An uploaded address book (.vcf or .csv, Google/Outlook exports): read, write what was read, read that again.</summary>
    private static void Contacts(byte[] data)
    {
        var text = Encoding.UTF8.GetString(data);
        var cards = BlueMail.Application.Features.Contacts.VCard.Read(text);
        var rows = BlueMail.Application.Features.Contacts.ContactCsv.Read(text);
        _ = BlueMail.Application.Features.Contacts.VCard.Read(BlueMail.Application.Features.Contacts.VCard.Write(cards.Concat(rows)));
        _ = BlueMail.Application.Features.Contacts.ContactCsv.Read(BlueMail.Application.Features.Contacts.ContactCsv.Write(cards.Concat(rows)));
    }

    /// <summary>What strangers send that BlueMail reads beyond the MIME layer: DMARC/TLS-RPT aggregate reports, ARF/DSN
    /// feedback, booking markup, List-Unsubscribe, and pages behind link previews. Each reader turns bad input into "none".</summary>
    private static void Inbound(byte[] data)
    {
        _ = BlueMail.Application.Features.Sending.AggregateReportParser.Parse(data);
        _ = BlueMail.Application.Features.Sending.ReportParser.Parse(data);
        var text = Encoding.UTF8.GetString(data);
        _ = BlueMail.Application.Features.Calendar.ReservationParser.Parse(text, TimeZoneInfo.Utc);
        _ = BlueMail.Application.Features.Mail.LinkPreviewParser.Parse(text, new Uri("https://tin.example.vn/bai-viet"));
        var cut = text.IndexOf('\n', StringComparison.Ordinal);
        var unsubscribe = BlueMail.Application.Features.Mail.UnsubscribeOptions.Parse(cut < 0 ? text : text[..cut], cut < 0 ? null : text[(cut + 1)..]);
        // ParseMailto is only given what Parse found (it starts with "mailto:"), as in UnsubscribeHandler.
        _ = BlueMail.Application.Features.Mail.UnsubscribeHandler.ParseMailto(unsubscribe.Mailto ?? "mailto:");
        _ = BlueMail.Application.Features.Mail.UnsubscribeHandler.ParseMailto("mailto:" + text);
    }

    /// <summary>
    /// A stranger's HTML as the reading pane gets it (remote content not allowed): no script, event handler or javascript:
    /// URL may survive, and nothing may load from outside except through the image proxy (no tracking pixel, no CSS url());
    /// data: URLs are inside the message and load nothing.
    /// A violation throws InvalidOperationException, which this target does not expect.
    /// </summary>
    private static void Html(byte[] data)
    {
        const string Proxy = "https://mail.test/api/v1/mail/img/";
        const string Cid = "https://mail.test/api/v1/mail/p/T";
        var result = BlueMail.Application.Features.Mail.MailHtml.Sanitize(Encoding.UTF8.GetString(data), _ => Cid, u => Proxy + u.Length, false);
        if (data.Length < 20_000)
        {
            // Our writer (BUG-481) must give what the library's gives: the cleaned text is what the browser parses again.
            var sanitizer = new Ganss.Xss.HtmlSanitizer();
            var html = Encoding.UTF8.GetString(data);
            if (BlueMail.Application.Features.Mail.MailHtml.Write(sanitizer.SanitizeDom(html).Body, sanitizer.OutputFormatter) != sanitizer.Sanitize(html))
            {
                throw new InvalidOperationException("written differently from the library");
            }
        }

        var doc = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(result.Html);
        foreach (var el in doc.All)
        {
            if (el.LocalName is "script" or "iframe" or "object" or "embed" or "base" or "link" or "meta" or "form")
            {
                throw new InvalidOperationException("element survived: " + el.LocalName);
            }

            foreach (var a in el.Attributes)
            {
                var value = a.Value.Trim().ToLowerInvariant();
                var url = a.Name is "href" or "src" or "srcset" or "action" or "formaction" or "xlink:href" or "background" or "poster" or "data" or "cite";
                // Browsers drop whitespace and control characters inside a scheme ("java\tscript:"); a fragment "#javascript:" is no scheme.
                // Only srcset is a comma-separated list; elsewhere a comma is part of the URL ("data:…;base64,…").
                var schemes = !url ? [] : (a.Name == "srcset" ? value.Split(',') : [value]).Select(u => new string([.. u.Where(c => c > ' ')]));
                if (a.Name.StartsWith("on", StringComparison.OrdinalIgnoreCase) || schemes.Any(u => u.StartsWith("javascript:", StringComparison.Ordinal)
                    || u.StartsWith("vbscript:", StringComparison.Ordinal)) || (a.Name == "style" && (value.Contains("url(", StringComparison.Ordinal) || value.Contains("expression(", StringComparison.Ordinal))))
                {
                    throw new InvalidOperationException($"attribute survived: {a.Name}={a.Value}");
                }

                // Only elements that load their src/poster matter (a <table src> loads nothing); background is always a load.
                var loads = el.LocalName is "img" or "video" or "audio" or "source" or "track" or "input" or "image" or "embed" or "frame";
                if ((a.Name is "background" || (loads && a.Name is "src" or "srcset" or "poster")) && !(a.Value.StartsWith(Proxy, StringComparison.Ordinal) || a.Value == Cid || value.StartsWith("data:", StringComparison.Ordinal)))
                {
                    throw new InvalidOperationException($"remote load survived: <{el.LocalName} {a.Name}={a.Value}>");
                }
            }

            if (el.LocalName == "style" && el.TextContent.Contains("url(", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("style element with url()");
            }
        }
    }

    private static void Text(byte[] data)
    {
        var text = Encoding.UTF8.GetString(data);
        _ = SmtpParser.Parse(text);
        _ = SmtpParser.ParsePath(text, "FROM", allowNull: true, allowUtf8: true);
        _ = DmarcRecord.Parse(text);
        _ = SubjectNormalizer.Normalize(text, out _);
        _ = SearchText.Prepare(text);
        _ = SearchText.Snippet(text);
        _ = SearchText.Clean(text);
    }

    private static void Mime(byte[] data)
    {
        using var s = new MemoryStream(data);
        var m = MimeMessage.Parse(s, MimeLimits.Default with { MaxDepth = 20, MaxParts = 500 });
        _ = m.Subject;
        _ = m.From;
        _ = m.SingleFrom;
        _ = m.To;
        _ = m.Date;
        _ = m.References;
        foreach (var e in m.Root.Walk())
        {
            _ = e.FileName;
            _ = e.ContentId;
            if (e.IsLeaf && e.BodyLength < 1_000_000)
            {
                var text = e.ReadText(s);
                if (e.MediaType == "text/html")
                {
                    _ = HtmlToText.Convert(text);
                }
                else if (e.MediaType == "text/calendar")
                {
                    _ = CalendarInvite.Parse(text);
                }
                else if (e.MediaType == "message/delivery-status")
                {
                    _ = DeliveryStatus.Parse(text);
                }
            }
        }
    }

    private static void MimeHeaders(byte[] data)
    {
        var text = Encoding.UTF8.GetString(data);
        _ = AddressParser.Parse(text);
        _ = DateParser.Parse(text);
        _ = EncodedWords.Decode(text);
        _ = HeaderValueWithParameters.Parse(text);
        _ = MessageIds.ParseList(text);
        _ = FormatFlowed.Decode(text, true);
    }

    private sealed class NoKeys : IDkimKeyResolver
    {
        public Task<(DnsStatus Status, IReadOnlyList<string> Records)> LookupAsync(string selector, string domain, CancellationToken ct) =>
            Task.FromResult((DnsStatus.Ok, (IReadOnlyList<string>)["v=DKIM1; k=rsa; p=MIGfMA0GCSqGSIb3DQEBAQUAA4GNADCBiQKBgQDBX5"]));
    }

    private static void Dkim(byte[] data)
    {
        var text = Encoding.Latin1.GetString(data);
        _ = TagList.Parse(text);
        _ = DkimKey.Parse(text);
        _ = new DkimVerifier(new NoKeys()).VerifyAsync(new MemoryStream(data)).GetAwaiter().GetResult();
        _ = new ArcVerifier(new NoKeys()).VerifyAsync(new MemoryStream(data)).GetAwaiter().GetResult();
    }
}
