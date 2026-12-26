using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BlueMail.Application.Features.Mail;
using BlueMail.Application.Features.Rules;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Persistence;
using BlueMail.IntegrationTests.Infrastructure;
using BlueMail.MailStore;
using BlueMail.Mime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BlueMail.IntegrationTests;

/// <summary>Phase 8: tabs, importance, mute, snooze, unsubscribe, contacts, settings, Trash clean-up.</summary>
[Collection(StackCollection.Name)]
public class OrganizeTests(StackFixture stack)
{
    [Fact]
    public async Task Contacts_with_photos_are_exported_one_card_at_a_time()
    {
        // BUG-298: every card with its photo went into one string: 40 contacts with 900 KB photos took about 300 MB at once.
        var (tenant, _, _) = await MailboxOf("yen@bluemail.test");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var email = $"photos-{tag}@bluemail.test";
        var user = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(user.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        const int count = 40;
        for (var i = 0; i < count; i++)
        {
            var id = (await Data(await api.PostAsJsonAsync("/api/v1/contacts",
                new { displayName = $"Photo {i} {tag}", emails = new[] { new { value = $"p{i}.{tag}@doitac.test" } }, phones = Array.Empty<object>() }))).GetGuid();
            var photo = new byte[900 * 1024];
            Random.Shared.NextBytes(photo);
            photo[0] = 0xFF;
            photo[1] = 0xD8;
            photo[2] = 0xFF;
            using var form = new MultipartFormDataContent { { new ByteArrayContent(photo), "file", "p.jpg" } };
            (await api.PutAsync($"/api/v1/contacts/{id}/photo", form)).EnsureSuccessStatusCode();
        }

        GC.Collect();
        var baseLive = GC.GetTotalMemory(true);
        long peak = 0;
        var done = false;
        var sampler = Task.Run(async () =>
        {
            while (!Volatile.Read(ref done))
            {
                // What is held at this moment, not what was let go: with a large processor cache .NET leaves hundreds of MB of garbage.
                GC.Collect();
                peak = Math.Max(peak, GC.GetTotalMemory(false));
                await Task.Delay(2);
            }
        });
        using var response = await api.GetAsync("/api/v1/contacts/export?format=vcf", HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        await using var body = await response.Content.ReadAsStreamAsync();
        using var reader = new StreamReader(body);
        var cards = 0;
        var photos = 0;
        while (await reader.ReadLineAsync() is { } line)
        {
            cards += line == "BEGIN:VCARD" ? 1 : 0;
            photos += line.StartsWith("PHOTO", StringComparison.Ordinal) ? 1 : 0;
        }

        Volatile.Write(ref done, true);
        await sampler;
        (cards, photos).Should().Be((count, count));
        (peak - baseLive).Should().BeLessThan(100L * 1024 * 1024, "one card at a time, not all photos at once");
    }

    private async Task<(Guid Tenant, Guid Mailbox, Guid User)> MailboxOf(string email)
    {
        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var user = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == email);
        return (user.TenantId, await db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == user.Id).Select(m => m.Id).SingleAsync(), user.Id);
    }

    private async Task<(Guid Message, Guid Thread)> Receive(string to, string raw, string? authResults = null)
    {
        var (tenant, mailbox, _) = await MailboxOf(to);
        await using var scope = stack.ApiScope();
        var bytes = Encoding.UTF8.GetBytes(raw.ReplaceLineEndings("\r\n"));
        var s = new MemoryStream(bytes);
        var facts = MessageFacts.Extract(MimeMessage.Parse(s), s);
        var rules = scope.ServiceProvider.GetRequiredService<MailboxRules>();
        var incoming = new IncomingMessage(facts, bytes, facts.From?.Address, DateTimeOffset.UtcNow, false, false, AuthResults: authResults);
        var plan = await rules.PlanAsync(tenant, mailbox, [to], incoming, default);
        s.Position = 0;
        var d = (await scope.ServiceProvider.GetRequiredService<PgMailStore>().DeliverAsync(new DeliveryRequest(tenant, s, facts, [plan.Delivery], incoming.ReceivedAt,
            AuthResultsJson: authResults is null ? null : MailboxRules.AuthJson(authResults))))[0];
        await rules.AfterDeliveryAsync(tenant, mailbox, plan, incoming, d.ThreadId);
        return (d.MessageId, d.ThreadId);
    }

    private async Task<HttpClient> Client(string email) => OidcLogin.ApiClient(stack, await OidcLogin.LoginAsync(stack, email, StackFixture.UserPassword));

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

    private Task<List<string?>> Labels(Guid messageId) => Db(db => (from ml in db.MessageLabels.IgnoreQueryFilters()
                                                                    join l in db.Labels.IgnoreQueryFilters() on ml.LabelId equals l.Id
                                                                    where ml.MessageId == messageId select l.SystemKey ?? l.Name).ToListAsync());

    [Fact]
    public async Task Tabs_and_importance_follow_explainable_rules_and_contacts_win()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        const string to = "anna@bluemail.test";
        (await Labels((await Receive(to, $"From: noti@facebookmail.com\nTo: {to}\nSubject: s {tag}\nMessage-ID: <s{tag}@t>\n\nx\n")).Message))
            .Should().Contain(SystemLabels.CategorySocial);
        (await Labels((await Receive(to, $"From: deals@shop.test\nTo: {to}\nList-Unsubscribe: <https://shop.test/u>\nSubject: p {tag}\nMessage-ID: <p{tag}@t>\n\nx\n")).Message))
            .Should().Contain(SystemLabels.CategoryPromotions);
        (await Labels((await Receive(to, $"From: dev@lists.test\nTo: {to}\nList-Id: <dev.lists.test>\nSubject: f {tag}\nMessage-ID: <f{tag}@t>\n\nx\n")).Message))
            .Should().Contain(SystemLabels.CategoryForums);
        (await Labels((await Receive(to, $"From: no-reply@bank.test\nTo: {to}\nSubject: u {tag}\nMessage-ID: <u{tag}@t>\n\nx\n")).Message))
            .Should().Contain(SystemLabels.CategoryUpdates);

        // A colleague writing directly to me: Primary and important.
        var colleague = await Labels((await Receive(to, $"From: tuan@bluemail.test\nTo: {to}\nSubject: c {tag}\nMessage-ID: <c{tag}@t>\n\nx\n")).Message);
        colleague.Should().Contain([SystemLabels.CategoryPrimary, SystemLabels.Important]);
        // The same From over the MX without DMARC is anyone's (BUG-191): not a colleague, not important.
        var forged = await Labels((await Receive(to, $"From: tuan@bluemail.test\nTo: {to}\nSubject: g {tag}\nMessage-ID: <g{tag}@t>\n\nx\n",
            "mx.bluemail.test; spf=softfail smtp.mailfrom=bluemail.test; dmarc=none header.from=bluemail.test")).Message);
        forged.Should().NotContain(SystemLabels.Important);
        var proven = await Labels((await Receive(to, $"From: tuan@bluemail.test\nTo: {to}\nSubject: v {tag}\nMessage-ID: <v{tag}@t>\n\nx\n",
            "mx.bluemail.test; spf=pass smtp.mailfrom=bluemail.test; dmarc=pass header.from=bluemail.test")).Message);
        proven.Should().Contain(SystemLabels.Important);

