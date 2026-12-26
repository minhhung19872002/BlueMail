using System.Net;
using System.Security.Cryptography;
using BlueMail.Application.Features.Mail;
using BlueMail.Infrastructure.Net;
using BlueMail.Infrastructure.Security;

namespace BlueMail.UnitTests.Mail;

public class MailHtmlTests
{
    private static SanitizedHtml Clean(string html, bool show = false) =>
        MailHtml.Sanitize(html, cid => cid == "logo@x" ? "https://mail.test/api/v1/mail/p/T" : null, url => "https://mail.test/api/v1/mail/img/" + url.Length, show);

    [Theory]
    [InlineData("short", 10, "short", false)]
    [InlineData("<p>aaaa</p><p>bbbb</p>", 13, "<p>aaaa</p>", true)] // the tag that would be split is left out
    [InlineData("<p>aaaa</p>bbbbbbbbbbbb", 16, "<p>aaaa</p>bbbbb", true)] // no tag open at the end: cut at the limit
    public void A_long_body_is_clipped_before_a_split_tag(string text, int max, string expected, bool clipped) =>
        MailHtml.Clip(text, max).Should().Be((expected, clipped));

    [Fact]
    public void Clipping_never_splits_a_surrogate_pair() =>
        MailHtml.Clip("ab\U0001F600cd", 3).Text.Should().Be("ab");

    [Fact]
    public void Superscript_and_subscript_from_the_editor_are_kept() =>
        Clean("<p>H<sub>2</sub>O, m<sup>2</sup></p>").Html.Should().Contain("<sub>2</sub>").And.Contain("<sup>2</sup>");

    [Theory]
    [InlineData("<script>alert(1)</script><p>x</p>", "<script")]
    [InlineData("<img src=x onerror=alert(1)>", "onerror")]
    [InlineData("<a href=\"javascript:alert(1)\">x</a>", "javascript:")]
    [InlineData("<a href=\"JaVaScRiPt:alert(1)\">x</a>", "alert")]
    [InlineData("<form action=\"https://evil.test\"><input name=p></form>", "<form")]
    [InlineData("<meta http-equiv=\"refresh\" content=\"0;url=https://evil.test\">", "refresh")]
    [InlineData("<div style=\"width: expression(alert(1))\">x</div>", "expression")]
    [InlineData("<div style=\"background:url(https://track.test/p.gif)\">x</div>", "track.test")]
    [InlineData("<table background=\"https://track.test/bg.gif\"><tr><td>x</td></tr></table>", "track.test")]
    [InlineData("<div style=\"background-image:image-set('https://track.test/p.gif' 1x)\">x</div>", "track.test")] // a string, not url() (BUG-183)
    [InlineData("<div style=\"background-image:-webkit-image-set('https://track.test/p.gif' 1x)\">x</div>", "track.test")]
    [InlineData("<div style=\"background-image:image-set(url(https://track.test/a.gif) 1x, 'https://track.test/b.gif' 2x)\">x</div>", "track.test")]
    [InlineData("<iframe src=\"https://evil.test\"></iframe>", "<iframe")]
    [InlineData("<svg><script>alert(1)</script></svg>", "<svg")]
    [InlineData("<object data=\"x.swf\"></object>", "<object")]
    [InlineData("<base href=\"https://evil.test/\">", "<base")]
    [InlineData("<style>@import url(https://track.test/a.css)</style>", "track.test")]
    [InlineData("<img src=\"data:image/svg+xml;base64,PHN2Zz48L3N2Zz4=\">", "svg+xml")]
    [InlineData("<a href=\"data:text/html,<script>alert(1)</script>\">x</a>", "data:")]
    public void Dangerous_content_is_removed(string html, string mustNotContain) =>
        Clean(html).Html.Should().NotContainEquivalentOf(mustNotContain);

