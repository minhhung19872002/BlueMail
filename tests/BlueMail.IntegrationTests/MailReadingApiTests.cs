using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR.Client;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Persistence;
using BlueMail.IntegrationTests.Infrastructure;
using BlueMail.MailStore;
using BlueMail.Mime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BlueMail.IntegrationTests;

/// <summary>Phase 4 web API: list, read, act, sync, attachments - over HTTP with a real BlueID token.</summary>
[Collection(StackCollection.Name)]
public class MailReadingApiTests(StackFixture stack)
{
    private async Task<(Guid Tenant, Guid Mailbox)> MailboxOf(string email)
    {
        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var user = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == email);
        return (user.TenantId, await db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == user.Id).Select(m => m.Id).SingleAsync());
    }

    private async Task<DeliveredMessage> Deliver(string to, string raw, IReadOnlyDictionary<string, VirusStatus>? status = null)
    {
        var (tenant, mailbox) = await MailboxOf(to);
        await using var scope = stack.ApiScope();
        var store = scope.ServiceProvider.GetRequiredService<PgMailStore>();
        var s = new MemoryStream(Encoding.UTF8.GetBytes(raw.ReplaceLineEndings("\r\n")));
        var facts = MessageFacts.Extract(MimeMessage.Parse(s), s);
        s.Position = 0;
        return (await store.DeliverAsync(new DeliveryRequest(tenant, s, facts, [new MailboxDelivery(mailbox, [SystemLabels.Inbox])], DateTimeOffset.UtcNow,
            AttachmentStatus: status)))[0];
    }

    private async Task<T> Db<T>(Func<BlueMailDbContext, Task<T>> query)
    {
        await using var scope = stack.ApiScope();
        return await query(scope.ServiceProvider.GetRequiredService<BlueMailDbContext>());
    }

    private async Task<HttpClient> Client(string email) => OidcLogin.ApiClient(stack, await OidcLogin.LoginAsync(stack, email, StackFixture.UserPassword));

    [Fact]
    public async Task Opening_a_large_message_does_not_read_it_into_memory()
    {
        // BUG-274: the body, the original and every download read the whole message into memory (a 50 MB one about 114 MB a
        // request): a few people opening one large message at once ran the API (512 MiB) out of memory.
        var tag = Guid.NewGuid().ToString("N")[..8];
        var file = System.Security.Cryptography.RandomNumberGenerator.GetBytes(22 * 1024 * 1024);
        var raw = $"From: a@doitac.test\r\nTo: thao@bluemail.test\r\nSubject: large {tag}\r\nMIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=b\r\n\r\n"
                  + $"--b\r\nContent-Type: text/plain\r\n\r\nthe body {tag}\r\n--b\r\nContent-Type: application/octet-stream\r\n"
                  + "Content-Disposition: attachment; filename=\"big.bin\"\r\nContent-Transfer-Encoding: base64\r\n\r\n"
                  + Convert.ToBase64String(file, Base64FormattingOptions.InsertLineBreaks) + "\r\n--b--\r\n";
        var d = await Deliver("thao@bluemail.test", raw);
        using var api = await Client("thao@bluemail.test");
        static async Task<long> Allocated(Func<Task> action)
        {
            GC.Collect();
            var before = GC.GetTotalAllocatedBytes(precise: true);
            await action();
            return GC.GetTotalAllocatedBytes(precise: true) - before;
        }

        // Once first: the first request of a client also signs in and compiles code.
        await Data(await api.GetAsync($"/api/v1/mail/messages/{d.MessageId}/original"));
        await Data(await api.GetAsync($"/api/v1/mail/messages/{d.MessageId}/body"));
        const long Limit = 24L * 1024 * 1024; // less than the message (30 MB), which a request had about four times
        JsonElement original = default, body = default;
        (await Allocated(async () => original = await Data(await api.GetAsync($"/api/v1/mail/messages/{d.MessageId}/original")))).Should().BeLessThan(Limit);
        original.GetProperty("headers").GetString().Should().StartWith("From: a@doitac.test").And.HaveLength(BlueMail.Application.Features.Mail.GetOriginalHandler.MaxShownBytes);
        (await Allocated(async () => body = await Data(await api.GetAsync($"/api/v1/mail/messages/{d.MessageId}/body")))).Should().BeLessThan(Limit);
        body.GetRawText().Should().Contain("the body " + tag);

        // BUG-286: a file was decoded into memory whole (and copied once more) for each download, and so was every file of the zip.
        var thread = await (await api.GetAsync($"/api/v1/mail/threads/{d.ThreadId}")).Content.ReadAsStringAsync();
        var link = new Uri(System.Text.RegularExpressions.Regex.Matches(thread, "https?://[^\"]+/api/v1/mail/p/[^\"]+").Select(m => m.Value).First()).PathAndQuery;
        await (await api.GetAsync(link)).Content.ReadAsByteArrayAsync();
        long received = 0;
        (await Allocated(async () =>
        {
            using var res = await api.GetAsync(link, HttpCompletionOption.ResponseHeadersRead);
            res.EnsureSuccessStatusCode();
            await using var s = await res.Content.ReadAsStreamAsync();
            var buffer = new byte[81920];
            int n;
            while ((n = await s.ReadAsync(buffer)) > 0)
            {
                received += n;
            }
        })).Should().BeLessThan(Limit);
        received.Should().Be(file.Length);
    }

    [Fact]
    public async Task A_very_long_body_is_clipped_instead_of_cleaned_whole()
    {
        // BUG-292: a stranger's body of 10 MB of HTML took 2 GB of allocations and 48 s at every opening (and at every reply).
        var tag = Guid.NewGuid().ToString("N")[..8];
        var html = "<p>start " + tag + "</p>" + string.Concat(Enumerable.Repeat("<div class=\"c\"><p>row <b>bold</b> <a href=\"https://example.com/x\">link</a></p></div>\r\n", 120_000));
        var raw = $"From: a@doitac.test\r\nTo: thao@bluemail.test\r\nSubject: html {tag}\r\nMIME-Version: 1.0\r\nContent-Type: text/html; charset=utf-8\r\n\r\n" + html;
        var d = await Deliver("thao@bluemail.test", raw);
        using var api = await Client("thao@bluemail.test");
        GC.Collect();
        var before = GC.GetTotalAllocatedBytes(precise: true);
        var body = await Data(await api.GetAsync($"/api/v1/mail/messages/{d.MessageId}/body"));
        (GC.GetTotalAllocatedBytes(precise: true) - before).Should().BeLessThan(300L * 1024 * 1024);
        body.GetProperty("clipped").GetBoolean().Should().BeTrue();
        body.GetProperty("htmlDocument").GetString().Should().Contain("start " + tag);
        body.GetProperty("htmlDocument").GetString()!.Length.Should().BeLessThan(1024 * 1024);

        // Replying quotes the same beginning.
        GC.Collect();
        before = GC.GetTotalAllocatedBytes(precise: true);
        (await Data(await api.GetAsync($"/api/v1/mail/compose/from-message/{d.MessageId}?mode=reply"))).GetRawText().Should().Contain("start " + tag);
        (GC.GetTotalAllocatedBytes(precise: true) - before).Should().BeLessThan(300L * 1024 * 1024);
    }

    [Fact]
    public async Task The_zip_of_a_message_of_many_files_reads_the_message_once()
    {
        // BUG-321: the zip opened (read, decrypted, parsed) the whole message again for every file; a stranger's message of
        // 50 MB may hold 10 000 parts.
        var tag = Guid.NewGuid().ToString("N")[..8];
        var sb = new StringBuilder($"From: a@doitac.test\r\nTo: thao@bluemail.test\r\nSubject: many {tag}\r\nMIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=b\r\n\r\n");
        sb.Append("--b\r\nContent-Type: text/plain\r\n\r\n").Append(string.Concat(Enumerable.Repeat(new string('x', 76) + "\r\n", 3_000_000 / 78))).Append("\r\n");
        for (var i = 0; i < 400; i++)
        {
            sb.Append($"--b\r\nContent-Type: text/plain\r\nContent-Disposition: attachment; filename=\"f{i}.txt\"\r\n\r\nfile {i}\r\n");
        }

        sb.Append("--b--\r\n");
        var d = await Deliver("thao@bluemail.test", sb.ToString());
        using var api = await Client("thao@bluemail.test");
        var zipUrl = (await Data(await api.GetAsync($"/api/v1/mail/messages/{d.MessageId}/body"))).GetProperty("zipUrl").GetString();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var bytes = await api.GetByteArrayAsync(new Uri(zipUrl!).PathAndQuery);
        sw.Stop();
        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(bytes));
        zip.Entries.Should().HaveCount(400);
        using (var r = new StreamReader(zip.GetEntry("f399.txt")!.Open()))
        {
            r.ReadToEnd().Should().Be("file 399");
        }

        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(8), "the message of 3 MB is read once, not 400 times");
    }

    [Fact]
    public async Task A_draft_of_many_files_of_one_message_reads_that_message_once()
    {
        // BUG-322: every forwarded file read its whole message again; 100 small files of one large message at every draft save.
        var tag = Guid.NewGuid().ToString("N")[..8];
        var sb = new StringBuilder($"From: a@doitac.test\r\nTo: thao@bluemail.test\r\nSubject: fwd many {tag}\r\nMIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=b\r\n\r\n");
        sb.Append("--b\r\nContent-Type: text/plain\r\n\r\n").Append(string.Concat(Enumerable.Repeat(new string('x', 76) + "\r\n", 6_000_000 / 78))).Append("\r\n");
        for (var i = 0; i < 100; i++)
        {
            sb.Append($"--b\r\nContent-Type: text/plain\r\nContent-Disposition: attachment; filename=\"f{i}.txt\"\r\n\r\nfile {i}\r\n");
        }

        sb.Append("--b--\r\n");
        var d = await Deliver("thao@bluemail.test", sb.ToString());
        var parts = await Db(db => db.Attachments.IgnoreQueryFilters().Where(a => a.MessageId == d.MessageId && !a.IsInline)
            .Select(a => new { a.PartPath, a.FileName }).ToListAsync());
        parts.Should().HaveCount(100);
        using var api = await Client("thao@bluemail.test");
        var state = new
        {
            to = new[] { new { address = "lan@bluemail.test" } }, subject = "Fwd: many " + tag, html = "<p>x</p>",
            attachments = parts.Select(p => new { kind = "part", messageId = d.MessageId, partPath = p.PartPath, fileName = p.FileName, contentType = "text/plain", size = 8, inline = false }).ToArray(),
        };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var saved = await Data(await api.PostAsJsonAsync("/api/v1/mail/drafts", new { state }));
        sw.Stop();
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(8), "the message of 6 MB is read once, not 100 times");
        (await api.DeleteAsync($"/api/v1/mail/drafts/{saved.GetProperty("id").GetGuid()}")).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Every_file_of_a_message_comes_in_one_zip()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var raw = $"From: a@doitac.test\r\nTo: thao@bluemail.test\r\nSubject: zip {tag}\r\nMIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=b\r\n\r\n"
                  + "--b\r\nContent-Type: text/plain\r\n\r\nbody\r\n"
                  + "--b\r\nContent-Type: text/plain\r\nContent-Disposition: attachment; filename=\"a.txt\"\r\n\r\nfirst " + tag + "\r\n"
                  + "--b\r\nContent-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=\"b.bin\"\r\nContent-Transfer-Encoding: base64\r\n\r\n"
                  + Convert.ToBase64String(Encoding.ASCII.GetBytes("second " + tag)) + "\r\n--b--\r\n";
        var d = await Deliver("thao@bluemail.test", raw);
        using var api = await Client("thao@bluemail.test");
        var zipUrl = (await Data(await api.GetAsync($"/api/v1/mail/messages/{d.MessageId}/body"))).GetProperty("zipUrl").GetString();
        using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(await api.GetByteArrayAsync(new Uri(zipUrl!).PathAndQuery)));
        zip.Entries.Select(e => e.FullName).Should().BeEquivalentTo("a.txt", "b.bin");
        string Text(string name)
        {
            using var r = new StreamReader(zip.GetEntry(name)!.Open());
            return r.ReadToEnd();
        }

        Text("a.txt").Should().Be("first " + tag);
        Text("b.bin").Should().Be("second " + tag);
    }

    [Fact]
    public async Task A_mailbox_has_a_bounded_number_of_labels_nested_a_bounded_depth()
    {
        // BUG-175: labels had no limit, and every IMAP command lists them all.
        Guid tenant, mailbox;
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            tenant = await db.Users.IgnoreQueryFilters().Where(x => x.PrimaryEmail == "lan@bluemail.test").Select(x => x.TenantId).SingleAsync();
        }

        var sub = Guid.NewGuid();
        var email = $"nhan-{sub.ToString("N")[..8]}@bluemail.test";
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(sub.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        (await api.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();

        // Nesting: 32 levels are fine, the 33rd is refused.
        Guid? parent = null;
        for (var i = 1; i <= PgMailStore.MaxLabelDepth; i++)
        {
            parent = (await Data(await api.PostAsJsonAsync("/api/v1/mail/labels", new { name = "L" + i, parentId = parent }))).GetGuid();
        }

        var deep = await api.PostAsJsonAsync("/api/v1/mail/labels", new { name = "L33", parentId = parent });
        deep.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await deep.Content.ReadAsStringAsync()).Should().Contain("too_many_labels");

        // Count: fill the mailbox up to the limit, then one more is refused.
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            mailbox = await db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == sub).Select(m => m.Id).SingleAsync();
            db.Labels.AddRange(Enumerable.Range(0, PgMailStore.MaxLabels - PgMailStore.MaxLabelDepth).Select(i => new Label
            {
                TenantId = tenant, MailboxId = mailbox, Name = "Đầy " + i, UidValidity = 1_000_000 + i,
            }));
            await db.SaveChangesAsync();
            // Made over days, so that only MaxLabels refuses the next one (not MaxNewLabelsPerDay, BUG-329).
            await db.Labels.IgnoreQueryFilters().Where(l => l.MailboxId == mailbox && l.SystemKey == null)
                .ExecuteUpdateAsync(l => l.SetProperty(x => x.CreatedAt, DateTimeOffset.UtcNow.AddDays(-2)));
        }

        var full = await api.PostAsJsonAsync("/api/v1/mail/labels", new { name = "Một nữa" });
        full.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await full.Content.ReadAsStringAsync()).Should().Contain("too_many_labels");
        (await Data(await api.GetAsync("/api/v1/mail/labels"))).GetProperty("labels").EnumerateArray()
            .Count(l => l.GetProperty("systemKey").ValueKind == JsonValueKind.Null).Should().Be(PgMailStore.MaxLabels);
    }

    [Fact]
    public async Task A_mailbox_makes_a_bounded_number_of_labels_a_day_deleted_ones_included()
    {
        // BUG-329: MaxLabels counts live labels and deleted ones stay, so creating and deleting in a loop grew mail.labels for ever.
        Guid tenant, mailbox;
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            tenant = await db.Users.IgnoreQueryFilters().Where(x => x.PrimaryEmail == "lan@bluemail.test").Select(x => x.TenantId).SingleAsync();
        }

        var sub = Guid.NewGuid();
        var email = $"nhan-{sub.ToString("N")[..8]}@bluemail.test";
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(sub.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        (await api.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        var made = (await Data(await api.PostAsJsonAsync("/api/v1/mail/labels", new { name = "Made" }))).GetGuid();
        (await api.DeleteAsync($"/api/v1/mail/labels/{made}")).IsSuccessStatusCode.Should().BeTrue();
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            mailbox = await db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == sub).Select(m => m.Id).SingleAsync();
            db.Labels.AddRange(Enumerable.Range(0, PgMailStore.MaxNewLabelsPerDay - 2).Select(i => new Label
            {
                TenantId = tenant, MailboxId = mailbox, Name = "Gone " + i, UidValidity = 2_000_000 + i, DeletedAt = DateTimeOffset.UtcNow,
            }));
            await db.SaveChangesAsync();
        }

        (await api.PostAsJsonAsync("/api/v1/mail/labels", new { name = "Last of the day" })).IsSuccessStatusCode.Should().BeTrue();
        var refused = await api.PostAsJsonAsync("/api/v1/mail/labels", new { name = "One more" });
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("too_many_labels");

        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            await db.Labels.IgnoreQueryFilters().Where(l => l.MailboxId == mailbox && l.SystemKey == null)
                .ExecuteUpdateAsync(l => l.SetProperty(x => x.CreatedAt, DateTimeOffset.UtcNow.AddDays(-2)));
        }

        (await api.PostAsJsonAsync("/api/v1/mail/labels", new { name = "Next day" })).IsSuccessStatusCode.Should().BeTrue();
    }

    private static async Task<JsonElement> Data(HttpResponseMessage r)
    {
        var body = await r.Content.ReadAsStringAsync();
        r.IsSuccessStatusCode.Should().BeTrue(body);
        return JsonDocument.Parse(body).RootElement.GetProperty("data").Clone();
    }

    private static async Task<Guid> LabelId(HttpClient api, string key)
    {
        var labels = await Data(await api.GetAsync("/api/v1/mail/labels"));
        return labels.GetProperty("labels").EnumerateArray().First(l => l.GetProperty("systemKey").GetString() == key).GetProperty("id").GetGuid();
    }

    private static string Path(string signedUrl) => new Uri(signedUrl).PathAndQuery;

    [Fact]
    public async Task Link_preview_never_reaches_internal_addresses()
    {
        using var api = await Client("thao@bluemail.test");
        // The stack's own services and the cloud metadata address: no preview, no error that tells what is there.
        foreach (var url in new[] { "http://10.77.0.25/", "http://169.254.169.254/latest/meta-data/", "http://localhost/" })
        {
            var r = await api.GetAsync("/api/v1/mail/link-preview?url=" + Uri.EscapeDataString(url));
            r.StatusCode.Should().Be(HttpStatusCode.OK, url);
            (await Data(r)).ValueKind.Should().Be(JsonValueKind.Null, url);
        }

        foreach (var url in new[] { "file:///etc/passwd", "http://example.com:8080/", "gopher://example.com/", "not a url" })
        {
            (await api.GetAsync("/api/v1/mail/link-preview?url=" + Uri.EscapeDataString(url))).StatusCode.Should().Be(HttpStatusCode.BadRequest, url);
        }
    }

    [Fact]
    public async Task Link_previews_are_limited_per_person_so_BlueMail_sends_no_stream_of_requests_for_anyone()
    {
        // BUG-348: each preview is a GET from BlueMail to a site the caller names; previews are made when a link is pasted.
        Guid tenant;
        await using (var scope = stack.ApiScope())
        {
            tenant = await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().Users.IgnoreQueryFilters()
                .Where(u => u.PrimaryEmail == "thao@bluemail.test").Select(u => u.TenantId).SingleAsync();
        }

        async Task<HttpClient> Fresh()
        {
            var email = "preview-" + Guid.NewGuid().ToString("N")[..8] + "@bluemail.test";
            var sub = await stack.SignInNewPersonAsync(tenant, email);
            return stack.BlueIdClient(stack.BlueId.UserToken(sub.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        }

        const string url = "/api/v1/mail/link-preview?url=http%3A%2F%2F127.0.0.1%2F"; // blocked by the fetcher at once: no request leaves
        using var api = await Fresh();
        for (var i = 0; i < BlueMail.Application.Features.Mail.LinkPreviewHandler.MaxPerHour; i++)
        {
            (await api.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.OK, $"preview {i + 1} of the hour");
        }

        (await api.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        using var other = await Fresh();
        (await other.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.OK, "the bound is per person");
    }

    [Fact]
    public async Task Inbox_list_thread_body_and_cursor_paging()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        for (var i = 0; i < 3; i++)
        {
            await Deliver("thao@bluemail.test", $"From: \"Đối tác {i}\" <p{i}@doitac.test>\nTo: thao@bluemail.test\nSubject: page {tag} {i}\nMessage-ID: <{tag}{i}@t>\n\nbody {i}\n");
        }

        using var api = await Client("thao@bluemail.test");
        var inbox = await LabelId(api, SystemLabels.Inbox);
        var first = await Data(await api.GetAsync($"/api/v1/mail/conversations?labelId={inbox}&limit=2"));
        first.GetProperty("items").GetArrayLength().Should().Be(2);
        first.GetProperty("total").GetInt64().Should().BeGreaterThanOrEqualTo(3);
        var cursor = first.GetProperty("nextCursor").GetString();
        cursor.Should().NotBeNull();
        var second = await Data(await api.GetAsync($"/api/v1/mail/conversations?labelId={inbox}&limit=2&cursor={Uri.EscapeDataString(cursor!)}"));
        var ids1 = first.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("threadId").GetGuid());
        var ids2 = second.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("threadId").GetGuid());
        ids1.Intersect(ids2).Should().BeEmpty("cursor pages never overlap");

        var top = first.GetProperty("items")[0];
        top.GetProperty("subject").GetString().Should().Be($"page {tag} 2", "newest first");
        top.GetProperty("participants")[0].GetProperty("name").GetString().Should().Be("Đối tác 2");

        var thread = await Data(await api.GetAsync($"/api/v1/mail/threads/{top.GetProperty("threadId").GetGuid()}"));
        var msg = thread.GetProperty("messages")[0].GetProperty("message");
        var body = await Data(await api.GetAsync($"/api/v1/mail/messages/{msg.GetProperty("id").GetGuid()}/body"));
        body.GetProperty("text").GetString().Should().Contain("body 2");
    }

    [Fact]
    public async Task The_row_of_a_conversation_names_the_draft_only_in_drafts()
    {
        // "Reply" in the list answered the person's own unfinished draft, and Drafts opened the mail that came after it.
        var tag = Guid.NewGuid().ToString("N")[..8];
        const string me = "thao@bluemail.test";
        using var api = await Client(me);
        async Task<Guid> Named(string key) => (await Data(await api.GetAsync($"/api/v1/mail/conversations?labelId={await LabelId(api, key)}&limit=100"))).GetProperty("items")
            .EnumerateArray().Should().ContainSingle(c => c.GetProperty("subject").GetString()!.Contains(tag)).Which.GetProperty("latestMessageId").GetGuid();
        var first = await Deliver(me, $"From: a@doitac.test\nTo: {me}\nSubject: plan {tag}\nMessage-ID: <k1{tag}@t>\n\nfirst\n");
        var reply = await Data(await api.GetAsync($"/api/v1/mail/compose/from-message/{first.MessageId}?mode=reply"));
        var draft = (await Data(await api.PostAsJsonAsync("/api/v1/mail/drafts", new { state = reply }))).GetProperty("messageId").GetGuid();
        (await Db(db => db.Messages.IgnoreQueryFilters().Where(m => m.Id == draft).Select(m => m.ThreadId).SingleAsync())).Should().Be(first.ThreadId, "one conversation");
        (await Named(SystemLabels.Inbox)).Should().Be(first.MessageId);
        (await Named(SystemLabels.Drafts)).Should().Be(draft);

        var later = await Deliver(me, $"From: a@doitac.test\nTo: {me}\nSubject: Re: plan {tag}\nMessage-ID: <k2{tag}@t>\nIn-Reply-To: <k1{tag}@t>\n\nlater\n");
        later.ThreadId.Should().Be(first.ThreadId);
        (await Named(SystemLabels.Inbox)).Should().Be(later.MessageId);
        (await Named(SystemLabels.Drafts)).Should().Be(draft);
    }

    [Fact]
    public async Task A_thread_view_lists_a_bounded_number_of_attachments_per_message()
    {
        // BUG-377: every attachment row of every message was loaded and listed: a stranger's message of 10 000 tiny parts, in a
        // thread of 100 such messages, was a million rows in one answer.
        var tag = Guid.NewGuid().ToString("N")[..8];
        var max = PgMailStore.MaxAttachmentsShown;
        var sb = new StringBuilder();
        sb.Append($"From: many@x.test\r\nTo: kenji@bluemail.test\r\nSubject: parts {tag}\r\nMessage-ID: <{tag}@x.test>\r\nMIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=b\r\n\r\n");
        for (var i = 0; i < max + 20; i++)
        {
            sb.Append($"--b\r\nContent-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=\"f{i:D4}.bin\"\r\n\r\nx\r\n");
        }

        sb.Append("--b--\r\n");
        var d = await Deliver("kenji@bluemail.test", sb.ToString());
        using var api = await Client("kenji@bluemail.test");
        var thread = await Data(await api.GetAsync($"/api/v1/mail/threads/{d.ThreadId}"));
        var atts = thread.GetProperty("messages")[0].GetProperty("attachments").EnumerateArray().ToList();
        atts.Should().HaveCount(max);
        atts[0].GetProperty("fileName").GetString().Should().Be("f0000.bin", "the first parts are listed");
    }

    [Fact]
    public async Task A_mailbox_trusts_a_bounded_number_of_image_senders_and_forgets_the_oldest()
    {
        // BUG-370: every "always show images from this sender" added a row for good (no way to take one back): appending a
        // message with a new From, trusting it and deleting it grew the table without end.
        var (tenant, _) = await MailboxOf("kenji@bluemail.test");
        var email = "trusted-" + Guid.NewGuid().ToString("N")[..8] + "@bluemail.test";
        var sub = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(sub.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        (await api.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        var (_, mailbox) = await MailboxOf(email);
        var max = PgMailStore.MaxTrustedImageSenders;
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            var old = DateTimeOffset.UtcNow.AddDays(-30);
            db.TrustedImageSenders.AddRange(Enumerable.Range(0, max).Select(i => new TrustedImageSender
            {
                Id = Guid.NewGuid(), TenantId = tenant, MailboxId = mailbox, Address = $"s{i}@old.test", CreatedAt = old.AddMinutes(i),
            }));
            await db.SaveChangesAsync();
            await db.TrustedImageSenders.IgnoreQueryFilters().Where(x => x.MailboxId == mailbox && x.Address == "s0@old.test")
                .ExecuteUpdateAsync(x => x.SetProperty(t => t.CreatedAt, old));
        }

        var tag = Guid.NewGuid().ToString("N")[..8];
        var d = await Deliver(email, $"From: news@shop.test\r\nTo: {email}\r\nSubject: trust {tag}\r\nMessage-ID: <{tag}@shop.test>\r\n\r\nHi\r\n");
        (await api.PostAsync($"/api/v1/mail/messages/{d.MessageId}/trust-images", null)).EnsureSuccessStatusCode();
        await using var check = stack.ApiScope();
        var rows = await check.ServiceProvider.GetRequiredService<BlueMailDbContext>().TrustedImageSenders.IgnoreQueryFilters()
            .Where(x => x.MailboxId == mailbox).Select(x => x.Address).ToListAsync();
        rows.Should().HaveCount(max).And.Contain("news@shop.test").And.NotContain("s0@old.test");
    }

    [Fact]
    public async Task Outside_images_are_fetched_a_bounded_number_of_times_per_person()
    {
        // BUG-349: an image link of a message one sent oneself, asked for again and again, was a GET from BlueMail each time.
        var (tenant, _) = await MailboxOf("kenji@bluemail.test");
        var email = "images-" + Guid.NewGuid().ToString("N")[..8] + "@bluemail.test";
        var sub = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(sub.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        var tag = Guid.NewGuid().ToString("N")[..8];
        var d = await Deliver(email, $"""
            From: news@shop.test
            To: {email}
            Subject: images {tag}
            Message-ID: <{tag}@shop.test>
            MIME-Version: 1.0
            Content-Type: text/html; charset=utf-8

            <p>Sale</p><img src="https://127.0.0.1/o.gif">
            """);
        (await api.PostAsync($"/api/v1/mail/messages/{d.MessageId}/trust-images", null)).EnsureSuccessStatusCode();
        var html = (await Data(await api.GetAsync($"/api/v1/mail/messages/{d.MessageId}/body"))).GetProperty("htmlDocument").GetString()!;
        var img = System.Text.RegularExpressions.Regex.Match(html, "/api/v1/mail/img/[A-Za-z0-9_.~-]+").Value;
        img.Should().NotBeEmpty(html);
        using var anon = stack.Api.CreateClient(); // signed URLs need no bearer token
        (await anon.GetAsync(img)).StatusCode.Should().Be(HttpStatusCode.Forbidden, "a loopback image is blocked, and counted");

        var userId = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == email).Select(u => u.Id).SingleAsync());
        await using (var scope = stack.ApiScope())
        {
            var valkey = scope.ServiceProvider.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>();
            for (var i = 1; i < BlueMail.Application.Features.Mail.SignedContent.MaxImagesPerHour; i++)
            {
                await BlueMail.Application.Common.HourlyBudget.TakeAsync(valkey, "image", tenant, userId, int.MaxValue);
            }
        }

        (await anon.GetAsync(img)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "the hour's images are used up");
    }

    [Fact]
    public async Task Html_body_is_sanitized_and_remote_images_follow_the_trust_choice()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var d = await Deliver("kenji@bluemail.test", $"""
            From: news@shop.test
            To: kenji@bluemail.test
            Subject: html {tag}
            Message-ID: <{tag}@shop.test>
            MIME-Version: 1.0
            Content-Type: text/html; charset=utf-8

            <p onclick="steal()">Sale</p><script>alert(1)</script><img src="https://track.shop.test/o.gif"><a href="javascript:x()">x</a>
            """);
        using var api = await Client("kenji@bluemail.test");
        var body = await Data(await api.GetAsync($"/api/v1/mail/messages/{d.MessageId}/body"));
        var html = body.GetProperty("htmlDocument").GetString()!;
        html.Should().Contain("Sale").And.NotContain("<script").And.NotContain("onclick").And.NotContain("javascript:").And.NotContain("track.shop.test");
        html.Should().Contain("Content-Security-Policy");
        body.GetProperty("hasRemoteImages").GetBoolean().Should().BeTrue();
        body.GetProperty("remoteImagesShown").GetBoolean().Should().BeFalse();

        (await api.PostAsync($"/api/v1/mail/messages/{d.MessageId}/trust-images", null)).EnsureSuccessStatusCode();
        var again = await Data(await api.GetAsync($"/api/v1/mail/messages/{d.MessageId}/body"));
        again.GetProperty("senderTrusted").GetBoolean().Should().BeTrue();
        again.GetProperty("htmlDocument").GetString().Should().Contain("/api/v1/mail/img/", "images now go through the proxy");

        // The same From with DMARC failed is not the trusted sender: no images without asking (BUG-201).
        var forged = await Deliver("kenji@bluemail.test", $"""
            From: news@shop.test
            To: kenji@bluemail.test
            Subject: forged {tag}
            Message-ID: <f{tag}@shop.test>
            MIME-Version: 1.0
            Content-Type: text/html; charset=utf-8

            <p>Sale</p><img src="https://track.shop.test/f.gif">
            """);
        await using (var scope = stack.ApiScope())
        {
            await scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>().Messages.IgnoreQueryFilters()
                .Where(m => m.Id == forged.MessageId).ExecuteUpdateAsync(m => m.SetProperty(x => x.AuthResults, "{\"spf\":\"fail\",\"dmarc\":\"fail\"}"));
        }

        var refused = await Data(await api.GetAsync($"/api/v1/mail/messages/{forged.MessageId}/body"));
        refused.GetProperty("senderTrusted").GetBoolean().Should().BeFalse();
        refused.GetProperty("remoteImagesShown").GetBoolean().Should().BeFalse();

        // A colleague trusted for images; the same address from outside with only a valid ARC chain is not them (BUG-202).
        var colleague = $"colleague.{tag}@bluemail.test";
        var inside = await Deliver("kenji@bluemail.test", $"""
            From: {colleague}
            To: kenji@bluemail.test
            Subject: inside {tag}
            Message-ID: <i{tag}@bluemail.test>
            MIME-Version: 1.0
            Content-Type: text/html; charset=utf-8

            <p>Plan</p><img src="https://img.shop.test/i.gif">
            """);
        (await api.PostAsync($"/api/v1/mail/messages/{inside.MessageId}/trust-images", null)).EnsureSuccessStatusCode();
        var sealedOutside = await Deliver("kenji@bluemail.test", $"""
            From: {colleague}
            To: kenji@bluemail.test
            Subject: sealed {tag}
            Message-ID: <s{tag}@attacker.test>
            MIME-Version: 1.0
            Content-Type: text/html; charset=utf-8

            <p>Plan</p><img src="https://track.attacker.test/s.gif">
            """);
        await using (var scope = stack.ApiScope())
        {
            await scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>().Messages.IgnoreQueryFilters()
                .Where(m => m.Id == sealedOutside.MessageId).ExecuteUpdateAsync(m => m.SetProperty(x => x.AuthResults, "{\"spf\":\"none\",\"dmarc\":\"none\",\"arc\":\"pass\"}"));
        }

        (await Data(await api.GetAsync($"/api/v1/mail/messages/{inside.MessageId}/body"))).GetProperty("senderTrusted").GetBoolean().Should().BeTrue();
        (await Data(await api.GetAsync($"/api/v1/mail/messages/{sealedOutside.MessageId}/body"))).GetProperty("senderTrusted").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Storage_shows_space_per_folder_and_the_largest_messages()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var big = new string('x', 300_000);
        var d = await Deliver("kenji@bluemail.test", $"""
            From: files@shop.test
            To: kenji@bluemail.test
            Subject: big {tag}
            Message-ID: <big{tag}@shop.test>

            {big}
            """);
        using var api = await Client("kenji@bluemail.test");
        var storage = await Data(await api.GetAsync("/api/v1/mail/storage"));
        storage.GetProperty("usedBytes").GetInt64().Should().BeGreaterThan(300_000);
        var inbox = storage.GetProperty("folders").EnumerateArray().Single(f => f.GetProperty("systemKey").GetString() == "INBOX");
        inbox.GetProperty("bytes").GetInt64().Should().BeGreaterThan(300_000);
        inbox.GetProperty("messages").GetInt32().Should().BeGreaterThan(0);
        storage.GetProperty("largest").EnumerateArray().Should().Contain(m => m.GetProperty("messageId").GetGuid() == d.MessageId);
    }

    [Fact]
    public async Task Reading_in_plain_text_sends_no_html_until_asked_for_one_message()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var d = await Deliver("kenji@bluemail.test", $"""
            From: news@shop.test
            To: kenji@bluemail.test
            Subject: plain {tag}
            Message-ID: <p{tag}@shop.test>
            MIME-Version: 1.0
            Content-Type: text/html; charset=utf-8

            <p>Xin chào <b>{tag}</b></p><img src="https://track.shop.test/o.gif">
            """);
        using var api = await Client("kenji@bluemail.test");
        try
        {
            (await api.PutAsJsonAsync("/api/v1/me/settings", new { readAsPlainText = true })).EnsureSuccessStatusCode();
            var body = await Data(await api.GetAsync($"/api/v1/mail/messages/{d.MessageId}/body"));
            body.GetProperty("htmlDocument").ValueKind.Should().Be(JsonValueKind.Null, "no HTML reaches the browser");
            body.GetProperty("text").GetString().Should().Contain("Xin chào").And.Contain(tag);
            body.GetProperty("convertedToText").GetBoolean().Should().BeTrue();

            var html = await Data(await api.GetAsync($"/api/v1/mail/messages/{d.MessageId}/body?showHtml=true"));
            html.GetProperty("htmlDocument").GetString().Should().Contain(tag);
            html.GetProperty("convertedToText").GetBoolean().Should().BeFalse();
        }
        finally
        {
            (await api.PutAsJsonAsync("/api/v1/me/settings", new { readAsPlainText = false })).EnsureSuccessStatusCode();
        }
    }

    [Fact]
    public async Task Settings_changed_at_once_or_from_an_old_page_do_not_undo_each_other()
    {
        // BUG-529: the web sent every setting back with each change: a page opened long ago, or two changes in a row, undid the others.
        using var api = await Client("kenji@bluemail.test");
        const string url = "/api/v1/me/settings";
        var before = await Data(await api.GetAsync(url));
        try
        {
            (await api.PutAsJsonAsync(url, new { })).EnsureSuccessStatusCode();
            var changes = new object[]
            {
                new { externalImages = "ASK" }, new { readAsPlainText = true }, new { pageSize = 25 }, new { trustContacts = true }, new { favorites = new[] { "/mail/sent" } },
            };
            foreach (var r in await Task.WhenAll(changes.Select(c => api.PatchAsJsonAsync(url, c))))
            {
                r.StatusCode.Should().Be(HttpStatusCode.OK);
            }

            var s = await Data(await api.GetAsync(url));
            (s.GetProperty("externalImages").GetString(), s.GetProperty("readAsPlainText").GetBoolean(), s.GetProperty("pageSize").GetInt32(),
                s.GetProperty("trustContacts").GetBoolean(), s.GetProperty("favorites").GetArrayLength()).Should().Be(("ASK", true, 25, true, 1));

            // BUG-689: what did not fit or was mistyped was dropped, and the change answered as saved.
            var many = Enumerable.Range(0, 21).Select(i => new { id = "g" + i, name = "Group " + i, members = new[] { Guid.NewGuid() } });
            foreach (var (change, code) in new (object, string)[]
                     {
                         (new { calendarGroups = many }, "settings_list_full"), (new { favorites = Enumerable.Range(0, 21).Select(i => "/mail/label/" + i) }, "settings_list_full"),
                         (new { safeRecipients = new[] { "news@doitac.test", "newsletter" } }, "settings_entry_invalid"),
                         (new { blockedTopLevelDomains = new[] { "xyz", "!" } }, "settings_entry_invalid"),
                     })
            {
                var refused = await api.PatchAsJsonAsync(url, change);
                (await refused.Content.ReadAsStringAsync()).Should().Contain(code);
            }

            (await api.PatchAsJsonAsync(url, new { readAsPlainText = "maybe" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await api.PatchAsJsonAsync(url, new[] { 1 })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await Data(await api.GetAsync(url))).GetRawText().Should().Be(s.GetRawText());
        }
        finally
        {
            (await api.PutAsJsonAsync(url, before)).EnsureSuccessStatusCode();
        }
    }

    [Fact]
    public async Task Actions_update_lists_counts_and_incremental_changes()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var d = await Deliver("anna@bluemail.test", $"From: x@doitac.test\nTo: anna@bluemail.test\nSubject: act {tag}\nMessage-ID: <{tag}@t>\n\nhello\n");
        using var api = await Client("anna@bluemail.test");
        var inbox = await LabelId(api, SystemLabels.Inbox);
        var trash = await LabelId(api, SystemLabels.Trash);
        var starred = await LabelId(api, SystemLabels.Starred);
        var since = (await Data(await api.GetAsync("/api/v1/mail/changes?sinceModseq=0"))).GetProperty("highestModseq").GetInt64();

        async Task Act(string action, Guid? label = null) =>
            (await api.PostAsJsonAsync("/api/v1/mail/actions", new { action, threadIds = new[] { d.ThreadId }, labelId = label })).EnsureSuccessStatusCode();

        await Act("markRead");
        await Act("star");
        var changes = await Data(await api.GetAsync($"/api/v1/mail/changes?sinceModseq={since}"));
        var entry = changes.GetProperty("changed").EnumerateArray().Single(e => e.GetProperty("id").GetGuid() == d.MessageId);
        entry.GetProperty("seen").GetBoolean().Should().BeTrue();
        entry.GetProperty("starred").GetBoolean().Should().BeTrue();
        entry.GetProperty("labelIds").EnumerateArray().Select(x => x.GetGuid()).Should().Contain([inbox, starred]);

        // A user label: create, apply, then delete the label (the message stays).
        var labelId = await Data(await api.PostAsJsonAsync("/api/v1/mail/labels", new { name = "Dự án " + tag, colorBg = "#16a765" }));
        await Act("addLabel", labelId.GetGuid());
        var inLabel = await Data(await api.GetAsync($"/api/v1/mail/conversations?labelId={labelId.GetGuid()}"));
        inLabel.GetProperty("items").GetArrayLength().Should().Be(1);
        (await api.PostAsJsonAsync("/api/v1/mail/labels", new { name = "Dự án " + tag })).StatusCode.Should().Be(HttpStatusCode.Conflict);

        await Act("trash");
        (await Data(await api.GetAsync($"/api/v1/mail/conversations?labelId={trash}"))).GetProperty("items").EnumerateArray()
            .Should().Contain(x => x.GetProperty("threadId").GetGuid() == d.ThreadId);
        (await Data(await api.GetAsync("/api/v1/mail/conversations?view=all"))).GetProperty("items").EnumerateArray()
            .Should().NotContain(x => x.GetProperty("threadId").GetGuid() == d.ThreadId, "All Mail hides Trash");

        (await api.DeleteAsync($"/api/v1/mail/labels/{labelId.GetGuid()}")).EnsureSuccessStatusCode();
        await Act("deleteForever");
        var after = await Data(await api.GetAsync($"/api/v1/mail/changes?sinceModseq={since}"));
        after.GetProperty("removed").EnumerateArray().Select(x => x.GetGuid()).Should().Contain(d.MessageId);
        (await api.GetAsync($"/api/v1/mail/threads/{d.ThreadId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // IMAP history is consistent: every UID ever added to INBOX for this message was later removed.
        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var log = await db.LabelChanges.IgnoreQueryFilters().Where(c => c.LabelId == inbox).ToListAsync();
        log.Where(c => c.Change == LabelChangeKind.Removed).Should().NotBeEmpty();
    }

    [Fact]
    public async Task Delete_forever_outside_trash_is_refused()
    {
        var d = await Deliver("somchai@bluemail.test", $"From: x@doitac.test\nTo: somchai@bluemail.test\nSubject: keep\nMessage-ID: <{Guid.NewGuid()}@t>\n\nx\n");
        using var api = await Client("somchai@bluemail.test");
        var r = await api.PostAsJsonAsync("/api/v1/mail/actions", new { action = "deleteForever", messageIds = new[] { d.MessageId } });
        r.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Attachments_download_via_signed_url_infected_ones_never()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var raw = $"""
            From: a@doitac.test
            To: tuan@bluemail.test
            Subject: files {tag}
            Message-ID: <{tag}@t>
            MIME-Version: 1.0
            Content-Type: multipart/mixed; boundary="b"

            --b
            Content-Type: text/plain; charset=utf-8

            xem tệp
            --b
            Content-Type: text/plain; name="ghi-chú.txt"
            Content-Disposition: attachment; filename*=utf-8''ghi-ch%C3%BA.txt

            nội dung tệp
            --b
            Content-Type: application/octet-stream; name="bad.bin"
            Content-Disposition: attachment; filename="bad.bin"

            BADBYTES
            --b--
            """;
        var d = await Deliver("tuan@bluemail.test", raw, new Dictionary<string, VirusStatus> { ["2"] = VirusStatus.Clean, ["3"] = VirusStatus.Infected });
        using var api = await Client("tuan@bluemail.test");
        var threadResponse = await api.GetAsync($"/api/v1/mail/threads/{d.ThreadId}");
        threadResponse.Headers.CacheControl!.NoStore.Should().BeTrue("API answers carry mail (BUG-218)");
        var thread = await Data(threadResponse);
        var atts = thread.GetProperty("messages")[0].GetProperty("attachments").EnumerateArray().ToList();
        var note = atts.Single(a => a.GetProperty("fileName").GetString() == "ghi-chú.txt");
        var bad = atts.Single(a => a.GetProperty("fileName").GetString() == "bad.bin");
        bad.GetProperty("downloadUrl").ValueKind.Should().Be(JsonValueKind.Null);

        using var anon = stack.Api.CreateClient(); // signed URLs need no bearer token
        var file = await anon.GetAsync(Path(note.GetProperty("downloadUrl").GetString()!));
        file.EnsureSuccessStatusCode();
        (await file.Content.ReadAsStringAsync()).Should().Contain("nội dung tệp");
        file.Content.Headers.ContentDisposition!.DispositionType.Should().Be("attachment");
        file.Headers.GetValues("X-Content-Type-Options").Should().Contain("nosniff");
        file.Headers.CacheControl!.NoStore.Should().BeTrue("a cached copy would outlive the sign-in (BUG-218)");

        var rawEml = await anon.GetAsync(Path(thread.GetProperty("messages")[0].GetProperty("rawUrl").GetString()!));
        (await rawEml.Content.ReadAsStringAsync()).Should().Contain($"Subject: files {tag}");

        var token = new Uri(note.GetProperty("downloadUrl").GetString()!).Segments[^1];
        (await anon.GetAsync("/api/v1/mail/p/" + token[..^3] + "AAA")).StatusCode.Should().Be(HttpStatusCode.NotFound, "tampered signature");
        (await anon.GetAsync("/api/v1/mail/img/" + token)).StatusCode.Should().Be(HttpStatusCode.NotFound, "a part token is not an image-proxy token");

        // BUG-218: a link ends with the sign-in it was made in (a URL left in a shared computer's history after signing out).
        var grant = JsonDocument.Parse(System.Buffers.Text.Base64Url.DecodeFromChars(token.AsSpan(0, token.IndexOf('.')))).RootElement;
        grant.GetProperty("Stamp").GetString().Should().NotBeNullOrEmpty();
        await stack.Api.Services.GetRequiredService<BlueMail.Application.Features.BlueId.BlueIdMailRevocations>().RevokeSessionsAsync([grant.GetProperty("Session").GetGuid()]);
        (await anon.GetAsync(Path(note.GetProperty("downloadUrl").GetString()!))).StatusCode.Should().Be(HttpStatusCode.NotFound, "the session was ended");

        using var again = await Client("tuan@bluemail.test");
        var fresh = (await Data(await again.GetAsync($"/api/v1/mail/threads/{d.ThreadId}"))).GetProperty("messages")[0].GetProperty("attachments").EnumerateArray()
            .Single(a => a.GetProperty("fileName").GetString() == "ghi-chú.txt").GetProperty("downloadUrl").GetString()!;
        (await anon.GetAsync(Path(fresh))).StatusCode.Should().Be(HttpStatusCode.OK, "a new sign-in makes working links");
        var stamp = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "tuan@bluemail.test").Select(u => u.SecurityStamp).SingleAsync());
        // BUG-408: the payload is signed, not encrypted; a pasted or forwarded link must not carry the person's security stamp itself.
        var freshGrant = JsonDocument.Parse(System.Buffers.Text.Base64Url.DecodeFromChars(new Uri(fresh).Segments[^1].AsSpan(0, new Uri(fresh).Segments[^1].IndexOf('.')))).RootElement;
        freshGrant.GetProperty("Stamp").GetString().Should().NotBe(stamp).And.NotContain(stamp!);
        try
        {
            // What BlueID's user.disabled / sessions_revoked (all) / password change does to the copy here.
            await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "tuan@bluemail.test").ExecuteUpdateAsync(s => s.SetProperty(u => u.SecurityStamp, "changed")));
            (await anon.GetAsync(Path(fresh))).StatusCode.Should().Be(HttpStatusCode.NotFound, "every session of the person was ended");
        }
        finally
        {
            await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "tuan@bluemail.test").ExecuteUpdateAsync(s => s.SetProperty(u => u.SecurityStamp, stamp)));
        }
    }

    [Fact]
    public async Task Other_users_and_tenants_cannot_see_or_change_a_thread()
    {
        var d = await Deliver("quang@bluemail.test", $"From: x@doitac.test\nTo: quang@bluemail.test\nSubject: private\nMessage-ID: <{Guid.NewGuid()}@t>\n\nsecret\n");
        using var sameTenant = await Client("yen@bluemail.test");
        using var otherTenant = await Client("jiwoo@acme.test");
        foreach (var api in new[] { sameTenant, otherTenant })
        {
            (await api.GetAsync($"/api/v1/mail/threads/{d.ThreadId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await api.GetAsync($"/api/v1/mail/messages/{d.MessageId}/body")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            var act = await Data(await api.PostAsJsonAsync("/api/v1/mail/actions", new { action = "trash", threadIds = new[] { d.ThreadId } }));
            act.GetProperty("messages").GetInt32().Should().Be(0, "ids outside the caller's mailbox are ignored");
        }

        (await sameTenant.GetAsync($"/api/v1/mail/conversations?labelId={Guid.NewGuid()}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_search_that_runs_too_long_is_stopped_and_answered()
    {
        // BUG-316: a search of many to: conditions ran for minutes in the shared database; it is stopped at its time limit.
        // The table is held by another transaction while the search runs, so the search is slow on every machine.
        var (tenant, _) = await MailboxOf("hoa@bluemail.test");
        var email = $"slow-{Guid.NewGuid().ToString("N")[..8]}@bluemail.test";
        var user = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(user.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        await Deliver(email, $"From: x@doitac.test\nTo: p@doitac.test\nSubject: wide\nMessage-ID: <wide-{user:N}@t>\n\nx\n");

        var q = string.Join(" OR ", Enumerable.Range(0, 20).Select(i => $"to:zq{i}"));
        var before = BlueMail.MailStore.Search.SearchGate.Timeout;
        BlueMail.MailStore.Search.SearchGate.Timeout = TimeSpan.FromSeconds(1);
        await using var scope = stack.ApiScope();
        var lockDb = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        await using var held = await lockDb.Database.BeginTransactionAsync();
        try
        {
            await lockDb.Database.ExecuteSqlRawAsync("LOCK TABLE mail.messages IN ACCESS EXCLUSIVE MODE");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var r = await api.GetAsync($"/api/v1/mail/conversations?view=all&q={Uri.EscapeDataString(q)}").WaitAsync(TimeSpan.FromSeconds(60));
            sw.Stop();
            await held.RollbackAsync();
            r.StatusCode.Should().Be(HttpStatusCode.BadRequest, await r.Content.ReadAsStringAsync());
            (await r.Content.ReadAsStringAsync()).Should().Contain("search_too_slow");
            sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10), "the database is not kept busy");
            BlueMail.MailStore.Search.SearchGate.HoldersOf(user).Should().Be(0, "the place is given back");
        }
        finally
        {
            BlueMail.MailStore.Search.SearchGate.Timeout = before;
        }

        (await api.GetAsync($"/api/v1/mail/conversations?view=all&q={Uri.EscapeDataString("subject:wide")}")).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Hub_subscriptions_of_one_person_are_bounded_per_minute()
    {
        // BUG-323: hub calls travel inside the connection, past the per-minute request limit; each Subscribe reads the database.
        var (tenant, _) = await MailboxOf("hoa@bluemail.test");
        var email = $"subs-{Guid.NewGuid().ToString("N")[..8]}@bluemail.test";
        var user = await stack.SignInNewPersonAsync(tenant, email);
        var token = stack.BlueId.UserToken(user.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]);
        await using var hub = new Microsoft.AspNetCore.SignalR.Client.HubConnectionBuilder()
            .WithUrl(new Uri(stack.Api.Server.BaseAddress, "/hubs/mail"), o =>
            {
                o.HttpMessageHandlerFactory = _ => stack.Api.Server.CreateHandler();
                o.Transports = Microsoft.AspNetCore.Http.Connections.HttpTransportType.LongPolling;
                o.AccessTokenProvider = () => Task.FromResult<string?>(token);
            })
            .Build();
        await hub.StartAsync();
        var accepted = 0;
        string? refused = null;
        for (var i = 0; i <= 2 * BlueMail.Api.Realtime.MailHub.MaxSubscribesPerMinute && refused is null; i++)
        {
            try
            {
                await hub.InvokeAsync<Guid>("Subscribe", (Guid?)null);
                accepted++;
            }
            catch (Microsoft.AspNetCore.SignalR.HubException e)
            {
                refused = e.Message;
            }
        }

        refused.Should().NotBeNull("a loop of subscriptions is stopped").And.Contain("rate_limited");
        accepted.Should().BeGreaterThanOrEqualTo(BlueMail.Api.Realtime.MailHub.MaxSubscribesPerMinute, "a page subscribes freely");
    }

    [Fact]
    public async Task One_person_holds_only_a_bounded_number_of_hub_connections()
    {
        // BUG-315: hub connections stay; the per-minute rate limit let one address hold thousands of them in the API's memory.
        var (tenant, _) = await MailboxOf("hoa@bluemail.test");
        var email = $"hub-{Guid.NewGuid().ToString("N")[..8]}@bluemail.test";
        var user = await stack.SignInNewPersonAsync(tenant, email);
        var token = stack.BlueId.UserToken(user.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]);
        Microsoft.AspNetCore.SignalR.Client.HubConnection Hub() => new Microsoft.AspNetCore.SignalR.Client.HubConnectionBuilder()
            .WithUrl(new Uri(stack.Api.Server.BaseAddress, "/hubs/mail"), o =>
            {
                o.HttpMessageHandlerFactory = _ => stack.Api.Server.CreateHandler();
                o.Transports = Microsoft.AspNetCore.Http.Connections.HttpTransportType.LongPolling;
                o.AccessTokenProvider = () => Task.FromResult<string?>(token);
            })
            .Build();

        var hubs = new List<Microsoft.AspNetCore.SignalR.Client.HubConnection>();
        try
        {
            for (var i = 0; i < BlueMail.Api.Realtime.MailHub.MaxConnectionsPerUser; i++)
            {
                var h = Hub();
                hubs.Add(h);
                await h.StartAsync();
                (await h.InvokeAsync<Guid>("Subscribe", (Guid?)null)).Should().NotBeEmpty();
            }

            var extra = Hub();
            hubs.Add(extra);
            var closed = new TaskCompletionSource();
            extra.Closed += _ => { closed.TrySetResult(); return Task.CompletedTask; };
            try
            {
                await extra.StartAsync();
                await extra.InvokeAsync<Guid>("Subscribe", (Guid?)null).WaitAsync(TimeSpan.FromSeconds(15));
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(15));
            }
            catch (Exception e) when (e is not TimeoutException)
            {
                // refused during the start or the call: that is the point
            }

            extra.State.Should().Be(Microsoft.AspNetCore.SignalR.Client.HubConnectionState.Disconnected, "one more connection than allowed is closed");
            BlueMail.Api.Realtime.MailHub.ConnectionsOf(user).Should().Be(BlueMail.Api.Realtime.MailHub.MaxConnectionsPerUser);

            // A tab closes: another may connect.
            await hubs[0].DisposeAsync();
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (BlueMail.Api.Realtime.MailHub.ConnectionsOf(user) >= BlueMail.Api.Realtime.MailHub.MaxConnectionsPerUser && DateTime.UtcNow < deadline)
            {
                await Task.Delay(100);
            }

            var again = Hub();
            hubs.Add(again);
            await again.StartAsync();
            (await again.InvokeAsync<Guid>("Subscribe", (Guid?)null)).Should().NotBeEmpty();
        }
        finally
        {
            foreach (var h in hubs)
            {
                await h.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task Hub_pushes_a_change_when_mail_arrives_and_refuses_foreign_mailboxes()
    {
        var token = await OidcLogin.LoginAsync(stack, "hoa@bluemail.test", StackFixture.UserPassword);
        await using var hub = new Microsoft.AspNetCore.SignalR.Client.HubConnectionBuilder()
            .WithUrl(new Uri(stack.Api.Server.BaseAddress, "/hubs/mail"), o =>
            {
                o.HttpMessageHandlerFactory = _ => stack.Api.Server.CreateHandler();
                o.Transports = Microsoft.AspNetCore.Http.Connections.HttpTransportType.LongPolling; // TestServer has no WebSockets
                o.AccessTokenProvider = () => Task.FromResult<string?>(token);
            })
            .Build();
        var got = new TaskCompletionSource<JsonElement>();
        hub.On<JsonElement>("mailboxChanged", e => got.TrySetResult(e));
        await hub.StartAsync();
        var mailbox = await hub.InvokeAsync<Guid>("Subscribe", (Guid?)null);
        mailbox.Should().Be((await MailboxOf("hoa@bluemail.test")).Mailbox);

        var (_, foreign) = await MailboxOf("lucas@acme.test");
        Func<Task> act = () => hub.InvokeAsync<Guid>("Subscribe", (Guid?)foreign);
        await act.Should().ThrowAsync<Microsoft.AspNetCore.SignalR.HubException>();

        await Deliver("hoa@bluemail.test", $"From: x@doitac.test\nTo: hoa@bluemail.test\nSubject: live\nMessage-ID: <{Guid.NewGuid()}@t>\n\nx\n");
        var e = await got.Task.WaitAsync(TimeSpan.FromSeconds(15));
        e.GetProperty("mailboxId").GetGuid().Should().Be(mailbox);
        e.GetProperty("kind").GetString().Should().Be("message.added");
    }
}