        // Someone I write to often is in my contacts: always Primary, important.
        using var api = await Client(to);
        var id = await Data(await api.PostAsJsonAsync("/api/v1/contacts", new { displayName = "Shop friend", emails = new[] { new { value = $"friend.{tag}@shop.test" } }, phones = Array.Empty<object>() }));
        await Db(db => db.Contacts.IgnoreQueryFilters().Where(c => c.Id == id.GetGuid()).ExecuteUpdateAsync(c => c.SetProperty(x => x.ContactCount, 5)));
        var friend = await Labels((await Receive(to, $"From: friend.{tag}@shop.test\nTo: {to}\nList-Unsubscribe: <https://shop.test/u>\nSubject: hi {tag}\nMessage-ID: <h{tag}@t>\n\nx\n")).Message);
        friend.Should().Contain(SystemLabels.CategoryPrimary).And.NotContain(SystemLabels.Important, "bulk headers never make mail important");
        var friend2 = await Labels((await Receive(to, $"From: friend.{tag}@shop.test\nTo: {to}\nSubject: hi2 {tag}\nMessage-ID: <h2{tag}@t>\n\nx\n")).Message);
        friend2.Should().Contain([SystemLabels.CategoryPrimary, SystemLabels.Important]);
        // BUG-344: anyone can write a contact's address in From; over the MX without proof it is not the contact's mail.
        var forgedFriend = await Labels((await Receive(to, $"From: friend.{tag}@shop.test\nTo: {to}\nSubject: hi3 {tag}\nMessage-ID: <h3{tag}@t>\n\nx\n",
            "mx.bluemail.test; spf=fail smtp.mailfrom=shop.test; dmarc=none header.from=shop.test")).Message);
        forgedFriend.Should().NotContain(SystemLabels.Important);
        // A domain without DMARC whose SPF passes for the From domain is the contact's.
        var spfFriend = await Labels((await Receive(to, $"From: friend.{tag}@shop.test\nTo: {to}\nSubject: hi4 {tag}\nMessage-ID: <h4{tag}@t>\n\nx\n",
            $$"""{"spf":"pass","spfDomain":"mail.shop.test","dkim":[],"dmarc":"none","fromDomain":"shop.test","arc":"none"}""")).Message);
        spfFriend.Should().Contain([SystemLabels.CategoryPrimary, SystemLabels.Important]);
    }

    [Fact]
    public async Task A_snooze_that_cannot_wake_is_tried_again_and_holds_up_nobody_elses()
    {
        // BUG-495: it was marked woken before its messages moved (they stayed in Snoozed for ever), and the error ended the whole round.
        var tag = Guid.NewGuid().ToString("N")[..8];
        const string stuck = "kenji@bluemail.test";
        const string other = "tuan@bluemail.test";
        var threads = new List<(Guid Message, Guid Thread)>();
        foreach (var (who, seconds) in new[] { (stuck, -20), (other, -10) })
        {
            using var api = await Client(who);
            var m = await Receive(who, $"From: c@partner.test\nTo: {who}\nSubject: wake {tag}\nMessage-ID: <w{seconds}{tag}@t>\n\nx\n");
            (await api.PostAsJsonAsync("/api/v1/mail/actions", new { action = "snooze", threadIds = new[] { m.Thread }, snoozeUntil = DateTimeOffset.UtcNow.AddHours(3) })).EnsureSuccessStatusCode();
            await Db(db => db.Snoozes.IgnoreQueryFilters().Where(x => x.ThreadId == m.Thread).ExecuteUpdateAsync(x => x.SetProperty(y => y.UntilAt, DateTimeOffset.UtcNow.AddSeconds(seconds))));
            threads.Add((m.Message, m.Thread));
        }

        var (first, second) = (threads[0], threads[1]);
        var mailbox = await Db(db => db.Messages.IgnoreQueryFilters().Where(m => m.Id == first.Message).Select(m => m.MailboxId).SingleAsync());
        var worker = stack.Api.Services.GetRequiredService<MailMaintenanceWorker>();
        await using (await stack.RefuseWritesAsync(mailbox))
        {
            await worker.WakeDueAsync(default);
        }

        (await Labels(second.Message)).Should().Contain(SystemLabels.Inbox).And.NotContain(SystemLabels.Snoozed);
        var row = await Db(db => db.Snoozes.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.ThreadId == first.Thread));
        row.Status.Should().Be(SnoozeStatus.Active);
        row.UntilAt.Should().BeAfter(DateTimeOffset.UtcNow.AddMinutes(3));

        await Db(db => db.Snoozes.IgnoreQueryFilters().Where(x => x.Id == row.Id).ExecuteUpdateAsync(x => x.SetProperty(y => y.UntilAt, DateTimeOffset.UtcNow.AddSeconds(-1))));
        await worker.WakeDueAsync(default);
        (await Labels(first.Message)).Should().Contain(SystemLabels.Inbox).And.NotContain(SystemLabels.Snoozed);
    }

    [Fact]
    public async Task A_conversation_snoozed_again_while_others_wake_stays_snoozed()
    {
        // The due ones are read together; one put off until next week while those before it woke came back at once.
        var tag = Guid.NewGuid().ToString("N")[..8];
        var threads = new List<(Guid Message, Guid Thread)>();
        foreach (var (who, seconds) in new[] { ("kenji@bluemail.test", -20), ("tuan@bluemail.test", -10) })
        {
            using var api = await Client(who);
            var m = await Receive(who, $"From: c@partner.test\nTo: {who}\nSubject: again {tag}\nMessage-ID: <a{seconds}{tag}@t>\n\nx\n");
            (await api.PostAsJsonAsync("/api/v1/mail/actions", new { action = "snooze", threadIds = new[] { m.Thread }, snoozeUntil = DateTimeOffset.UtcNow.AddHours(3) })).EnsureSuccessStatusCode();
            await Db(db => db.Snoozes.IgnoreQueryFilters().Where(x => x.ThreadId == m.Thread).ExecuteUpdateAsync(x => x.SetProperty(y => y.UntilAt, DateTimeOffset.UtcNow.AddSeconds(seconds))));
            threads.Add(m);
        }

        var mailbox = await Db(db => db.Messages.IgnoreQueryFilters().Where(m => m.Id == threads[0].Message).Select(m => m.MailboxId).SingleAsync());
        using var tuan = await Client("tuan@bluemail.test");
        await using (await stack.OnWriteAsync(mailbox, "PERFORM pg_sleep(3);"))
        {
            var waking = Task.Run(() => stack.Api.Services.GetRequiredService<MailMaintenanceWorker>().WakeDueAsync(default));
            await Task.Delay(1000);
            (await tuan.PostAsJsonAsync("/api/v1/mail/actions", new { action = "snooze", threadIds = new[] { threads[1].Thread }, snoozeUntil = DateTimeOffset.UtcNow.AddDays(7) })).EnsureSuccessStatusCode();
            waking.IsCompleted.Should().BeFalse("the first one is still waking");
            await waking;
        }

        (await Labels(threads[0].Message)).Should().Contain(SystemLabels.Inbox);
        (await Labels(threads[1].Message)).Should().Contain(SystemLabels.Snoozed).And.NotContain(SystemLabels.Inbox);
        (await Db(db => db.Snoozes.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.ThreadId == threads[1].Thread))).Status.Should().Be(SnoozeStatus.Active);
        await Db(db => db.Snoozes.IgnoreQueryFilters().Where(x => x.ThreadId == threads[1].Thread).ExecuteDeleteAsync());
    }

    [Fact]
    public async Task Muted_conversation_stays_archived_unless_addressed_to_me_and_snooze_comes_back()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        const string me = "kenji@bluemail.test";
        using var api = await Client(me);
        var first = await Receive(me, $"From: a@partner.test\nTo: team@partner.test, {me}\nSubject: thread {tag}\nMessage-ID: <m1{tag}@t>\n\nx\n");
        (await api.PostAsJsonAsync("/api/v1/mail/actions", new { action = "mute", threadIds = new[] { first.Thread } })).EnsureSuccessStatusCode();
        (await Labels(first.Message)).Should().NotContain(SystemLabels.Inbox);
        var cc = await Receive(me, $"From: b@partner.test\nTo: team@partner.test\nCc: x@partner.test\nSubject: Re: thread {tag}\nMessage-ID: <m2{tag}@t>\nIn-Reply-To: <m1{tag}@t>\n\nx\n");
        (await Labels(cc.Message)).Should().NotContain(SystemLabels.Inbox, "muted, not addressed to me");
        var direct = await Receive(me, $"From: b@partner.test\nTo: {me}\nSubject: Re: thread {tag}\nMessage-ID: <m3{tag}@t>\nIn-Reply-To: <m1{tag}@t>\n\nx\n");
        (await Labels(direct.Message)).Should().Contain(SystemLabels.Inbox, "addressed to me personally");

        // Snooze: leaves the Inbox; due time brings it back, newest unread.
        var s = await Receive(me, $"From: c@partner.test\nTo: {me}\nSubject: later {tag}\nMessage-ID: <s1{tag}@t>\n\nx\n");
        (await api.PostAsJsonAsync("/api/v1/mail/actions", new { action = "markRead", threadIds = new[] { s.Thread } })).EnsureSuccessStatusCode();
        (await api.PostAsJsonAsync("/api/v1/mail/actions", new { action = "snooze", threadIds = new[] { s.Thread }, snoozeUntil = DateTimeOffset.UtcNow.AddMinutes(-1) }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest, "the time must be in the future");
        (await api.PostAsJsonAsync("/api/v1/mail/actions", new { action = "snooze", threadIds = new[] { s.Thread }, snoozeUntil = DateTimeOffset.UtcNow.AddHours(3) })).EnsureSuccessStatusCode();
        (await Labels(s.Message)).Should().Contain(SystemLabels.Snoozed).And.NotContain(SystemLabels.Inbox);
        (await Data(await api.GetAsync("/api/v1/mail/snoozed"))).EnumerateArray().Should().Contain(x => x.GetProperty("threadId").GetGuid() == s.Thread);
        await Db(db => db.Snoozes.IgnoreQueryFilters().Where(x => x.ThreadId == s.Thread).ExecuteUpdateAsync(x => x.SetProperty(y => y.UntilAt, DateTimeOffset.UtcNow.AddSeconds(-1))));
        (await stack.Api.Services.GetRequiredService<MailMaintenanceWorker>().WakeDueAsync(default)).Should().BeGreaterThan(0);
        (await Labels(s.Message)).Should().Contain(SystemLabels.Inbox).And.NotContain(SystemLabels.Snoozed);
        (await Db(db => db.Messages.IgnoreQueryFilters().SingleAsync(m => m.Id == s.Message))).Seen.Should().BeFalse("it comes back unread");

        // New mail in a snoozed conversation brings it back at once.
        var t = await Receive(me, $"From: d@partner.test\nTo: {me}\nSubject: soon {tag}\nMessage-ID: <t1{tag}@t>\n\nx\n");
        (await api.PostAsJsonAsync("/api/v1/mail/actions", new { action = "snooze", threadIds = new[] { t.Thread }, snoozeUntil = DateTimeOffset.UtcNow.AddDays(2) })).EnsureSuccessStatusCode();
        await Receive(me, $"From: d@partner.test\nTo: {me}\nSubject: Re: soon {tag}\nMessage-ID: <t2{tag}@t>\nIn-Reply-To: <t1{tag}@t>\n\nx\n");
        (await Labels(t.Message)).Should().Contain(SystemLabels.Inbox).And.NotContain(SystemLabels.Snoozed);
        (await Db(db => db.Snoozes.IgnoreQueryFilters().AnyAsync(x => x.ThreadId == t.Thread && x.Status == SnoozeStatus.Active))).Should().BeFalse();

        // BUG-386: every snooze added a row kept for ever, also for conversation IDs not in the mailbox: 500 made-up IDs a request
        // from one account filled the table. One row per conversation of the mailbox, replaced when snoozed again.
        var made = Enumerable.Range(0, 50).Select(_ => Guid.NewGuid()).ToArray();
        (await api.PostAsJsonAsync("/api/v1/mail/actions", new { action = "snooze", threadIds = made, snoozeUntil = DateTimeOffset.UtcNow.AddDays(1) })).EnsureSuccessStatusCode();
        (await Db(db => db.Snoozes.IgnoreQueryFilters().CountAsync(x => made.Contains(x.ThreadId)))).Should().Be(0, "no such conversations here");
        for (var i = 0; i < 4; i++)
        {
            (await api.PostAsJsonAsync("/api/v1/mail/actions", new { action = "snooze", threadIds = new[] { s.Thread }, snoozeUntil = DateTimeOffset.UtcNow.AddDays(1) })).EnsureSuccessStatusCode();
            (await api.PostAsJsonAsync("/api/v1/mail/actions", new { action = "unsnooze", threadIds = new[] { s.Thread } })).EnsureSuccessStatusCode();
        }

        (await Db(db => db.Snoozes.IgnoreQueryFilters().CountAsync(x => x.ThreadId == s.Thread))).Should().Be(1, "snoozing again replaces the old row");

        // BUG-582: two requests at once answered 500, and in a shared mailbox a colleague's earlier snooze still woke the conversation.
        var together = await Task.WhenAll(Enumerable.Range(1, 8).Select(i =>
            api.PostAsJsonAsync("/api/v1/mail/actions", new { action = "snooze", threadIds = new[] { s.Thread }, snoozeUntil = DateTimeOffset.UtcNow.AddDays(i) })));
        together.Select(r => (int)r.StatusCode).Should().AllBeEquivalentTo(200);
        await Db(db => db.Snoozes.IgnoreQueryFilters().Where(x => x.ThreadId == s.Thread).ExecuteUpdateAsync(x => x.SetProperty(y => y.UserId, Guid.NewGuid())));
        var later = DateTimeOffset.UtcNow.AddDays(20).ToOffset(TimeSpan.FromHours(7)); // BUG-590
        (await api.PostAsJsonAsync("/api/v1/mail/actions", new { action = "snooze", threadIds = new[] { s.Thread }, snoozeUntil = later })).EnsureSuccessStatusCode();
        (await Db(db => db.Snoozes.IgnoreQueryFilters().Where(x => x.ThreadId == s.Thread).Select(x => x.UntilAt).ToListAsync()))
            .Should().ContainSingle("the last choice counts, whoever made it").Which.Should().BeCloseTo(later, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task A_snoozed_conversation_that_was_deleted_stays_deleted_and_only_what_left_the_inbox_comes_back()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        const string me = "kenji@bluemail.test";
        using var api = await Client(me);
        async Task Act(object body) => (await api.PostAsJsonAsync("/api/v1/mail/actions", body)).EnsureSuccessStatusCode();
        async Task Wake(Guid thread)
        {
            await Db(db => db.Snoozes.IgnoreQueryFilters().Where(x => x.ThreadId == thread).ExecuteUpdateAsync(x => x.SetProperty(y => y.UntilAt, DateTimeOffset.UtcNow.AddSeconds(-1))));
            await stack.Api.Services.GetRequiredService<MailMaintenanceWorker>().WakeDueAsync(default);
            (await Db(db => db.Snoozes.IgnoreQueryFilters().AnyAsync(x => x.ThreadId == thread && x.Status == SnoozeStatus.Active))).Should().BeFalse();
        }

        // Deleted while snoozed: gone from Snoozed at once, and it does not come back.
        var gone = await Receive(me, $"From: c@partner.test\nTo: {me}\nSubject: gone {tag}\nMessage-ID: <g1{tag}@t>\n\nx\n");
        await Act(new { action = "markRead", threadIds = new[] { gone.Thread } });
        await Act(new { action = "snooze", threadIds = new[] { gone.Thread }, snoozeUntil = DateTimeOffset.UtcNow.AddHours(3) });
        await Act(new { action = "trash", threadIds = new[] { gone.Thread } });
        (await Labels(gone.Message)).Should().Contain(SystemLabels.Trash).And.NotContain(SystemLabels.Snoozed);
        await Wake(gone.Thread);
        (await Labels(gone.Message)).Should().Contain(SystemLabels.Trash).And.NotContain(SystemLabels.Inbox, "BUG-625: what was deleted came back to the Inbox");
        (await Db(db => db.Messages.IgnoreQueryFilters().SingleAsync(m => m.Id == gone.Message))).Seen.Should().BeTrue();

        // One conversation: an archived message, a deleted one and one in the Inbox. Only the last leaves and comes back.
        var archived = await Receive(me, $"From: d@partner.test\nTo: {me}\nSubject: mixed {tag}\nMessage-ID: <x1{tag}@t>\n\nx\n");
        var deleted = await Receive(me, $"From: d@partner.test\nTo: {me}\nSubject: Re: mixed {tag}\nMessage-ID: <x2{tag}@t>\nIn-Reply-To: <x1{tag}@t>\n\nx\n");
        var kept = await Receive(me, $"From: d@partner.test\nTo: {me}\nSubject: Re: mixed {tag}\nMessage-ID: <x3{tag}@t>\nIn-Reply-To: <x1{tag}@t>\n\nx\n");
        kept.Thread.Should().Be(archived.Thread);
        await Act(new { action = "archive", messageIds = new[] { archived.Message } });
        await Act(new { action = "trash", messageIds = new[] { deleted.Message } });
        await Act(new { action = "markRead", threadIds = new[] { kept.Thread } });
        await Act(new { action = "snooze", threadIds = new[] { kept.Thread }, snoozeUntil = DateTimeOffset.UtcNow.AddHours(3) });
        (await Labels(kept.Message)).Should().Contain(SystemLabels.Snoozed).And.NotContain(SystemLabels.Inbox);
        (await Labels(deleted.Message)).Should().NotContain(SystemLabels.Snoozed);
        await Wake(kept.Thread);
        (await Labels(kept.Message)).Should().Contain(SystemLabels.Inbox).And.NotContain(SystemLabels.Snoozed);
        (await Labels(archived.Message)).Should().NotContain(SystemLabels.Inbox).And.NotContain(SystemLabels.Snoozed);
        (await Labels(deleted.Message)).Should().Contain(SystemLabels.Trash).And.NotContain(SystemLabels.Inbox);
        (await Db(db => db.Messages.IgnoreQueryFilters().SingleAsync(m => m.Id == kept.Message))).Seen.Should().BeFalse("it comes back unread");

        // An archived conversation can be snoozed too: its newest message comes to the Inbox.
        await Act(new { action = "archive", threadIds = new[] { kept.Thread } });
        await Act(new { action = "snooze", threadIds = new[] { kept.Thread }, snoozeUntil = DateTimeOffset.UtcNow.AddHours(3) });
        (await Labels(kept.Message)).Should().Contain(SystemLabels.Snoozed);
        await Wake(kept.Thread);
        (await Labels(kept.Message)).Should().Contain(SystemLabels.Inbox);
        (await Labels(archived.Message)).Should().NotContain(SystemLabels.Inbox);
    }

    [Fact]
    public async Task Pinned_conversation_is_found_by_is_pinned_and_unpins()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        const string me = "kenji@bluemail.test";
        using var api = await Client(me);
        var a = await Receive(me, $"From: a@partner.test\nTo: {me}\nSubject: pin me {tag}\nMessage-ID: <p1{tag}@t>\n\nx\n");
        var b = await Receive(me, $"From: a@partner.test\nTo: {me}\nSubject: Re: pin me {tag}\nMessage-ID: <p2{tag}@t>\nIn-Reply-To: <p1{tag}@t>\n\nx\n");
        var other = await Receive(me, $"From: b@partner.test\nTo: {me}\nSubject: other {tag}\nMessage-ID: <p3{tag}@t>\n\nx\n");

        async Task<List<JsonElement>> Pinned() => (await Data(await api.GetAsync($"/api/v1/mail/conversations?view=all&q={Uri.EscapeDataString("is:pinned " + tag)}")))
            .GetProperty("items").EnumerateArray().ToList();

        (await api.PostAsJsonAsync("/api/v1/mail/actions", new { action = "pin", threadIds = new[] { a.Thread } })).EnsureSuccessStatusCode();
        var pinned = await Pinned();
        pinned.Should().ContainSingle().Which.GetProperty("threadId").GetGuid().Should().Be(a.Thread);
        pinned[0].GetProperty("pinned").GetBoolean().Should().BeTrue();
        (await Data(await api.GetAsync($"/api/v1/mail/threads/{a.Thread}"))).GetProperty("pinned").GetBoolean().Should().BeTrue();
        (await Data(await api.GetAsync($"/api/v1/mail/threads/{other.Thread}"))).GetProperty("pinned").GetBoolean().Should().BeFalse();
        // Every message of the conversation carries the IMAP keyword, so mail programs keep the pin.
        (await Db(db => db.Messages.IgnoreQueryFilters().Where(m => m.Id == a.Message || m.Id == b.Message).Select(m => m.Keywords).ToListAsync()))
            .Should().AllSatisfy(k => k.Should().Contain(Pinning.Keyword));

        (await api.PostAsJsonAsync("/api/v1/mail/actions", new { action = "unpin", threadIds = new[] { a.Thread } })).EnsureSuccessStatusCode();
        (await Pinned()).Should().BeEmpty();
    }

    [Fact]
    public async Task One_click_unsubscribes_are_bounded_per_person()
    {
        // BUG-354: every one-click unsubscribe is a POST from BlueMail to the sender's URL; asked again and again it was one each time.
        var tag = Guid.NewGuid().ToString("N")[..8];
        var (tenant, _, _) = await MailboxOf("somchai@bluemail.test");
        var me = "unsub-" + tag + "@bluemail.test";
        var sub = await stack.SignInNewPersonAsync(tenant, me);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(sub.ToString(), tenant.ToString(), me, licenses: ["mail.standard"]));
        const string signed = "{\"spf\":\"pass\",\"spfDomain\":\"shop.test\",\"dkim\":[{\"domain\":\"shop.test\",\"result\":\"pass\"}],\"dmarc\":\"pass\",\"fromDomain\":\"shop.test\"}";
        var m = await Receive(me, $"From: news@shop.test\nTo: {me}\nList-Unsubscribe: <https://127.0.0.1/u{tag}>\nList-Unsubscribe-Post: List-Unsubscribe=One-Click\nSubject: oc {tag}\nMessage-ID: <oc{tag}@t>\n\nx\n",
            signed);
        (await api.PostAsync($"/api/v1/mail/messages/{m.Message}/unsubscribe", null)).StatusCode.Should().Be(HttpStatusCode.OK, "a blocked address: the page is offered");

        var (_, _, user) = await MailboxOf(me);
        await using (var scope = stack.ApiScope())
        {
            var valkey = scope.ServiceProvider.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>();
            for (var i = 0; i < BlueMail.Application.Features.Mail.UnsubscribeHandler.MaxOneClickPerHour; i++)
            {
                await BlueMail.Application.Common.HourlyBudget.TakeAsync(valkey, "unsubscribe", tenant, user, int.MaxValue);
            }
        }

        (await api.PostAsync($"/api/v1/mail/messages/{m.Message}/unsubscribe", null)).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Unsubscribe_by_mailto_sends_mail_and_explains_when_impossible()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        const string me = "somchai@bluemail.test";
        using var api = await Client(me);
        const string shopVouched = "{\"spf\":\"pass\",\"spfDomain\":\"bounces.shop.test\",\"dkim\":[],\"dmarc\":\"none\",\"fromDomain\":\"shop.test\"}";
        var m = await Receive(me, $"From: news@shop.test\nTo: {me}\nList-Unsubscribe: <mailto:leave.{tag}@shop.test?subject=stop&body=I%20agree%20to%20pay>, <https://shop.test/u>\nSubject: n {tag}\nMessage-ID: <n{tag}@t>\n\nx\n",
            shopVouched);
        var r = await Data(await api.PostAsync($"/api/v1/mail/messages/{m.Message}/unsubscribe", null));
        r.GetProperty("outcome").GetString().Should().Be("DONE");
        var sent = await Db(db => (from o in db.OutboundMessages.IgnoreQueryFilters()
                                   join x in db.OutboundRecipients.IgnoreQueryFilters() on o.Id equals x.OutboundMessageId
                                   where x.Rcpt == $"leave.{tag}@shop.test" select new { o.TenantId, o.BlobSha256 }).SingleAsync());
        await using (var scope = stack.ApiScope())
        {
            var ms = new MemoryStream();
            await scope.ServiceProvider.GetRequiredService<BlobStore>().ReadAsync(sent.TenantId, sent.BlobSha256, ms);
            var text = Encoding.UTF8.GetString(ms.ToArray());
            text.Should().Contain("Subject: stop").And.NotContain("agree to pay", "the sender writes no text into mail sent as the person (BUG-338)");
        }

        // BUG-691: a list that writes to an alias is asked from that alias.
        var alias = $"alias.{tag}@bluemail.test";
        await Db(async db =>
        {
            var u = await db.Users.IgnoreQueryFilters().SingleAsync(x => x.PrimaryEmail == me);
            db.UserAliases.Add(new BlueMail.Domain.Identity.UserAlias { Id = Guid.NewGuid(), TenantId = u.TenantId, UserId = u.Id, Email = alias });
            return await db.SaveChangesAsync();
        });
        var toAlias = await Receive(me, $"From: news@shop.test\nTo: {alias}\nList-Unsubscribe: <mailto:alias.{tag}@shop.test>\nSubject: a {tag}\nMessage-ID: <a{tag}@t>\n\nx\n", shopVouched);
        (await Data(await api.PostAsync($"/api/v1/mail/messages/{toAlias.Message}/unsubscribe", null))).GetProperty("outcome").GetString().Should().Be("DONE");
        var asked = await Db(db => (from o in db.OutboundMessages.IgnoreQueryFilters()
                                    join x in db.OutboundRecipients.IgnoreQueryFilters() on o.Id equals x.OutboundMessageId
                                    where x.Rcpt == $"alias.{tag}@shop.test" select new { o.TenantId, o.BlobSha256 }).SingleAsync());
        await using (var scope = stack.ApiScope())
        {
            var ms = new MemoryStream();
            await scope.ServiceProvider.GetRequiredService<BlobStore>().ReadAsync(asked.TenantId, asked.BlobSha256, ms);
            Encoding.UTF8.GetString(ms.ToArray()).Should().Contain($"<{alias}>").And.NotContain(me);
        }

        await Db(db => db.UserAliases.IgnoreQueryFilters().Where(a => a.Email == alias).ExecuteDeleteAsync());

        // BUG-338: the address of a stranger's header is only one of a domain that vouched for the message: never a colleague,
        // nor anyone when nothing vouched.
        var colleague = await Receive(me, $"From: news@shop.test\nTo: {me}\nList-Unsubscribe: <mailto:kenji@bluemail.test?subject=I%20quit%20{tag}>, <https://shop.test/u>\nSubject: c {tag}\nMessage-ID: <c{tag}@t>\n\nx\n",
            shopVouched);
        (await Data(await api.PostAsync($"/api/v1/mail/messages/{colleague.Message}/unsubscribe", null))).GetProperty("outcome").GetString().Should().Be("OPEN_URL");
        var unvouched = await Receive(me, $"From: news@shop.test\nTo: {me}\nList-Unsubscribe: <mailto:leave2.{tag}@shop.test>, <https://shop.test/u>\nSubject: u {tag}\nMessage-ID: <u{tag}@t>\n\nx\n");
        (await Data(await api.PostAsync($"/api/v1/mail/messages/{unvouched.Message}/unsubscribe", null))).GetProperty("outcome").GetString().Should().Be("OPEN_URL");
        (await Db(db => db.Messages.IgnoreQueryFilters().AnyAsync(x => x.Subject == $"I quit {tag}"))).Should().BeFalse();
        (await Db(db => db.OutboundRecipients.IgnoreQueryFilters().AnyAsync(x => x.Rcpt == $"leave2.{tag}@shop.test"))).Should().BeFalse();
        var none = await Receive(me, $"From: a@shop.test\nTo: {me}\nSubject: plain {tag}\nMessage-ID: <x{tag}@t>\n\nx\n");
        (await api.PostAsync($"/api/v1/mail/messages/{none.Message}/unsubscribe", null)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Saving_or_merging_a_contact_several_times_at_once_keeps_its_groups()
    {
        // BUG-547: the old groups were removed for good before the new ones were added, and two saves at once got in each other's way.
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var api = await Client("thao@bluemail.test");
        var groups = new List<Guid>();
        foreach (var n in new[] { "A", "B" })
        {
            groups.Add((await Data(await api.PostAsJsonAsync("/api/v1/contacts/groups", new { name = $"{n} {tag}" }))).GetGuid());
        }

        object Body(Guid[] ids) => new
        {
            displayName = $"Dung {tag}", emails = new[] { new { value = $"dung.{tag}@doitac.test", label = (string?)null } }, phones = Array.Empty<object>(), groupIds = ids,
        };
        Task<List<Guid>> GroupsOf(Guid contact) => Db(db => db.ContactGroupMembers.IgnoreQueryFilters().Where(m => m.ContactId == contact).Select(m => m.GroupId).ToListAsync());
        var id = (await Data(await api.PostAsJsonAsync("/api/v1/contacts", Body([.. groups])))).GetGuid();
        for (var round = 0; round < 5; round++)
        {
            var saves = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => api.PutAsJsonAsync($"/api/v1/contacts/{id}", Body([.. groups])))));
            saves.Select(r => r.StatusCode).Should().AllBeEquivalentTo(HttpStatusCode.OK);
            (await GroupsOf(id)).Should().BeEquivalentTo(groups);
        }

        var first = (await Data(await api.PostAsJsonAsync("/api/v1/contacts", Body([groups[0]])))).GetGuid();
        var merges = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => api.PostAsync("/api/v1/contacts/merge-duplicates", null))));
        merges.Select(r => r.StatusCode).Should().AllBeEquivalentTo(HttpStatusCode.OK);
        (await Db(db => db.Contacts.IgnoreQueryFilters().AnyAsync(x => x.Id == first))).Should().BeFalse("it was merged into the older one");
        (await GroupsOf(id)).Should().BeEquivalentTo(groups);
        await Data(await api.PostAsJsonAsync("/api/v1/contacts/delete", new { ids = new[] { id } }));
    }

    [Fact]
    public async Task Contact_groups_are_created_renamed_filled_listed_and_deleted_only_by_their_owner()
    {
        // Outlook "New Contact Group" (docs/11): a group of my contacts; the list filters by it; another person cannot touch it.
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var api = await Client("thao@bluemail.test");
        var groupId = (await Data(await api.PostAsJsonAsync("/api/v1/contacts/groups", new { name = $"Đối tác {tag}" }))).GetGuid();
        (await api.PostAsJsonAsync("/api/v1/contacts/groups", new { name = $"  Đối tác {tag} " })).StatusCode.Should().Be(HttpStatusCode.Conflict, "names are unique per person");

        async Task<Guid> NewContact(string name, Guid[] groups) => (await Data(await api.PostAsJsonAsync("/api/v1/contacts", new
        {
            displayName = name, emails = new[] { new { value = $"{name.Replace(' ', '.')}@doitac.test".ToLowerInvariant(), label = (string?)null } },
            phones = Array.Empty<object>(), groupIds = groups,
        }))).GetGuid();
        var inGroup = await NewContact($"An {tag}", [groupId]);
        await NewContact($"Binh {tag}", []);
        var leaving = await NewContact($"Chi {tag}", [groupId]);

        var members = await Data(await api.GetAsync($"/api/v1/contacts?groupId={groupId}"));
        members.GetProperty("items").EnumerateArray().Select(c => c.GetProperty("id").GetGuid()).Should().BeEquivalentTo([inGroup, leaving]);
        (await Data(await api.PostAsJsonAsync("/api/v1/contacts/delete", new { ids = new[] { leaving } }))).GetInt32().Should().Be(1);
        (await Db(db => db.Contacts.IgnoreQueryFilters().AnyAsync(x => x.Id == leaving))).Should().BeFalse("a deleted contact is gone, not hidden (BUG-222)");
        var groups = await Data(await api.GetAsync("/api/v1/contacts/groups"));
        var mine = groups.EnumerateArray().Single(g => g.GetProperty("id").GetGuid() == groupId);
        mine.GetProperty("members").GetInt32().Should().Be(1, "a deleted contact leaves its groups");

        (await api.PutAsJsonAsync($"/api/v1/contacts/groups/{groupId}", new { name = $"Khách hàng {tag}" })).StatusCode.Should().Be(HttpStatusCode.OK);

        // Someone else sees none of it and cannot rename or delete it, nor put their contact into it.
        using var other = await Client("kenji@bluemail.test");
        (await Data(await other.GetAsync("/api/v1/contacts/groups"))).EnumerateArray().Should().NotContain(g => g.GetProperty("id").GetGuid() == groupId);
        (await other.PutAsJsonAsync($"/api/v1/contacts/groups/{groupId}", new { name = "x" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await other.DeleteAsync($"/api/v1/contacts/groups/{groupId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var theirs = (await Data(await other.PostAsJsonAsync("/api/v1/contacts", new
        {
            displayName = $"Lạ {tag}", emails = Array.Empty<object>(), phones = Array.Empty<object>(), groupIds = new[] { groupId },
        }))).GetGuid();
        (await Data(await api.GetAsync($"/api/v1/contacts?groupId={groupId}"))).GetProperty("items").EnumerateArray()
            .Select(c => c.GetProperty("id").GetGuid()).Should().NotContain(theirs);

        // Deleted: gone from the list, its name free again; the contacts stay.
        (await api.DeleteAsync($"/api/v1/contacts/groups/{groupId}")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Data(await api.GetAsync("/api/v1/contacts/groups"))).EnumerateArray().Should().NotContain(g => g.GetProperty("id").GetGuid() == groupId);
        (await api.PostAsJsonAsync("/api/v1/contacts/groups", new { name = $"Khách hàng {tag}" })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Data(await api.GetAsync($"/api/v1/contacts?q=An%20{tag}"))).GetProperty("items").EnumerateArray().Should().ContainSingle();
    }

    [Fact]
    public async Task Groups_named_in_vcard_categories_are_made_once_and_exported_again_rfc_6350()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var api = await Client("thao@bluemail.test");
        var existing = (await Data(await api.PostAsJsonAsync("/api/v1/contacts/groups", new { name = $"Gia đình {tag}" }))).GetGuid();
        var vcf = $"BEGIN:VCARD\r\nVERSION:3.0\r\nFN:Bình {tag}\r\nEMAIL:binh.{tag}@x.test\r\nCATEGORIES:myContacts,Gia đình {tag},Đối tác\\, NCC {tag}\r\nEND:VCARD\r\n"
                  + $"BEGIN:VCARD\r\nVERSION:4.0\r\nFN:Chi {tag}\r\nEMAIL:chi.{tag}@x.test\r\nCATEGORIES:Đối tác\\, NCC {tag}\r\nCATEGORIES:starred\r\nEND:VCARD\r\n";
        for (var round = 0; round < 2; round++)
        {
            // A second import of the same file adds no groups and no second membership.
            using var form = new MultipartFormDataContent { { new ByteArrayContent(Encoding.UTF8.GetBytes(vcf)), "file", "c.vcf" } };
            (await api.PostAsync("/api/v1/contacts/import", form)).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var groups = (await Data(await api.GetAsync("/api/v1/contacts/groups"))).EnumerateArray()
            .Where(g => g.GetProperty("name").GetString()!.Contains(tag, StringComparison.Ordinal))
            .ToDictionary(g => g.GetProperty("name").GetString()!, g => (Id: g.GetProperty("id").GetGuid(), Members: g.GetProperty("members").GetInt32()));
        groups.Keys.Should().BeEquivalentTo($"Gia đình {tag}", $"Đối tác, NCC {tag}");
        groups[$"Gia đình {tag}"].Should().Be((existing, 1), "the group that already existed is used");
        groups[$"Đối tác, NCC {tag}"].Members.Should().Be(2);
        var chi = (await Data(await api.GetAsync($"/api/v1/contacts?q=Chi%20{tag}"))).GetProperty("items").EnumerateArray().Single();
        chi.GetProperty("isFavorite").GetBoolean().Should().BeTrue("Google's starred label is a favourite");

        var vcard = await (await api.GetAsync($"/api/v1/contacts/export?format=vcf&groupId={groups[$"Đối tác, NCC {tag}"].Id}")).Content.ReadAsStringAsync();
        vcard.Should().Contain($"FN:Bình {tag}").And.Contain($"FN:Chi {tag}");
        ContactFormatsCheck.Categories(vcard, $"Bình {tag}").Should().BeEquivalentTo($"Gia đình {tag}", $"Đối tác, NCC {tag}");
        var csv = await (await api.GetAsync("/api/v1/contacts/export?format=csv")).Content.ReadAsStringAsync();
        BlueMail.Application.Features.Contacts.ContactCsv.Read(csv).Single(c => c.DisplayName == $"Chi {tag}").Categories.Should().Equal($"Đối tác, NCC {tag}");
    }

    private static class ContactFormatsCheck
    {
        public static IReadOnlyList<string> Categories(string vcf, string name) =>
            BlueMail.Application.Features.Contacts.VCard.Read(vcf).Single(c => c.DisplayName == name).Categories;
    }

    [Fact]
    public async Task Importing_contacts_stops_at_the_bound_for_all_of_them()
    {
        // BUG-224: MaxContacts was applied to each file, so importing again and again had no limit.
        var tag = "cap" + Guid.NewGuid().ToString("N")[..8];
        var who = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "thao@bluemail.test").Select(u => new { u.Id, u.TenantId }).SingleAsync());
        try
        {
            await Db(async db =>
            {
                var have = await db.Contacts.IgnoreQueryFilters().CountAsync(x => x.UserId == who.Id && x.DeletedAt == null);
                db.Contacts.AddRange(Enumerable.Range(0, BlueMail.Application.Features.Contacts.SaveContactHandler.MaxContacts - have).Select(i =>
                    new BlueMail.Domain.Contacts.Contact { TenantId = who.TenantId, UserId = who.Id, DisplayName = $"{tag} {i}" }));
                return await db.SaveChangesAsync();
            });

            using var api = await Client("thao@bluemail.test");
            var vcf = $"BEGIN:VCARD\r\nVERSION:3.0\r\nFN:{tag} new\r\nEMAIL:{tag}@acme.test\r\nEND:VCARD\r\n";
            using var form = new MultipartFormDataContent { { new ByteArrayContent(Encoding.UTF8.GetBytes(vcf)), "file", "c.vcf" } };
            var r = await Data(await api.PostAsync("/api/v1/contacts/import", form));
            (r.GetProperty("created").GetInt32(), r.GetProperty("skipped").GetInt32()).Should().Be((0, 1));
        }
        finally
        {
            await Db(db => db.Contacts.IgnoreQueryFilters().Where(x => x.UserId == who.Id && x.DisplayName.StartsWith(tag)).ExecuteDeleteAsync());
        }
    }

    [Fact]
    public async Task An_imported_card_that_does_not_fit_the_contact_it_shares_an_address_with_is_kept_beside_it()
    {
        // BUG-702: merged into a full contact, the new addresses were cut and the answer said "merged". A number alone was left out.
        var tag = "fit" + Guid.NewGuid().ToString("N")[..8];
        using var api = await Client("thao@bluemail.test");
        async Task<JsonElement> Import(string vcf)
        {
            using var form = new MultipartFormDataContent { { new ByteArrayContent(Encoding.UTF8.GetBytes(vcf)), "file", "c.vcf" } };
            return await Data(await api.PostAsync("/api/v1/contacts/import", form));
        }

        string Card(string name, IEnumerable<string> emails) => $"BEGIN:VCARD\r\nVERSION:3.0\r\nFN:{name}\r\n" + string.Concat(emails.Select(e => $"EMAIL:{e}\r\n")) + "END:VCARD\r\n";
        try
        {
            await Import(Card(tag + " A", Enumerable.Range(0, 20).Select(i => $"{tag}{i}@acme.test")));
            var second = Card(tag + " B", [$"{tag}0@acme.test", $"{tag}new@acme.test"]) + $"BEGIN:VCARD\r\nVERSION:3.0\r\nFN:\r\nTEL:{tag}77\r\nEND:VCARD\r\n";
            var r = await Import(second);
            (r.GetProperty("created").GetInt32(), r.GetProperty("merged").GetInt32(), r.GetProperty("skipped").GetInt32()).Should().Be((2, 0, 0));
            var rows = await Db(db => db.Contacts.IgnoreQueryFilters().Where(x => x.DisplayName.StartsWith(tag)).ToListAsync());
            rows.Select(x => x.DisplayName).Should().BeEquivalentTo([tag + " A", tag + " B", tag + "77"]);
            rows.Single(x => x.DisplayName == tag + " B").EmailKeys.Should().Contain($"{tag}new@acme.test");

            r = await Import(Card(tag + " B", [$"{tag}0@acme.test", $"{tag}new@acme.test"]));
            (r.GetProperty("created").GetInt32(), r.GetProperty("merged").GetInt32()).Should().Be((0, 1), "the same file again finds the one made the first time");
        }
        finally
        {
            await Db(db => db.Contacts.IgnoreQueryFilters().Where(x => x.DisplayName.StartsWith(tag)).ExecuteDeleteAsync());
        }
    }

    [Fact]
    public async Task A_large_contacts_import_waits_for_the_memory_budget()
    {
        // BUG-303: an import holds about ten times its file in memory (the text, unfolded lines, decoded photos); a few large ones at
        // once ran the API out of memory. They now take a share of the budget for large messages first.
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var api = await Client("thao@bluemail.test");
        var vcf = $"BEGIN:VCARD\r\nVERSION:3.0\r\nFN:{tag} big\r\nEMAIL:{tag}@acme.test\r\nNOTE:{new string('n', 300_000)}\r\nEND:VCARD\r\n";
        var held = await BlueMail.Application.Scanning.MessageMemory.ReserveAsync(long.MaxValue, default);
        Task<HttpResponseMessage> answer;
        using var form = new MultipartFormDataContent { { new ByteArrayContent(Encoding.UTF8.GetBytes(vcf)), "file", "c.vcf" } };
        try
        {
            answer = api.PostAsync("/api/v1/contacts/import", form);
            await Task.Delay(1500);
            answer.IsCompleted.Should().BeFalse("the import waits while the budget is held");
        }
        finally
        {
            held.Dispose();
        }

        try
        {
            (await answer).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            var who = await Db(db => db.Users.IgnoreQueryFilters().FirstAsync(u => u.PrimaryEmail == "thao@bluemail.test"));
            await Db(db => db.Contacts.IgnoreQueryFilters().Where(x => x.UserId == who.Id && x.DisplayName.StartsWith(tag)).ExecuteDeleteAsync());
        }
    }

    [Fact]
    public async Task Merging_loses_no_star_no_typed_name_and_no_address()
    {
        // BUG-584: the star of the merged copy was lost, a name the person typed gave way to the one saved by itself from a sent message,
        // and addresses past the twentieth disappeared with the copy.
        var tag = Guid.NewGuid().ToString("N")[..8];
        var tenant = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "thao@bluemail.test").Select(u => u.TenantId).SingleAsync());
        var email = $"keeper-{tag}@bluemail.test";
        var userId = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(userId.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            async Task Add(string name, bool auto, bool star, params string[] emails)
            {
                var c = new BlueMail.Domain.Contacts.Contact { Id = Guid.NewGuid(), TenantId = tenant, UserId = userId, IsAutoSaved = auto, IsFavorite = star };
                Application.Features.Contacts.ContactMapping.Apply(c, new Application.Features.Contacts.ContactCard
                {
                    DisplayName = name, Emails = emails.Select(e => new Application.Features.Contacts.LabeledValue(e, null)).ToList(),
                });
                db.Contacts.Add(c);
                await db.SaveChangesAsync();
            }

            await Add("NGUYEN AN (PKD)", true, false, "an@x.test");
            await Add("Chị An", false, false, "an@x.test");
            await Add("An", false, true, "an@x.test");
            await Add("Many 1", false, false, [.. Enumerable.Range(0, 15).Select(i => $"m{i}@x.test")]);
            await Add("Many 2", false, false, [.. Enumerable.Range(14, 15).Select(i => $"m{i}@x.test")]);
        }

        (await Data(await api.PostAsync("/api/v1/contacts/merge-duplicates", null))).GetInt32().Should().Be(2, "the two with 29 addresses do not fit in one contact");
        var rows = await Db(db => db.Contacts.IgnoreQueryFilters().AsNoTracking().Where(c => c.UserId == userId).ToListAsync());
        var an = rows.Should().ContainSingle(c => c.EmailKeys.Contains("an@x.test")).Which;
        an.DisplayName.Should().Be("Chị An");
        an.IsFavorite.Should().BeTrue();
        an.IsAutoSaved.Should().BeFalse();
        rows.SelectMany(c => c.EmailKeys).Where(k => k.StartsWith('m')).Distinct().Should().HaveCount(29);

        // BUG-585: "Name <address>" counted as an address, and a message to one that is not kept added an empty contact each time.
        var saved = await Data(await api.PostAsJsonAsync("/api/v1/contacts", new { displayName = "Bob", emails = new[] { new { value = "Bob B <bob@x.test>" } }, phones = Array.Empty<object>() }));
        (await Db(db => db.Contacts.IgnoreQueryFilters().Where(c => c.Id == saved.GetGuid()).Select(c => c.EmailKeys).SingleAsync())).Should().Equal("bob@x.test");
        for (var i = 0; i < 2; i++)
        {
            await using var scope = stack.ApiScope();
            await scope.ServiceProvider.GetRequiredService<Application.Features.Contacts.ContactRecorder>()
                .RecordSentAsync(tenant, userId, [new BlueMail.Mime.MailboxAddress("Odd", "odd")], default);
        }

        (await Db(db => db.Contacts.IgnoreQueryFilters().CountAsync(c => c.UserId == userId && c.DisplayName == "Odd"))).Should().Be(0);
    }

    [Fact]
    public async Task Merging_duplicates_leaves_none_that_share_an_address_and_keeps_their_groups()
    {
        // C{b, a} went into B; B then had the address of A and stayed beside it until somebody merged again.
        var tag = Guid.NewGuid().ToString("N")[..8];
        Guid tenant;
        await using (var first = stack.ApiScope()) { tenant = await first.ServiceProvider.GetRequiredService<BlueMailDbContext>().Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "thao@bluemail.test").Select(u => u.TenantId).SingleAsync(); }
        var email = $"chain-{tag}@bluemail.test";
        var userId = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(userId.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        foreach (var (name, emails) in new[] { ("A", new[] { "a@x.test" }), ("B", ["b@x.test"]), ("C", ["b@x.test", "a@x.test"]) })
        {
            var c = new BlueMail.Domain.Contacts.Contact { Id = Guid.NewGuid(), TenantId = tenant, UserId = userId };
            Application.Features.Contacts.ContactMapping.Apply(c, new Application.Features.Contacts.ContactCard
            {
                DisplayName = name, Emails = emails.Select(e => new Application.Features.Contacts.LabeledValue(e, null)).ToList(),
            });
            db.Contacts.Add(c);
            var group = Guid.NewGuid();
            db.ContactGroups.Add(new BlueMail.Domain.Contacts.ContactGroup { Id = group, TenantId = tenant, UserId = userId, Name = "G" + name + tag });
            await db.SaveChangesAsync(); // one after the other: A is the oldest
            db.ContactGroupMembers.Add(new BlueMail.Domain.Contacts.ContactGroupMember { TenantId = tenant, GroupId = group, ContactId = c.Id });
            await db.SaveChangesAsync();
        }

        (await Data(await api.PostAsync("/api/v1/contacts/merge-duplicates", null))).GetInt32().Should().Be(2);
        var left = await db.Contacts.IgnoreQueryFilters().AsNoTracking().Where(c => c.UserId == userId).ToListAsync();
        left.Should().ContainSingle().Which.EmailKeys.Should().BeEquivalentTo("a@x.test", "b@x.test");
        left[0].DisplayName.Should().Be("A");
        (await db.ContactGroupMembers.IgnoreQueryFilters().CountAsync(m => m.ContactId == left[0].Id)).Should().Be(3);
        (await Data(await api.PostAsync("/api/v1/contacts/merge-duplicates", null))).GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task Duplicates_are_merged_in_batches_across_a_large_address_book()
    {
        // BUG-397: merging loaded every contact of the person (up to 50 000) as tracked entities at once; now only sets sharing an
        // address are loaded, a batch at a time. Pairs across several batches, a set of three, and singles that stay.
        var tag = Guid.NewGuid().ToString("N")[..8];
        Guid tenant;
        await using (var first = stack.ApiScope()) { tenant = await first.ServiceProvider.GetRequiredService<BlueMailDbContext>().Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "thao@bluemail.test").Select(u => u.TenantId).SingleAsync(); }
        var email = $"merger-{tag}@bluemail.test";
        var userId = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(userId.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        var pairs = Application.Features.Contacts.MergeDuplicatesHandler.BatchSize + 300;
        Guid group;
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            BlueMail.Domain.Contacts.Contact New(string name, params string[] emails)
            {
                var c = new BlueMail.Domain.Contacts.Contact { Id = Guid.NewGuid(), TenantId = tenant, UserId = userId };
                Application.Features.Contacts.ContactMapping.Apply(c, new Application.Features.Contacts.ContactCard
                {
                    DisplayName = name, Emails = emails.Select(e => new Application.Features.Contacts.LabeledValue(e, null)).ToList(),
                });
                return c;
            }

            var copies = new List<BlueMail.Domain.Contacts.Contact>();
            for (var i = 0; i < pairs; i++)
            {
                db.Contacts.Add(New($"P{i}", $"p{i}@x.test"));
                copies.Add(New($"P{i} copy", $"P{i}@x.test"));
            }

            db.Contacts.AddRange(New("T1", "t1@x.test"), New("T2", "t2@x.test"));
            db.Contacts.AddRange(Enumerable.Range(0, 10).Select(i => New($"S{i}", $"s{i}@x.test")));
            await db.SaveChangesAsync();
            db.Contacts.AddRange(copies.Append(New("T3", "t1@x.test", "t2@x.test"))); // saved later: T1 is the older one it merges into
            group = Guid.NewGuid();
            db.ContactGroups.Add(new BlueMail.Domain.Contacts.ContactGroup { Id = group, TenantId = tenant, UserId = userId, Name = "G" + tag });
            await db.SaveChangesAsync();
            db.ContactGroupMembers.Add(new BlueMail.Domain.Contacts.ContactGroupMember { TenantId = tenant, GroupId = group, ContactId = copies[^1].Id });
            await db.SaveChangesAsync();
        }

        (await Data(await api.PostAsync("/api/v1/contacts/merge-duplicates", null))).GetInt32().Should().Be(pairs + 2, "each copy, T3 into T1, and T2, whose address T1 has then");
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            (await db.Contacts.IgnoreQueryFilters().CountAsync(c => c.UserId == userId)).Should().Be(pairs + 1 + 10);
            var member = await db.ContactGroupMembers.IgnoreQueryFilters().Where(m => m.GroupId == group).Select(m => m.ContactId).SingleAsync();
            (await db.Contacts.IgnoreQueryFilters().Where(c => c.Id == member).Select(c => c.DisplayName).SingleAsync()).Should().Be($"P{pairs - 1}");
        }
    }

    /// <summary>
    /// PostgreSQL text cannot hold U+0000. JSON bodies lose it at the door; a file and the headers of an upload do not pass there, and
    /// one in them was a 500 (BUG-486).
    /// </summary>
    [Fact]
    public async Task A_nul_in_a_file_or_an_upload_header_is_no_server_error()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var api = await Client("thao@bluemail.test");
        var vcf = $"BEGIN:VCARD\r\nVERSION:2.1\r\nFN;ENCODING=QUOTED-PRINTABLE:Nul=00 {tag}\r\nEMAIL:nul.{tag}@acme.test\r\nNOTE:a\u0000b\r\nEND:VCARD\r\n";
        using (var form = new MultipartFormDataContent { { new ByteArrayContent(Encoding.UTF8.GetBytes(vcf)), "file", "c.vcf" } })
        {
            (await Data(await api.PostAsync("/api/v1/contacts/import", form))).GetProperty("created").GetInt32().Should().Be(1);
        }

        (await Data(await api.GetAsync($"/api/v1/contacts?q={tag}"))).GetProperty("items").EnumerateArray().Single()
            .GetProperty("displayName").GetString().Should().Be($"Nul {tag}");

        foreach (var type in new[] { "text/pl\u0000ain", "text/plain\r\nX-Added: 1", "văn bản" })
        {
            using var upload = new HttpRequestMessage(HttpMethod.Post, "/api/v1/uploads");
            upload.Headers.Add("Tus-Resumable", "1.0.0");
            upload.Headers.Add("Upload-Length", "10");
            upload.Headers.Add("Upload-Metadata", "filename " + Convert.ToBase64String("a\u0000.txt"u8.ToArray()) + ",filetype " + Convert.ToBase64String(Encoding.UTF8.GetBytes(type)));
            (await Data(await api.SendAsync(upload))).GetProperty("contentType").GetString().Should().Be("application/octet-stream");
        }
    }

    [Fact]
    public async Task Contacts_import_export_merge_directory_and_autosave()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var api = await Client("thao@bluemail.test");
        var vcf = $"BEGIN:VCARD\r\nVERSION:3.0\r\nFN:Nguyễn An {tag}\r\nEMAIL;TYPE=work:an.{tag}@acme.test\r\nTEL;TYPE=cell:0912 345 678\r\nEND:VCARD\r\n" +
                  $"BEGIN:VCARD\r\nVERSION:3.0\r\nFN:An Nguyễn {tag}\r\nEMAIL:AN.{tag}@acme.test\r\nEMAIL:an.{tag}@gmail.test\r\nORG:ACME\r\nEND:VCARD\r\n";
        using (var form = new MultipartFormDataContent { { new ByteArrayContent(Encoding.UTF8.GetBytes(vcf)), "file", "c.vcf" } })
        {
            var r = await Data(await api.PostAsync("/api/v1/contacts/import", form));
            (r.GetProperty("created").GetInt32(), r.GetProperty("merged").GetInt32()).Should().Be((1, 1), "the second card shares an address");
        }

        var list = await Data(await api.GetAsync($"/api/v1/contacts?q={tag}"));
        var c = list.GetProperty("items").EnumerateArray().Single();
        c.GetProperty("emails").GetArrayLength().Should().Be(2);
        c.GetProperty("org").GetString().Should().Be("ACME");

        // Duplicates created by hand are merged on request.
        await Data(await api.PostAsJsonAsync("/api/v1/contacts", new { displayName = "Dup", emails = new[] { new { value = $"an.{tag}@gmail.test" } }, phones = Array.Empty<object>() }));
        (await Data(await api.PostAsync("/api/v1/contacts/merge-duplicates", null))).GetInt32().Should().BeGreaterThan(0);
        (await Data(await api.GetAsync($"/api/v1/contacts?q={tag}"))).GetProperty("total").GetInt32().Should().Be(1);

        var vcard = await (await api.GetAsync("/api/v1/contacts/export?format=vcf")).Content.ReadAsStringAsync();
        vcard.Should().Contain($"FN:Nguyễn An {tag}");
        var csv = await (await api.GetAsync("/api/v1/contacts/export?format=csv")).Content.ReadAsStringAsync();
        csv.Should().Contain($"an.{tag}@acme.test");

        // Photo: only real images.
        using (var bad = new MultipartFormDataContent { { new ByteArrayContent("<svg/>"u8.ToArray()), "file", "x.png" } })
        {
            (await api.PutAsync($"/api/v1/contacts/{c.GetProperty("id").GetGuid()}/photo", bad)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        // Organisation directory: administrators can hide someone.
        var dir = await Data(await api.GetAsync("/api/v1/contacts/directory?q=quang"));
        dir.EnumerateArray().Should().Contain(e => e.GetProperty("email").GetString() == "quang@bluemail.test");
        using var admin = await Client("lan@bluemail.test");
        var quang = dir.EnumerateArray().First(e => e.GetProperty("email").GetString() == "quang@bluemail.test").GetProperty("id").GetGuid();
        (await admin.PutAsJsonAsync($"/api/v1/admin/directory/{quang}", new { hidden = true })).EnsureSuccessStatusCode();
        (await Data(await api.GetAsync("/api/v1/contacts/directory?q=quang"))).EnumerateArray().Should().BeEmpty();
        (await admin.PutAsJsonAsync($"/api/v1/admin/directory/{quang}", new { hidden = false })).EnsureSuccessStatusCode();

        // Suggestions while composing include contacts.
        var sug = await Data(await api.GetAsync($"/api/v1/mail/compose/suggest?q=an.{tag}"));
        sug.EnumerateArray().Should().Contain(s => s.GetProperty("kind").GetString() == "contact");
    }

    [Fact]
    public async Task Administrators_changes_of_inbox_tabs_and_the_directory_are_in_the_audit_log()
    {
        // BUG-563: these three were the only administrator writes that left no trace.
        using var admin = await Client("lan@bluemail.test");
        var since = DateTimeOffset.UtcNow.AddSeconds(-5);
        var domain = Guid.NewGuid().ToString("N")[..10] + ".test";
        var rule = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/category-rules", new { fromDomain = domain, category = "UPDATES" }))).GetInt32();
        (await admin.DeleteAsync($"/api/v1/admin/category-rules/{rule}")).EnsureSuccessStatusCode();
        var (_, _, somchai) = await MailboxOf("somchai@bluemail.test");
        (await admin.PutAsJsonAsync($"/api/v1/admin/directory/{somchai}", new { hidden = true })).EnsureSuccessStatusCode();
        (await admin.PutAsJsonAsync($"/api/v1/admin/directory/{somchai}", new { hidden = false })).EnsureSuccessStatusCode();

        await using var scope = stack.ApiScope();
        var rows = await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().AuditLogs.IgnoreQueryFilters().AsNoTracking()
            .Where(a => a.OccurredAt >= since && (a.EntityId == rule.ToString() || a.EntityId == somchai.ToString())).OrderBy(a => a.OccurredAt).ToListAsync();
        rows.Where(a => a.EntityId == rule.ToString()).Select(a => a.Action).Should().Equal("category_rule.add", "category_rule.delete");
        rows.Where(a => a.EntityId == rule.ToString()).Should().OnlyContain(a => (a.NewValue + a.OldValue)!.Contains(domain), "what was added, and what was deleted");
        rows.Where(a => a.EntityId == somchai.ToString()).Select(a => a.Action).Should().Equal("directory.visibility", "directory.visibility");
    }

    [Fact]
    public async Task Compose_suggests_correspondents_the_mailbox_answered_not_any_stranger()
    {
        // BUG-342: every From the mailbox ever got was a suggestion: a phishing mail named like a colleague sat next to the real one.
        var (tenant, _, _) = await MailboxOf("hoa@bluemail.test");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var email = $"suggest-{tag}@bluemail.test";
        var user = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(user.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        (await api.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        var fake = await Receive(email, $"From: \"Hoa {tag}\" <hoa.{tag}@lookalike.test>\nTo: {email}\nSubject: invoice {tag}\nMessage-ID: <p{tag}@t>\n\nx\n");
        var real = await Receive(email, $"From: \"Partner {tag}\" <partner.{tag}@shop.test>\nTo: {email}\nSubject: hello {tag}\nMessage-ID: <h{tag}@t>\n\nx\n");
        await Db(db => db.Messages.IgnoreQueryFilters().Where(m => m.Id == real.Message).ExecuteUpdateAsync(m => m.SetProperty(x => x.Answered, true)));

        async Task<List<string?>> Suggested(string q) => (await Data(await api.GetAsync($"/api/v1/mail/compose/suggest?q={q}"))).EnumerateArray()
            .Where(x => x.GetProperty("kind").GetString() == "recent").Select(x => x.GetProperty("address").GetString()).ToList();
        (await Suggested($"hoa.{tag}")).Should().BeEmpty("a stranger the person never wrote to is not suggested");
        (await Suggested($"partner.{tag}")).Should().Equal($"partner.{tag}@shop.test");
        fake.Message.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Contacts_saved_by_excel_or_outlook_on_a_vietnamese_windows_are_imported()
    {
        // BUG-754: columns parted by ";" gave "no contacts in the file"; the letters of windows-1258 were saved as U+FFFD.
        var (tenant, _, _) = await MailboxOf("hoa@bluemail.test");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var email = $"ansi-{tag}@bluemail.test";
        var user = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(user.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        api.DefaultRequestHeaders.AcceptLanguage.ParseAdd("vi");
        (await api.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == user).ExecuteUpdateAsync(u => u.SetProperty(x => x.Locale, "vi")));
        var file = BlueMail.Mime.Charsets.GetEncoding("windows-1258")!.GetBytes($"Name;E-mail Address\r\nĐă\u0323ng Lan {tag};lan.{tag}@partner.test\r\n");
        using var form = new MultipartFormDataContent { { new ByteArrayContent(file), "file", "danh-ba.csv" } };
        (await Data(await api.PostAsync("/api/v1/contacts/import", form))).GetProperty("created").GetInt32().Should().Be(1);
        (await Data(await api.GetAsync($"/api/v1/contacts?q={tag}"))).GetProperty("items").EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("displayName").GetString().Should().Be($"Đặng Lan {tag}");
    }

    [Fact]
    public async Task Names_are_found_without_their_accents_everywhere()
    {
        // BUG-751: "ke toan" did not find the group "Kế toán", and the suggestions dropped a contact the database had found.
        var (tenant, _, _) = await MailboxOf("hoa@bluemail.test");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var email = $"accent-{tag}@bluemail.test";
        var user = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(user.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        (await api.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        await Db(async db =>
        {
            await db.Users.IgnoreQueryFilters().Where(u => u.Id == user).ExecuteUpdateAsync(u => u.SetProperty(x => x.DisplayName, $"Đặng {tag} Hiếu"));
            db.Groups.Add(new BlueMail.Domain.Identity.Group { Id = Guid.NewGuid(), TenantId = tenant, Name = $"Kế toán {tag}", Email = $"g1-{tag}@bluemail.test" });
            db.SharedMailboxes.Add(new BlueMail.Domain.Identity.SharedMailbox { Id = Guid.NewGuid(), TenantId = tenant, Name = $"Hỗ trợ {tag}", Email = $"s1-{tag}@bluemail.test" });
            return await db.SaveChangesAsync();
        });
        await Data(await api.PostAsJsonAsync("/api/v1/contacts", new { displayName = $"Nguyễn {tag}", emails = new[] { new { value = $"c1-{tag}@partner.test", label = (string?)null } }, phones = Array.Empty<object>() }));
        var mail = await Receive(email, $"From: \"=?utf-8?B?{Convert.ToBase64String(Encoding.UTF8.GetBytes($"Trần {tag}"))}?=\" <p1-{tag}@shop.test>\nTo: {email}\nSubject: x {tag}\nMessage-ID: <a{tag}@t>\n\nx\n");
        await Db(db => db.Messages.IgnoreQueryFilters().Where(m => m.Id == mail.Message).ExecuteUpdateAsync(m => m.SetProperty(x => x.Answered, true).SetProperty(x => x.FromName, $"Trần {tag}")));

        async Task<List<string?>> Suggested(string q) => (await Data(await api.GetAsync("/api/v1/mail/compose/suggest?q=" + Uri.EscapeDataString(q))))
            .EnumerateArray().Select(x => x.GetProperty("address").GetString()).ToList();
        (await Suggested($"nguyen {tag}")).Should().Contain($"c1-{tag}@partner.test");
        (await Suggested($"ke toan {tag}")).Should().Contain($"g1-{tag}@bluemail.test");
        (await Suggested($"ho tro {tag}")).Should().Contain($"s1-{tag}@bluemail.test");
        (await Suggested($"tran {tag}")).Should().Contain($"p1-{tag}@shop.test");
        async Task<int> Listed(string q) => (await Data(await api.GetAsync("/api/v1/contacts/directory?q=" + Uri.EscapeDataString(q)))).GetArrayLength();
        (await Listed($"ke toan {tag}")).Should().Be(1);
        (await Listed($"ho tro {tag}")).Should().Be(1);

        using var admin = await Client("lan@bluemail.test");
        var found = await admin.GetAsync("/api/v1/admin/users?search=" + Uri.EscapeDataString($"dang {tag} hieu"));
        (await found.Content.ReadAsStringAsync()).Should().Contain(email, "the administrators' list of people");
    }

    [Fact]
    public async Task Names_are_listed_in_the_order_people_read_them()
    {
        // BUG-752: in the order of the bytes, Á and Đ came after Z and small letters after capitals.
        var (tenant, _, _) = await MailboxOf("hoa@bluemail.test");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var email = $"order-{tag}@bluemail.test";
        var user = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(user.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        (await api.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        string[] read = ["An", "Ánh", "bảo", "Dũng", "Đặng", "Yến", "Zoe"];
        await Db(async db =>
        {
            db.Groups.AddRange(read.Reverse().Select((n, i) => new BlueMail.Domain.Identity.Group { Id = Guid.NewGuid(), TenantId = tenant, Name = $"{n} {tag}", Email = $"o{i}-{tag}@bluemail.test" }));
            return await db.SaveChangesAsync();
        });
        foreach (var n in read.Reverse())
        {
            await Data(await api.PostAsJsonAsync("/api/v1/contacts", new { displayName = $"{n} {tag}", emails = Array.Empty<object>(), phones = Array.Empty<object>() }));
            await Data(await api.PostAsJsonAsync("/api/v1/mail/labels", new { name = $"{n} {tag}" }));
        }

        var expected = read.Select(n => $"{n} {tag}").ToArray();
        (await Data(await api.GetAsync($"/api/v1/contacts/directory?q={tag}"))).EnumerateArray().Where(x => x.GetProperty("kind").GetString() == "GROUP")
            .Select(x => x.GetProperty("name").GetString()).Should().Equal(expected);
        (await Data(await api.GetAsync($"/api/v1/contacts?q={tag}"))).GetProperty("items").EnumerateArray().Select(x => x.GetProperty("displayName").GetString()).Should().Equal(expected);
        (await Data(await api.GetAsync("/api/v1/mail/labels"))).GetProperty("labels").EnumerateArray().Select(x => x.GetProperty("name").GetString())
            .Where(x => x!.EndsWith(tag, StringComparison.Ordinal)).Should().Equal(expected);
    }

    [Fact]
    public async Task Contact_groups_are_bounded_however_they_are_made()
    {
        // BUG-237: groups had no limit by hand, and a file's CATEGORIES made one per name, any number of times.
        var (tenant, _, _) = await MailboxOf("hoa@bluemail.test");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var email = $"groups-{tag}@bluemail.test";
        var user = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(user.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        const int max = BlueMail.Application.Features.Contacts.SaveContactGroupHandler.MaxGroups;
        await Db(async db =>
        {
            db.ContactGroups.AddRange(Enumerable.Range(0, max - 1).Select(i => new BlueMail.Domain.Contacts.ContactGroup { TenantId = tenant, UserId = user, Name = $"g{i}" }));
            return await db.SaveChangesAsync();
        });

        await Data(await api.PostAsJsonAsync("/api/v1/contacts/groups", new { name = "the last one" }));
        var over = await api.PostAsJsonAsync("/api/v1/contacts/groups", new { name = "one too many" });
        over.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await over.Content.ReadAsStringAsync()).Should().Contain("too_many_groups");

        var vcf = $"BEGIN:VCARD\r\nVERSION:3.0\r\nFN:Ba {tag}\r\nEMAIL:ba.{tag}@partner.test\r\nCATEGORIES:the last one,new from a file\r\nEND:VCARD\r\n";
        using var form = new MultipartFormDataContent { { new ByteArrayContent(Encoding.UTF8.GetBytes(vcf)), "file", "contacts.vcf" } };
        (await Data(await api.PostAsync("/api/v1/contacts/import", form))).GetProperty("created").GetInt32().Should().Be(1, "the contact still comes");
        (await Db(db => db.ContactGroups.IgnoreQueryFilters().CountAsync(g => g.UserId == user))).Should().Be(max);
        (await Db(db => (from m in db.ContactGroupMembers.IgnoreQueryFilters() join g in db.ContactGroups.IgnoreQueryFilters() on m.GroupId equals g.Id
                         where g.UserId == user select g.Name).ToListAsync())).Should().Equal("the last one");
    }

    [Fact]
    public async Task People_I_write_to_become_other_contacts_counted_once_per_send()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var api = await Client("hoa@bluemail.test");
        var target = $"partner.{tag}@partner.test";
        for (var i = 0; i < 2; i++)
        {
            var draft = await Data(await api.PostAsJsonAsync("/api/v1/mail/drafts", new { state = new { to = new[] { new { name = "Đối tác", address = target } }, subject = "s " + tag, html = "<p>x</p>" } }));
            var send = await Data(await api.PostAsJsonAsync($"/api/v1/mail/drafts/{draft.GetProperty("id").GetGuid()}/send", new { undoSeconds = 5 }));
            var outgoing = send.GetProperty("outgoingId").GetGuid();
            await Db(db => db.Outgoing.IgnoreQueryFilters().Where(o => o.Id == outgoing).ExecuteUpdateAsync(o => o.SetProperty(x => x.SendAt, DateTimeOffset.UtcNow.AddSeconds(-1))));
            await stack.Api.Services.GetRequiredService<BlueMail.Application.Features.Sending.OutgoingDispatcher>().RunOnceAsync(default);
        }

        var other = await Data(await api.GetAsync($"/api/v1/contacts?other=true&q={tag}"));
        var c = other.GetProperty("items").EnumerateArray().Single();
        c.GetProperty("displayName").GetString().Should().Be("Đối tác");
        c.GetProperty("isAutoSaved").GetBoolean().Should().BeTrue();
        (await Db(db => db.Contacts.IgnoreQueryFilters().SingleAsync(x => x.Id == c.GetProperty("id").GetGuid()))).ContactCount.Should().Be(2);
    }

    [Fact]
    public async Task Settings_round_trip_and_always_show_images()
    {
        using var api = await Client("ngoc@bluemail.test");
        var saved = await Data(await api.PutAsJsonAsync("/api/v1/me/settings", new { pageSize = 100, undoSendSeconds = 7, externalImages = "ALWAYS", keyboardShortcuts = true, inboxCategories = new[] { "SOCIAL" } }));
        saved.GetProperty("pageSize").GetInt32().Should().Be(100);
        saved.GetProperty("undoSendSeconds").GetInt32().Should().Be(10, "invalid values fall back to the default");
        saved.GetProperty("inboxCategories").EnumerateArray().Select(x => x.GetString()).Should().Equal("PRIMARY", "SOCIAL");

        var tag = Guid.NewGuid().ToString("N")[..8];
        var m = await Receive("ngoc@bluemail.test", $"From: x@shop.test\nTo: ngoc@bluemail.test\nSubject: img {tag}\nMessage-ID: <i{tag}@t>\nContent-Type: text/html\n\n<p>Hi</p><img src=\"https://cdn.shop.test/a.png\">\n");
        var body = await Data(await api.GetAsync($"/api/v1/mail/messages/{m.Message}/body"));
        body.GetProperty("remoteImagesShown").GetBoolean().Should().BeTrue();
        await api.PutAsJsonAsync("/api/v1/me/settings", new { externalImages = "ASK" });

        (await api.PutAsJsonAsync("/api/v1/me/profile", new { locale = "xx", timeZone = "Asia/Ho_Chi_Minh" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await api.PutAsJsonAsync("/api/v1/me/profile", new { locale = "vi", timeZone = "Asia/Ho_Chi_Minh", hourCycle = "h23", weekStart = 1 }))
            .EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task A_mailbox_that_fails_does_not_keep_everybody_s_trash()
    {
        // BUG-525: one mailbox that could not be written stopped the deletion after 30 days for all, and the clean-up steps after it.
        var tag = Guid.NewGuid().ToString("N")[..8];
        var messages = new List<Guid>();
        foreach (var who in new[] { "mei@bluemail.test", "ngoc@bluemail.test" })
        {
            using var api = await Client(who);
            var m = await Receive(who, $"From: x@shop.test\nTo: {who}\nSubject: purge {tag}\nMessage-ID: <p{tag}.{who}>\n\nx\n");
            (await api.PostAsJsonAsync("/api/v1/mail/actions", new { action = "trash", messageIds = new[] { m.Message } })).EnsureSuccessStatusCode();
            messages.Add(m.Message);
        }

        await Db(db => db.Set<LabelChange>().IgnoreQueryFilters()
            .Where(c => db.MessageLabels.IgnoreQueryFilters().Any(ml => messages.Contains(ml.MessageId) && ml.LabelId == c.LabelId && ml.ImapUid == c.ImapUid))
            .ExecuteUpdateAsync(c => c.SetProperty(x => x.OccurredAt, DateTimeOffset.UtcNow.AddDays(-31))));
        async Task<bool> Gone(Guid id) => (await Db(db => db.Messages.IgnoreQueryFilters().SingleAsync(m => m.Id == id))).ExpungedAt is not null;
        var jobs = stack.Api.Services.GetRequiredService<BlueMail.Application.Jobs.PeriodicJobs>();
        await using (await stack.RefuseWritesAsync((await MailboxOf("mei@bluemail.test")).Mailbox))
        {
            await jobs.PurgeTrashAndSpamAsync(default);
            (await Gone(messages[0]), await Gone(messages[1])).Should().Be((false, true));
        }

        await jobs.PurgeTrashAndSpamAsync(default);
        (await Gone(messages[0])).Should().BeTrue("tried again at the next run");
    }

    [Fact]
    public async Task A_person_who_puts_20000_messages_in_the_trash_does_not_stop_the_clean_up_for_everybody()
    {
        // For each message the whole change log of the folder was read: past the database's 30 seconds, at every run, for every mailbox.
        var tag = Guid.NewGuid().ToString("N")[..8];
        var m = await Receive("ngoc@bluemail.test", $"From: x@shop.test\nTo: ngoc@bluemail.test\nSubject: many {tag}\nMessage-ID: <m{tag}@t>\n\nx\n");
        var (tenant, mailbox, _) = await MailboxOf("ngoc@bluemail.test");
        try
        {
            await stack.SqlAsync($"""
                CREATE TABLE mail.many_{tag} AS SELECT gen_random_uuid() AS id, g AS n,
                    (SELECT id FROM mail.labels WHERE mailbox_id = '{mailbox}' AND system_key = 'TRASH') AS label FROM generate_series(1, 20000) g;
                INSERT INTO mail.messages (tenant_id, id, mailbox_id, blob_sha256, thread_id, rfc_message_id, received_at, size, modseq)
                    SELECT m.tenant_id, x.id, m.mailbox_id, m.blob_sha256, m.thread_id, 'many-' || x.id, now(), 10, 1
                    FROM mail.messages m, mail.many_{tag} x WHERE m.tenant_id = '{tenant}' AND m.id = '{m.Message}';
                INSERT INTO mail.message_labels (tenant_id, message_id, label_id, imap_uid, modseq) SELECT '{tenant}', id, label, 1000000 + n, 1 FROM mail.many_{tag};
                INSERT INTO mail.label_changes (tenant_id, label_id, imap_uid, modseq, change, occurred_at)
                    SELECT '{tenant}', label, 1000000 + n, 1, 'ADDED', now() FROM mail.many_{tag};
                INSERT INTO mail.label_changes (tenant_id, label_id, imap_uid, modseq, change, occurred_at)
                    SELECT '{tenant}', label, 2000000 + n, 1, 'REMOVED', now() FROM mail.many_{tag}; -- as many were there before and were taken out again
                ANALYZE mail.messages; ANALYZE mail.message_labels; ANALYZE mail.label_changes;
                """);
            await stack.Api.Services.GetRequiredService<BlueMail.Application.Jobs.PeriodicJobs>().PurgeTrashAndSpamAsync(default);
        }
        finally
        {
            await stack.SqlAsync($"""
                DELETE FROM mail.label_changes WHERE label_id = (SELECT label FROM mail.many_{tag} LIMIT 1) AND imap_uid > 1000000;
                DELETE FROM mail.message_labels WHERE label_id = (SELECT label FROM mail.many_{tag} LIMIT 1) AND imap_uid > 1000000;
                DELETE FROM mail.messages WHERE tenant_id = '{tenant}' AND mailbox_id = '{mailbox}' AND rfc_message_id LIKE 'many-%';
                DROP TABLE mail.many_{tag};
                """);
        }
    }

    [Fact]
    public async Task Trash_and_spam_are_emptied_after_30_days_except_legal_hold()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var api = await Client("mei@bluemail.test");
        var old = await Receive("mei@bluemail.test", $"From: x@shop.test\nTo: mei@bluemail.test\nSubject: old {tag}\nMessage-ID: <o{tag}@t>\n\nx\n");
        var held = await Receive("mei@bluemail.test", $"From: x@shop.test\nTo: mei@bluemail.test\nSubject: held {tag}\nMessage-ID: <h{tag}@t>\n\nx\n");
        var fresh = await Receive("mei@bluemail.test", $"From: x@shop.test\nTo: mei@bluemail.test\nSubject: fresh {tag}\nMessage-ID: <f{tag}@t>\n\nx\n");
        (await api.PostAsJsonAsync("/api/v1/mail/actions", new { action = "trash", messageIds = new[] { old.Message, held.Message, fresh.Message } })).EnsureSuccessStatusCode();
        await Db(async db =>
        {
            var trash = await db.Labels.IgnoreQueryFilters().Where(l => l.SystemKey == "TRASH" && db.Messages.IgnoreQueryFilters().Any(m => m.Id == old.Message && m.MailboxId == l.MailboxId))
                .Select(l => l.Id).SingleAsync();
            var uids = await db.MessageLabels.IgnoreQueryFilters().Where(ml => ml.LabelId == trash && (ml.MessageId == old.Message || ml.MessageId == held.Message))
                .Select(ml => ml.ImapUid).ToListAsync();
            await db.Set<LabelChange>().IgnoreQueryFilters().Where(c => c.LabelId == trash && uids.Contains(c.ImapUid))
                .ExecuteUpdateAsync(c => c.SetProperty(x => x.OccurredAt, DateTimeOffset.UtcNow.AddDays(-31)));
            return await db.Messages.IgnoreQueryFilters().Where(m => m.Id == held.Message).ExecuteUpdateAsync(m => m.SetProperty(x => x.LegalHoldCount, 1));
        });

        await using (var scope = stack.ApiScope())
        {
            await scope.ServiceProvider.GetRequiredService<PgMailStore>().PurgeTrashAndSpamAsync(MailMaintenanceWorker.TrashRetention, 10_000, new Dictionary<Guid, Exception>());
        }

        (await Db(db => db.Messages.IgnoreQueryFilters().SingleAsync(m => m.Id == old.Message))).ExpungedAt.Should().NotBeNull();
        (await Db(db => db.Messages.IgnoreQueryFilters().SingleAsync(m => m.Id == held.Message))).ExpungedAt.Should().BeNull("legal hold");
        (await Db(db => db.Messages.IgnoreQueryFilters().SingleAsync(m => m.Id == fresh.Message))).ExpungedAt.Should().BeNull("not 30 days yet");
        await Db(db => db.Messages.IgnoreQueryFilters().Where(m => m.Id == held.Message).ExecuteUpdateAsync(m => m.SetProperty(x => x.LegalHoldCount, 0)));
    }

    [Fact]
    public async Task Shared_contacts_can_be_read_by_the_colleague_only_and_never_changed()
    {
        var tag = Guid.NewGuid().ToString("N")[..6];
        using var priya = await Client("priya@acme.test");
        var id = (await Data(await priya.PostAsJsonAsync("/api/v1/contacts", new { displayName = "Supplier " + tag, emails = new[] { new { value = $"s.{tag}@shop.test" } }, phones = Array.Empty<object>() }))).GetGuid();
        (await Data(await priya.PutAsJsonAsync("/api/v1/contacts/shares", new { email = "amara@acme.test", shared = true })))
            .GetProperty("mine").EnumerateArray().Should().ContainSingle(x => x.GetProperty("email").GetString() == "amara@acme.test");
        (await priya.PutAsJsonAsync("/api/v1/contacts/shares", new { email = "priya@acme.test", shared = true })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await priya.PutAsJsonAsync("/api/v1/contacts/shares", new { email = "thao@bluemail.test", shared = true })).StatusCode.Should().Be(HttpStatusCode.NotFound, "other organisations look unknown");

        using var amara = await Client("amara@acme.test");
        var owner = (await Data(await amara.GetAsync("/api/v1/contacts/shares"))).GetProperty("withMe").EnumerateArray()
            .Single(x => x.GetProperty("email").GetString() == "priya@acme.test").GetProperty("userId").GetGuid();
        var list = await Data(await amara.GetAsync($"/api/v1/contacts?owner={owner}&q={tag}"));
        list.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("displayName").GetString()).Should().Equal("Supplier " + tag);
        (await amara.PutAsJsonAsync($"/api/v1/contacts/{id}", new { displayName = "x", emails = Array.Empty<object>(), phones = Array.Empty<object>() })).StatusCode
            .Should().Be(HttpStatusCode.NotFound, "read only");

        // Nobody else, and nothing after the share ends.
        using var joao = await Client("joao@acme.test");
        (await joao.GetAsync($"/api/v1/contacts?owner={owner}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        await Data(await priya.PutAsJsonAsync("/api/v1/contacts/shares", new { email = "amara@acme.test", shared = false }));
        (await amara.GetAsync($"/api/v1/contacts?owner={owner}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        await using var scope = stack.ApiScope();
        (await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().AuditLogs.IgnoreQueryFilters()
                .Where(a => a.Action == "contacts.share" && a.UserId == owner).OrderByDescending(a => a.Id).Take(2).Select(a => a.NewValue).ToListAsync())
            .Select(v => JsonDocument.Parse(v!).RootElement.GetProperty("shared").GetBoolean()).Should().Equal(false, true); // BUG-523
    }
}
