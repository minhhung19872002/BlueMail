using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR.Client;
using BlueMail.Domain.Admin;
using BlueMail.Infrastructure.Persistence;
using BlueMail.IntegrationTests.Infrastructure;
using BlueMail.MailStore;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BlueMail.IntegrationTests;

/// <summary>Phase 9: domains wizard, users, groups, policies, routing, operations, tenants (PROMPT 7.1–7.4, 7.6).</summary>
[Collection(StackCollection.Name)]
public class AdminConsoleTests(StackFixture stack)
{
    private async Task<HttpClient> Client(string email, string? password = null) =>
        OidcLogin.ApiClient(stack, await OidcLogin.LoginAsync(stack, email, password ?? StackFixture.UserPassword));

    private static async Task<JsonElement> Data(HttpResponseMessage r)
    {
        var body = await r.Content.ReadAsStringAsync();
        r.IsSuccessStatusCode.Should().BeTrue(body);
        return JsonDocument.Parse(body).RootElement.GetProperty("data").Clone();
    }

    private async Task<T> Db<T>(Func<BlueMailDbContext, Task<T>> f)
    {
        await using var scope = stack.ApiScope();
        return await f(scope.ServiceProvider.GetRequiredService<BlueMailDbContext>());
    }

    private async Task<ResolvedRecipient> Resolve(string address)
    {
        await using var scope = stack.ApiScope();
        return await scope.ServiceProvider.GetRequiredService<RecipientResolver>().ResolveAsync(address, 0, default);
    }

