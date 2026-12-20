using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BlueMail.Application.Features.Mail;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Persistence;
using BlueMail.IntegrationTests.Infrastructure;
using BlueMail.MailStore;
using BlueMail.Mime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;

namespace BlueMail.IntegrationTests;

/// <summary>
/// "Save to BlueDrive" (docs/16 D1, BlueDrive's answer 3.1): BlueMail exchanges the person's token at BlueID for one of BlueDrive and
/// uploads into the "Email attachments" folder. BlueDrive is a fake that keeps what it receives and answers like BlueDrive.
/// </summary>
[Collection(StackCollection.Name)]
public sealed class DriveSaveTests(StackFixture stack)
{
    private sealed record Received(string Method, string Url, string Token, byte[] Body, string? ContentType);

    private sealed class FakeDrive : HttpMessageHandler
    {
        public ConcurrentQueue<Received> Calls { get; } = new();

        public string? Refuse { get; set; }

        public bool Down { get; set; }

        /// <summary>Length of the generated file "big" (BUG-284).</summary>
        public long BigLength { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Down)
            {
                throw new HttpRequestException("No connection could be made because the target machine actively refused it.");
            }

            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
            var url = request.RequestUri!.AbsoluteUri;
            Calls.Enqueue(new Received(request.Method.Method, url, request.Headers.Authorization?.Parameter ?? "", body,
                request.Content?.Headers.ContentType?.MediaType));
            if (Refuse is { } code && request.Method == HttpMethod.Put)
            {
                return new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { title = "Quota", status = 409, code }), Encoding.UTF8, "application/problem+json"),
                };
            }

            if (request.Method == HttpMethod.Get && url.StartsWith("https://drive.test/api/v1/files/", StringComparison.Ordinal))
            {
                // Drive answers 302 to a signed URL; the test handler gives the content straight away.
                if (url.EndsWith("/files/big/content", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new Zeros(BigLength)) { Headers = { ContentType = new("application/octet-stream") } } };
                }

                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("nội dung " + url)) { Headers = { ContentType = new("text/plain") } } };
            }

            if (url.EndsWith("/grant", StringComparison.Ordinal))
            {
                using var grant = JsonDocument.Parse(body);
                var role = grant.RootElement.GetProperty("role").GetString();
                var results = grant.RootElement.GetProperty("recipients").EnumerateArray().Select(e => e.GetString()!.ToLowerInvariant())
                    .Select(e => e.EndsWith("@bluemail.test", StringComparison.Ordinal)
                        ? (object)new { email = e, outcome = role == "edit" ? "granted" : "link_only" }
                        : new { email = e, outcome = "refused", reason = "external_sharing_disabled" })
                    .ToList();
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { results }) };
            }

            object answer = request.Method == HttpMethod.Post && url == "https://drive.test/api/v1/me/special-folders/email-attachments"
                ? new { id = "f-1", name = "Email attachments", webUrl = "https://drive.test/folders/f-1" }
                : new { fileId = "file-" + Calls.Count, name = Uri.UnescapeDataString(url[(url.IndexOf("name=", StringComparison.Ordinal) + 5)..url.IndexOf('&')]) };
            return new HttpResponseMessage(HttpStatusCode.Created) { Content = JsonContent.Create(answer) };
        }
    }

    private async Task<DeliveredMessage> Deliver(string to, string raw)
    {
        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var user = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == to);
        var mailbox = await db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == user.Id).Select(m => m.Id).SingleAsync();
        var store = scope.ServiceProvider.GetRequiredService<PgMailStore>();
        var s = new MemoryStream(Encoding.UTF8.GetBytes(raw.ReplaceLineEndings("\r\n")));
        var facts = MessageFacts.Extract(MimeMessage.Parse(s), s);
        s.Position = 0;
        return (await store.DeliverAsync(new DeliveryRequest(user.TenantId, s, facts, [new MailboxDelivery(mailbox, [SystemLabels.Inbox])], DateTimeOffset.UtcNow)))[0];
    }

    private static async Task<string?> Code(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.TryGetProperty("code", out var c) ? c.GetString() : null;

    [Fact]
    public async Task Attachments_are_saved_to_bluedrive_with_an_exchanged_token_and_drives_refusals_are_told_by_code()
    {
        var drive = new FakeDrive();
        DriveClient.Handler = drive;
        try
        {
            var tag = Guid.NewGuid().ToString("N")[..8];
            var d = await Deliver("hoa@bluemail.test", $"""
                From: a@doitac.test
                To: hoa@bluemail.test
                Subject: drive {tag}
                Message-ID: <drive-{tag}@t>
                MIME-Version: 1.0
                Content-Type: multipart/mixed; boundary="b"

                --b
                Content-Type: text/plain; charset=utf-8

                hai tệp
                --b
                Content-Type: application/pdf; name="báo cáo.pdf"
                Content-Disposition: attachment; filename*=utf-8''b%C3%A1o%20c%C3%A1o.pdf
                Content-Transfer-Encoding: base64

                {Convert.ToBase64String(Encoding.ASCII.GetBytes("%PDF-1.4 " + tag))}
                --b
                Content-Type: text/plain; name="note.txt"
                Content-Disposition: attachment; filename="note.txt"

                ghi chú {tag}
                --b--
                """);
            var token = await OidcLogin.LoginAsync(stack, "hoa@bluemail.test", StackFixture.UserPassword);
            using var api = OidcLogin.ApiClient(stack, token);
            var me = JsonDocument.Parse(await api.GetStringAsync("/api/v1/me")).RootElement.GetProperty("data");
            me.GetProperty("driveSave").GetBoolean().Should().BeTrue("BM_DRIVE_API_URL and BM_DRIVE_RESOURCE are set");
            var url = $"/api/v1/mail/messages/{d.MessageId}/save-to-drive";

            // No exchange rule BlueMail -> BlueDrive yet: BlueID refuses, nothing reaches Drive.
            stack.BlueId.ExchangeTargets.TryRemove("https://api.drive.test", out _);
            var refused = await api.PostAsJsonAsync(url, new { parts = new[] { "2" } });
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await Code(refused)).Should().Be("drive_not_allowed");
            drive.Calls.Should().BeEmpty();

            stack.BlueId.ExchangeTargets["https://api.drive.test"] = true;

            // A part that does not exist: nothing is uploaded, not even the good one.
            var missing = await api.PostAsJsonAsync(url, new { parts = new[] { "2", "9" } });
            missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
            drive.Calls.Should().BeEmpty();

            var saved = await api.PostAsJsonAsync(url, new { parts = new[] { "2", "3" } });
            var body = await saved.Content.ReadAsStringAsync();
            saved.StatusCode.Should().Be(HttpStatusCode.OK, body);
            var data = JsonDocument.Parse(body).RootElement.GetProperty("data");
            data.GetProperty("folderUrl").GetString().Should().Be("https://drive.test/folders/f-1");
            data.GetProperty("files").EnumerateArray().Select(f => f.GetProperty("name").GetString()).Should().Equal("báo cáo.pdf", "note.txt");

            var calls = drive.Calls.ToList();
            calls.Select(c => c.Method).Should().Equal("POST", "PUT", "PUT");
            calls[1].Url.Should().Be("https://drive.test/api/v1/folders/f-1/content?name=b%C3%A1o%20c%C3%A1o.pdf&conflict=rename");
            Encoding.ASCII.GetString(calls[1].Body).Should().Be("%PDF-1.4 " + tag, "the decoded file, not the MIME part");
            calls[1].ContentType.Should().Be("application/pdf");
            Encoding.UTF8.GetString(calls[2].Body).Should().Contain("ghi chú " + tag);
            foreach (var c in calls)
            {
                c.Token.Should().NotBe(token, "BlueMail's own token never goes to another product");
                var jwt = new JsonWebToken(c.Token);
                jwt.Audiences.Should().Equal("https://api.drive.test");
                jwt.GetClaim("scp").Value.Should().Be("drive.write");
            }

            // Drive's refusals carry a code; BlueMail tells which.
            drive.Refuse = "quota_exceeded";
            var full = await api.PostAsJsonAsync(url, new { parts = new[] { "3" } });
            full.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await Code(full)).Should().Be("drive_quota_exceeded");

            // Drive not reachable: 502 drive_unavailable, not a server error of BlueMail's.
            drive.Down = true;
            var down = await api.PostAsJsonAsync(url, new { parts = new[] { "3" } });
            down.StatusCode.Should().Be(HttpStatusCode.BadGateway);
            (await Code(down)).Should().Be("drive_unavailable");
            drive.Down = false;

            // Someone else's message: not found, like every other mail action.
            using var other = OidcLogin.ApiClient(stack, await OidcLogin.LoginAsync(stack, "lan@bluemail.test", StackFixture.UserPassword));
            (await other.PostAsJsonAsync(url, new { parts = new[] { "2" } })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        finally
        {
            DriveClient.Handler = null;
        }
    }

    /// <summary>Generated bytes, never held.</summary>
    private sealed class Zeros(long length) : Stream
    {
        private long _at;

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = (int)Math.Min(count, length - _at);
            buffer.AsSpan(offset, n).Fill((byte)'z');
            _at += n;
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _at; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_large_file_from_bluedrive_is_copied_without_holding_it_in_memory()
    {
        // BUG-284: copies (up to 150 MB) were read into a MemoryStream and copied once more, in an API of 512 MB.
        var drive = new FakeDrive { BigLength = 30L * 1024 * 1024 };
        DriveClient.Handler = drive;
        stack.BlueId.ExchangeTargets["https://api.drive.test"] = true;
        try
        {
            var token = await OidcLogin.LoginAsync(stack, "hoa@bluemail.test", StackFixture.UserPassword);
            using var api = OidcLogin.ApiClient(stack, token);
            (await api.PostAsJsonAsync("/api/v1/mail/uploads/from-drive", new { fileId = "d-1", name = "warm.txt", userAccessToken = "ignored" })).EnsureSuccessStatusCode();
            GC.Collect();
            var before = GC.GetTotalAllocatedBytes(precise: true);
            var up = await api.PostAsJsonAsync("/api/v1/mail/uploads/from-drive", new { fileId = "big", name = "lớn.bin", userAccessToken = "ignored" });
            var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
            var body = await up.Content.ReadAsStringAsync();
            up.StatusCode.Should().Be(HttpStatusCode.OK, body);
            JsonDocument.Parse(body).RootElement.GetProperty("data").GetProperty("length").GetInt64().Should().Be(drive.BigLength);
            allocated.Should().BeLessThan(200L * 1024 * 1024, "the copy goes through a temporary file (it took 376 MB for 30 MB)");

            // The uploaded content, read back for a preview: streamed, not the whole upload in memory twice.
            var id = JsonDocument.Parse(body).RootElement.GetProperty("data").GetProperty("id").GetGuid();
            GC.Collect();
            before = GC.GetTotalAllocatedBytes(precise: true);
            using var content = await api.GetAsync($"/api/v1/uploads/{id:N}/content", HttpCompletionOption.ResponseHeadersRead);
            content.StatusCode.Should().Be(HttpStatusCode.OK);
            await using var stream = await content.Content.ReadAsStreamAsync();
            var buffer = new byte[81920];
            long total = 0;
            int n;
            while ((n = await stream.ReadAsync(buffer)) > 0)
            {
                total += n;
            }

            allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
            total.Should().Be(drive.BigLength);
            allocated.Should().BeLessThan(16L * 1024 * 1024, "decrypted as it arrives, not a chunk of 8 MB at a time (BUG-289)");
        }
        finally
        {
            DriveClient.Handler = null;
        }
    }

    [Fact]
    public async Task Files_from_bluedrive_are_attached_as_copies_or_sent_as_links_that_recipients_get_access_to()
    {
        var drive = new FakeDrive();
        DriveClient.Handler = drive;
        stack.BlueId.ExchangeTargets["https://api.drive.test"] = true;

        try
        {
            var token = await OidcLogin.LoginAsync(stack, "hoa@bluemail.test", StackFixture.UserPassword);
            using var api = OidcLogin.ApiClient(stack, token);

            // "Attach as copy": an upload of the person, scanned, with Drive's bytes.
            var up = await api.PostAsJsonAsync("/api/v1/mail/uploads/from-drive", new { fileId = "d-42", name = "kế hoạch.txt", userAccessToken = "ignored" });
            var upBody = await up.Content.ReadAsStringAsync();
            up.StatusCode.Should().Be(HttpStatusCode.OK, upBody);
            var upload = JsonDocument.Parse(upBody).RootElement.GetProperty("data");
            upload.GetProperty("fileName").GetString().Should().Be("kế hoạch.txt");
            upload.GetProperty("scanStatus").GetString().Should().Be("Clean");
            var get = drive.Calls.Single(c => c.Method == "GET");
            get.Url.Should().Be("https://drive.test/api/v1/files/d-42/content");
            new JsonWebToken(get.Token).Audiences.Should().Equal("https://api.drive.test");
            upload.GetProperty("length").GetInt64().Should().Be(Encoding.UTF8.GetByteCount("nội dung " + get.Url));

            // "Share link": the link is kept in the draft (a bad URL is dropped, an unknown role becomes view) and access is given on send.
            var draft = await api.PostAsJsonAsync("/api/v1/mail/drafts", new
            {
                state = new
                {
                    from = "hoa@bluemail.test", subject = "Tài liệu", html = "<p><a href=\"https://drive.test/files/d-7\">ngân sách.xlsx</a></p>",
                    to = new[] { new { address = "lan@bluemail.test" }, new { address = "khach@partner.test" } },
                    driveLinks = new object[]
                    {
                        new { id = "d-7", name = "ngân sách.xlsx", webUrl = "https://drive.test/files/d-7", role = "owner" },
                        new { id = "d-8", name = "x", webUrl = "javascript:alert(1)", role = "edit" },
                        new { id = "d-9", name = "đã xoá khỏi thư", webUrl = "https://drive.test/files/d-9", role = "edit" },
                    },
                },
            });
            var draftBody = await draft.Content.ReadAsStringAsync();
            draft.StatusCode.Should().Be(HttpStatusCode.OK, draftBody);
            var saved = JsonDocument.Parse(draftBody).RootElement.GetProperty("data");
            var links = saved.GetProperty("state").GetProperty("driveLinks").EnumerateArray().ToList();
            links.Should().ContainSingle();
            links[0].GetProperty("role").GetString().Should().Be("view");

            var send = await api.PostAsJsonAsync($"/api/v1/mail/drafts/{saved.GetProperty("id").GetGuid()}/send", new { undoSeconds = 0 });
            var sendBody = await send.Content.ReadAsStringAsync();
            send.StatusCode.Should().Be(HttpStatusCode.OK, sendBody);
            var shares = JsonDocument.Parse(sendBody).RootElement.GetProperty("data").GetProperty("driveShares").EnumerateArray()
                .Select(x => (x.GetProperty("email").GetString(), x.GetProperty("outcome").GetString(),
                    x.TryGetProperty("reason", out var why) ? why.GetString() : null))
                .ToList();
            shares.Should().BeEquivalentTo(new[] { ("lan@bluemail.test", "link_only", (string?)null), ("khach@partner.test", "refused", "external_sharing_disabled") });
            var grant = drive.Calls.Single(c => c.Url.EndsWith("/grant", StringComparison.Ordinal));
            grant.Url.Should().Be("https://drive.test/api/v1/items/d-7/grant");
            JsonDocument.Parse(grant.Body).RootElement.GetProperty("role").GetString().Should().Be("view");
        }
        finally
        {
            DriveClient.Handler = null;
        }
    }
}
