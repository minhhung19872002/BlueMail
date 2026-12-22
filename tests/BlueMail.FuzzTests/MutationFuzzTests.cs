using System.Diagnostics;
using System.Text;
using BlueMail.TestSamples;

namespace BlueMail.FuzzTests;

/// <summary>
/// Short in-process mutation fuzzing that runs with every test run (PROMPT 8.1 "chạy trong CI một khoảng ngắn").
/// Deterministic (fixed seed) so a failure reproduces; the failing input is written to tests/interop/out/fuzz.
/// Long runs use libFuzzer through SharpFuzz (see Program.cs and docs/06).
/// </summary>
public sealed class MutationFuzzTests
{
    private static readonly int Iterations = int.TryParse(Environment.GetEnvironmentVariable("BM_FUZZ_ITERATIONS"), out var n) ? n : 1500;
    private static readonly TimeSpan PerInput = TimeSpan.FromSeconds(5);

    /// <summary>Time per target: 60 s in every test run, longer for scheduled runs (BM_FUZZ_SECONDS, docs/06).</summary>
    private static readonly TimeSpan PerTarget = TimeSpan.FromSeconds(int.TryParse(Environment.GetEnvironmentVariable("BM_FUZZ_SECONDS"), out var sec) ? sec : 60);

    public static TheoryData<string> Targets => new(FuzzTargets.All.Select(t => t.Name));

    [Theory]
    [MemberData(nameof(Targets))]
    public async Task No_unexpected_exception_hang_or_memory_blowup(string name)
    {
        var target = FuzzTargets.All.Single(t => t.Name == name);
        var seeds = Seeds(name);
        var rng = new Random(int.TryParse(Environment.GetEnvironmentVariable("BM_FUZZ_SEED"), out var seed) ? seed : 20261123);
        var watch = Stopwatch.StartNew();
        for (var i = 0; i < Iterations && watch.Elapsed < PerTarget; i++)
        {
            var input = Mutate(seeds[rng.Next(seeds.Count)], seeds, rng);
            Exception? error = null;
            var task = Task.Run(() =>
            {
                try
                {
                    target.Run(input);
                }
                catch (Exception ex) when (target.Expected.Contains(ex.GetType()))
                {
                }
                catch (Exception ex)
                {
                    error = ex;
                }
            });
            var finished = await Task.WhenAny(task, Task.Delay(PerInput)) == task;
            if (!finished || error is not null)
            {
                var file = Save(name, i, input);
                Assert.Fail(finished ? $"{name} #{i}: {error!.GetType().Name}: {error.Message} (input {file})\n{error.StackTrace}"
                                     : $"{name} #{i}: no result after {PerInput.TotalSeconds}s (input {file})");
            }

            GC.GetTotalMemory(false).Should().BeLessThan(1_500_000_000, $"{name} #{i} keeps memory bounded");
        }
    }

