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

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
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
            var refused = await api.PostAsJsonAsync(url, new { parts = new[] { "2" } });
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await Code(refused)).Should().Be("drive_not_allowed");
            drive.Calls.Should().BeEmpty();

            if (!stack.BlueId.ExchangeTargets.Contains("https://api.drive.test"))
            {
                stack.BlueId.ExchangeTargets.Add("https://api.drive.test");
            }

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

            // Someone else's message: not found, like every other mail action.
            using var other = OidcLogin.ApiClient(stack, await OidcLogin.LoginAsync(stack, "lan@bluemail.test", StackFixture.UserPassword));
            (await other.PostAsJsonAsync(url, new { parts = new[] { "2" } })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        finally
        {
            DriveClient.Handler = null;
        }
    }
}