    [Fact]
    public void Remote_images_are_blocked_by_default_and_proxied_when_shown()
    {
        var blocked = Clean("<p>Hi</p><img src=\"https://track.test/open.gif?id=42\">");
        blocked.HasRemoteImages.Should().BeTrue();
        blocked.RemoteImagesShown.Should().BeFalse();
        blocked.Html.Should().NotContain("track.test").And.Contain("bm-blocked-image");

        var shown = Clean("<img src=\"https://track.test/open.gif?id=42\">", show: true);
        shown.RemoteImagesShown.Should().BeTrue();
        shown.Html.Should().Contain("https://mail.test/api/v1/mail/img/").And.NotContain("track.test");
    }

    [Fact]
    public void Cid_images_use_signed_internal_urls_and_unknown_cids_are_dropped()
    {
        var r = Clean("<img src=\"cid:logo@x\"><img src=\"cid:missing@x\">");
        r.Html.Should().Contain("https://mail.test/api/v1/mail/p/T");
        r.Html.Should().NotContain("cid:");
        r.HasRemoteImages.Should().BeFalse();
    }

    [Theory] // RFC 2392: percent-encoded, and "+" is only itself
    [InlineData("CAF+abc@mail.example", "CAF+abc@mail.example")]
    [InlineData("CAF%2Babc@mail.example", "CAF+abc@mail.example")]
    [InlineData("a%20b@x", "a b@x")]
    [InlineData("a+b@x", "a b@x")] // written as in a form, as before
    public void A_picture_is_found_by_its_id_with_a_plus(string src, string id) =>
        MailHtml.Sanitize($"<img src=\"cid:{src}\">", cid => cid == id ? "https://mail.test/found" : null, u => u, showRemote: false).Html.Should().Contain("https://mail.test/found");

    [Fact]
    public void Links_open_in_new_tab_without_referrer_and_deceptive_links_are_marked()
    {
        var r = Clean("<a href=\"https://paypal.com.evil.test/login\">https://www.paypal.com</a> <a href=\"https://www.bluemail.test/x\">bluemail.test</a>");
        r.Html.Should().Contain("target=\"_blank\"").And.Contain("rel=\"noopener noreferrer\"");
        r.Html.Should().Contain("bm-link-mismatch");
        MailHtml.LooksDeceptive("bluemail.test", "https://www.bluemail.test/x").Should().BeFalse();
        MailHtml.LooksDeceptive("Click here", "https://evil.test").Should().BeFalse("ordinary link text names no host");
        MailHtml.LooksDeceptive("ngân-hàng.vn", "https://xn--ngn-hng-dwao.vn/").Should().BeFalse("IDN shown as U-label");
    }

    [Theory]
    [InlineData("report.pdf", false)]
    [InlineData("Báo-giá.XLSX", false)]
    [InlineData("bank.example", true)]
    [InlineData("https://bank.example/report.pdf", true)]
    [InlineData("files.zip", true)] // .zip is a top-level domain
    public void The_name_of_a_file_as_link_text_is_no_host_name(string text, bool deceptive) =>
        MailHtml.LooksDeceptive(text, "https://files.evil.test/x").Should().Be(deceptive);

    [Fact]
    public void A_link_to_a_host_that_is_no_valid_idn_is_marked_instead_of_failing_the_message()
    {
        // fuzz "html" #42904: Uri.IdnHost throws UriFormatException for a host with U+FFFD, which ended the whole reading pane.
        MailHtml.LooksDeceptive("https://evil.example/", "https://ok.example\uFFFDbg.png").Should().BeTrue();
        Clean("<a href=\"https://ok.example\uFFFDbg.png\">https://evil.example/</a>").Html.Should().Contain("bm-link-mismatch");
    }

    [Fact]
    public void Document_has_strict_csp()
    {
        var doc = MailHtml.Document("<p>x</p>", "https://mail.test", rtl: false);
        doc.Should().Contain("default-src 'none'").And.Contain("img-src https://mail.test data:").And.NotContain("script-src");
    }
}

