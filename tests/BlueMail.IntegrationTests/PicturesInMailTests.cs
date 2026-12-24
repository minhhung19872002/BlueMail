using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Persistence;
using BlueMail.IntegrationTests.Infrastructure;
using BlueMail.MailStore;
using BlueMail.Mime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BlueMail.IntegrationTests;

/// <summary>Pictures inside the text of a message, and files marked inline: read, sent, answered and forwarded (BUG-667..670).</summary>
[Collection(StackCollection.Name)]
public class PicturesInMailTests(StackFixture stack)
{
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    private async Task<HttpClient> Client(string email) => OidcLogin.ApiClient(stack, await OidcLogin.LoginAsync(stack, email, StackFixture.UserPassword));

    private static async Task<JsonElement> Data(HttpResponseMessage r)
    {
        var body = await r.Content.ReadAsStringAsync();
        r.IsSuccessStatusCode.Should().BeTrue(body);
        return JsonDocument.Parse(body).RootElement.GetProperty("data").Clone();
    }

    private async Task<List<Attachment>> FilesOf(Guid messageId)
    {
        await using var scope = stack.ApiScope();
        return await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().Attachments.IgnoreQueryFilters().AsNoTracking()
            .Where(a => a.MessageId == messageId).OrderBy(a => a.PartPath).ToListAsync();
    }

    private static async Task<Guid> Upload(HttpClient api, string name)
    {
        var create = new HttpRequestMessage(HttpMethod.Post, "/api/v1/uploads");
        create.Headers.Add("Tus-Resumable", "1.0.0");
        create.Headers.Add("Upload-Length", Png.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        create.Headers.Add("Upload-Metadata", "filename " + Convert.ToBase64String(Encoding.UTF8.GetBytes(name)) + ",filetype " + Convert.ToBase64String("image/png"u8.ToArray()));
        var id = (await Data(await api.SendAsync(create))).GetProperty("id").GetGuid();
        var patch = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/uploads/{id:N}") { Content = new ByteArrayContent(Png) };
        patch.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/offset+octet-stream");
        patch.Headers.Add("Tus-Resumable", "1.0.0");
        patch.Headers.Add("Upload-Offset", "0");
        (await api.SendAsync(patch)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        return id;
    }

    [Fact]
    public async Task The_link_of_a_large_file_says_when_the_file_is_gone()
    {
        // BUG-678: the content of a deleted upload has no chunks: the link answered 200 with the full length and sent nothing.
        using var api = await Client("thao@bluemail.test");
        var upload = await Upload(api, "large.png");
        var token = Guid.NewGuid().ToString("N");
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            var u = await db.Uploads.IgnoreQueryFilters().SingleAsync(x => x.Id == upload);
            db.LargeAttachments.Add(new BlueMail.Domain.Mail.LargeAttachment
            {
                TenantId = u.TenantId, UserId = u.UserId, ObjectKey = BlueMail.MailStore.UploadStore.ChunkKey(u.TenantId, u.Id, 0)[..^7],
                FileName = "large.png", ContentType = "image/png", Size = Png.Length, ExpiresAt = DateTimeOffset.UtcNow.AddDays(1),
                TokenHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(token))),
            });
            await db.SaveChangesAsync();
        }