    private static string Save(string target, int i, byte[] input)
    {
        var dir = Path.Combine(Root(), "tests", "interop", "out", "fuzz");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"{target}-{i}.bin");
        File.WriteAllBytes(path, input);
        return path;
    }

    private static List<byte[]> Seeds(string target)
    {
        var corpus = Directory.EnumerateFiles(Path.Combine(Root(), "tests", "BlueMail.Corpus", "messages"), "*.eml", SearchOption.AllDirectories)
            .Select(File.ReadAllBytes).ToList();
        return target switch
        {
            "dns" =>
            [
                BlueMail.Dns.DnsWire.EncodeQuery(1, "mx.bluemail.test", BlueMail.Dns.DnsType.MX, 1232, false),
                [0x12, 0x34, 0x81, 0x80, 0, 1, 0, 1, 0, 0, 0, 0, 3, (byte)'a', (byte)'b', (byte)'c', 0, 0, 1, 0, 1, 0xC0, 12, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 10, 0, 0, 1],
                [0x12, 0x34, 0x81, 0x80, 0, 1, 0, 1, 0, 0, 0, 0, 3, (byte)'a', (byte)'b', (byte)'c', 0, 0, 16, 0, 1, 0xC0, 12, 0, 16, 0, 1, 0, 0, 0, 60, 0, 6, 5, (byte)'h', (byte)'e', (byte)'l', (byte)'l', (byte)'o'],
                DnssecSeed(),
            ],
            "mime-headers" =>
            [
                Encoding.UTF8.GetBytes("\"Le, Minh\" <minh@x.test>, Team: a@b.test;, =?utf-8?B?TMOibg==?= <lan@y.test>"),
                Encoding.UTF8.GetBytes("Mon, 2 Nov 2026 09:15:00 +0700 (ICT)"),
                Encoding.UTF8.GetBytes("attachment; filename*0*=utf-8''%E1%BA%A1; filename*1=b.pdf"),
            ],
            "scanner" => [.. ScannerSamples.Dangerous().Concat(ScannerSamples.Clean()).Where(s => s.Data.Length < 2_000_000).Select(s => s.Data)],
            "imap" =>
            [
                Encoding.UTF8.GetBytes("* OK [CAPABILITY IMAP4rev1 LITERAL+ AUTH=PLAIN] ready\r\n* LIST (\\HasNoChildren \\Sent) \"/\" \"Sent\"\r\n* 3 EXISTS\r\nA1 OK [READ-WRITE] done\r\n"),
                Encoding.UTF8.GetBytes("* 1 FETCH (UID 7 FLAGS (\\Seen) INTERNALDATE \" 7-Feb-2026 09:05:00 +0700\" RFC822.SIZE 12 X-GM-LABELS (\\Inbox \"Dự án\") BODY[] {12}\r\nSubject: x\r\n)\r\n"),
                Encoding.UTF8.GetBytes("* LIST () \"/\" &U,BTFw-/&ZeVnLIqe-\r\n* SEARCH 1 2 3\r\n+ go\r\n* BYE bye\r\n"),
            ],
            "smtp" =>
            [
                Encoding.ASCII.GetBytes("\u0001DATA\r\nSubject: x\r\n\r\n..dot\r\n.\r\nQUIT\r\n"),
                Encoding.ASCII.GetBytes("\u0001BDAT 5\r\nabcdeBDAT 3 LAST\r\nxyzRSET\r\nBDAT 2\r\nhi"),
                Encoding.UTF8.GetBytes("EHLO a\r\nMAIL FROM:<ân@ví.test> SMTPUTF8 SIZE=10 BODY=8BITMIME\r\nRCPT TO:<b@c> NOTIFY=NEVER\r\nDATA\r\nx\n.\nVRFY x\r\nSTARTTLS\r\n"),
                Encoding.ASCII.GetBytes("HELO\r\nMAIL FROM:<>\r\nRCPT TO:<\"q uo\\\"te\"@[192.0.2.1]>\r\nBDAT 99999999999999999999\r\nNOOP\r\n"),
            ],
            "text" =>
            [
                Encoding.UTF8.GetBytes("RE[2]: Fwd: TL: [team] 回复：Báo giá"),
                Encoding.UTF8.GetBytes("v=DMARC1; p=reject; sp=none; pct=50; adkim=s; aspf=r; rua=mailto:a@b"),
                Encoding.UTF8.GetBytes("MAIL FROM:<@a,@b:x@y.test> SIZE=1 SIZE=1"),
                Encoding.UTF8.GetBytes("สวัสดี 合同已经签署 👨‍👩‍👧 \0 �"),
            ],
            "auth-results" =>
            [
                .. corpus,
                Encoding.ASCII.GetBytes("Received: x\r\nAuthentication-Results: (c (nested)) \"mx.fuzz.test\" ; dkim=pass\r\n\tfolded\r\nauthentication-results :mx.fuzz.test\n\nbody"),
                Encoding.ASCII.GetBytes("Authentication-Results: mx.fuzz.test.evil; spf=pass\r\nAuthentication-Results:\r\n\r\n"),
            ],
            "smime" => FuzzTargets.SmimeSeeds(),
            "fetch" =>
            [
                .. corpus,
                Encoding.ASCII.GetBytes("From: a@x.test\r\nContent-Type: multipart/mixed; boundary=a\r\n\r\n--a\r\nContent-Type: multipart/alternative; boundary=b\r\n\r\n--b\r\n\r\none\r\n--b--\r\n--a\r\nContent-Type: message/rfc822\r\n\r\nSubject: in\r\nContent-Type: multipart/mixed; boundary=a\r\n\r\n--a\r\n\r\ntwo\r\n--a--\r\n--a--\r\n"),
                Encoding.ASCII.GetBytes("/INBOX;UIDVALIDITY=385759045/;UID=20/;SECTION=1.2/;PARTIAL=0.1024"),
            ],
            "mbox" => [.. corpus.Select(m => (byte[])[.. "From an@x.test Mon Nov  2 09:15:00 2026\r\n"u8, .. m, .. "\n>From x\n\nFrom b@y.test Tue Nov  3 09:15:00 2026\n"u8, .. m])],
            "records" =>
            [
                .. new[]
                {
                    "v=spf1 ip4:192.0.2.0/24 ip6:2001:db8::/32 a:%{d} mx/24 ptr include:_spf.%{o} exists:%{i}.%{l}.%{d2}._spf.x.test -all",
                    "v=spf1 redirect=_spf.%{d} exp=explain.%{d}",
                    "v=DMARC1; p=reject; sp=quarantine; pct=50; adkim=s; aspf=r; rua=mailto:dmarc@x.test!10m,mailto:%40@y.test; ruf=mailto:f@x.test",
                    "v=DKIM1; k=rsa; h=sha256; t=y:s; s=email; p=MIGfMA0GCSqGSIb3DQEBAQUAA4GNADCBiQKBgQDBX5",
                    "version: STSv1\r\nmode: enforce\r\nmx: *.x.test\r\nmx: mail.x.test\r\nmax_age: 604800\r\n",
                    "v=TLSRPTv1; rua=mailto:tls@x.test,https://rpt.x.test/v1",
                }.Select(Encoding.UTF8.GetBytes),
            ],
            "search" =>
            [
                .. new[]
                {
                    "from:an@acme.vn subject:(báo giá) has:attachment -in:trash",
                    "category:primary OR category:social is:unread newer_than:7d larger:2M",
                    "{to:me cc:me} filename:xlsx label:\"Dự án/Q4\" after:2026/11/01 before:2026-12-31",
                    "((((a OR b) c) -d) \"exact phrase\") list:news.acme.vn rfc822msgid:abc@acme.vn in:anywhere",
                    "older_than:1y smaller:10K is:starred is:important is:muted has:userlabels deliveredto:minh@bluemail.test",
                }.Select(Encoding.UTF8.GetBytes),
            ],
            "contacts" =>
            [
                .. new[]
                {
                    "BEGIN:VCARD\r\nVERSION:3.0\r\nFN:Nguyễn Văn An\r\nN:Nguyễn;An;Văn;;\r\nNICKNAME:An\r\nEMAIL;TYPE=work:an@acme.vn\r\nTEL;TYPE=cell:+84 90 123 4567\r\nADR;TYPE=work:;;1 Lê Lợi;Hà Nội;;100000;VN\r\nORG:Acme;Kinh doanh\r\nBDAY:--0315\r\nANNIVERSARY:20100101\r\nCATEGORIES:Đối tác,starred,myContacts\r\nNOTE:dòng 1\\ndòng 2\\, còn nữa\r\nPHOTO;ENCODING=b;TYPE=JPEG:/9j/4AAQ\r\n =\r\nEND:VCARD\r\n",
                    "BEGIN:VCARD\nVERSION:2.1\nN;CHARSET=UTF-8;ENCODING=QUOTED-PRINTABLE:=E1=BA=A0n;=\nB=C3=ACnh\nEMAIL;PREF;INTERNET:b@x.vn\nX-MS-MANAGER:Lan\nEND:VCARD\n",
                    "Name,Given Name,Family Name,E-mail 1 - Value,Phone 1 - Value,Labels,Birthday,Notes\r\n\"Trần, Bình\",Bình,Trần,binh@x.vn,0901,* starred ::: Đối tác ::: myContacts,1990-05-01,\"a \"\"quoted\"\" note\r\nnext line\"\r\n",
                    "First Name,Last Name,E-mail Address,Mobile Phone,Company,Categories,Anniversary\r\nHoa,Lê,hoa@y.vn,+84 1,Acme,Khách hàng;VIP,2015-06-30\r\n,,,,,,\r\n",
                }.Select(Encoding.UTF8.GetBytes),
            ],
            "inbound" =>
            [
                .. corpus,
                Encoding.UTF8.GetBytes("From: noreply-dmarc@google.com\r\nTo: dmarc@bluemail.test\r\nSubject: Report domain: bluemail.test\r\nMIME-Version: 1.0\r\nContent-Type: application/xml; name=r.xml\r\n\r\n<?xml version=\"1.0\"?><feedback><report_metadata><org_name>google.com</org_name><report_id>1</report_id><date_range><begin>1700000000</begin><end>1700086400</end></date_range></report_metadata><policy_published><domain>bluemail.test</domain><p>reject</p></policy_published><record><row><source_ip>192.0.2.1</source_ip><count>3</count><policy_evaluated><disposition>none</disposition><dkim>pass</dkim><spf>fail</spf></policy_evaluated></row><identifiers><header_from>bluemail.test</header_from></identifiers><auth_results><dkim><domain>bluemail.test</domain><result>pass</result></dkim></auth_results></record></feedback>\r\n"),
                Encoding.UTF8.GetBytes("From: fbl@isp.example\r\nSubject: complaint\r\nMIME-Version: 1.0\r\nContent-Type: multipart/report; report-type=feedback-report; boundary=b\r\n\r\n--b\r\nContent-Type: text/plain\r\n\r\nabuse\r\n--b\r\nContent-Type: message/feedback-report\r\n\r\nFeedback-Type: abuse\r\nUser-Agent: x/1\r\nVersion: 1\r\nOriginal-Rcpt-To: a@isp.example\r\n\r\n--b\r\nContent-Type: message/rfc822-headers\r\n\r\nReturn-Path: <bounce+abc=isp.example@bluemail.test>\r\nMessage-ID: <x@bluemail.test>\r\n--b--\r\n"),
                Encoding.UTF8.GetBytes("<html><head><title>Đặt phòng</title><meta property=\"og:title\" content=\"Giá vàng\"><meta name=description content=x></head><body><script type=\"application/ld+json\">{\"@context\":\"http://schema.org\",\"@type\":\"FlightReservation\",\"reservationNumber\":\"ABC123\",\"reservationFor\":{\"@type\":\"Flight\",\"flightNumber\":\"VN 245\",\"departureAirport\":{\"iataCode\":\"HAN\"},\"arrivalAirport\":{\"iataCode\":\"SGN\"},\"departureTime\":\"2026-12-20T08:00:00+07:00\",\"arrivalTime\":\"2026-12-20T10:10:00+07:00\"}}</script></body></html>"),
                Encoding.UTF8.GetBytes("<https://news.example/u?id=1>, <mailto:unsub@news.example?subject=stop&body=x%20y>\nList-Unsubscribe=One-Click"),
            ],
            "html" =>
            [
                .. new[]
                {
                    "<p style=\"color:red;background:url(https://t.example/p.gif)\">Xin chào <b>anh</b></p><img src=\"https://t.example/open.gif\" width=1 height=1><img src=\"cid:logo@x\">",
                    "<table background=\"https://t.example/bg.png\"><tr><td bgcolor=#fff><a href=\"javascript:alert(1)\">x</a><a href=\"https://ok.example/\">ok</a></td></tr></table>",
                    "<svg><script>alert(1)</script></svg><math><mi xlink:href=\"javascript:x\">y</mi></math><img src=x onerror=alert(1)><iframe src=//evil></iframe>",
                    "<style>@import url(https://t.example/a.css); p{background-image:url('https://t.example/b')}</style><div style=\"behavior:url(x.htc);width:expression(alert(1))\">z</div>",
                    "<picture><source srcset=\"https://t.example/1.webp 1x\"><img srcset=\"https://t.example/2.png 2x\" src=data:image/png;base64,AAAA></picture><video poster=https://t.example/v.jpg></video>",
                    "<form action=https://evil.example><input type=password name=p></form><base href=https://evil.example/><meta http-equiv=refresh content=\"0;url=https://evil.example\">",
                }.Select(Encoding.UTF8.GetBytes),
            ],
            "icalendar" =>
            [
                .. new[]
                {
                    "FREQ=YEARLY;BYWEEKNO=20,-1;BYDAY=MO,FR;WKST=SU",
                    "FREQ=YEARLY;INTERVAL=3;BYYEARDAY=1,100,-1;BYHOUR=9,17;BYMINUTE=0,30",
                    "FREQ=MONTHLY;BYDAY=MO,TU,WE,TH,FR;BYSETPOS=-1;UNTIL=20301231T000000Z",
                    "FREQ=YEARLY;BYDAY=20MO;COUNT=5",
                    "FREQ=WEEKLY;INTERVAL=2;BYDAY=TU,SU;WKST=SU;COUNT=40",
                    "FREQ=MONTHLY;BYMONTHDAY=13;BYDAY=FR",
                }.Select(r => Encoding.UTF8.GetBytes(
                    "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nMETHOD:REQUEST\r\nBEGIN:VTIMEZONE\r\nTZID:SE Asia Standard Time\r\nBEGIN:STANDARD\r\n"
                    + "DTSTART:16010101T000000\r\nTZOFFSETFROM:+0700\r\nTZOFFSETTO:+0700\r\nEND:STANDARD\r\nEND:VTIMEZONE\r\nBEGIN:VEVENT\r\n"
                    + "UID:fuzz-1\r\nSEQUENCE:2\r\nSUMMARY;LANGUAGE=vi:H\u1ECDp \\, tu\u1EA7n\r\nDTSTART;TZID=SE Asia Standard Time:20260105T090000\r\n"
                    + "DTEND;TZID=SE Asia Standard Time:20260105T100000\r\nRRULE:" + r + "\r\nEXDATE;TZID=SE Asia Standard Time:20260112T090000\r\n"
                    + "ORGANIZER;CN=\"Lan, Tr\u1EA7n\":mailto:lan@x.test\r\nATTENDEE;PARTSTAT=NEEDS-ACTION;RSVP=TRUE:mailto:minh@y.test\r\n"
                    + "END:VEVENT\r\nEND:VCALENDAR\r\n")),
            ],
            _ => corpus,
        };
    }

    /// <summary>Bit flips, byte edits, insertions of interesting tokens, truncation, duplication and splicing.</summary>
    private static byte[] Mutate(byte[] seed, List<byte[]> all, Random rng)
    {
        var data = new List<byte>(seed);
        var rounds = 1 + rng.Next(8);
        byte[][] tokens =
        [
            "\r\n"u8.ToArray(), "\n"u8.ToArray(), "--"u8.ToArray(), "=?utf-8?B?"u8.ToArray(), "?="u8.ToArray(), "Content-Type: multipart/mixed; boundary=X\r\n"u8.ToArray(),
            ":"u8.ToArray(), ";"u8.ToArray(), "\""u8.ToArray(), "("u8.ToArray(), "<"u8.ToArray(), [0], [0xFF], [0xC0, 12], "PK\x03\x04"u8.ToArray(), "%PDF-"u8.ToArray(),
            "stream\r\n"u8.ToArray(), "/FlateDecode"u8.ToArray(), "b="u8.ToArray(), "i=1;"u8.ToArray(),
        ];
        for (var r = 0; r < rounds; r++)
        {
            var pos = data.Count == 0 ? 0 : rng.Next(data.Count);
            switch (rng.Next(7))
            {
                case 0 when data.Count > 0:
                    data[pos] ^= (byte)(1 << rng.Next(8));
                    break;
                case 1 when data.Count > 0:
                    data[pos] = (byte)rng.Next(256);
                    break;
                case 2:
                    data.InsertRange(pos, tokens[rng.Next(tokens.Length)]);
                    break;
                case 3 when data.Count > 1:
                    data.RemoveRange(pos, Math.Min(data.Count - pos, 1 + rng.Next(64)));
                    break;
                case 4 when data.Count > 0:
                    var len = Math.Min(data.Count - pos, 1 + rng.Next(256));
                    data.InsertRange(pos, data.GetRange(pos, len));
                    break;
                case 5:
                    var other = all[rng.Next(all.Count)];
                    var cut = other.Length == 0 ? 0 : rng.Next(other.Length);
                    data = [.. data.Take(pos), .. other.Skip(cut)];
                    break;
                default:
                    if (data.Count > 0)
                    {
                        data.RemoveRange(pos, data.Count - pos);
                    }

                    break;
            }
        }

        return [.. data];
    }

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BlueMail.slnx")))
        {
            dir = dir.Parent;
        }

        return dir!.FullName;
    }

    /// <summary>A response with the DNSSEC record types (RRSIG, DNSKEY, DS, NSEC, NSEC3) for the "dns" target.</summary>
    private static byte[] DnssecSeed()
    {
        var b = new List<byte> { 0x12, 0x34, 0x81, 0xA0, 0, 1, 0, 5, 0, 0, 0, 0, 3, (byte)'a', (byte)'b', (byte)'c', 0, 0, 1, 0, 1 };
        void Rr(int type, byte[] rdata)
        {
            b.AddRange([0xC0, 12, (byte)(type >> 8), (byte)type, 0, 1, 0, 0, 0, 60, (byte)(rdata.Length >> 8), (byte)rdata.Length]);
            b.AddRange(rdata);
        }

        Rr(46, [0, 1, 13, 1, 0, 0, 0, 60, 0x70, 0, 0, 0, 0x60, 0, 0, 0, 0xEE, 0x42, 0xC0, 12, 1, 2, 3, 4, 5, 6, 7, 8]); // RRSIG
        Rr(48, [1, 1, 3, 13, 9, 8, 7, 6, 5, 4, 3, 2]); // DNSKEY
        Rr(43, [0xEE, 0x42, 13, 2, 1, 2, 3, 4, 5, 6, 7, 8]); // DS
        Rr(47, [0xC0, 12, 0, 6, 0x40, 0, 0, 0, 0, 0x03]); // NSEC: next name, bitmap A, RRSIG, NSEC
        Rr(50, [1, 1, 0, 10, 2, 0xAB, 0xCD, 4, 1, 2, 3, 4, 0, 1, 0x40]); // NSEC3 (opt-out), bitmap A
        return [.. b];
    }
}