public class SafeHttpFetcherTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.77.0.10")]
    [InlineData("172.16.5.4")]
    [InlineData("192.168.1.1")]
    [InlineData("169.254.169.254")] // cloud metadata
    [InlineData("100.64.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]
    [InlineData("::1")]
    [InlineData("fe80::1")]
    [InlineData("fd00::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("64:ff9b::a9fe:a9fe")] // NAT64 of 169.254.169.254
    [InlineData("2002:0a00:0001::1")]   // 6to4 of 10.0.0.1
    public void Internal_addresses_are_not_public(string ip) => SafeHttpFetcher.IsPublic(IPAddress.Parse(ip)).Should().BeFalse();

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("1.1.1.1")]
    [InlineData("2606:4700:4700::1111")]
    public void Public_addresses_are_allowed(string ip) => SafeHttpFetcher.IsPublic(IPAddress.Parse(ip)).Should().BeTrue();

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://x.test/a.png")]
    [InlineData("http://x.test:8080/a.png")]
    [InlineData("http://user:pw@x.test/a.png")]
    [InlineData("gopher://x.test/")]
    public void Only_http_and_https_on_standard_ports(string url) => SafeHttpFetcher.IsAllowedUrl(new Uri(url)).Should().BeFalse();

    [Fact]
    public async Task Host_resolving_to_an_internal_address_is_refused_dns_rebinding()
    {
        using var f = new SafeHttpFetcher((_, _) => Task.FromResult(new[] { IPAddress.Loopback }));
        var act = () => f.FetchAsync("http://looks-public.test/pixel.png", default);
        (await act.Should().ThrowAsync<FetchException>()).Which.Reason.Should().Be(FetchFailure.Forbidden);
    }

    [Fact]
    public async Task Only_a_few_images_are_downloaded_at_once()
    {
        // BUG-280: every image of a message downloaded at once (up to 10 MB each, held twice): a few dozen ran the API out of memory.
        SafeHttpFetcher.CacheBytes.Should().BeLessThanOrEqualTo(32L * 1024 * 1024);
        var gate = new SlowImages();
        using var f = new SafeHttpFetcher(gate);
        var all = Enumerable.Range(0, 20).Select(i => f.FetchAsync($"https://images.example/{i}.png", default)).ToList();
        await Task.Delay(500);
        gate.Release();
        await Task.WhenAll(all);
        gate.MostAtOnce.Should().BeLessThanOrEqualTo(SafeHttpFetcher.MaxDownloads);
        all.Should().OnlyContain(t => t.Result.Content.Length == 1000);
    }

    /// <summary>An answer without a length whose body never ends, or stops after some bytes and keeps the connection.</summary>
    private sealed class Endless(string type, bool stalls) : HttpMessageHandler
    {
        public long Sent;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = new StreamContent(new Body(this, stalls));
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(type);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }

        private sealed class Body(Endless owner, bool stalls) : Stream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (stalls && owner.Sent > 0)
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }

                if (owner.Sent > 100_000_000)
                {
                    throw new InvalidOperationException("read far past every limit"); // instead of filling the test's memory
                }

                var n = stalls ? Math.Min(1000, buffer.Length) : buffer.Length;
                owner.Sent += n;
                return n;
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_revocation_list_without_a_length_is_read_up_to_the_limit(bool post)
    {
        using var server = new Endless("application/pkix-crl", stalls: false);
        using var f = new SafeHttpFetcher(server);
        (await f.FetchRevocationAsync(new Uri("http://crl.example/a.crl"), post ? [1] : null, null, default)).Should().BeNull();
        server.Sent.Should().BeLessThan(2 * SafeHttpFetcher.MaxBytes);
    }

    private sealed class Answer(string type, byte[] body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var content = new ByteArrayContent(body);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(type);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    /// <summary>"image/jpg" is no registered type but a common one, and file stores name none ("binary/octet-stream"): the picture was missing.</summary>
    [Theory]
    [InlineData("image/jpg", "FFD8FFE000104A4649460001", "image/jpeg")]
    [InlineData("image/pjpeg", "FFD8FFE000104A4649460001", "image/jpeg")]
    [InlineData("image/x-png", "89504E470D0A1A0A0000000D", "image/png")]
    [InlineData("binary/octet-stream", "89504E470D0A1A0A0000000D", "image/png")]
    [InlineData("application/octet-stream", "FFD8FFE000104A4649460001", "image/jpeg")]
    [InlineData("application/octet-stream", "474946383961010001000000", "image/gif")]
    [InlineData("application/octet-stream", "524946461A00000057454250", "image/webp")]
    [InlineData("image/png", "89504E470D0A1A0A0000000D", "image/png")]
    public async Task Pictures_under_another_name_for_their_type_are_shown(string type, string bytes, string expected)
    {
        using var server = new Answer(type, Convert.FromHexString(bytes));
        using var f = new SafeHttpFetcher(server);
        (await f.FetchAsync("https://images.example/a", default)).ContentType.Should().Be(expected);
    }

    [Theory]
    [InlineData("application/octet-stream", "3C7376672078")] // <svg x
    [InlineData("binary/octet-stream", "")]
    [InlineData("text/html", "89504E470D0A1A0A0000000D")]
    [InlineData("image/svg+xml", "3C7376672078")]
    public async Task What_is_no_picture_is_still_refused(string type, string bytes)
    {
        using var server = new Answer(type, Convert.FromHexString(bytes));
        using var f = new SafeHttpFetcher(server);
        var act = () => f.FetchAsync("https://images.example/a", default);
        (await act.Should().ThrowAsync<FetchException>()).Which.Reason.Should().Be(FetchFailure.NotAnImage);
    }

    [Fact]
    public async Task A_server_that_stops_in_the_middle_does_not_keep_the_download()
    {
        // HttpClient's timeout ends with the headers: four such images in one mail took every download of the process.
        using var server = new Endless("image/png", stalls: true);
        using var f = new SafeHttpFetcher(server) { MaxTime = TimeSpan.FromMilliseconds(300) };
        for (var i = 0; i < SafeHttpFetcher.MaxDownloads + 1; i++)
        {
            server.Sent = 0;
            var act = () => f.FetchAsync($"https://images.example/{i}.png", default).WaitAsync(TimeSpan.FromSeconds(10));
            (await act.Should().ThrowAsync<FetchException>()).Which.Reason.Should().Be(FetchFailure.Upstream);
        }

        using var pages = new Endless("text/html", stalls: true);
        using var g = new SafeHttpFetcher(pages) { MaxTime = TimeSpan.FromMilliseconds(300) };
        var page = () => g.FetchPageAsync("https://pages.example/", default).WaitAsync(TimeSpan.FromSeconds(10));
        (await page.Should().ThrowAsync<FetchException>()).Which.Reason.Should().Be(FetchFailure.Upstream);
        pages.Sent = 0;
        (await g.FetchRevocationAsync(new Uri("http://crl.example/a.crl"), null, null, default).WaitAsync(TimeSpan.FromSeconds(10))).Should().BeNull();
    }

    private sealed class SlowImages : HttpMessageHandler
    {
        private readonly TaskCompletionSource _go = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _now;

        public int MostAtOnce { get; private set; }

        public void Release() => _go.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var now = Interlocked.Increment(ref _now);
            lock (_go)
            {
                MostAtOnce = Math.Max(MostAtOnce, now);
            }

            try
            {
                await _go.Task.WaitAsync(cancellationToken);
                var content = new ByteArrayContent(new byte[1000]);
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }
            finally
            {
                Interlocked.Decrement(ref _now);
            }
        }
    }

    [Fact]
    public async Task Literal_metadata_address_is_refused()
    {
        using var f = new SafeHttpFetcher();
        var act = () => f.FetchAsync("http://169.254.169.254/latest/meta-data/", default);
        (await act.Should().ThrowAsync<FetchException>()).Which.Reason.Should().Be(FetchFailure.Forbidden);
    }
}

public class LinkPreviewTests
{
    [Theory]
    [InlineData(null, "utf-8")]
    [InlineData("\"iso-8859-1\"", "iso-8859-1")]
    [InlineData("no-such-charset", "utf-8")]
    [InlineData("utf-7", "utf-8")] // refused by .NET with NotSupportedException: the preview must not fail
    public void A_page_charset_that_is_missing_unknown_or_refused_reads_as_utf8(string? charset, string expected) =>
        SafeHttpFetcher.PageEncoding(charset).WebName.Should().Be(expected);

    private static readonly Uri Page = new("https://tin.example.vn/bai-viet/1");

    [Fact]
    public void Open_graph_comes_first_then_title_and_description()
    {
        const string html = """
            <html><head><meta charset="utf-8"><title>Fallback &amp; title</title>
            <meta property="og:title" content="Giá vàng hôm nay &#8211; tăng mạnh">
            <meta content='Thị trường   biến động
            mạnh' property='og:description'>
            <meta property="og:site_name" content="Tin Example">
            <meta name="description" content="not used">
            </head><body><meta property="og:title" content="in the body: ignored"></body></html>
            """;
        LinkPreviewParser.Parse(html, Page).Should().Be(new LinkPreviewDto(Page.AbsoluteUri, "Giá vàng hôm nay – tăng mạnh", "Thị trường biến động mạnh", "Tin Example"));

        LinkPreviewParser.Parse("<head><TITLE> Chỉ có tiêu đề </TITLE><meta name=description content=Mô_tả></head>", Page)
            .Should().Be(new LinkPreviewDto(Page.AbsoluteUri, "Chỉ có tiêu đề", "Mô_tả", "tin.example.vn"));
        LinkPreviewParser.Parse("<head><meta name=\"viewport\" content=\"x\"></head>", Page).Should().BeNull("no title: no card");
    }

    [Fact]
    public void Text_is_plain_and_cut()
    {
        var html = $"<head><meta property=\"og:title\" content=\"&lt;script&gt;alert(1)&lt;/script&gt;\u0007\"><meta property=\"og:description\" content=\"{new string('a', 500)}\"></head>";
        var p = LinkPreviewParser.Parse(html, Page)!;
        p.Title.Should().Be("<script>alert(1)</script>", "kept as text: the web app inserts it as text, never as HTML");
        p.Description!.Length.Should().Be(LinkPreviewParser.MaxDescription);
        p.Description.Should().EndWith("…");
    }

    [Theory]
    [InlineData("//[")]
    [InlineData("//a b")]
    [InlineData("//x:99999")]
    [InlineData("//%zz")]
    [InlineData("///")]
    public void A_redirect_location_that_joins_to_no_url_leads_nowhere(string location)
    {
        // BUG-156: new Uri(base, relative) threw UriFormatException out of the fetch (a 500) instead of refusing the redirect.
        SafeHttpFetcher.RedirectTarget(new Uri("https://img.example/a/b.png"), new Uri(location, UriKind.RelativeOrAbsolute)).Should().BeNull();
    }

    [Fact]
    public void A_relative_or_absolute_redirect_location_is_followed()
    {
        var from = new Uri("https://img.example/a/b.png");
        SafeHttpFetcher.RedirectTarget(from, new Uri("c.png", UriKind.Relative)).Should().Be(new Uri("https://img.example/a/c.png"));
        SafeHttpFetcher.RedirectTarget(from, new Uri("//cdn.example/x", UriKind.Relative)).Should().Be(new Uri("https://cdn.example/x"));
        SafeHttpFetcher.RedirectTarget(from, new Uri("https://other.example/y")).Should().Be(new Uri("https://other.example/y"));
    }

    [Theory]
    [InlineData("https://mta-sts.evil.example/.well-known/mta-sts.txt")] // a recipient domain whose mta-sts host is internal
    [InlineData("https://10.77.0.10:5432/report")] // TLS-RPT rua=https://… naming an internal address directly
    [InlineData("https://[::1]/report")]
    public async Task The_outbound_handler_for_strangers_urls_refuses_internal_addresses(string url)
    {
        using var http = new HttpClient(SafeHttpFetcher.PublicOnlyHandler((_, _) => Task.FromResult(new[] { IPAddress.Parse("10.0.0.5") })));
        (await http.Awaiting(h => h.PostAsync(url, new StringContent("{}"))).Should().ThrowAsync<HttpRequestException>())
            .WithInnerException<FetchException>().Which.Reason.Should().Be(FetchFailure.Forbidden);
        SafeHttpFetcher.PublicOnlyHandler().AllowAutoRedirect.Should().BeFalse("a public host must not bounce the request inside");
    }

    [Fact]
    public async Task A_url_whose_host_is_no_valid_idn_is_a_bad_url_not_a_failure()
    {
        // Uri.TryCreate accepts the host; HttpClient's IdnHost then threw UriFormatException out of the link preview and image proxy.
        using var f = new SafeHttpFetcher();
        (await f.Awaiting(x => x.FetchPageAsync("https://ok.example\uFFFDbg/", default)).Should().ThrowAsync<FetchException>()).Which.Reason.Should().Be(FetchFailure.BadUrl);
        (await f.Awaiting(x => x.FetchAsync("https://ok.example\uFFFDbg/a.png", default)).Should().ThrowAsync<FetchException>()).Which.Reason.Should().Be(FetchFailure.BadUrl);
    }

    [Fact]
    public async Task Pages_on_internal_addresses_are_refused()
    {
        using var f = new SafeHttpFetcher((_, _) => Task.FromResult(new[] { IPAddress.Parse("10.0.0.5") }));
        (await f.Awaiting(x => x.FetchPageAsync("https://intranet.example/", default)).Should().ThrowAsync<FetchException>())
            .Which.Reason.Should().Be(FetchFailure.Forbidden);
        (await f.Awaiting(x => x.FetchPageAsync("http://127.0.0.1:8080/", default)).Should().ThrowAsync<FetchException>())
            .Which.Reason.Should().Be(FetchFailure.BadUrl);
        (await f.Awaiting(x => x.FetchPageAsync("file:///etc/passwd", default)).Should().ThrowAsync<FetchException>())
            .Which.Reason.Should().Be(FetchFailure.BadUrl);
    }
}

public class SignedUrlTests
{
    private static readonly SignedUrls Signer = new(new KeyService(RandomNumberGenerator.GetBytes(32)));

    [Fact]
    public void Round_trip_tamper_and_expiry()
    {
        var g = SignedUrls.Grant(SignedKind.Part, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "1.2");
        var token = Signer.Sign(g);
        Signer.Verify(token).Should().Be(g);

        var tampered = token[..5] + (token[5] == 'A' ? 'B' : 'A') + token[6..];
        Signer.Verify(tampered).Should().BeNull();
        Signer.Verify(token, DateTimeOffset.UtcNow.Add(SignedUrls.Lifetime).AddMinutes(1)).Should().BeNull();
        Signer.Verify("garbage").Should().BeNull();
        Signer.Verify("a.b").Should().BeNull();

        var other = new SignedUrls(new KeyService(RandomNumberGenerator.GetBytes(32)));
        other.Verify(token).Should().BeNull("another deployment's key");
    }

    [Theory]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("C:\\Users\\x\\evil.exe", "evil.exe")]
    [InlineData("a<b>c:d.pdf", "a_b_c_d.pdf")]
    [InlineData("...", "attachment")]
    [InlineData("hoá đơn.pdf", "hoá đơn.pdf")]
    public void File_names_are_made_safe(string name, string expected) =>
        SignedContent.SafeFileName(name).Should().Be(expected);

    [Fact]
    public void Files_of_one_name_in_an_archive_are_numbered_without_counting_from_the_start_each_time()
    {
        var few = new ZipNames();
        new[] { "a.txt", "A.txt", "a (3).txt", "a.txt", "b", "b" }.Select(few.Next).Should().Equal("a.txt", "A (2).txt", "a (3).txt", "a (4).txt", "b", "b (2)");

        var many = new ZipNames();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Enumerable.Range(0, 20_000).Select(_ => many.Next("scan.pdf")).Distinct().Should().HaveCount(20_000);
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
    }
}