        using var anyone = stack.Api.CreateClient();
        (await anyone.GetByteArrayAsync("/api/v1/files/" + token)).Should().Equal(Png);
        (await api.DeleteAsync($"/api/v1/uploads/{upload:N}")).EnsureSuccessStatusCode();
        using var gone = await anyone.GetAsync("/api/v1/files/" + token, HttpCompletionOption.ResponseHeadersRead);
        gone.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await gone.Content.ReadAsStringAsync()).Should().Contain("link_expired");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_picture_taken_out_of_the_text_is_not_sent(bool plainText)
    {
        using var api = await Client("thao@bluemail.test");
        var kept = await Upload(api, "kept.png");
        var removed = await Upload(api, "removed.png");
        object Picture(Guid id, string name) => new { kind = "upload", uploadId = id, fileName = name, contentType = "image/png", size = Png.Length, inline = true };
        var draft = await Data(await api.PostAsJsonAsync("/api/v1/mail/drafts", new
        {
            state = new
            {
                to = new[] { new { address = "tuan@bluemail.test" } }, subject = "pictures", html = $"<p>x <img src=\"cid:{kept:N}@upload\"></p>", plainText,
                attachments = new[] { Picture(kept, "kept.png"), Picture(removed, "removed.png") },
            },
        }));
        (await FilesOf(draft.GetProperty("messageId").GetGuid())).Select(a => a.FileName).Should().Equal(["kept.png"], "the person took the other one out and sees it nowhere");
    }

    [Fact]
    public async Task Files_marked_inline_and_text_after_them_are_seen_and_a_forward_keeps_everything()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var picture = Convert.ToBase64String(Png);
        // As Apple Mail writes it: text with a picture, a PDF marked inline, more text.
        var raw = $"""
            From: an@doitac.test
            To: thao@bluemail.test
            Subject: photos {tag}
            Message-ID: <{tag}@doitac.test>
            MIME-Version: 1.0
            Content-Type: multipart/mixed; boundary=m

            --m
            Content-Type: multipart/related; boundary=r

            --r
            Content-Type: text/html; charset=utf-8

            <p>before {tag} <img src="cid:pic1@phone"></p>
            --r
            Content-Type: image/png; name=pic.png
            Content-Disposition: inline; filename=pic.png
            Content-ID: <pic1@phone>
            Content-Transfer-Encoding: base64

            {picture}
            --r--
            --m
            Content-Type: application/pdf; name=report.pdf
            Content-Disposition: inline; filename=report.pdf

            %PDF-1.4
            --m
            Content-Type: text/html; charset=utf-8

            <p>after {tag}</p>
            --m--
            """;
        Guid id, threadId;
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            var user = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == "thao@bluemail.test");
            var mailbox = await db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == user.Id).Select(m => m.Id).SingleAsync();
            var s = new MemoryStream(Encoding.UTF8.GetBytes(raw.ReplaceLineEndings("\r\n")));
            var facts = MessageFacts.Extract(MimeMessage.Parse(s), s);
            s.Position = 0;
            var d = (await scope.ServiceProvider.GetRequiredService<PgMailStore>().DeliverAsync(new DeliveryRequest(user.TenantId, s, facts,
                [new MailboxDelivery(mailbox, [SystemLabels.Inbox])], DateTimeOffset.UtcNow)))[0];
            (id, threadId) = (d.MessageId, d.ThreadId);
        }

        using var api = await Client("thao@bluemail.test");
        var body = await Data(await api.GetAsync($"/api/v1/mail/messages/{id}/body"));
        body.GetProperty("htmlDocument").GetString().Should().Contain("before " + tag).And.Contain("after " + tag);
        var thread = await Data(await api.GetAsync($"/api/v1/mail/threads/{threadId}"));
        thread.GetProperty("messages")[0].GetProperty("attachments").EnumerateArray().Where(a => !a.GetProperty("inline").GetBoolean())
            .Select(a => a.GetProperty("fileName").GetString()).Should().Equal("report.pdf");

        var fwd = await Data(await api.GetAsync($"/api/v1/mail/compose/from-message/{id}?mode=forward"));
        fwd.GetProperty("attachments").EnumerateArray().Select(a => (a.GetProperty("fileName").GetString(), a.GetProperty("inline").GetBoolean()))
            .Should().BeEquivalentTo([("pic.png", true), ("report.pdf", false)]);
        fwd.GetProperty("html").GetString().Should().Contain($"src=\"cid:{id:N}.").And.Contain("after " + tag);
        var draft = await Data(await api.PostAsJsonAsync("/api/v1/mail/drafts", new { state = fwd }));
        var files = await FilesOf(draft.GetProperty("messageId").GetGuid());
        files.Select(a => (a.FileName, a.IsInline)).Should().BeEquivalentTo([("pic.png", true), ("report.pdf", false)]);

        // The reply quotes the text with its picture, not the file.
        var reply = await Data(await api.GetAsync($"/api/v1/mail/compose/from-message/{id}?mode=reply"));
        var part = reply.GetProperty("attachments").EnumerateArray().Should().ContainSingle().Subject.GetProperty("partPath").GetString();
        var shown = await api.GetAsync($"/api/v1/mail/messages/{id}/picture?part={part}");
        shown.Content.Headers.ContentType!.MediaType.Should().Be("image/png");
        (await shown.Content.ReadAsByteArrayAsync()).Should().Equal(Png);
        (await api.GetAsync($"/api/v1/mail/messages/{id}/picture?part=2")).StatusCode.Should().Be(HttpStatusCode.NotFound, "only pictures");
        using var other = await Client("tuan@bluemail.test");
        (await other.GetAsync($"/api/v1/mail/messages/{id}/picture?part={part}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // The message quoted is gone by the time the reply is saved: the reply goes without its picture, it is not refused.
        await using (var scope = stack.ApiScope())
        {
            await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().Messages.IgnoreQueryFilters().Where(m => m.Id == id)
                .ExecuteUpdateAsync(u => u.SetProperty(m => m.ExpungedAt, DateTimeOffset.UtcNow));
        }

        var answered = await Data(await api.PostAsJsonAsync("/api/v1/mail/drafts", new { state = reply }));
        (await FilesOf(answered.GetProperty("messageId").GetGuid())).Should().BeEmpty();
    }
}
