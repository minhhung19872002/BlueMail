using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Persistence;
using BlueMail.IntegrationTests.Infrastructure;
using BlueMail.MailStore;
using BlueMail.Mime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BlueMail.IntegrationTests;

/// <summary>Offline mail (docs/00 D32): a key per sign-in session, the last N days with their bodies, and an organisation switch.</summary>
[Collection(StackCollection.Name)]
public sealed class OfflineMailTests(StackFixture stack)
{
    private const string Email = "ngoc@bluemail.test";

    private static async Task<JsonElement> Data(HttpResponseMessage r)
    {
        var body = await r.Content.ReadAsStringAsync();
        r.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body).RootElement.GetProperty("data").Clone();
    }

    private async Task<(Guid User, Guid Tenant)> Who()
    {
        await using var scope = stack.ApiScope();
        var u = await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().Users.IgnoreQueryFilters().SingleAsync(x => x.PrimaryEmail == Email);
        return (u.Id, u.TenantId);
    }

    private async Task<HttpClient> Session(string sid)
    {
        var (user, tenant) = await Who();
        return OidcLogin.ApiClient(stack, stack.BlueId.UserToken(user.ToString(), tenant.ToString(), Email, [], ["mail.standard"], sid: sid));
    }

    private async Task<Guid> Deliver(string subject, DateTimeOffset at)
    {
        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var (user, tenant) = await Who();
        var mailbox = await db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == user).Select(m => m.Id).SingleAsync();
        var raw = new MessageBuilder
        {
            From = new MailboxAddress("An", "an@doitac.test"), To = [new MailboxAddress(null, Email)], Subject = subject,
            MessageId = Guid.NewGuid().ToString("N") + "@doitac.test", TextBody = "offline body " + subject, Date = at,
        }.ToBytes();
        var s = new MemoryStream(raw, writable: false);
        var facts = MessageFacts.Extract(MimeMessage.Parse(s), s);
        s.Position = 0;
        return (await scope.ServiceProvider.GetRequiredService<PgMailStore>()
            .DeliverAsync(new DeliveryRequest(tenant, s, facts, [new MailboxDelivery(mailbox, [SystemLabels.Inbox])], at)))[0].ThreadId;
    }

    private static async Task<List<JsonElement>> Package(HttpClient api, int days)
    {
        var all = new List<JsonElement>();
        string? cursor = null;
        do
        {
            var page = await Data(await api.GetAsync($"/api/v1/mail/offline/package?days={days}" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor))));
            page.GetProperty("highestModseq").GetInt64().Should().BePositive();
            all.AddRange(page.GetProperty("items").EnumerateArray());
            cursor = page.GetProperty("nextCursor").ValueKind == JsonValueKind.String ? page.GetProperty("nextCursor").GetString() : null;
        }
        while (cursor is not null);
        return all;
    }

    [Fact]
    public async Task After_a_restore_older_copies_are_made_again_and_folder_uids_start_anew()
    {
        // BUG-1033: what came after the backup is gone and its numbers go to other mail.
        await Deliver("before the backup", DateTimeOffset.UtcNow);
        using var api = await Session("restore-" + Guid.NewGuid().ToString("N"));
        async Task<(long Highest, bool TooOld)> Changes(long since)
        {
            var d = await Data(await api.GetAsync($"/api/v1/mail/changes?sinceModseq={since}"));
            return (d.GetProperty("highestModseq").GetInt64(), d.GetProperty("tooOld").GetBoolean());
        }

        var seen = (await Changes(long.MaxValue / 2)).Highest + 3; // a copy that knew three changes the backup does not have
        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var (user, _) = await Who();
        var mailbox = await db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == user).Select(m => m.Id).SingleAsync();
        Task<Dictionary<Guid, long>> Validity() => db.Labels.IgnoreQueryFilters().AsNoTracking().Where(l => l.MailboxId == mailbox).ToDictionaryAsync(l => l.Id, l => l.UidValidity);
        var before = await Validity();

        // The script itself, for this mailbox only.
        var sql = await File.ReadAllTextAsync(Path.Combine(StackFixture.RepoRoot(), "scripts", "after-restore.sql"));
        sql.Should().Contain(PgMailStore.ModseqSeries.ToString(System.Globalization.CultureInfo.InvariantCulture));
        foreach (var statement in sql.Split('\n').Where(l => l.StartsWith("UPDATE", StringComparison.Ordinal)))
        {
            var one = statement.Trim().TrimEnd(';') + (statement.Contains("mail.labels", StringComparison.Ordinal) ? " WHERE mailbox_id = {0}" : " WHERE id = {0}");
            (await db.Database.ExecuteSqlRawAsync(one, mailbox)).Should().BePositive();
        }

        (await Validity()).Should().OnlyContain(l => l.Value > before[l.Key]);
        (await Changes(seen)).TooOld.Should().BeTrue();
        var now = (await Changes(seen)).Highest;
        await Deliver("after the restore", DateTimeOffset.UtcNow);
        (await Changes(now)).Should().Be((now + 1, false), "a copy made since goes on as always");
        (await Changes(seen)).TooOld.Should().BeTrue("also one that comes back later");
    }

    [Fact]
    public async Task A_message_that_cannot_be_read_keeps_nothing_else_out_of_the_copy()
    {
        // BUG-562: one message whose content could not be read failed its page of the copy, at every try: offline mail never got past it.
        var tag = Guid.NewGuid().ToString("N")[..8];
        var good = await Deliver("good " + tag, DateTimeOffset.UtcNow.AddHours(-2));
        var bad = await Deliver("bad " + tag, DateTimeOffset.UtcNow.AddHours(-1));
        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var row = db.Messages.IgnoreQueryFilters().Where(m => m.ThreadId == bad);
        var sha = await row.Select(m => m.BlobSha256).SingleAsync();
        var missing = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        db.Blobs.Add(new BlueMail.Domain.Mail.Blob
        {
            TenantId = (await Who()).Tenant, Sha256 = missing, ObjectKey = "missing/" + tag, Size = 100, CreatedAt = DateTimeOffset.UtcNow, LastUsedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync(); // known, but not in storage
        await row.ExecuteUpdateAsync(m => m.SetProperty(x => x.BlobSha256, missing));
        try
        {
            using var api = await Session("offline-bad-" + tag);
            var copy = await Package(api, 7);
            int Bodies(Guid thread) => copy.Single(i => i.GetProperty("summary").GetProperty("threadId").GetGuid() == thread).GetProperty("bodies").EnumerateObject().Count();
            Bodies(good).Should().Be(1);
            Bodies(bad).Should().Be(0, "it is listed, and read online");
        }
        finally
        {
            await row.ExecuteUpdateAsync(m => m.SetProperty(x => x.BlobSha256, sha));
        }
    }

    [Fact]
    public async Task Each_session_gets_its_own_key_and_the_copy_holds_the_last_days_with_bodies()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var recent = await Deliver("recent " + tag, DateTimeOffset.UtcNow.AddDays(-2));
        var old = await Deliver("old " + tag, DateTimeOffset.UtcNow.AddDays(-40));

        using var one = await Session("offline-a-" + tag);
        using var two = await Session("offline-b-" + tag);
        var a = await Data(await one.GetAsync("/api/v1/me/offline"));
        var b = await Data(await two.GetAsync("/api/v1/me/offline"));
        a.GetProperty("allowed").GetBoolean().Should().BeTrue();
        Convert.FromBase64String(a.GetProperty("key").GetString()!).Should().HaveCount(32);
        a.GetProperty("key").GetString().Should().NotBe(b.GetProperty("key").GetString(), "another sign-in cannot read this session's copy");
        a.GetProperty("session").GetString().Should().NotBe(b.GetProperty("session").GetString());
        (await Data(await one.GetAsync("/api/v1/me/offline"))).GetProperty("key").GetString().Should().Be(a.GetProperty("key").GetString(), "stable within a session");

        var month = await Package(one, 30);
        var item = month.Single(i => i.GetProperty("summary").GetProperty("threadId").GetGuid() == recent);
        var message = item.GetProperty("thread").GetProperty("messages")[0].GetProperty("message");
        var body = item.GetProperty("bodies").GetProperty(message.GetProperty("id").GetString()!);
        (body.GetProperty("text").GetString() + body.GetProperty("htmlDocument").GetString()).Should().Contain("offline body recent " + tag);
        body.GetProperty("remoteImagesShown").GetBoolean().Should().BeFalse("the copy never loads outside images");
        month.Should().NotContain(i => i.GetProperty("summary").GetProperty("threadId").GetGuid() == old, "older than 30 days");
        (await Package(one, 90)).Should().Contain(i => i.GetProperty("summary").GetProperty("threadId").GetGuid() == old);
        (await one.GetAsync("/api/v1/mail/offline/package?days=5")).StatusCode.Should().Be(HttpStatusCode.BadRequest, "7, 30 or 90 days");

        // Incremental sync asks for exactly the conversations that changed; unknown ids are left out.
        var some = await Data(await one.GetAsync($"/api/v1/mail/offline/package?days=30&threadIds={old}&threadIds={Guid.NewGuid()}"));
        some.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("summary").GetProperty("threadId").GetGuid()).Should().Equal(old);
        some.GetProperty("items")[0].GetProperty("summary").GetProperty("messageCount").GetInt32().Should().Be(1);
        some.GetProperty("nextCursor").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task A_package_does_not_build_unbounded_bodies_in_memory()
    {
        // BUG-279: anyone can add messages to a thread; the bodies of 25 threads of any size were built at once.
        var tag = Guid.NewGuid().ToString("N")[..8];
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            var (user, tenant) = await Who();
            var mailbox = await db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == user).Select(m => m.Id).SingleAsync();
            var first = Guid.NewGuid().ToString("N") + "@doitac.test";
            var big = string.Concat(Enumerable.Repeat(new string('x', 70) + "\r\n", 200_000 / 72));
            for (var i = 0; i < 5; i++)
            {
                var raw = new MessageBuilder
                {
                    From = new MailboxAddress("An", "an@doitac.test"), To = [new MailboxAddress(null, Email)], Subject = "big thread " + tag,
                    MessageId = i == 0 ? first : Guid.NewGuid().ToString("N") + "@doitac.test", InReplyTo = i == 0 ? null : first,
                    References = i == 0 ? [] : [first], TextBody = big, Date = DateTimeOffset.UtcNow.AddMinutes(i - 10),
                }.ToBytes();
                var s = new MemoryStream(raw, writable: false);
                var facts = MessageFacts.Extract(MimeMessage.Parse(s), s);
                s.Position = 0;
                await scope.ServiceProvider.GetRequiredService<PgMailStore>()
                    .DeliverAsync(new DeliveryRequest(tenant, s, facts, [new MailboxDelivery(mailbox, [SystemLabels.Inbox])], DateTimeOffset.UtcNow.AddMinutes(i - 10)));
            }
        }

        using var api = await Session("offline-big-" + tag);
        var item = (await Package(api, 7)).Single(i => i.GetProperty("summary").GetProperty("subject").GetString() == "big thread " + tag);
        var messages = item.GetProperty("thread").GetProperty("messages").EnumerateArray().ToList();
        messages.Should().HaveCount(5, "the thread itself is all there");
        var bodies = item.GetProperty("bodies").EnumerateObject().Select(b => b.Name).ToList();
        bodies.Count.Should().BeLessThan(5, "past the thread's share the bodies are read online");
        bodies.Should().Contain(messages[^1].GetProperty("message").GetProperty("id").GetString(), "the newest are kept first");
    }

    [Fact]
    public async Task A_package_reads_only_the_newest_bodies_of_a_thread_and_one_at_a_time_per_person()
    {
        // BUG-320: every body of up to 100 short messages per thread was read from storage and parsed, 25 threads a request,
        // as many requests at once as a person sent.
        var tag = Guid.NewGuid().ToString("N")[..8];
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            var (user, tenant) = await Who();
            var mailbox = await db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == user).Select(m => m.Id).SingleAsync();
            var first = Guid.NewGuid().ToString("N") + "@doitac.test";
            for (var i = 0; i < 30; i++)
            {
                var raw = new MessageBuilder
                {
                    From = new MailboxAddress("An", "an@doitac.test"), To = [new MailboxAddress(null, Email)], Subject = "long thread " + tag,
                    MessageId = i == 0 ? first : Guid.NewGuid().ToString("N") + "@doitac.test", InReplyTo = i == 0 ? null : first,
                    References = i == 0 ? [] : [first], TextBody = "short " + i, Date = DateTimeOffset.UtcNow.AddMinutes(i - 40),
                }.ToBytes();
                var s = new MemoryStream(raw, writable: false);
                var facts = MessageFacts.Extract(MimeMessage.Parse(s), s);
                s.Position = 0;
                await scope.ServiceProvider.GetRequiredService<PgMailStore>()
                    .DeliverAsync(new DeliveryRequest(tenant, s, facts, [new MailboxDelivery(mailbox, [SystemLabels.Inbox])], DateTimeOffset.UtcNow.AddMinutes(i - 40)));
            }
        }

        using var api = await Session("offline-long-" + tag);
        var item = (await Package(api, 7)).Single(i => i.GetProperty("summary").GetProperty("subject").GetString() == "long thread " + tag);
        var messages = item.GetProperty("thread").GetProperty("messages").EnumerateArray().ToList();
        messages.Should().HaveCount(30);
        var bodies = item.GetProperty("bodies").EnumerateObject().Select(b => b.Name).ToList();
        bodies.Should().HaveCount(BlueMail.Application.Features.Mail.OfflineMail.MaxThreadBodies);
        bodies.Should().Contain(messages[^1].GetProperty("message").GetProperty("id").GetString(), "the newest are kept");

        var (me, _) = await Who();
        var held = await BlueMail.Application.Features.Mail.OfflineMail.Packages.EnterAsync(me, default);
        Task<HttpResponseMessage> waiting;
        try
        {
            waiting = api.GetAsync("/api/v1/mail/offline/package?days=7&limit=1");
            await Task.Delay(1000);
            waiting.IsCompleted.Should().BeFalse("the person's package place is taken");
        }
        finally
        {
            held.Dispose();
        }

        (await waiting.WaitAsync(TimeSpan.FromSeconds(30))).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task The_organisation_can_turn_offline_mail_off()
    {
        using var admin = OidcLogin.ApiClient(stack, await OidcLogin.LoginAsync(stack, "lan@bluemail.test", StackFixture.UserPassword));
        using var api = await Session("offline-policy-" + Guid.NewGuid().ToString("N")[..8]);
        (await admin.PutAsJsonAsync("/api/v1/admin/policies/offline_mail", new { value = false })).EnsureSuccessStatusCode();
        try
        {
            var access = await Data(await api.GetAsync("/api/v1/me/offline"));
            access.GetProperty("allowed").GetBoolean().Should().BeFalse();
            access.GetProperty("key").ValueKind.Should().Be(JsonValueKind.Null, "no key, so the browser wipes its copy");
            var refused = await api.GetAsync("/api/v1/mail/offline/package?days=30");
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await refused.Content.ReadAsStringAsync()).Should().Contain("offline_disabled");
        }
        finally
        {
            await admin.PutAsJsonAsync("/api/v1/admin/policies/offline_mail", new { value = (string?)null });
        }

        (await Data(await api.GetAsync("/api/v1/me/offline"))).GetProperty("allowed").GetBoolean().Should().BeTrue();
    }
}