    [Fact]
    public async Task Domain_wizard_verifies_by_txt_checks_records_and_rotates_dkim()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var domain = $"khach-{tag}.test";
        using var admin = await Client("lan@bluemail.test");
        using var user = await Client("minh@bluemail.test");
        (await user.GetAsync("/api/v1/admin/domains")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var id = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/domains", new { domain }))).GetGuid();
        (await admin.PostAsJsonAsync("/api/v1/admin/domains", new { domain = domain.ToUpperInvariant() })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        var plan = await Data(await admin.GetAsync($"/api/v1/admin/domains/{id}/records"));
        var records = plan.GetProperty("records").EnumerateArray().ToList();
        var token = records.Single(r => r.GetProperty("kind").GetString() == "VERIFICATION").GetProperty("expected").GetString()!;
        var dkim = records.Single(r => r.GetProperty("kind").GetString() == "DKIM");
        plan.GetProperty("domain").GetProperty("verified").GetBoolean().Should().BeFalse();

        // Unverified: no mail accepted for it.
        var tenant = (await Data(await admin.GetAsync("/api/v1/me"))).GetProperty("tenantId").GetGuid();
        await stack.SignInNewPersonAsync(tenant, $"giam.doc@{domain}");
        (await Resolve($"giam.doc@{domain}")).Status.Should().Be(RecipientStatus.NotOurDomain);

        // The admin publishes the records; the check sees them.
        stack.Dns.Records[("TXT", domain)] = [token, "v=spf1 include:_spf.bluemail.test -all"];
        stack.Dns.Records[("MX", domain)] = ["mx.bluemail.test"];
        stack.Dns.Records[("TXT", dkim.GetProperty("name").GetString()!)] = [dkim.GetProperty("expected").GetString()!];
        var check = await Data(await admin.GetAsync($"/api/v1/admin/domains/{id}/records?check=true"));
        check.GetProperty("domain").GetProperty("verified").GetBoolean().Should().BeTrue();
        string State(JsonElement c, string kind) => c.GetProperty("records").EnumerateArray().First(r => r.GetProperty("kind").GetString() == kind).GetProperty("state").GetString()!;
        (State(check, "MX"), State(check, "SPF"), State(check, "DKIM"), State(check, "DMARC")).Should().Be(("OK", "OK", "OK", "MISSING"));
        (await Resolve($"giam.doc@{domain}")).Status.Should().Be(RecipientStatus.Ok);

        // DKIM rotation: a pending key becomes active once its record is in DNS; the old key retires.
        // Asked at once (a double click): one rotation, the others are told one is under way, not a server error (BUG-351).
        var rotations = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => admin.PostAsync($"/api/v1/admin/domains/{id}/dkim/rotate", null))));
        rotations.Count(r => r.StatusCode == HttpStatusCode.OK).Should().Be(1, string.Join(",", rotations.Select(r => (int)r.StatusCode)));
        rotations.Count(r => r.StatusCode == HttpStatusCode.Conflict).Should().Be(5, string.Join(",", rotations.Select(r => (int)r.StatusCode)));
        var pending = await Data(rotations.Single(r => r.StatusCode == HttpStatusCode.OK));
        (await admin.PostAsync($"/api/v1/admin/domains/{id}/dkim/rotate", null)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        var after = await Data(await admin.GetAsync($"/api/v1/admin/domains/{id}/records"));
        var newRecord = after.GetProperty("records").EnumerateArray().First(r => r.GetProperty("name").GetString()!.StartsWith(pending.GetProperty("selector").GetString()!, StringComparison.Ordinal));
        stack.Dns.Records[("TXT", newRecord.GetProperty("name").GetString()!)] = [newRecord.GetProperty("expected").GetString()!];
        // BUG-573: the old key was retired in a step of its own; when the new one was not activated, the domain had no active key and
        // the next message made a third one, which no DNS record knows.
        var trigger = "refuse_" + tag;
        await stack.SqlAsync($$"""
            CREATE FUNCTION tenant.{{trigger}}() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN RAISE EXCEPTION 'refused'; END $f$;
            CREATE TRIGGER {{trigger}} BEFORE UPDATE ON tenant.dkim_keys FOR EACH ROW WHEN (NEW.domain_id = '{{id}}' AND NEW.status = 'ACTIVE') EXECUTE FUNCTION tenant.{{trigger}}();
            """);
        try
        {
            (await admin.GetAsync($"/api/v1/admin/domains/{id}/records?check=true")).StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        }
        finally
        {
            await stack.SqlAsync($"DROP TRIGGER {trigger} ON tenant.dkim_keys; DROP FUNCTION tenant.{trigger}();");
        }

        (await Db(db => db.DkimKeys.IgnoreQueryFilters().CountAsync(k => k.DomainId == id && k.Status == Domain.Tenants.DkimKeyStatus.Active)))
            .Should().Be(1, "the old key signs until the new one does");
        var rotated = await Data(await admin.GetAsync($"/api/v1/admin/domains/{id}/records?check=true"));
        var keys = rotated.GetProperty("domain").GetProperty("dkimKeys").EnumerateArray().Select(k => k.GetProperty("status").GetString()).ToList();
        keys.Should().BeEquivalentTo(["ACTIVE", "RETIRING"]);

        // MTA-STS policy is served for the verified domain.
        var policy = await stack.Api.CreateClient().SendAsync(new HttpRequestMessage(HttpMethod.Get, "/.well-known/mta-sts.txt") { Headers = { Host = "mta-sts." + domain } });
        (await policy.Content.ReadAsStringAsync()).Should().Contain("version: STSv1").And.Contain("mx: mx.bluemail.test");

        // The proxy may get certificates on demand for the verified domain's helper hosts only (CNAMEs to us, docs/14).
        using var proxy = stack.Api.CreateClient();
        foreach (var host in new[] { "mta-sts." + domain, "autoconfig." + domain, "AUTODISCOVER." + domain + "." })
        {
            (await proxy.GetAsync($"/tls/ask?domain={Uri.EscapeDataString(host)}")).StatusCode.Should().Be(HttpStatusCode.OK, host);
        }

        foreach (var host in new[] { domain, "www." + domain, "mta-sts.not-here.test", "mta-sts.", "", "mta-sts." + domain + ".evil.test" })
        {
            (await proxy.GetAsync($"/tls/ask?domain={Uri.EscapeDataString(host)}")).StatusCode.Should().Be(HttpStatusCode.NotFound, host);
        }

        // Domain alias and catch-all.
        var alias = $"alias-{tag}.test";
        var aliasId = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/domains", new { domain = alias, aliasOfDomainId = id }))).GetGuid();
        await Db(db => db.Domains.IgnoreQueryFilters().Where(d => d.Id == aliasId).ExecuteUpdateAsync(d => d.SetProperty(x => x.VerifiedAt, DateTimeOffset.UtcNow)));
        (await Resolve($"giam.doc@{alias}")).Should().Match<ResolvedRecipient>(r => r.Status == RecipientStatus.Ok && r.Address == $"giam.doc@{alias}");
        (await admin.PutAsJsonAsync($"/api/v1/admin/domains/{id}/catch-all", new { target = "someone@doitac.test" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PutAsJsonAsync($"/api/v1/admin/domains/{id}/catch-all", new { target = $"giam.doc@{domain}" })).EnsureSuccessStatusCode();
        (await Resolve($"nobody@{domain}")).Kind.Should().Be("catch-all");

        // Mail routing (docs/00 D39): internal relay sends addresses nobody here has out by the domain's MX; mailboxes here still receive.
        (await admin.PutAsJsonAsync($"/api/v1/admin/domains/{id}/mail-routing", new { routing = "INTERNAL_RELAY" })).StatusCode.Should().Be(HttpStatusCode.Conflict, "a catch-all is set");
        (await admin.PutAsJsonAsync($"/api/v1/admin/domains/{id}/catch-all", new { target = (string?)null })).EnsureSuccessStatusCode();
        (await admin.PutAsJsonAsync($"/api/v1/admin/domains/{id}/mail-routing", new { routing = "SOMEWHERE" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Resolve($"nobody@{domain}")).Status.Should().Be(RecipientStatus.Unknown);
        (await admin.PutAsJsonAsync($"/api/v1/admin/domains/{id}/mail-routing", new { routing = "INTERNAL_RELAY" })).EnsureSuccessStatusCode();
        (await Data(await admin.GetAsync($"/api/v1/admin/domains/{id}/records"))).GetProperty("domain").GetProperty("mailRouting").GetString().Should().Be("INTERNAL_RELAY");
        (await Resolve($"nobody@{domain}")).Status.Should().Be(RecipientStatus.NotOurDomain);
        (await Resolve($"giam.doc@{domain}")).Status.Should().Be(RecipientStatus.Ok);
        (await Resolve($"nobody@{alias}")).Status.Should().Be(RecipientStatus.Unknown, "the alias domain has its own routing");
        (await admin.PutAsJsonAsync($"/api/v1/admin/domains/{id}/catch-all", new { target = $"giam.doc@{domain}" })).StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await admin.PutAsJsonAsync($"/api/v1/admin/domains/{id}/mail-routing", new { routing = "AUTHORITATIVE" })).EnsureSuccessStatusCode();
        (await Resolve($"nobody@{domain}")).Status.Should().Be(RecipientStatus.Unknown);
        (await admin.DeleteAsync($"/api/v1/admin/domains/{id}")).StatusCode.Should().Be(HttpStatusCode.Conflict, "users and an alias domain still use it");
    }

    /// <summary>BUG-574: a domain with a meeting room could be deleted; the room stayed in the list and its address was dead.</summary>
    [Fact]
    public async Task A_domain_with_a_meeting_room_is_in_use()
    {
        var domain = $"phong-{Guid.NewGuid().ToString("N")[..8]}.test";
        using var admin = await Client("lan@bluemail.test");
        var tenant = (await Data(await admin.GetAsync("/api/v1/me"))).GetProperty("tenantId").GetGuid();
        var id = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/domains", new { domain }))).GetGuid();
        var room = await Db(async db =>
        {
            var r = db.Rooms.Add(new Domain.Calendar.Room { TenantId = tenant, Name = "Phòng " + domain, Email = "hop@" + domain }).Entity;
            await db.SaveChangesAsync();
            return r.Id;
        });
        (await admin.DeleteAsync($"/api/v1/admin/domains/{id}")).StatusCode.Should().Be(HttpStatusCode.Conflict);
        await Db(db => db.Rooms.IgnoreQueryFilters().Where(r => r.Id == room).ExecuteUpdateAsync(r => r.SetProperty(x => x.DeletedAt, DateTimeOffset.UtcNow)));
        (await admin.DeleteAsync($"/api/v1/admin/domains/{id}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Groups_post_permissions_external_members_shared_mailboxes()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var admin = await Client("lan@bluemail.test");
        var gid = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/groups", new
        {
            email = $"duan-{tag}@bluemail.test", name = "Dự án", description = (string?)null, whoCanPost = "MEMBERS", allowExternal = false, moderated = false,
        }))).GetGuid();
        (await admin.PostAsJsonAsync($"/api/v1/admin/groups/{gid}/members", new { email = "tuan@bluemail.test", role = "MANAGER" })).EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync($"/api/v1/admin/groups/{gid}/members", new { email = "khach@doitac.test", role = "MEMBER" })).EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync($"/api/v1/admin/groups/{gid}/members", new { email = "no.such@bluemail.test", role = "MEMBER" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var r = await Resolve($"duan-{tag}@bluemail.test");
        r.ExternalMembers.Should().Equal("khach@doitac.test");
        await using var scope = stack.ApiScope();
        var posting = scope.ServiceProvider.GetRequiredService<BlueMail.Application.Features.Admin.Directory.GroupPosting>();
        (await posting.CheckAsync(r.TenantId, gid, "tuan@bluemail.test", default)).Should().Be(BlueMail.Application.Features.Admin.Directory.PostingDecision.Allow);
        (await posting.CheckAsync(r.TenantId, gid, "khach@doitac.test", default)).Should().Be(BlueMail.Application.Features.Admin.Directory.PostingDecision.Allow, "an external member");
        (await posting.CheckAsync(r.TenantId, gid, "minh@bluemail.test", default)).Should().Be(BlueMail.Application.Features.Admin.Directory.PostingDecision.Refuse, "not a member");
        (await posting.CheckAsync(r.TenantId, gid, "stranger@doitac.test", default)).Should().Be(BlueMail.Application.Features.Admin.Directory.PostingDecision.Refuse);
        await admin.PutAsJsonAsync($"/api/v1/admin/groups/{gid}", new { email = "", name = "Dự án", description = (string?)null, whoCanPost = "ANYONE", allowExternal = true, moderated = true });
        (await posting.CheckAsync(r.TenantId, gid, "stranger@doitac.test", default)).Should().Be(BlueMail.Application.Features.Admin.Directory.PostingDecision.Moderate);
        (await posting.CheckAsync(r.TenantId, gid, "tuan@bluemail.test", default)).Should().Be(BlueMail.Application.Features.Admin.Directory.PostingDecision.Allow, "managers skip moderation");

        // Shared mailboxes start at BlueID (resource accounts, contract 1.19 section 13); who may use them is BlueMail's.
        var tenant = (await Data(await admin.GetAsync("/api/v1/me"))).GetProperty("tenantId").GetGuid();
        var sid = await stack.AddResourceAccountAsync(tenant, "SHARED_MAILBOX", $"hotro-{tag}@bluemail.test", "Hỗ trợ");
        var mei = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "mei@bluemail.test").Select(u => u.Id).SingleAsync());
        // BUG-583: the same member saved eight times at once answered 500.
        var together = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            admin.PutAsJsonAsync($"/api/v1/admin/shared-mailboxes/{sid}/members", new { userId = mei, canRead = true, canSendAs = true, canSendOnBehalf = false })));
        together.Select(r => (int)r.StatusCode).Should().Contain(200).And.OnlyContain(s => s == 200 || s == 503);
        (await admin.PutAsJsonAsync($"/api/v1/admin/shared-mailboxes/{sid}/members", new { userId = mei, canRead = true, canSendAs = true, canSendOnBehalf = false }))
            .EnsureSuccessStatusCode();
        (await Resolve($"hotro-{tag}@bluemail.test")).Kind.Should().Be("shared");
        using var meiApi = await Client("mei@bluemail.test");
        var from = await Data(await meiApi.GetAsync("/api/v1/mail/compose/from-options"));
        from.EnumerateArray().Should().Contain(f => f.GetProperty("address").GetString() == $"hotro-{tag}@bluemail.test");

        // BUG-385: a shared mailbox whose resource BlueID turned off is locked (it receives nothing) but stayed usable as From,
        // as itself and on its behalf, from the web, scheduled mail and mail programs.
        await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == sid).ExecuteUpdateAsync(m => m.SetProperty(x => x.LockedAt, DateTimeOffset.UtcNow)
            .SetProperty(x => x.LockReason, BlueMail.Application.Features.BlueId.BlueIdDirectoryMirror.ResourceDisabled)));
        from = await Data(await meiApi.GetAsync("/api/v1/mail/compose/from-options"));
        from.EnumerateArray().Should().NotContain(f => f.GetProperty("address").GetString() == $"hotro-{tag}@bluemail.test");
        (await admin.PutAsJsonAsync($"/api/v1/admin/shared-mailboxes/{sid}/members", new { userId = mei, canRead = true, canSendAs = false, canSendOnBehalf = true }))
            .EnsureSuccessStatusCode();
        from = await Data(await meiApi.GetAsync("/api/v1/mail/compose/from-options"));
        from.EnumerateArray().Should().NotContain(f => f.GetProperty("address").GetString() == $"hotro-{tag}@bluemail.test", "not on its behalf either");
        await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == sid).ExecuteUpdateAsync(m => m.SetProperty(x => x.LockedAt, (DateTimeOffset?)null)
            .SetProperty(x => x.LockReason, (string?)null)));
        from = await Data(await meiApi.GetAsync("/api/v1/mail/compose/from-options"));
        from.EnumerateArray().Should().Contain(f => f.GetProperty("address").GetString() == $"hotro-{tag}@bluemail.test", "usable again once turned on");
    }

    [Fact]
    public async Task Policies_are_typed_and_read_where_they_act()
    {
        using var admin = await Client("lan@bluemail.test");
        var list = await Data(await admin.GetAsync("/api/v1/admin/policies"));
        list.EnumerateArray().Select(p => p.GetProperty("key").GetString()).Should().Contain(["max_message_size_mb", "outbound_footer"]).And.NotContain("require_2fa", "sign-in policies are BlueID's (docs/13)");
        (await admin.PutAsJsonAsync("/api/v1/admin/policies/max_message_size_mb", new { value = "big" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await admin.PutAsJsonAsync("/api/v1/admin/policies/no_such_key", new { value = 1 })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        // The S/MIME trusted roots take certificates of authorities only (PEM).
        (await admin.PutAsJsonAsync("/api/v1/admin/policies/smime_trusted_roots", new { value = "not a certificate" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Blocked file types stop uploads; the external banner flag reaches the web.
        (await admin.PutAsJsonAsync("/api/v1/admin/policies/blocked_extensions", new { value = new[] { "exe", ".js" } })).EnsureSuccessStatusCode();
        (await admin.PutAsJsonAsync("/api/v1/admin/policies/external_sender_banner", new { value = false })).EnsureSuccessStatusCode();
        try
        {
            using var user = await Client("ngoc@bluemail.test");
            var upload = new HttpRequestMessage(HttpMethod.Post, "/api/v1/uploads");
            upload.Headers.Add("Tus-Resumable", "1.0.0");
            upload.Headers.Add("Upload-Length", "10");
            upload.Headers.Add("Upload-Metadata", "filename " + Convert.ToBase64String("setup.EXE"u8.ToArray()));
            (await user.SendAsync(upload)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            var dotted = new HttpRequestMessage(HttpMethod.Post, "/api/v1/uploads");
            dotted.Headers.Add("Tus-Resumable", "1.0.0");
            dotted.Headers.Add("Upload-Length", "10");
            dotted.Headers.Add("Upload-Metadata", "filename " + Convert.ToBase64String("setup.exe. "u8.ToArray()));
            (await user.SendAsync(dotted)).StatusCode.Should().Be(HttpStatusCode.BadRequest, "Windows saves it as setup.exe (BUG-193)");

            // BUG-193: a file checked under one name and renamed in the draft is checked again when sent.
            var allowed = new HttpRequestMessage(HttpMethod.Post, "/api/v1/uploads");
            allowed.Headers.Add("Tus-Resumable", "1.0.0");
            allowed.Headers.Add("Upload-Length", "10");
            allowed.Headers.Add("Upload-Metadata", "filename " + Convert.ToBase64String("bao-cao.pdf"u8.ToArray()));
            var uploadId = (await Data(await user.SendAsync(allowed))).GetProperty("id").GetGuid();
            var patch = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/uploads/{uploadId:N}") { Content = new ByteArrayContent("0123456789"u8.ToArray()) };
            patch.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/offset+octet-stream");
            patch.Headers.Add("Tus-Resumable", "1.0.0");
            patch.Headers.Add("Upload-Offset", "0");
            (await user.SendAsync(patch)).StatusCode.Should().Be(HttpStatusCode.NoContent);
            var draftId = (await Data(await user.PostAsJsonAsync("/api/v1/mail/drafts", new
            {
                state = new
                {
                    to = new[] { new { name = (string?)null, address = "tuan@bluemail.test" } }, subject = "renamed", html = "<p>x</p>",
                    attachments = new[] { new { kind = "upload", uploadId, fileName = "bao-cao.pdf.exe", contentType = "application/octet-stream", size = 10L } },
                },
            }))).GetProperty("id").GetGuid();
            var send = await user.PostAsJsonAsync($"/api/v1/mail/drafts/{draftId}/send", new { undoSeconds = 0 });
            send.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await send.Content.ReadAsStringAsync()).Should().Contain("attachment_type_blocked");
            (await user.DeleteAsync($"/api/v1/mail/drafts/{draftId}")).EnsureSuccessStatusCode();

            // A blocked file inside a message forwarded as an attachment is a blocked file too (BUG-211): the MX and the
            // submission port look into attached messages, so sending from the web does as well.
            var ngoc = await Resolve("ngoc@bluemail.test");
            var raw = Encoding.ASCII.GetBytes(
                "From: x@doitac.test\r\nTo: ngoc@bluemail.test\r\nSubject: tool\r\nMessage-ID: <" + Guid.NewGuid().ToString("N") + "@t>\r\nMIME-Version: 1.0\r\n" +
                "Content-Type: multipart/mixed; boundary=b\r\n\r\n--b\r\nContent-Type: text/plain\r\n\r\nsee file\r\n--b\r\n" +
                "Content-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=setup.exe\r\nContent-Transfer-Encoding: base64\r\n\r\nTVqQAAMAAAAEAAAA\r\n--b--\r\n");
            Guid held;
            await using (var scope = stack.ApiScope())
            {
                var facts = BlueMail.MailStore.MessageFacts.Extract(BlueMail.Mime.MimeMessage.Parse(raw), new MemoryStream(raw));
                held = (await scope.ServiceProvider.GetRequiredService<PgMailStore>().DeliverAsync(new DeliveryRequest(ngoc.TenantId, new MemoryStream(raw), facts,
                    [new MailboxDelivery(ngoc.MailboxIds[0], [BlueMail.Domain.Mail.SystemLabels.Inbox])], DateTimeOffset.UtcNow)))[0].MessageId;
            }

            var forwardId = (await Data(await user.PostAsJsonAsync("/api/v1/mail/drafts", new
            {
                state = new
                {
                    to = new[] { new { name = (string?)null, address = "tuan@bluemail.test" } }, subject = "fwd", html = "<p>x</p>",
                    attachments = new[] { new { kind = "message", messageId = held, fileName = "tool.eml", contentType = "message/rfc822", size = (long)raw.Length } },
                },
            }))).GetProperty("id").GetGuid();
            var forward = await user.PostAsJsonAsync($"/api/v1/mail/drafts/{forwardId}/send", new { undoSeconds = 0 });
            (await forward.Content.ReadAsStringAsync()).Should().Contain("attachment_type_blocked");
            (await user.DeleteAsync($"/api/v1/mail/drafts/{forwardId}")).EnsureSuccessStatusCode();

            // The same message attached inside another one, forwarded as a file of that one (a part): looked into as well (BUG-322
            // reads it once with the other files of its message).
            var outer = Encoding.ASCII.GetBytes(
                "From: y@doitac.test\r\nTo: ngoc@bluemail.test\r\nSubject: outer\r\nMessage-ID: <" + Guid.NewGuid().ToString("N") + "@t>\r\nMIME-Version: 1.0\r\n" +
                "Content-Type: multipart/mixed; boundary=o\r\n\r\n--o\r\nContent-Type: text/plain\r\n\r\nsee mail\r\n--o\r\n" +
                "Content-Type: text/plain\r\nContent-Disposition: attachment; filename=note.txt\r\n\r\nnote\r\n--o\r\n" +
                "Content-Type: message/rfc822\r\nContent-Disposition: attachment; filename=tool.eml\r\n\r\n" + Encoding.ASCII.GetString(raw) + "\r\n--o--\r\n");
            Guid outerId;
            await using (var scope = stack.ApiScope())
            {
                var facts = BlueMail.MailStore.MessageFacts.Extract(BlueMail.Mime.MimeMessage.Parse(outer), new MemoryStream(outer));
                outerId = (await scope.ServiceProvider.GetRequiredService<PgMailStore>().DeliverAsync(new DeliveryRequest(ngoc.TenantId, new MemoryStream(outer), facts,
                    [new MailboxDelivery(ngoc.MailboxIds[0], [BlueMail.Domain.Mail.SystemLabels.Inbox])], DateTimeOffset.UtcNow)))[0].MessageId;
            }

            var partFwdId = (await Data(await user.PostAsJsonAsync("/api/v1/mail/drafts", new
            {
                state = new
                {
                    to = new[] { new { name = (string?)null, address = "tuan@bluemail.test" } }, subject = "fwd part", html = "<p>x</p>",
                    attachments = new[]
                    {
                        new { kind = "part", messageId = outerId, partPath = "2", fileName = "note.txt", contentType = "text/plain", size = 4L },
                        new { kind = "part", messageId = outerId, partPath = "3", fileName = "tool.eml", contentType = "message/rfc822", size = (long)raw.Length },
                    },
                },
            }))).GetProperty("id").GetGuid();
            var partForward = await user.PostAsJsonAsync($"/api/v1/mail/drafts/{partFwdId}/send", new { undoSeconds = 0 });
            (await partForward.Content.ReadAsStringAsync()).Should().Contain("attachment_type_blocked");
            (await user.DeleteAsync($"/api/v1/mail/drafts/{partFwdId}")).EnsureSuccessStatusCode();

            // BUG-291: the check read each attached message whole into memory (up to 100 of 50 MB in the API); now from a file.
            var bigRaw = Encoding.ASCII.GetBytes(
                "From: x@doitac.test\r\nTo: ngoc@bluemail.test\r\nSubject: big\r\nMessage-ID: <" + Guid.NewGuid().ToString("N") + "@t>\r\nMIME-Version: 1.0\r\n" +
                "Content-Type: multipart/mixed; boundary=b\r\n\r\n--b\r\nContent-Type: text/plain\r\n\r\nsee file\r\n--b\r\n" +
                "Content-Type: application/pdf\r\nContent-Disposition: attachment; filename=report.pdf\r\nContent-Transfer-Encoding: base64\r\n\r\n" +
                Convert.ToBase64String(new byte[16 * 1024 * 1024], Base64FormattingOptions.InsertLineBreaks) + "\r\n--b--\r\n");
            Guid big;
            await using (var scope = stack.ApiScope())
            {
                var facts = BlueMail.MailStore.MessageFacts.Extract(BlueMail.Mime.MimeMessage.Parse(bigRaw), new MemoryStream(bigRaw));
                big = (await scope.ServiceProvider.GetRequiredService<PgMailStore>().DeliverAsync(new DeliveryRequest(ngoc.TenantId, new MemoryStream(bigRaw), facts,
                    [new MailboxDelivery(ngoc.MailboxIds[0], [BlueMail.Domain.Mail.SystemLabels.Inbox])], DateTimeOffset.UtcNow)))[0].MessageId;
            }

            var bigDraft = (await Data(await user.PostAsJsonAsync("/api/v1/mail/drafts", new
            {
                state = new
                {
                    to = new[] { new { name = (string?)null, address = "tuan@bluemail.test" } }, subject = "fwd big", html = "<p>x</p>",
                    attachments = new[] { new { kind = "message", messageId = big, fileName = "big.eml", contentType = "message/rfc822", size = (long)bigRaw.Length } },
                },
            }))).GetProperty("id").GetGuid();
            GC.Collect();
            var before = GC.GetTotalAllocatedBytes(precise: true);
            var sent = await Data(await user.PostAsJsonAsync($"/api/v1/mail/drafts/{bigDraft}/send", new { undoSeconds = 30 }));
            (GC.GetTotalAllocatedBytes(precise: true) - before).Should().BeLessThan(bigRaw.Length / 2, "the attached message is checked from a file");
            (await user.PostAsync($"/api/v1/mail/outgoing/{sent.GetProperty("outgoingId").GetGuid()}/cancel", null)).EnsureSuccessStatusCode();
            await user.DeleteAsync($"/api/v1/mail/drafts/{bigDraft}");
            (await Data(await user.GetAsync("/api/v1/me"))).GetProperty("externalSenderBanner").GetBoolean().Should().BeFalse();
        }
        finally
        {
            await admin.PutAsJsonAsync("/api/v1/admin/policies/blocked_extensions", new { value = (string?)null });
            await admin.PutAsJsonAsync("/api/v1/admin/policies/external_sender_banner", new { value = (string?)null });
        }

        // Routing rules: an inbound rule needs a condition; outbound rules only BCC or reject.
        (await admin.PostAsJsonAsync("/api/v1/admin/routing-rules", new
        {
            name = "x", direction = "OUTBOUND", condition = new { subjectContains = "x" }, action = new { type = "REDIRECT", address = "a@bluemail.test" }, isEnabled = true,
        })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var rule = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/routing-rules", new
        {
            name = "Lưu trữ thư gửi kế toán", direction = "INBOUND", condition = new { recipientContains = "quang@" }, action = new { type = "BCC", address = "lan@bluemail.test" },
            isEnabled = true,
        }))).GetGuid();
        await using (var scope = stack.ApiScope())
        {
            var engine = scope.ServiceProvider.GetRequiredService<BlueMail.Application.Features.Admin.Policies.RoutingEngine>();
            var tenant = (await Resolve("quang@bluemail.test")).TenantId;
            var actions = await engine.EvaluateAsync(tenant, Domain.Tenants.RoutingDirection.Inbound,
                new BlueMail.Application.Features.Admin.Policies.RoutedMessage("x@doitac.test", ["quang@bluemail.test"], "hi", false), default);
            actions.Should().ContainSingle(a => a.Type == "BCC" && a.Address == "lan@bluemail.test");
        }

        (await admin.DeleteAsync($"/api/v1/admin/routing-rules/{rule}")).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Pages_of_equal_rows_show_each_one_once()
    {
        // BUG-600: people of one name, and addresses stopped in the same moment, came twice or on no page at all.
        var tag = Guid.NewGuid().ToString("N")[..8];
        var at = DateTimeOffset.UtcNow;
        await Db(async db =>
        {
            var lan = await db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "lan@bluemail.test").Select(u => new { u.Id, u.TenantId }).SingleAsync();
            for (var i = 0; i < 230; i++)
            {
                db.Suppressions.Add(new Domain.Mail.Suppression { TenantId = lan.TenantId, Address = $"p{i}.{tag}@x.test", Reason = Domain.Mail.SuppressionReason.HardBounce, CreatedAt = at });
                db.Contacts.Add(new Domain.Contacts.Contact { TenantId = lan.TenantId, UserId = lan.Id, DisplayName = "Lan " + tag, Org = "o" + i });
            }

            return await db.SaveChangesAsync();
        });

        using var admin = await Client("lan@bluemail.test");
        foreach (var list in new[] { $"/api/v1/admin/suppressions?search={tag}", $"/api/v1/contacts?q={tag}" })
        {
            var seen = new List<string>();
            for (var page = 1; page <= 5; page++)
            {
                seen.AddRange((await Data(await admin.GetAsync($"{list}&page={page}&pageSize=50"))).GetProperty("items").EnumerateArray().Select(x => x.GetProperty("id").ToString()));
            }

            seen.Should().HaveCount(230).And.OnlyHaveUniqueItems(list);
        }
    }

    [Fact]
    public async Task Trace_queue_suppressions_health_and_reports()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var (tenant, _) = await Db(async db => (await db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "lan@bluemail.test").Select(u => u.TenantId).SingleAsync(), 0));
        await Db(async db =>
        {
            db.MailLog.Add(new MailLogEntry { TenantId = tenant, Direction = MailDirection.Inbound, RfcMessageId = $"t{tag}@x", EnvelopeFrom = $"s.{tag}@doitac.test",
                Rcpt = "minh@bluemail.test", Size = 100, Status = MailLogStatus.Delivered, SpamScore = 7, OccurredAt = DateTimeOffset.UtcNow });
            db.Suppressions.Add(new Domain.Mail.Suppression { TenantId = tenant, Address = $"gone.{tag}@x.test", Reason = Domain.Mail.SuppressionReason.HardBounce,
                CreatedAt = DateTimeOffset.UtcNow });
            return await db.SaveChangesAsync();
        });

        using var admin = await Client("lan@bluemail.test");
        // BUG-570: the complaints of every organisation were counted in each one's sending health.
        async Task<int> Complaints() => (await Data(await admin.GetAsync("/api/v1/admin/health?days=30"))).GetProperty("complaints").GetInt32();
        var before = await Complaints();
        await Db(async db =>
        {
            var other = await db.Users.IgnoreQueryFilters().Where(u => u.TenantId != tenant).Select(u => u.TenantId).FirstAsync();
            foreach (var (t, name) in new[] { ((Guid?)other, "theirs"), (null, "platform"), (tenant, "ours") })
            {
                db.Suppressions.Add(new Domain.Mail.Suppression { TenantId = t, Address = $"{name}.{tag}@x.test", Reason = Domain.Mail.SuppressionReason.Complaint, CreatedAt = DateTimeOffset.UtcNow });
            }

            return await db.SaveChangesAsync();
        });
        (await Complaints()).Should().Be(before + 1, "only the organisation's own");
        using var user = await Client("minh@bluemail.test");
        (await user.GetAsync("/api/v1/admin/trace")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        // BUG-590: PostgreSQL takes times in UTC only; one with another offset, as ISO 8601 allows, was a server error.
        var (dayAgo, inAnHour) = (Uri.EscapeDataString(DateTimeOffset.UtcNow.AddDays(-1).ToOffset(TimeSpan.FromHours(7)).ToString("O")), Uri.EscapeDataString(DateTimeOffset.UtcNow.AddHours(1).ToOffset(TimeSpan.FromHours(7)).ToString("O")));
        (await Data(await admin.GetAsync($"/api/v1/admin/reports/spam_rate?from={dayAgo}&to={inAnHour}"))).GetProperty("rows").GetArrayLength().Should().BeGreaterThan(0);
        var trace = await Data(await admin.GetAsync($"/api/v1/admin/trace?sender=s.{tag}&from={dayAgo}&to={inAnHour}"));
        var row = trace.GetProperty("items").EnumerateArray().Single();
        var detail = await Data(await admin.GetAsync($"/api/v1/admin/trace/{row.GetProperty("id").GetInt64()}"));
        detail.GetProperty("row").GetProperty("spamScore").GetDouble().Should().Be(7);

        var supp = await Data(await admin.GetAsync($"/api/v1/admin/suppressions?search=gone.{tag}"));
        var sid = supp.GetProperty("items")[0].GetProperty("id").GetInt64();
        (await admin.DeleteAsync($"/api/v1/admin/suppressions/{sid}")).EnsureSuccessStatusCode();
        (await Data(await admin.GetAsync($"/api/v1/admin/suppressions?search=gone.{tag}"))).GetProperty("total").GetInt32().Should().Be(0);

        (await Data(await admin.GetAsync("/api/v1/admin/queue?status=ALL"))).GetProperty("total").GetInt32().Should().BeGreaterThanOrEqualTo(0);
        var health = await Data(await admin.GetAsync("/api/v1/admin/health?days=30"));
        health.GetProperty("days").GetInt32().Should().Be(30);

        var report = await Data(await admin.GetAsync("/api/v1/admin/reports/spam_rate"));
        report.GetProperty("columns").EnumerateArray().Select(c => c.GetString()).Should().Contain("spam_percent");
        (await admin.GetAsync("/api/v1/admin/reports/nope")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var xlsx = await admin.GetAsync("/api/v1/admin/reports/storage_by_user/xlsx");
        xlsx.EnsureSuccessStatusCode();
        using var zip = new System.IO.Compression.ZipArchive(await xlsx.Content.ReadAsStreamAsync());
        var sheet = await new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open()).ReadToEndAsync();
        sheet.Should().Contain("Dung lượng theo người dùng").And.Contain("Đầy đủ:", "every export says whether it is complete").And.Contain("lan@bluemail.test");
    }

    [Fact]
    public async Task Reports_count_by_the_readers_own_days()
    {
        var (tid, tag) = (Guid.NewGuid().ToString(), Guid.NewGuid().ToString("N")[..8]);
        HttpClient Admin(string name, string zone) => stack.BlueIdClient(stack.BlueId.UserToken(Guid.NewGuid().ToString(), tid, $"{name}-{tag}@zones.test", ["Mail.Admin"], tweak: c => c["zoneinfo"] = zone));
        using var hanoi = Admin("hanoi", "Asia/Ho_Chi_Minh");
        using var newYork = Admin("newyork", "America/New_York");
        var tenant = (await Data(await hanoi.GetAsync("/api/v1/me"))).GetProperty("tenantId").GetGuid();
        (await newYork.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();

        // A winter day two or more days ago: UTC+7, and UTC-5 or -4.
        var day = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-3);
        DateTimeOffset Utc(int days, int hour) => new(day.AddDays(days).ToDateTime(new TimeOnly(hour, 0)), TimeSpan.Zero);
        await Db(async db =>
        {
            foreach (var at in new[] { Utc(-1, 18), Utc(0, 1) })
            {
                db.MailLog.Add(new MailLogEntry { TenantId = tenant, Direction = MailDirection.Inbound, RfcMessageId = Guid.NewGuid() + "@x", EnvelopeFrom = "a@x.test", Rcpt = "b@zones.test",
                    Size = 1, Status = MailLogStatus.Delivered, SpamScore = 7, OccurredAt = at });
            }

            foreach (var d in new[] { -1, 0, 1 })
            {
                var report = new Domain.Mail.AggregateReport { TenantId = tenant, Domain = "zones.test", Kind = Domain.Mail.AggregateReportKind.TlsRpt, OrgName = "reporter " + d, ReportId = tag + d,
                    BeginAt = Utc(d, 0), EndAt = Utc(d, 23) };
                db.AggregateReports.Add(report);
                await db.SaveChangesAsync();
                db.AggregateReportRows.Add(new Domain.Mail.AggregateReportRow { ReportId = report.Id, TenantId = tenant, Source = "sts", Count = 1 });
            }

            return await db.SaveChangesAsync();
        });

        async Task<List<JsonElement>> Rows(HttpClient api, string kind, DateTimeOffset from) => [.. (await Data(await api.GetAsync(
            $"/api/v1/admin/reports/{kind}?from={Uri.EscapeDataString(from.ToString("O"))}&to={Uri.EscapeDataString(from.AddDays(1).ToString("O"))}"))).GetProperty("rows").EnumerateArray()];
        var name = day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        // Midnight to midnight in Hanoi: both messages are of that day.
        foreach (var kind in new[] { "mail_by_day", "spam_rate" })
        {
            (await Rows(hanoi, kind, Utc(-1, 17))).Select(r => (r[0].GetString(), r[1].GetInt32())).Should().Equal([(name, 2)], kind);
        }

        // A reporter's day is a UTC day: the one with the chosen date, west and east of Greenwich.
        var offset = TimeZoneInfo.FindSystemTimeZoneById("America/New_York").GetUtcOffset(Utc(0, 12));
        (await Rows(newYork, "tls_reports", Utc(0, 0) - offset)).Select(r => (r[0].GetString(), r[2].GetString())).Should().Equal((name, "reporter 0"));
        (await Rows(hanoi, "tls_reports", Utc(-1, 17))).Select(r => (r[0].GetString(), r[2].GetString())).Should().Equal((name, "reporter 0"));

        var xlsx = await hanoi.GetAsync($"/api/v1/admin/reports/mail_by_day/xlsx?from={Uri.EscapeDataString(Utc(-1, 17).ToString("O"))}&to={Uri.EscapeDataString(Utc(0, 17).ToString("O"))}");
        using var zip = new System.IO.Compression.ZipArchive(await xlsx.Content.ReadAsStreamAsync());
        (await new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open()).ReadToEndAsync()).Should().Contain(name + " 00:00 Asia/Ho_Chi_Minh");

        (await hanoi.GetAsync("/api/v1/admin/reports/mail_by_day?to=0001-01-02T00:00:00Z")).StatusCode.Should().Be(HttpStatusCode.OK, "a date long ago is no server error");
    }

    [Fact]
    public async Task Dmarc_and_tls_reports_received_are_stored_once_for_the_owner_and_shown_in_reports()
    {
        // PROMPT 7.6: "tổng hợp báo cáo DMARC và TLS-RPT nhận về". Reports arrive at MX for dmarc-reports@ / tls-reports@.
        var id = Guid.NewGuid().ToString("N");
        var begin = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeSeconds();
        static byte[] Gz(string s)
        {
            using var ms = new MemoryStream();
            using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
            {
                gz.Write(System.Text.Encoding.UTF8.GetBytes(s));
            }

            return ms.ToArray();
        }

        static byte[] Mail(string type, byte[] payload) => System.Text.Encoding.ASCII.GetBytes(
            "From: reports@reporter.test\r\nTo: dmarc-reports@bluemail.test\r\nSubject: report\r\nMIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=\"b\"\r\n\r\n" +
            $"--b\r\nContent-Type: text/plain\r\n\r\ncover\r\n--b\r\nContent-Type: {type}; name=\"r.gz\"\r\nContent-Transfer-Encoding: base64\r\n\r\n" +
            Convert.ToBase64String(payload, Base64FormattingOptions.InsertLineBreaks) + "\r\n--b--\r\n");

        string Dmarc(string domain) =>
            $"<feedback><report_metadata><org_name>reporter.test</org_name><report_id>{id}</report_id><date_range><begin>{begin}</begin><end>{begin + 86399}</end></date_range></report_metadata>" +
            $"<policy_published><domain>{domain}</domain><p>none</p></policy_published>" +
            "<record><row><source_ip>198.51.100.7</source_ip><count>4</count><policy_evaluated><disposition>none</disposition><dkim>pass</dkim><spf>fail</spf></policy_evaluated></row>" +
            "<identifiers><header_from>bluemail.test</header_from></identifiers></record></feedback>";

        var tls = "{\"organization-name\":\"reporter.test\",\"report-id\":\"" + id + "\",\"date-range\":{\"start-datetime\":\"" +
                  DateTimeOffset.FromUnixTimeSeconds(begin).ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture) + "\",\"end-datetime\":\"" +
                  DateTimeOffset.FromUnixTimeSeconds(begin + 86399).ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture) + "\"}," +
                  "\"policies\":[{\"policy\":{\"policy-type\":\"sts\",\"policy-domain\":\"bluemail.test\"},\"summary\":{\"total-successful-session-count\":90,\"total-failure-session-count\":2}," +
                  "\"failure-details\":[{\"result-type\":\"certificate-expired\",\"failed-session-count\":2}]}]}";

        async Task<int> Handle(byte[] raw)
        {
            await using var scope = stack.ApiScope();
            return await scope.ServiceProvider.GetRequiredService<Application.Features.Sending.AggregateReportProcessor>().HandleAsync(raw, default);
        }

        (await Handle(Mail("application/gzip", Gz(Dmarc("bluemail.test"))))).Should().Be(1);
        (await Handle(Mail("application/gzip", Gz(Dmarc("bluemail.test"))))).Should().Be(0, "the same report delivered again is kept once");
        (await Handle(Mail("application/gzip", Gz(Dmarc("nobody-owns-this.example"))))).Should().Be(0, "reports about domains nobody here owns are dropped");
        (await Handle(Mail("application/tlsrpt+gzip", Gz(tls)))).Should().Be(1);

        var lanTenant = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "lan@bluemail.test").Select(u => u.TenantId).SingleAsync());
        (await Db(db => db.AggregateReports.IgnoreQueryFilters().Where(r => r.ReportId == id).Select(r => r.TenantId).ToListAsync()))
            .Should().HaveCount(2).And.OnlyContain(t => t == lanTenant);

        using var admin = await Client("lan@bluemail.test");
        var dmarc = await Data(await admin.GetAsync("/api/v1/admin/reports/dmarc_reports"));
        var cols = dmarc.GetProperty("columns").EnumerateArray().Select(c => c.GetString()).ToList();
        var row = dmarc.GetProperty("rows").EnumerateArray().Single(r => r[cols.IndexOf("source_ip")].GetString() == "198.51.100.7");
        row[cols.IndexOf("messages")].GetInt64().Should().Be(4);
        row[cols.IndexOf("dkim")].GetString().Should().Be("pass");
        row[cols.IndexOf("spf")].GetString().Should().Be("fail");

        var tlsReport = await Data(await admin.GetAsync("/api/v1/admin/reports/tls_reports"));
        var tcols = tlsReport.GetProperty("columns").EnumerateArray().Select(c => c.GetString()).ToList();
        tlsReport.GetProperty("rows").EnumerateArray().Should().Contain(r => r[tcols.IndexOf("failures")].GetString() == "certificate-expired:2"
                                                                             && r[tcols.IndexOf("successful")].GetInt64() == 90);

        // Another organisation's administrator does not see them.
        using var other = await Client("olivia@acme.test");
        var theirs = await Data(await other.GetAsync("/api/v1/admin/reports/dmarc_reports"));
        theirs.GetProperty("rows").EnumerateArray().Should().NotContain(r => r[cols.IndexOf("source_ip")].GetString() == "198.51.100.7");
    }

    [Fact]
    public async Task Open_hub_connections_stop_following_a_mailbox_when_access_ends()
    {
        // BUG-399: access was checked only when a hub connection subscribed: a member removed from a shared mailbox (or left with
        // send rights only) kept its change stream, and a locked account kept its connection, for as long as the WebSocket lived.
        using var admin = await Client("lan@bluemail.test");
        var tenant = (await Data(await admin.GetAsync("/api/v1/me"))).GetProperty("tenantId").GetGuid();
        var tag = Guid.NewGuid().ToString("N")[..8];
        var sid = await stack.AddResourceAccountAsync(tenant, "SHARED_MAILBOX", $"rt-{tag}@bluemail.test", "RT");
        var email = $"rt-member-{tag}@bluemail.test";
        var userId = await stack.SignInNewPersonAsync(tenant, email);
        var token = stack.BlueId.UserToken(userId.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]);
        (await admin.PutAsJsonAsync($"/api/v1/admin/shared-mailboxes/{sid}/members", new { userId, canRead = true, canSendAs = false, canSendOnBehalf = false }))
            .EnsureSuccessStatusCode();
        var shared = await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == sid).Select(m => m.Id).SingleAsync());

        await using var hub = new Microsoft.AspNetCore.SignalR.Client.HubConnectionBuilder()
            .WithUrl(new Uri(stack.Api.Server.BaseAddress, "/hubs/mail"), o =>
            {
                o.HttpMessageHandlerFactory = _ => stack.Api.Server.CreateHandler();
                o.Transports = Microsoft.AspNetCore.Http.Connections.HttpTransportType.LongPolling;
                o.AccessTokenProvider = () => Task.FromResult<string?>(token);
            })
            .Build();
        var seen = new System.Collections.Concurrent.ConcurrentQueue<Guid>();
        hub.On<JsonElement>("mailboxChanged", e => seen.Enqueue(e.GetProperty("mailboxId").GetGuid()));
        var closed = new TaskCompletionSource();
        hub.Closed += _ =>
        {
            closed.TrySetResult();
            return Task.CompletedTask;
        };
        await hub.StartAsync();
        var own = await hub.InvokeAsync<Guid>("Subscribe", (Guid?)null);
        (await hub.InvokeAsync<Guid>("Subscribe", (Guid?)shared)).Should().Be(shared);
        var events = stack.Api.Services.GetRequiredService<BlueMail.MailStore.IMailEvents>();
        async Task<bool> Hears(Guid mailbox)
        {
            for (var i = 0; i < 3; i++)
            {
                seen.Clear();
                await events.PublishAsync(tenant, mailbox, 1, "message.added");
                await Task.Delay(1000);
                if (seen.Contains(mailbox))
                {
                    return true;
                }
            }

            return false;
        }

        (await Hears(shared)).Should().BeTrue();
        (await admin.PutAsJsonAsync($"/api/v1/admin/shared-mailboxes/{sid}/members", new { userId, canRead = false, canSendAs = true, canSendOnBehalf = false }))
            .EnsureSuccessStatusCode();
        var stopped = false;
        for (var i = 0; i < 5 && !stopped; i++)
        {
            stopped = !await Hears(shared);
        }

        stopped.Should().BeTrue("without the right to read, the open connection stops following the shared mailbox");
        Func<Task> again = () => hub.InvokeAsync<Guid>("Subscribe", (Guid?)shared);
        await again.Should().ThrowAsync<Microsoft.AspNetCore.SignalR.HubException>("send rights alone follow nothing");
        (await Hears(own)).Should().BeTrue("the person's own mailbox is still followed");

        await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.Id == own).ExecuteUpdateAsync(m => m.SetProperty(x => x.LockedAt, DateTimeOffset.UtcNow)));
        try
        {
            await stack.Api.Services.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>().GetSubscriber()
                .PublishAsync(StackExchange.Redis.RedisChannel.Literal(BlueMail.Infrastructure.Security.SessionValidator.Channel), userId.ToString());
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(20));
        }
        finally
        {
            await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.Id == own).ExecuteUpdateAsync(m => m.SetProperty(x => x.LockedAt, (DateTimeOffset?)null)));
        }
    }

    [Fact]
    public async Task The_tls_summary_is_summed_per_domain_and_policy()
    {
        // BUG-396: the summary read every row of up to 90 days into memory before grouping; it is now summed in the database.
        var domain = "tls-" + Guid.NewGuid().ToString("N")[..8] + ".test";
        var day = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1));
        BlueMail.Domain.Mail.TlsResult Row(string mx, string? failure, int count) => new()
        {
            Day = day, PolicyDomain = domain, PolicyType = "sts", MxHost = mx, ReceivingIp = "192.0.2.1", SendingIp = "198.51.100.1",
            PolicyString = new string('x', 3000), FailureType = failure, Count = count,
        };
        await Db(async db =>
        {
            db.TlsResults.AddRange(Row("mx1." + domain, null, 900_000_000), Row("mx2." + domain, null, 5), Row("mx1." + domain, "certificate-expired", 700_000_000),
                Row("mx2." + domain, "certificate-expired", 3), Row("mx2." + domain, "starttls-not-supported", 2));
            return await db.SaveChangesAsync();
        });
        try
        {
            await using var scope = stack.ApiScope();
            var summary = await new Application.Features.Admin.Operations.TlsSummaryHandler(scope.ServiceProvider.GetRequiredService<BlueMailDbContext>())
                .Handle(new Application.Features.Admin.Operations.TlsSummaryQuery(7), default);
            var mine = summary.Single(x => x.Domain == domain);
            (mine.PolicyType, mine.Successful, mine.Failed).Should().Be(("sts", 900_000_005, 700_000_005));
            mine.FailureTypes.Should().Equal("certificate-expired", "starttls-not-supported");
        }
        finally
        {
            await Db(db => db.TlsResults.Where(r => r.PolicyDomain == domain).ExecuteDeleteAsync());
        }
    }

    [Fact]
    public async Task Received_aggregate_reports_are_bounded_per_day_and_kept_for_a_limited_time()
    {
        // BUG-228: anybody can mail the report address; made-up reports about our domains were stored without bound and kept for ever.
        var tenant = (await Resolve("lan@bluemail.test")).TenantId;
        var tag = "cap-" + Guid.NewGuid().ToString("N")[..8];
        var begin = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeSeconds();
        byte[] Report(string id) => System.Text.Encoding.ASCII.GetBytes(
            "From: reports@reporter.test\r\nTo: dmarc-reports@bluemail.test\r\nSubject: report\r\nMIME-Version: 1.0\r\nContent-Type: application/xml; name=\"r.xml\"\r\n\r\n" +
            $"<feedback><report_metadata><org_name>{tag}</org_name><report_id>{id}</report_id><date_range><begin>{begin}</begin><end>{begin + 86399}</end></date_range></report_metadata>" +
            "<policy_published><domain>bluemail.test</domain><p>none</p></policy_published>" +
            "<record><row><source_ip>198.51.100.8</source_ip><count>1</count><policy_evaluated><disposition>none</disposition><dkim>pass</dkim><spf>pass</spf></policy_evaluated></row>" +
            "<identifiers><header_from>bluemail.test</header_from></identifiers></record></feedback>\r\n");

        async Task<int> Handle(byte[] raw)
        {
            await using var scope = stack.ApiScope();
            return await scope.ServiceProvider.GetRequiredService<Application.Features.Sending.AggregateReportProcessor>().HandleAsync(raw, default);
        }

        try
        {
            (await Handle(Report(tag + "-first"))).Should().Be(1);
            await Db(async db =>
            {
                var have = await db.AggregateReports.IgnoreQueryFilters().CountAsync(r => r.TenantId == tenant && r.ReceivedAt > DateTimeOffset.UtcNow.AddDays(-1));
                for (var i = have; i < Application.Features.Sending.AggregateReportProcessor.MaxReportsPerTenantPerDay - 1; i++)
                {
                    db.AggregateReports.Add(new BlueMail.Domain.Mail.AggregateReport
                    {
                        TenantId = tenant, Kind = BlueMail.Domain.Mail.AggregateReportKind.Dmarc, Domain = "bluemail.test", OrgName = tag, ReportId = $"{tag}-{i}",
                        BeginAt = DateTimeOffset.UtcNow.AddDays(-1), EndAt = DateTimeOffset.UtcNow, ReceivedAt = DateTimeOffset.UtcNow,
                    });
                }

                // One received long ago.
                db.AggregateReports.Add(new BlueMail.Domain.Mail.AggregateReport
                {
                    TenantId = tenant, Kind = BlueMail.Domain.Mail.AggregateReportKind.Dmarc, Domain = "bluemail.test", OrgName = tag, ReportId = $"{tag}-old",
                    BeginAt = DateTimeOffset.UtcNow.AddYears(5), EndAt = DateTimeOffset.UtcNow.AddYears(5),
                    ReceivedAt = DateTimeOffset.UtcNow.AddDays(-Application.Features.Sending.AggregateReportProcessor.RetentionDays - 1),
                });
                return await db.SaveChangesAsync();
            });

            // BUG-392: counted, then stored without a lock: reports arriving at once all saw the room left and all were kept.
            var parallel = await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() => Handle(Report($"{tag}-p{i}")))));
            parallel.Sum().Should().Be(1, "one place was left for the day");
            (await Handle(Report(tag + "-over"))).Should().Be(0, "the tenant had its reports for the day");
            await stack.Api.Services.GetRequiredService<Application.Jobs.PeriodicJobs>().PruneLogsAsync(default);
            (await Db(db => db.AggregateReports.IgnoreQueryFilters().AnyAsync(r => r.ReportId == tag + "-old"))).Should().BeFalse("kept by the day it arrived, whatever dates it claims");
            (await Db(db => db.AggregateReports.IgnoreQueryFilters().AnyAsync(r => r.ReportId == tag + "-first"))).Should().BeTrue();
        }
        finally
        {
            await Db(db => db.AggregateReports.IgnoreQueryFilters().Where(r => r.OrgName == tag).ExecuteDeleteAsync());
        }
    }

    [Fact]
    public async Task Data_protection_keys_are_sealed_in_the_database()
    {
        // BUG-239: the key ring was stored in the clear, so a copy of the database alone could make a jobs dashboard ticket.
        var dp = stack.Api.Services.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>().CreateProtector("test.bug239");
        dp.Unprotect(dp.Protect("x")).Should().Be("x");
        var rows = await Db(db => db.DataProtectionKeys.Select(k => k.Xml!).ToListAsync());
        rows.Should().NotBeEmpty();
        rows.Should().NotContain(x => x.Contains("<masterKey", StringComparison.Ordinal), "the key's secret is sealed with the master key");
        rows.Should().Contain(x => x.Contains("<sealedKey", StringComparison.Ordinal));

        // A key stored before the change goes at start; a revocation (no secret) stays.
        const string unsealed = "<key id=\"00000000-0000-0000-0000-000000000239\" version=\"1\"><descriptor><descriptor><masterKey><value>AAAA</value></masterKey></descriptor></descriptor></key>";
        const string revocation = "<revocation version=\"1\"><key id=\"00000000-0000-0000-0000-000000000240\" /><reason>test</reason></revocation>";
        await Db(async db =>
        {
            db.DataProtectionKeys.AddRange(new() { FriendlyName = "bug239-unsealed", Xml = unsealed }, new() { FriendlyName = "bug239-revocation", Xml = revocation });
            return await db.SaveChangesAsync();
        });
        (await Db(db => BlueMail.Infrastructure.Security.DataProtectionAtRest.DropUnsealedKeysAsync(db, default))).Should().Be(1);
        (await Db(db => db.DataProtectionKeys.Where(k => k.FriendlyName!.StartsWith("bug239-")).Select(k => k.FriendlyName).ToListAsync()))
            .Should().Equal("bug239-revocation");
        await Db(db => db.DataProtectionKeys.Where(k => k.FriendlyName!.StartsWith("bug239-")).ExecuteDeleteAsync());
        dp.Unprotect(dp.Protect("y")).Should().Be("y", "the sealed key still opens");
    }

    [Fact]
    public async Task One_clean_up_step_that_fails_keeps_no_later_step_from_deleting() // BUG-1031
    {
        var tag = "step-" + Guid.NewGuid().ToString("N")[..8];
        var old = DateTimeOffset.UtcNow.AddDays(-Application.Jobs.PeriodicJobs.MailLogDays - 1);
        var tenant = await Db(db => db.Tenants.Select(t => t.Id).FirstAsync());
        await Db(async db =>
        {
            db.Quarantine.Add(new BlueMail.Domain.Mail.QuarantinedMessage
            {
                TenantId = tenant, BlobSha256 = new byte[32], Subject = tag, FromAddress = "x@spam.test", Reason = "SPAM", Status = BlueMail.Domain.Mail.QuarantineStatus.Deleted, DecidedAt = old,
            });
            return await db.SaveChangesAsync();
        });
        await Db(db => db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION public.refuse_clean_up() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'refused'; END $$;
            CREATE TRIGGER refuse_clean_up BEFORE DELETE ON identity.login_events FOR EACH STATEMENT EXECUTE FUNCTION public.refuse_clean_up();
            """));
        try
        {
            var run = () => stack.Api.Services.GetRequiredService<Application.Jobs.PeriodicJobs>().PruneLogsAsync(default);
            await run.Should().ThrowAsync<Exception>("the job shows that a step failed");
            (await Db(db => db.Quarantine.IgnoreQueryFilters().CountAsync(q => q.Subject == tag))).Should().Be(0);
        }
        finally
        {
            await Db(db => db.Database.ExecuteSqlRawAsync("DROP FUNCTION public.refuse_clean_up() CASCADE"));
            await Db(db => db.Quarantine.IgnoreQueryFilters().Where(q => q.Subject == tag).ExecuteDeleteAsync());
        }
    }

    [Fact]
    public async Task A_moment_without_dns_answers_breaks_no_domain()
    {
        var domain = $"silent-{Guid.NewGuid().ToString("N")[..8]}.test";
        using var admin = await Client("lan@bluemail.test");
        var id = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/domains", new { domain }))).GetGuid();
        foreach (var r in (await Data(await admin.GetAsync($"/api/v1/admin/domains/{id}/records"))).GetProperty("records").EnumerateArray())
        {
            var (type, name, expected) = (r.GetProperty("type").GetString()!, r.GetProperty("name").GetString()!, r.GetProperty("expected").GetString()!);
            stack.Dns.Records.AddOrUpdate((type, name), [type == "MX" ? expected.Split(' ')[1] : expected], (_, old) => [.. old, expected]);
        }

        async Task<string> Flags(bool check)
        {
            var d = (await Data(await admin.GetAsync($"/api/v1/admin/domains/{id}/records?check={check}"))).GetProperty("domain");
            return string.Join(' ', new[] { "mxOk", "spfOk", "dkimOk", "dmarcOk", "mtaStsOk" }.Where(f => d.GetProperty(f).GetBoolean()));
        }

        (await Flags(check: true)).Should().Be("mxOk spfOk dkimOk dmarcOk mtaStsOk");
        var watch = stack.Api.Services.GetRequiredService<BlueMail.Application.Features.Admin.Domains.DomainWatchWorker>();
        var longAgo = new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
        async Task<int> Watch()
        {
            await Db(db => db.Domains.IgnoreQueryFilters().Where(d => d.Id == id).ExecuteUpdateAsync(d => d.SetProperty(x => x.LastCheckedAt, longAgo.AddDays(-1))));
            return await watch.RunOnceAsync(longAgo, default);
        }

        stack.Dns.Silent[domain] = true;
        try
        {
            (await Watch()).Should().Be(0, "nothing is known to be broken: no administrator is told");
            (await Flags(check: true)).Should().Be("mxOk spfOk dkimOk dmarcOk mtaStsOk");
        }
        finally
        {
            stack.Dns.Silent.TryRemove(domain, out _);
        }

        // An answer that the record is gone still counts.
        stack.Dns.Records.TryRemove(("MX", domain), out _);
        (await Watch()).Should().Be(1);
        stack.Dns.Silent[domain] = true;
        (await Flags(check: true)).Should().Be("spfOk dkimOk dmarcOk mtaStsOk", "no answer does not mend a broken record either");
        stack.Dns.Silent.TryRemove(domain, out _);
    }

    [Theory] // BUG-1029
    [InlineData("INTERNAL_RELAY", false, "MX", 0)] // the other mail system receives: its MX is the right one
    [InlineData("INTERNAL_RELAY", false, "TXT", 1)] // mail is still sent from here
    [InlineData("AUTHORITATIVE", true, "TXT", 0)] // an alias receives only
    [InlineData("AUTHORITATIVE", true, "MX", 1)]
    public async Task The_domain_watch_reports_only_records_the_domain_needs(string routing, bool alias, string goes, int told)
    {
        var domain = $"needs-{Guid.NewGuid().ToString("N")[..8]}.test";
        using var admin = await Client("lan@bluemail.test");
        Guid? target = alias ? (await Data(await admin.PostAsJsonAsync("/api/v1/admin/domains", new { domain = "main-" + domain }))).GetGuid() : null;
        var id = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/domains", new { domain, aliasOfDomainId = target }))).GetGuid();
        foreach (var r in (await Data(await admin.GetAsync($"/api/v1/admin/domains/{id}/records"))).GetProperty("records").EnumerateArray())
        {
            var (type, name, expected) = (r.GetProperty("type").GetString()!, r.GetProperty("name").GetString()!, r.GetProperty("expected").GetString()!);
            stack.Dns.Records.AddOrUpdate((type, name), [type == "MX" ? expected.Split(' ')[1] : expected], (_, old) => [.. old, expected]);
        }

        (await Data(await admin.GetAsync($"/api/v1/admin/domains/{id}/records?check=true"))).GetProperty("domain").GetProperty("mxOk").GetBoolean().Should().BeTrue();
        await Db(db => db.Domains.IgnoreQueryFilters().Where(d => d.Id == id).ExecuteUpdateAsync(d => d
            .SetProperty(x => x.LastCheckedAt, new DateTimeOffset(1979, 1, 1, 0, 0, 0, TimeSpan.Zero))
            .SetProperty(x => x.MailRouting, routing == "INTERNAL_RELAY" ? BlueMail.Domain.Tenants.DomainMailRouting.InternalRelay : BlueMail.Domain.Tenants.DomainMailRouting.Authoritative)));
        stack.Dns.Records[(goes, domain)] = goes == "MX" ? ["mx.other.test"] : [];

        var watch = stack.Api.Services.GetRequiredService<BlueMail.Application.Features.Admin.Domains.DomainWatchWorker>();
        (await watch.RunOnceAsync(new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero), default)).Should().Be(told);
        await Db(db => db.Domains.IgnoreQueryFilters().Where(d => d.Id == id).ExecuteUpdateAsync(d => d.SetProperty(x => x.LastCheckedAt, DateTimeOffset.UtcNow)));
    }

    [Fact]
    public async Task The_domain_watch_checks_the_longest_unchecked_domains_first()
    {
        // The watch took 200 due domains in no order (an EF warning on the VM); past 200, domains whose check never lands
        // could be taken again and again. Now: never checked first, then the oldest check. A red check depends on the heap order.
        var watch = stack.Api.Services.GetRequiredService<BlueMail.Application.Features.Admin.Domains.DomainWatchWorker>();
        var cutoff = new DateTimeOffset(1995, 1, 1, 0, 0, 0, TimeSpan.Zero);
        // Domains of other tests never checked yet would come first: let the watch take them before this test's domains exist.
        while (await Db(db => db.Domains.IgnoreQueryFilters().AnyAsync(d => d.DeletedAt == null && d.LastCheckedAt == null)))
        {
            await watch.RunOnceAsync(cutoff, default);
        }

        var tenant = await Db(db => db.Tenants.Select(t => t.Id).FirstAsync());
        var tag = Guid.NewGuid().ToString("N")[..8];
        var start = new DateTimeOffset(1990, 1, 1, 0, 0, 0, TimeSpan.Zero);
        // The five checked longest ago are written last, so the table's own order puts them behind the 200 newer ones.
        foreach (var range in new[] { Enumerable.Range(5, 200), Enumerable.Range(0, 5) })
        {
            await Db(async db =>
            {
                db.Domains.AddRange(range.Select(i => new BlueMail.Domain.Tenants.TenantDomain
                {
                    TenantId = tenant, Domain = $"w{i:D3}-{tag}.watch.test", VerificationToken = "x", LastCheckedAt = start.AddDays(i),
                }));
                return await db.SaveChangesAsync();
            });
        }

        try
        {
            await watch.RunOnceAsync(cutoff, default);
            (await Db(db => db.Domains.IgnoreQueryFilters().Where(d => d.Domain.EndsWith($"-{tag}.watch.test") && d.LastCheckedAt < cutoff)
                    .Select(d => d.Domain).OrderBy(d => d).ToListAsync()))
                .Should().Equal(Enumerable.Range(200, 5).Select(i => $"w{i:D3}-{tag}.watch.test"), "the 200 checked longest ago go first");
        }
        finally
        {
            await Db(db => db.Domains.IgnoreQueryFilters().Where(d => d.Domain.EndsWith($"-{tag}.watch.test")).ExecuteDeleteAsync());
        }
    }

    [Fact]
    public async Task Sign_in_and_mail_logs_are_kept_for_a_limited_time()
    {
        // Every IMAP/SMTP sign-in writes a row with the address it came from, every message one per recipient (BUG-214).
        var tenant = (await Resolve("lan@bluemail.test")).TenantId;
        var tag = Guid.NewGuid().ToString("N")[..8];
        var now = DateTimeOffset.UtcNow;
        List<Guid> drafts;
        var (activeA, activeB, today) = (Guid.NewGuid(), Guid.NewGuid(), DateOnly.FromDateTime(now.UtcDateTime));
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            foreach (var days in new[] { 1, Application.Jobs.PeriodicJobs.LoginEventDays + 1 })
            {
                db.LoginEvents.Add(new BlueMail.Domain.Identity.LoginEvent
                {
                    Id = Guid.NewGuid(), TenantId = tenant, Ip = "203.0.113.9", UserAgent = tag + days, OccurredAt = now.AddDays(-days),
                });
            }

            foreach (var days in new[] { Application.Jobs.PeriodicJobs.MailLogDays - 1, Application.Jobs.PeriodicJobs.MailLogDays + 1 })
            {
                db.MailLog.Add(new MailLogEntry { TenantId = tenant, Rcpt = $"{tag}-{days}@bluemail.test", OccurredAt = now.AddDays(-days) });
            }

            // Greylisting: a triple that never came back (a spammer's) goes; one that passed stays, so the sender is not delayed again.
            db.Greylist.Add(new BlueMail.Domain.Mail.GreylistEntry { TenantId = tenant, IpNetwork = "203.0.113.0/24", Sender = tag + "-spam@x.test", Recipient = "lan@bluemail.test", FirstSeen = now.AddDays(-3) });
            db.Greylist.Add(new BlueMail.Domain.Mail.GreylistEntry { TenantId = tenant, IpNetwork = "203.0.113.0/24", Sender = tag + "-new@x.test", Recipient = "lan@bluemail.test", FirstSeen = now.AddHours(-1) });
            db.Greylist.Add(new BlueMail.Domain.Mail.GreylistEntry { TenantId = tenant, IpNetwork = "203.0.113.0/24", Sender = tag + "-ok@x.test", Recipient = "lan@bluemail.test", FirstSeen = now.AddDays(-30), PassedAt = now.AddDays(-30) });
            // BUG-389: answers to invitations (also the away declines strangers' invitations cause) were kept for ever: one goes
            // when it is old and its invitation has left the mailbox.
            var box = Guid.NewGuid();
            db.InviteResponses.Add(new BlueMail.Domain.Mail.InviteResponse { TenantId = tenant, MailboxId = box, Uid = tag + "-gone", Response = "DECLINED", RespondedAt = now.AddDays(-40) });
            db.InviteResponses.Add(new BlueMail.Domain.Mail.InviteResponse { TenantId = tenant, MailboxId = box, Uid = tag + "-kept", Response = "ACCEPTED", RespondedAt = now.AddDays(-40) });
            db.InviteResponses.Add(new BlueMail.Domain.Mail.InviteResponse { TenantId = tenant, MailboxId = box, Uid = tag + "-recent", Response = "DECLINED", RespondedAt = now.AddDays(-1) });
            db.InviteMessages.Add(new BlueMail.Domain.Mail.InviteMessage { TenantId = tenant, MailboxId = box, MessageId = Guid.NewGuid(), Uid = tag + "-kept", Method = "REQUEST" });
            // BUG-387: a passed triple was kept for ever; one not seen again for GreylistPassedDays goes (any client could add them).
            db.Greylist.Add(new BlueMail.Domain.Mail.GreylistEntry { TenantId = tenant, IpNetwork = "203.0.113.0/24", Sender = tag + "-stale@x.test", Recipient = "lan@bluemail.test", FirstSeen = now.AddDays(-40), PassedAt = now.AddDays(-36) });

            // The outbound queue keeps who every message went to and the remote answer: like the mail log, then gone (BUG-217).
            void Outbound(string name, int days, BlueMail.Domain.Mail.RecipientDeliveryStatus status)
            {
                var id = Guid.NewGuid();
                db.OutboundMessages.Add(new BlueMail.Domain.Mail.OutboundMessage { Id = id, TenantId = tenant, BlobSha256 = new byte[32], EnvelopeFrom = $"{tag}-{name}@bluemail.test", CreatedAt = now.AddDays(-days) });
                db.OutboundRecipients.Add(new BlueMail.Domain.Mail.OutboundRecipient { TenantId = tenant, OutboundMessageId = id, Rcpt = "someone@doitac.test", Domain = "doitac.test", Status = status, NextAttemptAt = now });
                db.FeedbackEvents.Add(new BlueMail.Domain.Mail.FeedbackEvent { TenantId = tenant, OutboundMessageId = id, Kind = BlueMail.Domain.Mail.FeedbackKind.AsyncBounce, Rcpt = $"{tag}-{name}@doitac.test", ReceivedAt = now.AddDays(-days) });
            }

            Outbound("old", Application.Jobs.PeriodicJobs.MailLogDays + 1, BlueMail.Domain.Mail.RecipientDeliveryStatus.Delivered);
            Outbound("pending", Application.Jobs.PeriodicJobs.MailLogDays + 1, BlueMail.Domain.Mail.RecipientDeliveryStatus.Deferred);
            Outbound("recent", Application.Jobs.PeriodicJobs.MailLogDays - 1, BlueMail.Domain.Mail.RecipientDeliveryStatus.Bounced);

            // A sent or discarded draft kept its whole composed text (BUG-223); one whose send is still pending stays.
            var mailbox = (await Resolve("lan@bluemail.test")).MailboxIds[0];
            var lan = await db.Mailboxes.IgnoreQueryFilters().Where(m => m.Id == mailbox).Select(m => m.OwnerId).SingleAsync();
            Guid Draft(string name, int? deletedDaysAgo)
            {
                var id = Guid.NewGuid();
                db.Drafts.Add(new BlueMail.Domain.Mail.Draft
                {
                    Id = id, TenantId = tenant, MailboxId = mailbox, UserId = lan, State = $$"""{"subject":"{{tag}}-{{name}}"}""",
                    DeletedAt = deletedDaysAgo is { } d ? now.AddDays(-d) : null,
                });
                return id;
            }

            var gone = Draft("sent-long-ago", Application.Jobs.PeriodicJobs.FinishedDraftDays + 1);
            drafts = [gone, Draft("sent-lately", 1), Draft("open", null)];
            var scheduled = Draft("scheduled", Application.Jobs.PeriodicJobs.FinishedDraftDays + 1);
            drafts.Add(scheduled);
            // Every day each person used mail (BUG-235): old days go, but each person's latest stays for "last active".
            foreach (var (who, days) in new[] { (activeA, 1), (activeA, Application.Jobs.PeriodicJobs.MailLogDays + 1), (activeA, Application.Jobs.PeriodicJobs.MailLogDays + 9),
                                                 (activeB, Application.Jobs.PeriodicJobs.MailLogDays + 9) })
            {
                db.UserActivityDays.Add(new BlueMail.Domain.Admin.UserActivityDay { TenantId = tenant, UserId = who, Day = today.AddDays(-days) });
            }

            // Expired confidential mail and shared large files kept their subject, file name and recipients (BUG-231).
            foreach (var days in new[] { 1, Application.Jobs.PeriodicJobs.ExpiredLinkDays + 1 })
            {
                var c = new BlueMail.Domain.Mail.ConfidentialMessage
                {
                    Id = Guid.NewGuid(), TenantId = tenant, SenderUserId = lan, RfcMessageId = $"{tag}-{days}@t", Subject = $"{tag}-{days}",
                    FromAddress = "lan@bluemail.test", BlobSha256 = new byte[32], ExpiresAt = now.AddDays(-days),
                };
                db.ConfidentialMessages.Add(c);
                db.ConfidentialRecipients.Add(new BlueMail.Domain.Mail.ConfidentialRecipient
                {
                    Id = Guid.NewGuid(), TenantId = tenant, ConfidentialMessageId = c.Id, Address = $"{tag}-{days}@doitac.test", TokenHash = Guid.NewGuid().ToString("N"),
                });
                db.LargeAttachments.Add(new BlueMail.Domain.Mail.LargeAttachment
                {
                    Id = Guid.NewGuid(), TenantId = tenant, UserId = lan, ObjectKey = $"{tenant:N}/uploads/{Guid.NewGuid():N}", FileName = $"{tag}-{days}.pdf",
                    Size = 1, Sha256 = new byte[32], TokenHash = Guid.NewGuid().ToString("N"), ExpiresAt = now.AddDays(-days),
                });
            }

            db.VacationReplies.Add(new BlueMail.Domain.Mail.VacationReply { TenantId = tenant, UserId = lan, Sender = tag + "-old@x.test", LastRepliedAt = now.AddDays(-5) });
            db.VacationReplies.Add(new BlueMail.Domain.Mail.VacationReply { TenantId = tenant, UserId = lan, Sender = tag + "-new@x.test", LastRepliedAt = now.AddDays(-1) });
            db.Outgoing.Add(new BlueMail.Domain.Mail.Outgoing
            {
                TenantId = tenant, UserId = lan, MailboxId = mailbox, DraftId = scheduled, FromAddress = "lan@bluemail.test",
                Status = BlueMail.Domain.Mail.OutgoingStatus.Scheduled, SendAt = now.AddDays(30), RfcMessageId = $"<{tag}@bluemail.test>",
            });

            // Finished send requests (BUG-1036): a year for recalling, then they go; one still waiting never does.
            foreach (var (name, status, age) in new[]
                     {
                         ("sent-old", BlueMail.Domain.Mail.OutgoingStatus.Submitted, 366), ("sent-new", BlueMail.Domain.Mail.OutgoingStatus.Submitted, 364),
                         ("failed-old", BlueMail.Domain.Mail.OutgoingStatus.Failed, 366), ("waiting-old", BlueMail.Domain.Mail.OutgoingStatus.Scheduled, 366),
                     })
            {
                db.Outgoing.Add(new BlueMail.Domain.Mail.Outgoing
                {
                    TenantId = tenant, UserId = lan, MailboxId = mailbox, DraftId = Guid.NewGuid(), FromAddress = "lan@bluemail.test", Status = status,
                    SendAt = now.AddDays(-age), RfcMessageId = $"{tag}-{name}",
                });
            }

            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlAsync($"UPDATE mail.outgoing SET updated_at = send_at WHERE rfc_message_id LIKE {tag + "-%"}");

            // Warnings and errors of every process (Serilog's table, made by the sink on its first write): addresses and IPs in
            // their text, kept for ever while the log files beside them go after 14 days (BUG-259).
            await db.Database.ExecuteSqlRawAsync("""
                CREATE SCHEMA IF NOT EXISTS logs;
                CREATE TABLE IF NOT EXISTS logs.app_logs (occurred_at timestamptz, level varchar(50), message text, exception text, properties jsonb)
                """);
            foreach (var days in new[] { 1, Application.Jobs.PeriodicJobs.AppLogDays + 1 })
            {
                await db.Database.ExecuteSqlAsync($"INSERT INTO logs.app_logs (occurred_at, level, message) VALUES ({now.AddDays(-days)}, 'Warning', {tag + "-" + days})");
            }

            // Quarantine (BUG-260): held mail nobody decided on stayed for ever, content included; decided rows kept a stranger's
            // subject, address and the recipients for ever.
            foreach (var (name, status, ageDays, decidedDays) in new (string, BlueMail.Domain.Mail.QuarantineStatus, int, int?)[]
                     {
                         ("held-new", BlueMail.Domain.Mail.QuarantineStatus.Held, 1, null),
                         ("held-old", BlueMail.Domain.Mail.QuarantineStatus.Held, Application.Jobs.PeriodicJobs.QuarantineDays + 1, null),
                         ("decided-new", BlueMail.Domain.Mail.QuarantineStatus.Released, 3, 2),
                         ("decided-old", BlueMail.Domain.Mail.QuarantineStatus.Deleted, Application.Jobs.PeriodicJobs.MailLogDays + 2, Application.Jobs.PeriodicJobs.MailLogDays + 1),
                     })
            {
                var q = new BlueMail.Domain.Mail.QuarantinedMessage
                {
                    TenantId = tenant, BlobSha256 = new byte[32], Subject = $"{tag}-{name}", FromAddress = "x@spam.test", Reason = "SPAM", Status = status,
                    DecidedAt = decidedDays is { } d ? now.AddDays(-d) : null,
                };
                db.Quarantine.Add(q);
                await db.SaveChangesAsync();
                await db.Quarantine.IgnoreQueryFilters().Where(x => x.Id == q.Id).ExecuteUpdateAsync(x => x.SetProperty(y => y.CreatedAt, now.AddDays(-ageDays)));
            }
        }

        await stack.Api.Services.GetRequiredService<Application.Jobs.PeriodicJobs>().PruneLogsAsync(default);
        (await Db(db => db.Database.SqlQuery<string>($"SELECT message AS value FROM logs.app_logs WHERE message LIKE {tag + "%"}").ToListAsync()))
            .Should().Equal([tag + "-1"], "process logs in the database go after a while too (BUG-259)");
        await Db(db => db.Database.ExecuteSqlAsync($"DELETE FROM logs.app_logs WHERE message LIKE {tag + "%"}"));
        (await Db(db => db.Quarantine.IgnoreQueryFilters().Where(q => q.Subject!.StartsWith(tag)).OrderBy(q => q.Subject).Select(q => q.Subject + ":" + q.Status).ToListAsync()))
            .Should().Equal([$"{tag}-decided-new:RELEASED", $"{tag}-held-new:HELD", $"{tag}-held-old:DELETED"],
                "held mail nobody decided on is deleted after a while (its content then goes, BlobRefs); old decided rows go (BUG-260)");
        await Db(db => db.Quarantine.IgnoreQueryFilters().Where(q => q.Subject!.StartsWith(tag)).ExecuteDeleteAsync());
        (await Db(db => db.LoginEvents.IgnoreQueryFilters().Where(e => e.UserAgent!.StartsWith(tag)).Select(e => e.UserAgent).ToListAsync()))
            .Should().Equal([tag + 1], "sign-ins older than the retention go");
        (await Db(db => db.MailLog.IgnoreQueryFilters().Where(e => e.Rcpt.StartsWith(tag)).Select(e => e.Rcpt).ToListAsync()))
            .Should().Equal([$"{tag}-{Application.Jobs.PeriodicJobs.MailLogDays - 1}@bluemail.test"], "the longest report (180 days) still has its days");
        Application.Jobs.PeriodicJobs.MailLogDays.Should().BeGreaterThan(180);
        (await Db(db => db.Greylist.IgnoreQueryFilters().Where(g => g.Sender.StartsWith(tag)).Select(g => g.Sender).OrderBy(s => s).ToListAsync()))
            .Should().Equal([tag + "-new@x.test", tag + "-ok@x.test"]);
        (await Db(db => db.InviteResponses.IgnoreQueryFilters().Where(r => r.Uid.StartsWith(tag)).Select(r => r.Uid).OrderBy(u => u).ToListAsync()))
            .Should().Equal([tag + "-kept", tag + "-recent"], "an answer stays while its invitation is in the mailbox, and for a while after");
        (await Db(db => db.OutboundMessages.IgnoreQueryFilters().Where(m => m.EnvelopeFrom.StartsWith(tag)).Select(m => m.EnvelopeFrom).OrderBy(s => s).ToListAsync()))
            .Should().Equal([tag + "-pending@bluemail.test", tag + "-recent@bluemail.test"], "a recipient still waiting keeps its message");
        (await Db(db => db.FeedbackEvents.IgnoreQueryFilters().Where(e => e.Rcpt.StartsWith(tag)).Select(e => e.Rcpt).ToListAsync()))
            .Should().Equal([tag + "-recent@doitac.test"]);
        (await Db(db => db.Drafts.IgnoreQueryFilters().Where(d => drafts.Contains(d.Id)).Select(d => d.Id).ToListAsync()))
            .Should().BeEquivalentTo(drafts.Skip(1), "only the draft sent long ago, with no send pending, goes");
        (await Db(db => db.Outgoing.IgnoreQueryFilters().Where(o => o.RfcMessageId.StartsWith(tag)).Select(o => o.RfcMessageId).OrderBy(s => s).ToListAsync()))
            .Should().Equal([tag + "-sent-new", tag + "-waiting-old"], "finished send requests go after a year (BUG-1036)");
        await Db(db => db.Outgoing.IgnoreQueryFilters().Where(o => o.RfcMessageId.Contains(tag)).ExecuteDeleteAsync());
        await Db(db => db.Drafts.IgnoreQueryFilters().Where(d => drafts.Contains(d.Id)).ExecuteDeleteAsync());
        (await Db(db => db.VacationReplies.IgnoreQueryFilters().Where(v => v.Sender.StartsWith(tag)).Select(v => v.Sender).ToListAsync()))
            .Should().Equal([tag + "-new@x.test"], "past the interval a row only keeps a stranger's address");
        await Db(db => db.VacationReplies.IgnoreQueryFilters().Where(v => v.Sender.StartsWith(tag)).ExecuteDeleteAsync());
        (await Db(db => db.UserActivityDays.IgnoreQueryFilters().Where(a => a.UserId == activeA || a.UserId == activeB).ToListAsync()))
            .Select(a => (a.UserId == activeA ? "A" : "B") + (today.DayNumber - a.Day.DayNumber)).Order()
            .Should().Equal(["A1", $"B{Application.Jobs.PeriodicJobs.MailLogDays + 9}"], "old days go, each person's latest day stays (BUG-235)");
        await Db(db => db.UserActivityDays.IgnoreQueryFilters().Where(a => a.UserId == activeA || a.UserId == activeB).ExecuteDeleteAsync());
        var kept = $"{tag}-1";
        (await Db(db => db.ConfidentialMessages.IgnoreQueryFilters().Where(c => c.Subject.StartsWith(tag)).Select(c => c.Subject).ToListAsync()))
            .Should().Equal([kept], "expired confidential mail keeps its row only a while, so a late visitor reads \"expired\" (BUG-231)");
        (await Db(db => db.ConfidentialRecipients.IgnoreQueryFilters().Where(r => r.Address.StartsWith(tag)).Select(r => r.Address).ToListAsync()))
            .Should().Equal([kept + "@doitac.test"]);
        (await Db(db => db.LargeAttachments.IgnoreQueryFilters().Where(f => f.FileName.StartsWith(tag)).Select(f => f.FileName).ToListAsync()))
            .Should().Equal([kept + ".pdf"]);
        await Db(db => db.ConfidentialMessages.IgnoreQueryFilters().Where(c => c.Subject.StartsWith(tag)).ExecuteDeleteAsync());
        await Db(db => db.LargeAttachments.IgnoreQueryFilters().Where(f => f.FileName.StartsWith(tag)).ExecuteDeleteAsync());
    }

    [Fact]
    public async Task Jobs_run_on_hangfire_and_only_platform_admins_open_the_dashboard()
    {
        // The periodic jobs are registered in Hangfire's PostgreSQL storage.
        using (var conn = Hangfire.JobStorage.Current.GetConnection())
        {
            Hangfire.Storage.StorageConnectionExtensions.GetRecurringJobs(conn).Select(j => j.Id).Should().Contain(
                [Application.Jobs.PeriodicJobs.PurgeId, Application.Jobs.PeriodicJobs.BlobsId, Application.Jobs.PeriodicJobs.DomainsId]);
        }

        var jobs = stack.Api.Services.GetRequiredService<Application.Jobs.PeriodicJobs>();
        await jobs.PurgeTrashAndSpamAsync(default);
        await jobs.CollectBlobsAsync(default);

        // Without the cookie, and for a tenant administrator, the dashboard stays closed.
        using var anon = stack.Api.CreateClient();
        (await anon.GetAsync("/hangfire")).StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
        using var tenantAdmin = await Client("lan@bluemail.test");
        (await tenantAdmin.PostAsync("/api/v1/admin/platform/jobs-dashboard", null)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        anon.DefaultRequestHeaders.Add("Cookie", "bm_jobs=forged");
        (await anon.GetAsync("/hangfire")).StatusCode.Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);

        // A platform administrator gets a cookie bound to the session; the dashboard opens with it.
        using var platform = await Client(StackFixture.PlatformAdmin, StackFixture.PlatformAdminPassword);
        var openedBefore = await Db(db => db.AuditLogs.CountAsync(a => a.Action == "platform.jobs_dashboard"));
        var issued = await platform.PostAsync("/api/v1/admin/platform/jobs-dashboard", null);
        issued.StatusCode.Should().Be(HttpStatusCode.OK);
        (await Db(db => db.AuditLogs.CountAsync(a => a.Action == "platform.jobs_dashboard"))).Should().Be(openedBefore + 1, "who opened the job controls is recorded (BUG-405)");
        var cookie = issued.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("bm_jobs=", StringComparison.Ordinal));
        cookie.Should().Contain("httponly").And.Contain("path=/hangfire").And.Contain("samesite=strict");
        int.Parse(System.Text.RegularExpressions.Regex.Match(cookie, "max-age=([0-9]+)").Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)
            .Should().BeLessThanOrEqualTo(900, "the ticket ends with the access token that carried the platform role (BUG-241)");
        using var browser = stack.Api.CreateClient();
        browser.DefaultRequestHeaders.Add("Cookie", cookie.Split(';')[0]);
        var page = await browser.GetAsync("/hangfire/recurring");
        page.StatusCode.Should().Be(HttpStatusCode.OK);
        (await page.Content.ReadAsStringAsync()).Should().Contain(Application.Jobs.PeriodicJobs.PurgeId);
        page.Headers.GetValues("Content-Security-Policy").Single().Should().Contain("script-src 'self'").And.NotContain("'unsafe-inline'; script");
    }

    [Fact]
    public async Task Platform_admin_manages_tenants()
    {
        using var platform = await Client(StackFixture.PlatformAdmin, StackFixture.PlatformAdminPassword);
        using var tenantAdmin = await Client("lan@bluemail.test");
        var tenants = await Data(await platform.GetAsync("/api/v1/admin/tenants?pageSize=100"));
        var bm = tenants.GetProperty("items").EnumerateArray().First(t => t.GetProperty("code").GetString() == "bluemail").GetProperty("id").GetGuid();
        (await tenantAdmin.GetAsync($"/api/v1/admin/tenants/{bm}")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var detail = await Data(await platform.GetAsync($"/api/v1/admin/tenants/{bm}"));
        detail.GetProperty("usage").GetProperty("users").GetInt32().Should().BeGreaterThan(5);


        // Suspension mode: 450 (retry) by default, 550 when the platform says so.
        var body = new
        {
            name = detail.GetProperty("name").GetString(), plan = detail.GetProperty("plan").GetString(), userLimit = 0, storageQuotaBytes = 0L, outboundDailyLimit = 0,
            defaultLocale = "vi", defaultTimeZone = "Asia/Ho_Chi_Minh", suspendTemporary = false, branding = "{}",
        };
        (await platform.PutAsJsonAsync($"/api/v1/admin/tenants/{bm}", body)).EnsureSuccessStatusCode();
        (await Db(db => db.Tenants.IgnoreQueryFilters().SingleAsync(t => t.Id == bm))).SuspendTemporary.Should().BeFalse();

        // Branding the web app reads: an https logo and a #rrggbb colour only (the same rules as BlueAdmin's settings).
        (await platform.PutAsJsonAsync($"/api/v1/admin/tenants/{bm}", body with { branding = """{"logoUrl":"http://x.test/l.png"}""" })).StatusCode
            .Should().Be(HttpStatusCode.BadRequest);
        (await platform.PutAsJsonAsync($"/api/v1/admin/tenants/{bm}", body with { branding = """{"accentColor":"red"}""" })).StatusCode
            .Should().Be(HttpStatusCode.BadRequest);
        (await platform.PutAsJsonAsync($"/api/v1/admin/tenants/{bm}", body with { branding = """{"logoUrl":"https://x.test/l.png","accentColor":"#0f6cbd"}""" }))
            .EnsureSuccessStatusCode();
        (await platform.PutAsJsonAsync($"/api/v1/admin/tenants/{bm}", body with { suspendTemporary = true })).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task A_catch_all_works_with_every_address_the_console_accepts_for_it()
    {
        // An address of an alias domain or "lan+lost@" was accepted, and mail to unknown addresses was refused all the same.
        var tag = Guid.NewGuid().ToString("N")[..8];
        var (domain, alias) = ($"hung-{tag}.test", $"hungphu-{tag}.test");
        using var admin = await Client("lan@bluemail.test");
        var tenant = (await Data(await admin.GetAsync("/api/v1/me"))).GetProperty("tenantId").GetGuid();
        var id = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/domains", new { domain }))).GetGuid();
        var aliasId = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/domains", new { domain = alias, aliasOfDomainId = id }))).GetGuid();
        await Db(db => db.Domains.IgnoreQueryFilters().Where(d => d.Id == id || d.Id == aliasId).ExecuteUpdateAsync(d => d.SetProperty(x => x.VerifiedAt, DateTimeOffset.UtcNow)));
        await stack.SignInNewPersonAsync(tenant, $"thu.ky@{domain}");
        var box = (await Resolve($"thu.ky@{domain}")).MailboxIds.Single();
        Task<HttpResponseMessage> Set(Guid of, string target) => admin.PutAsJsonAsync($"/api/v1/admin/domains/{of}/catch-all", new { target });
        foreach (var target in new[] { $"thu.ky@{domain}", $"thu.ky@{alias}", $"thu.ky+lac@{domain}" })
        {
            (await Set(id, target)).EnsureSuccessStatusCode();
            (await Resolve($"nobody@{domain}")).Should().Match<ResolvedRecipient>(
                r => r.Status == RecipientStatus.Ok && r.Kind == "catch-all" && r.Address == $"nobody@{domain}" && r.MailboxIds.Single() == box, target);
        }

        // Somebody's address, not one that only another catch-all takes.
        (await Set(aliasId, $"thu.ky@{domain}")).EnsureSuccessStatusCode();
        (await Set(id, $"nobody@{alias}")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_member_writing_from_the_alias_domain_may_post_to_the_group()
    {
        // The alias domain counted as the organisation's, and its people as strangers.
        var tag = Guid.NewGuid().ToString("N")[..8];
        var (domain, alias) = ($"to-{tag}.test", $"tophu-{tag}.test");
        using var admin = await Client("lan@bluemail.test");
        var tenant = (await Data(await admin.GetAsync("/api/v1/me"))).GetProperty("tenantId").GetGuid();
        var id = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/domains", new { domain }))).GetGuid();
        var aliasId = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/domains", new { domain = alias, aliasOfDomainId = id }))).GetGuid();
        await Db(db => db.Domains.IgnoreQueryFilters().Where(d => d.Id == id || d.Id == aliasId).ExecuteUpdateAsync(d => d.SetProperty(x => x.VerifiedAt, DateTimeOffset.UtcNow)));
        foreach (var who in new[] { "ha", "son", "tam" })
        {
            await stack.SignInNewPersonAsync(tenant, $"{who}@{domain}");
        }

        var gid = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/groups", new
        {
            email = $"to-{tag}@bluemail.test", name = "Tổ", description = (string?)null, whoCanPost = "MEMBERS", allowExternal = false, moderated = true,
        }))).GetGuid();
        (await admin.PostAsJsonAsync($"/api/v1/admin/groups/{gid}/members", new { email = $"ha@{domain}", role = "MANAGER" })).EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync($"/api/v1/admin/groups/{gid}/members", new { email = $"son@{domain}", role = "MEMBER" })).EnsureSuccessStatusCode();
        await using var scope = stack.ApiScope();
        var posting = scope.ServiceProvider.GetRequiredService<BlueMail.Application.Features.Admin.Directory.GroupPosting>();
        foreach (var at in new[] { domain, alias })
        {
            (await posting.CheckAsync(tenant, gid, $"ha@{at}", default)).Should().Be(BlueMail.Application.Features.Admin.Directory.PostingDecision.Allow, at);
            (await posting.CheckAsync(tenant, gid, $"Son@{at}", default)).Should().Be(BlueMail.Application.Features.Admin.Directory.PostingDecision.Moderate, at);
            (await posting.CheckAsync(tenant, gid, $"tam@{at}", default)).Should().Be(BlueMail.Application.Features.Admin.Directory.PostingDecision.Refuse, at);
        }
    }
}
