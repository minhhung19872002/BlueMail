using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BlueMail.IntegrationTests.Infrastructure;
using BlueMail.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BlueMail.IntegrationTests;

/// <summary>Calendar: events, recurrence, invitations by iMIP between two users, answers and cancellations.</summary>
[Collection(StackCollection.Name)]
public class CalendarTests(StackFixture stack)
{
    private async Task<HttpClient> Client(string email) => OidcLogin.ApiClient(stack, await OidcLogin.LoginAsync(stack, email, StackFixture.UserPassword));

    private static async Task<JsonElement> Data(HttpResponseMessage r)
    {
        var body = await r.Content.ReadAsStringAsync();
        r.IsSuccessStatusCode.Should().BeTrue(body);
        return JsonDocument.Parse(body).RootElement.GetProperty("data").Clone();
    }

    private static string Range(DateTimeOffset from, DateTimeOffset to) =>
        $"/api/v1/calendar/events?from={Uri.EscapeDataString(from.ToString("O"))}&to={Uri.EscapeDataString(to.ToString("O"))}";

    private static async Task<Guid> LatestMessage(HttpClient api, string subject)
    {
        var list = await Data(await api.GetAsync("/api/v1/mail/conversations?view=all&limit=100"));
        return list.GetProperty("items").EnumerateArray().First(c => c.GetProperty("subject").GetString() == subject).GetProperty("latestMessageId").GetGuid();
    }

    [Fact]
    public async Task Every_time_of_a_series_names_the_first_one()
    {
        // BUG-651: "the whole series" opened from its third time was saved with that time as its start; the two before it were gone.
        using var api = await Client("tomas@acme.test");
        var title = "Series " + Guid.NewGuid().ToString("N")[..8];
        var first = new DateTimeOffset(DateTimeOffset.UtcNow.Date.AddDays(3).AddHours(9), TimeSpan.Zero);
        object Body(DateTimeOffset start, string summary) => new { summary, start, end = start.AddHours(1), allDay = false, timeZone = "UTC", recurrenceRule = "FREQ=WEEKLY;COUNT=4" };
        var id = (await Data(await api.PostAsJsonAsync("/api/v1/calendar/events", Body(first, title)))).GetProperty("id").GetGuid();
        async Task<List<System.Text.Json.JsonElement>> Times() =>
            [.. (await Data(await api.GetAsync(Range(first.AddDays(-1), first.AddDays(40))))).EnumerateArray().Where(e => e.GetProperty("id").GetGuid() == id)];

        var times = await Times();
        times.Should().HaveCount(4);
        times.Should().OnlyContain(e => e.GetProperty("seriesStart").GetDateTimeOffset() == first);
        (await api.PutAsJsonAsync($"/api/v1/calendar/events/{id}", Body(times[2].GetProperty("seriesStart").GetDateTimeOffset(), title + " b"))).EnsureSuccessStatusCode();
        (await Times()).Select(e => e.GetProperty("start").GetDateTimeOffset()).Should().Equal(first, first.AddDays(7), first.AddDays(14), first.AddDays(21));
    }

    [Fact]
    public async Task A_guest_whose_mailbox_fails_keeps_nobody_else_from_the_invitation()
    {
        // BUG-504: the event was saved, the request failed at the first such guest and the guests after them were never invited.
        using var lucas = await Client("lucas@acme.test");
        using var sofia = await Client("sofia@acme.test");
        var title = "Guests " + Guid.NewGuid().ToString("N")[..6];
        var start = DateTimeOffset.UtcNow.AddDays(3);
        Guid stuck;
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            stuck = await db.Mailboxes.IgnoreQueryFilters().Where(m => db.Users.IgnoreQueryFilters().Any(u => u.Id == m.OwnerId && u.PrimaryEmail == "priya@acme.test")).Select(m => m.Id).SingleAsync();
        }

        await using (await stack.RefuseWritesAsync(stuck))
        {
            await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", new
            {
                summary = title, start, end = start.AddMinutes(30), allDay = false, timeZone = "UTC",
                attendees = new[] { new { name = "Priya", address = "priya@acme.test" }, new { name = "Sofia", address = "sofia@acme.test" } },
            }));
        }

        await LatestMessage(sofia, "Invitation: " + title);
        var notice = await LatestMessage(lucas, "Delivery Status Notification (Failure)");
        (await (await lucas.GetAsync($"/api/v1/mail/messages/{notice}/original")).Content.ReadAsStringAsync()).Should().Contain("priya@acme.test").And.NotContain("sofia@acme.test");
    }

    [Fact]
    public async Task A_group_member_whose_mailbox_fails_keeps_no_other_member_from_the_invitation()
    {
        // BUG-504: the members after such a mailbox got nothing.
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var admin = await Client("lan@bluemail.test");
        using var ngoc = await Client("ngoc@bluemail.test");
        var address = $"team-{tag}@bluemail.test";
        var gid = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/groups", new
        {
            email = address, name = "Team " + tag, description = (string?)null, whoCanPost = "ANYONE", allowExternal = false, moderated = false,
        }))).GetGuid();
        foreach (var member in new[] { "mei@bluemail.test", "hoa@bluemail.test" })
        {
            (await admin.PostAsJsonAsync($"/api/v1/admin/groups/{gid}/members", new { email = member, role = "MEMBER" })).EnsureSuccessStatusCode();
        }

        await using var scope = stack.ApiScope();
        var members = (await scope.ServiceProvider.GetRequiredService<BlueMail.MailStore.RecipientResolver>().ResolveAsync(address, 0, default)).MailboxIds;
        members.Should().HaveCount(2);
        await using (await stack.RefuseWritesAsync(members[0]))
        {
            var start = DateTimeOffset.UtcNow.AddDays(6);
            await Data(await ngoc.PostAsJsonAsync("/api/v1/calendar/events", new
            {
                summary = "team " + tag, start, end = start.AddMinutes(30), allDay = false, timeZone = "UTC", attendees = new[] { new { name = (string?)null, address } },
            }));
        }

        var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
        (await db.Messages.IgnoreQueryFilters().Where(m => members.Contains(m.MailboxId) && m.Subject!.Contains("team " + tag)).Select(m => m.MailboxId).ToListAsync())
            .Should().Equal(members[1]);
    }

    [Fact]
    public async Task Invitations_to_colleagues_count_against_the_persons_daily_recipients()
    {
        // BUG-360: invitations to people of the organisation were delivered without counting (only outside guests were, BUG-319),
        // while mail written on the web counts every recipient: an event of 100 colleagues, changed again and again, filled their
        // inboxes past the person's 10 000 recipients a day.
        var tag = Guid.NewGuid().ToString("N")[..8];
        Guid tenant, colleagueMailbox;
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            var somchai = await db.Users.IgnoreQueryFilters().AsNoTracking().SingleAsync(u => u.PrimaryEmail == "somchai@bluemail.test");
            tenant = somchai.TenantId;
            colleagueMailbox = await db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == somchai.Id).Select(m => m.Id).SingleAsync();
        }

        var me = "inv-" + tag + "@bluemail.test";
        var sub = await stack.SignInNewPersonAsync(tenant, me);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(sub.ToString(), tenant.ToString(), me, licenses: ["mail.standard"]));
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            var person = await db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == me).Select(u => u.Id).SingleAsync();
            var valkey = scope.ServiceProvider.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>();
            await valkey.GetDatabase().StringSetAsync($"bm:sendlimit:person:{DateTime.UtcNow:yyyyMMdd}:{person:N}",
                BlueMail.Application.Features.Sending.TenantSendingLimit.MaxRecipientsPerPersonPerDay, TimeSpan.FromHours(1));
        }

        var start = DateTimeOffset.UtcNow.AddDays(4);
        var invite = await api.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = "Họp " + tag, start, end = start.AddMinutes(30), allDay = false, timeZone = "UTC",
            attendees = new[] { new { name = "Somchai", address = "somchai@bluemail.test" } },
        });
        invite.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, await invite.Content.ReadAsStringAsync());
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            (await db.Messages.IgnoreQueryFilters().CountAsync(m => m.MailboxId == colleagueMailbox && m.Subject != null && m.Subject.Contains(tag)))
                .Should().Be(0, "the colleague gets nothing past the person's day");
        }
    }

    [Fact]
    public async Task Invitations_meet_the_posting_rules_of_groups_the_other_organisations_policies_and_blocked_senders()
    {
        // BUG-422: invitations go out by SystemMail, which delivered straight to the mailboxes: past a group closed to outsiders or
        // moderated, past the recipient organisation's inbound rules, and into the Inbox of someone who blocked the sender.
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var admin = await Client("lan@bluemail.test");
        using var mei = await Client("mei@bluemail.test");
        using var tomas = await Client("tomas@acme.test");
        using var ngoc = await Client("ngoc@bluemail.test");
        var address = $"kin-{tag}@bluemail.test";
        object Group(bool moderated) => new { email = address, name = "Kín " + tag, description = (string?)null, whoCanPost = "ANYONE", allowExternal = false, moderated };
        var gid = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/groups", Group(false)))).GetGuid();
        (await admin.PostAsJsonAsync($"/api/v1/admin/groups/{gid}/members", new { email = "mei@bluemail.test", role = "MEMBER" })).EnsureSuccessStatusCode();
        var rule = (await Data(await admin.PostAsJsonAsync("/api/v1/admin/routing-rules", new
        {
            name = "REJECT " + tag, direction = "INBOUND", condition = new { subjectContains = "reject-" + tag }, action = new { type = "REJECT" }, isEnabled = true,
        }))).GetGuid();

        async Task Invite(HttpClient from, string summary, string guest)
        {
            var start = DateTimeOffset.UtcNow.AddDays(6);
            (await from.PostAsJsonAsync("/api/v1/calendar/events", new
            {
                summary, start, end = start.AddMinutes(30), allDay = false, timeZone = "UTC", attendees = new[] { new { name = (string?)null, address = guest } },
            })).EnsureSuccessStatusCode();
        }

        async Task<List<string?>> LabelsOf(string text)
        {
            await using var scope = stack.ApiScope();
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            return await (from m in db.Messages.IgnoreQueryFilters()
                          join b in db.Mailboxes.IgnoreQueryFilters() on m.MailboxId equals b.Id
                          join u in db.Users.IgnoreQueryFilters() on b.OwnerId equals u.Id
                          join ml in db.MessageLabels.IgnoreQueryFilters() on m.Id equals ml.MessageId
                          join l in db.Labels.IgnoreQueryFilters() on ml.LabelId equals l.Id
                          where u.PrimaryEmail == "mei@bluemail.test" && m.Subject != null && m.Subject!.Contains(text)
                          select l.SystemKey).ToListAsync();
        }

        try
        {
            var began = DateTimeOffset.UtcNow;
            await Invite(tomas, "direct-" + tag, "mei@bluemail.test");
            (await LabelsOf("direct-" + tag)).Should().Contain("INBOX", "nothing stands against it");
            await Invite(ngoc, "inside-" + tag, address);
            (await LabelsOf("inside-" + tag)).Should().Contain("INBOX", "colleagues may post to the group");

            await Invite(tomas, "closed-" + tag, address);
            (await LabelsOf("closed-" + tag)).Should().BeEmpty("the group is closed to outsiders");
            await Invite(tomas, "reject-" + tag, "mei@bluemail.test");
            (await LabelsOf("reject-" + tag)).Should().BeEmpty("the organisation rejects it");
            await using (var scope = stack.ApiScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
                (await db.MailLog.IgnoreQueryFilters().AnyAsync(l => l.EnvelopeFrom == "tomas@acme.test" && l.Rcpt == "mei@bluemail.test" && l.OccurredAt >= began
                        && l.Status == BlueMail.Domain.Admin.MailLogStatus.Bounced && l.SmtpResponse!.StartsWith("550 5.7.1 Rejected")))
                    .Should().BeTrue("the sender's organisation sees why it did not arrive");

                // A forward posts as the person whose rule forwards it, not as the From, which its writer chose.
                var mail = scope.ServiceProvider.GetRequiredService<BlueMail.Application.Features.Rules.SystemMail>();
                var tenant = await db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "tomas@acme.test").Select(u => u.TenantId).SingleAsync();
                Task<bool> Forward(string by, string subject) => mail.SendAsync(tenant, null, "srs@acme.test", address, System.Text.Encoding.ASCII.GetBytes(
                    $"From: ngoc@bluemail.test\r\nTo: tomas@acme.test\r\nSubject: {subject}\r\nMessage-ID: <{Guid.NewGuid():N}@acme.test>\r\n\r\nx\r\n"),
                    notification: false, null, null, default, postedBy: by);
                (await Forward("tomas@acme.test", "forged-" + tag)).Should().BeFalse("tomas may not post to the group");
                (await LabelsOf("forged-" + tag)).Should().BeEmpty();
                (await Forward("ngoc@bluemail.test", "passed-" + tag)).Should().BeTrue();
                (await LabelsOf("passed-" + tag)).Should().Contain("INBOX");
            }


            (await admin.PutAsJsonAsync($"/api/v1/admin/groups/{gid}", Group(true))).EnsureSuccessStatusCode();
            await Invite(ngoc, "moderated-" + tag, address);
            (await LabelsOf("moderated-" + tag)).Should().BeEmpty("a moderator lets it through first");
            await using (var scope = stack.ApiScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
                (await db.Quarantine.IgnoreQueryFilters().CountAsync(q => q.Subject != null && q.Subject.Contains("moderated-" + tag) && q.Reason == "group_moderation")).Should().Be(1);
            }

            await Data(await mei.PostAsJsonAsync("/api/v1/mail/blocked", new { addressOrDomain = "tomas@acme.test" }));
            await Invite(tomas, "blocked-" + tag, "mei@bluemail.test");
            (await LabelsOf("blocked-" + tag)).Should().Contain("SPAM").And.NotContain("INBOX", "mei blocked the sender");
        }
        finally
        {
            await using var scope = stack.ApiScope();
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            await db.BlockedSenders.IgnoreQueryFilters().Where(b => b.AddressOrDomain == "tomas@acme.test").ExecuteDeleteAsync();
            await db.Quarantine.IgnoreQueryFilters().Where(q => q.Subject != null && q.Subject.Contains(tag)).ExecuteDeleteAsync();
            await admin.DeleteAsync($"/api/v1/admin/routing-rules/{rule}");
            await admin.DeleteAsync($"/api/v1/admin/groups/{gid}");
        }
    }

    [Fact]
    public async Task The_answer_of_a_person_invited_with_a_shared_mailbox_is_their_own()
    {
        // BUG-686: priya may send as the desk, which is invited too: her answer went out as the desk's, and she stayed "not answered".
        using var olivia = await Client("olivia@acme.test");
        var tag = Guid.NewGuid().ToString("N")[..6];
        var desk = $"front-{tag}@acme.test";
        var sid = await stack.AddResourceAccountAsync((await Data(await olivia.GetAsync("/api/v1/me"))).GetProperty("tenantId").GetGuid(), "SHARED_MAILBOX", desk, "Front");
        using var priya = await Client("priya@acme.test");
        var priyaId = (await Data(await priya.GetAsync("/api/v1/me"))).GetProperty("id").GetGuid();
        (await olivia.PutAsJsonAsync($"/api/v1/admin/shared-mailboxes/{sid}/members", new { userId = priyaId, canRead = true, canSendAs = true, canSendOnBehalf = false }))
            .EnsureSuccessStatusCode();

        using var lucas = await Client("lucas@acme.test");
        var title = "Front meeting " + tag;
        var start = DateTimeOffset.UtcNow.AddDays(40);
        var id = (await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = title, start, end = start.AddHours(1), allDay = false, attendees = new[] { new { name = "Front", address = desk }, new { name = "Priya", address = "priya@acme.test" } },
        }))).GetProperty("id").GetGuid();
        var invite = await LatestMessage(priya, "Invitation: " + title);
        await Data(await priya.PostAsJsonAsync($"/api/v1/mail/messages/{invite}/invite/respond", new { response = "ACCEPTED" }));
        var reply = await LatestMessage(lucas, "Accepted: " + title);
        var from = (await Data(await lucas.GetAsync($"/api/v1/mail/messages/{reply}/invite"))).GetProperty("attendees").EnumerateArray()
            .Select(a => a.GetProperty("address").GetString());
        from.Should().Equal("priya@acme.test");
        (await lucas.DeleteAsync($"/api/v1/calendar/events/{id}")).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Weekly_meeting_invite_answer_skip_one_and_cancel()
    {
        using var lucas = await Client("lucas@acme.test");
        using var priya = await Client("priya@acme.test");
        var title = "Weekly sync " + Guid.NewGuid().ToString("N")[..6];
        var start = new DateTimeOffset(2026, 12, 7, 9, 0, 0, TimeSpan.FromHours(1)); // a Monday, Paris
        var created = await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = title, location = "Room 2", start, end = start.AddMinutes(30), allDay = false, timeZone = "Europe/Paris",
            recurrenceRule = "FREQ=WEEKLY;COUNT=4", attendees = new[] { new { name = "Priya", address = "priya@acme.test" } }, reminderMinutes = 10,
        }));
        var id = created.GetProperty("id").GetGuid();
        created.GetProperty("isOrganizer").GetBoolean().Should().BeTrue();

        var window = await Data(await lucas.GetAsync(Range(start.AddDays(-1), start.AddDays(60))));
        var mine = window.EnumerateArray().Where(e => e.GetProperty("id").GetGuid() == id).ToList();
        mine.Should().HaveCount(4);
        mine.Select(e => e.GetProperty("start").GetDateTimeOffset().ToOffset(TimeSpan.FromHours(1)).Hour).Should().AllBeEquivalentTo(9);

        // Priya gets the invitation and accepts: the event appears in her calendar.
        var invite = await LatestMessage(priya, "Invitation: " + title);
        var card = await Data(await priya.GetAsync($"/api/v1/mail/messages/{invite}/invite"));
        card.GetProperty("recurring").GetBoolean().Should().BeTrue();
        card.GetProperty("canRespond").GetBoolean().Should().BeTrue();
        await Data(await priya.PostAsJsonAsync($"/api/v1/mail/messages/{invite}/invite/respond", new { response = "ACCEPTED" }));
        var hers = (await Data(await priya.GetAsync(Range(start.AddDays(-1), start.AddDays(60))))).EnumerateArray()
            .Where(e => e.GetProperty("summary").GetString() == title).ToList();
        hers.Should().HaveCount(4);
        hers[0].GetProperty("myResponse").GetString().Should().Be("ACCEPTED");
        hers[0].GetProperty("isOrganizer").GetBoolean().Should().BeFalse();

        // Lucas opens her answer: his event shows Priya as accepted.
        var reply = await LatestMessage(lucas, "Accepted: " + title);
        await Data(await lucas.GetAsync($"/api/v1/mail/messages/{reply}/invite"));
        var his = (await Data(await lucas.GetAsync(Range(start, start.AddDays(1))))).EnumerateArray().Single(e => e.GetProperty("id").GetGuid() == id);
        his.GetProperty("attendees")[0].GetProperty("response").GetString().Should().Be("ACCEPTED");

        // Skip the second week: three occurrences left.
        var second = start.AddDays(7);
        await Data(await lucas.DeleteAsync($"/api/v1/calendar/events/{id}?occurrence={Uri.EscapeDataString(second.ToString("O"))}"));
        (await Data(await lucas.GetAsync(Range(start.AddDays(-1), start.AddDays(60))))).EnumerateArray()
            .Count(e => e.GetProperty("id").GetGuid() == id).Should().Be(3);

        // Cancel the whole series: Priya receives the cancellation; opening it removes the meeting from her calendar.
        await Data(await lucas.DeleteAsync($"/api/v1/calendar/events/{id}"));
        var cancel = await LatestMessage(priya, "Cancelled: " + title);
        (await Data(await priya.GetAsync($"/api/v1/mail/messages/{cancel}/invite"))).GetProperty("cancelled").GetBoolean().Should().BeTrue();
        (await Data(await priya.GetAsync(Range(start.AddDays(-1), start.AddDays(60))))).EnumerateArray()
            .Should().NotContain(e => e.GetProperty("summary").GetString() == title);
    }

    /// <summary>Meeting mail that arrives over the MX and is scored spam: delivered into Spam by the mailbox rules.</summary>
    private async Task ReceiveMeetingSpam(string from, string to, string method, string subject, string vevent)
    {
        var ics = $"BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//x//x//EN\r\nMETHOD:{method}\r\nBEGIN:VEVENT\r\n{vevent}DTSTAMP:20261201T000000Z\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";
        var bytes = new BlueMail.Mime.MessageBuilder
        {
            From = new BlueMail.Mime.MailboxAddress(null, from), To = [new BlueMail.Mime.MailboxAddress(null, to)],
            Subject = subject, MessageId = BlueMail.Mime.MessageBuilder.NewMessageId("acme.test"), Date = DateTimeOffset.UtcNow,
            TextBody = subject, Calendar = (method, ics),
        }.ToBytes();
        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
        var user = await db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == to).SingleAsync();
        var mailbox = await db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == user.Id).Select(m => m.Id).SingleAsync();
        var s = new MemoryStream(bytes);
        var facts = BlueMail.MailStore.MessageFacts.Extract(BlueMail.Mime.MimeMessage.Parse(s), s);
        var rules = scope.ServiceProvider.GetRequiredService<BlueMail.Application.Features.Rules.MailboxRules>();
        var incoming = new BlueMail.Application.Features.Rules.IncomingMessage(facts, bytes, from, DateTimeOffset.UtcNow, IsSpam: true, SpamIsFinal: false,
            "mx.bluemail.test", "mx.bluemail.test; spf=pass smtp.mailfrom=acme.test; dmarc=pass header.from=acme.test", BlueMail.Dkim.ArcStatus.None);
        var plan = await rules.PlanAsync(user.TenantId, mailbox, [to], incoming, default);
        s.Position = 0;
        var copy = (await scope.ServiceProvider.GetRequiredService<BlueMail.MailStore.PgMailStore>()
            .DeliverAsync(new BlueMail.MailStore.DeliveryRequest(user.TenantId, s, facts, [plan.Delivery], incoming.ReceivedAt)))[0];
        await rules.AfterDeliveryAsync(user.TenantId, mailbox, plan, incoming, copy.ThreadId, copy.MessageId);
    }

    private async Task<int> CountAudit(string action)
    {
        await using var scope = stack.ApiScope();
        return await scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>().AuditLogs.CountAsync(a => a.Action == action);
    }

    /// <summary>Meeting mail as one of the guests could write it: a raw iTIP message from <paramref name="from"/> (BUG-184).</summary>
    private async Task SendMeetingMail(string from, string to, string method, string subject, string vevent, string? authResults = null)
    {
        var ics = $"BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//x//x//EN\r\nMETHOD:{method}\r\nBEGIN:VEVENT\r\n{vevent}DTSTAMP:20261201T000000Z\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";
        var bytes = new BlueMail.Mime.MessageBuilder
        {
            From = new BlueMail.Mime.MailboxAddress(null, from), To = [new BlueMail.Mime.MailboxAddress(null, to)],
            Subject = subject, MessageId = BlueMail.Mime.MessageBuilder.NewMessageId("acme.test"), Date = DateTimeOffset.UtcNow,
            TextBody = subject, Calendar = (method, ics),
        }.ToBytes();
        await using var scope = stack.ApiScope();
        var tenant = await scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>().Users.IgnoreQueryFilters()
            .Where(u => u.PrimaryEmail == to).Select(u => u.TenantId).SingleAsync();
        (await scope.ServiceProvider.GetRequiredService<BlueMail.Application.Features.Rules.SystemMail>()
            .SendAsync(tenant, null, from, to, bytes, notification: false, null, null, default, authResults)).Should().BeTrue();
    }

    [Fact]
    public async Task Answering_a_strangers_invitation_with_the_uid_of_a_meeting_in_the_calendar_does_not_take_that_meeting_over()
    {
        // BUG-391: answering any REQUEST wrote it over the calendar item of the same UID: a stranger who knew the UID of a meeting
        // (a forwarded invitation shows it) sent one with their own organizer, time and place; one click on any answer moved the
        // meeting, and the stranger became its organizer (the real organizer's later changes were then ignored).
        using var lucas = await Client("lucas@acme.test");
        using var priya = await Client("priya@acme.test");
        var title = "Board meeting " + Guid.NewGuid().ToString("N")[..6];
        var start = new DateTimeOffset(2027, 3, 3, 9, 0, 0, TimeSpan.Zero);
        await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = title, start, end = start.AddHours(1), allDay = false, timeZone = "UTC",
            attendees = new[] { new { name = "Priya", address = "priya@acme.test" } },
        }));
        var invite = await LatestMessage(priya, "Invitation: " + title);
        var uid = (await Data(await priya.GetAsync($"/api/v1/mail/messages/{invite}/invite"))).GetProperty("uid").GetString()!;
        await Data(await priya.PostAsJsonAsync($"/api/v1/mail/messages/{invite}/invite/respond", new { response = "ACCEPTED", sendReply = false }));

        await SendMeetingMail("mallory@partner.test", "priya@acme.test", "REQUEST", "Moved: " + title,
            $"UID:{uid}\r\nSEQUENCE:0\r\nSUMMARY:{title}\r\nDTSTART:20270303T150000Z\r\nDTEND:20270303T160000Z\r\nLOCATION:https://evil.test/join\r\n"
            + "ORGANIZER:mailto:mallory@partner.test\r\nATTENDEE;PARTSTAT=NEEDS-ACTION:mailto:priya@acme.test\r\n");
        var forged = await LatestMessage(priya, "Moved: " + title);
        var answer = await priya.PostAsJsonAsync($"/api/v1/mail/messages/{forged}/invite/respond", new { response = "ACCEPTED", sendReply = false });
        answer.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await answer.Content.ReadAsStringAsync()).Should().Contain("invite_not_from_organizer");
        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
        var item = await db.CalendarItems.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(x => x.Uid == uid && x.DeletedAt == null && db.Users.IgnoreQueryFilters().Any(u => u.Id == x.UserId && u.PrimaryEmail == "priya@acme.test"));
        (item.OrganizerEmail, item.StartAt).Should().Be(("lucas@acme.test", start), "the meeting stays the organizer's");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData("Room 3")]
    public async Task An_invitation_names_the_place_only_when_there_is_one(string? location)
    {
        // BUG-1026: the text of an invitation without a place ended in an empty "Where:".
        using var lucas = await Client("lucas@acme.test");
        using var priya = await Client("priya@acme.test");
        var title = "Place " + Guid.NewGuid().ToString("N")[..8];
        var start = new DateTimeOffset(DateTimeOffset.UtcNow.Date.AddDays(5).AddHours(9), TimeSpan.Zero);
        await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = title, start, end = start.AddHours(1), allDay = false, timeZone = "UTC", location,
            attendees = new[] { new { name = "Priya", address = "priya@acme.test" } },
        }));
        var invite = await LatestMessage(priya, "Invitation: " + title);
        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
        var text = await db.Messages.IgnoreQueryFilters().Where(m => m.Id == invite).Select(m => m.Snippet).SingleAsync();
        text.Should().Contain("When:");
        if (string.IsNullOrWhiteSpace(location))
        {
            text.Should().NotContain("Where:");
        }
        else
        {
            text.Should().Contain("Where: " + location);
        }
    }

    [Fact]
    public async Task A_guest_answers_only_for_themselves_and_only_the_organizer_cancels_or_moves_a_meeting()
    {
        using var lucas = await Client("lucas@acme.test");
        using var priya = await Client("priya@acme.test");
        var title = "Budget review " + Guid.NewGuid().ToString("N")[..6];
        var start = new DateTimeOffset(2027, 2, 3, 10, 0, 0, TimeSpan.Zero);
        var created = await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = title, start, end = start.AddHours(1), allDay = false, timeZone = "UTC",
            attendees = new[] { new { name = "Priya", address = "priya@acme.test" }, new { name = "Sofia", address = "sofia@acme.test" } },
        }));
        var id = created.GetProperty("id").GetGuid();
        var invite = await LatestMessage(priya, "Invitation: " + title);
        var uid = (await Data(await priya.GetAsync($"/api/v1/mail/messages/{invite}/invite"))).GetProperty("uid").GetString()!;
        await Data(await priya.PostAsJsonAsync($"/api/v1/mail/messages/{invite}/invite/respond", new { response = "ACCEPTED", sendReply = false }));

        // Priya, a guest, writes a REPLY that also answers for Sofia: opening it changes Priya's answer only.
        await SendMeetingMail("priya@acme.test", "lucas@acme.test", "REPLY", "Answer A: " + title,
            $"UID:{uid}\r\nORGANIZER:mailto:lucas@acme.test\r\nATTENDEE;PARTSTAT=TENTATIVE:mailto:priya@acme.test\r\nATTENDEE;PARTSTAT=DECLINED:mailto:sofia@acme.test\r\n");
        await Data(await lucas.GetAsync($"/api/v1/mail/messages/{await LatestMessage(lucas, "Answer A: " + title)}/invite"));
        // A REPLY from Priya's address naming only Sofia changes nothing.
        await SendMeetingMail("priya@acme.test", "lucas@acme.test", "REPLY", "Answer B: " + title,
            $"UID:{uid}\r\nORGANIZER:mailto:lucas@acme.test\r\nATTENDEE;PARTSTAT=DECLINED:mailto:sofia@acme.test\r\n");
        await Data(await lucas.GetAsync($"/api/v1/mail/messages/{await LatestMessage(lucas, "Answer B: " + title)}/invite"));
        // Priya's address from outside (stored MX results): failing DMARC, or our own domain without passing it, speaks for nobody (BUG-191/192).
        foreach (var (tag, auth) in new[] { ("C", """{"spf":"fail","dkim":[],"dmarc":"fail","dmarcPolicy":"none"}"""), ("D", """{"spf":"softfail","dkim":[],"dmarc":"none"}""") })
        {
            await SendMeetingMail("priya@acme.test", "lucas@acme.test", "REPLY", $"Answer {tag}: " + title,
                $"UID:{uid}\r\nORGANIZER:mailto:lucas@acme.test\r\nATTENDEE;PARTSTAT=DECLINED:mailto:priya@acme.test\r\n", auth);
            var forged = await LatestMessage(lucas, $"Answer {tag}: " + title);
            await Data(await lucas.GetAsync($"/api/v1/mail/messages/{forged}/invite"));
        }

        var his = (await Data(await lucas.GetAsync(Range(start, start.AddDays(1))))).EnumerateArray().Single(e => e.GetProperty("id").GetGuid() == id);
        string? Response(string address) => his.GetProperty("attendees").EnumerateArray()
            .Single(a => a.GetProperty("address").GetString() == address).TryGetProperty("response", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
        Response("priya@acme.test").Should().Be("TENTATIVE");
        Response("sofia@acme.test").Should().NotBe("DECLINED", "Sofia has not answered; another guest cannot answer for her");

        // Priya proposes a new time in Sofia's name: no proposal to show or accept.
        await SendMeetingMail("priya@acme.test", "lucas@acme.test", "COUNTER", "Proposal: " + title,
            $"UID:{uid}\r\nORGANIZER:mailto:lucas@acme.test\r\nATTENDEE;PARTSTAT=TENTATIVE:mailto:sofia@acme.test\r\nDTSTART:20270203T150000Z\r\nDTEND:20270203T160000Z\r\nSUMMARY:{title}\r\n");
        var proposal = await LatestMessage(lucas, "Proposal: " + title);
        var card = await Data(await lucas.GetAsync($"/api/v1/mail/messages/{proposal}/invite"));
        card.TryGetProperty("proposedBy", out var by).Should().BeTrue();
        by.ValueKind.Should().Be(JsonValueKind.Null);
        (await lucas.PostAsync($"/api/v1/mail/messages/{proposal}/invite/accept-proposal", null)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Sofia, a guest who knows the meeting's UID, cannot cancel or move it in Priya's calendar.
        await SendMeetingMail("sofia@acme.test", "priya@acme.test", "CANCEL", "Called off: " + title,
            $"UID:{uid}\r\nSEQUENCE:50\r\nSTATUS:CANCELLED\r\nORGANIZER:mailto:lucas@acme.test\r\nATTENDEE:mailto:priya@acme.test\r\nDTSTART:20270203T100000Z\r\nDTEND:20270203T110000Z\r\nSUMMARY:{title}\r\n");
        await Data(await priya.GetAsync($"/api/v1/mail/messages/{await LatestMessage(priya, "Called off: " + title)}/invite"));
        await SendMeetingMail("sofia@acme.test", "priya@acme.test", "REQUEST", "Moved: " + title,
            $"UID:{uid}\r\nSEQUENCE:60\r\nORGANIZER:mailto:sofia@acme.test\r\nATTENDEE:mailto:priya@acme.test\r\nDTSTART:20270203T030000Z\r\nDTEND:20270203T040000Z\r\nSUMMARY:{title}\r\n");
        await Data(await priya.GetAsync($"/api/v1/mail/messages/{await LatestMessage(priya, "Moved: " + title)}/invite"));
        var hers = (await Data(await priya.GetAsync(Range(start.AddDays(-1), start.AddDays(1))))).EnumerateArray()
            .Where(e => e.GetProperty("summary").GetString() == title).ToList();
        hers.Should().ContainSingle("only the organizer cancels the meeting (a cancelled one leaves the list)");
        hers[0].GetProperty("start").GetDateTimeOffset().Should().Be(start, "only the organizer moves the meeting");

        // The organizer's own cancellation still works.
        await Data(await lucas.DeleteAsync($"/api/v1/calendar/events/{id}"));
        await Data(await priya.GetAsync($"/api/v1/mail/messages/{await LatestMessage(priya, "Cancelled: " + title)}/invite"));
        (await Data(await priya.GetAsync(Range(start.AddDays(-1), start.AddDays(1))))).EnumerateArray()
            .Should().NotContain(e => e.GetProperty("summary").GetString() == title);
    }

    [Fact]
    public async Task A_calendar_holds_a_bounded_number_of_items_and_deleted_ones_go_after_a_while()
    {
        // BUG-327: nothing bounded a person's calendar items, and deleted ones were kept forever.
        using var sofia = await Client("sofia@acme.test");
        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
        var (user, tenant) = await db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "sofia@acme.test").Select(u => new ValueTuple<Guid, Guid>(u.Id, u.TenantId)).SingleAsync();
        var live = await db.CalendarItems.IgnoreQueryFilters().CountAsync(x => x.UserId == user && x.DeletedAt == null);
        var fill = Application.Features.Calendar.CalendarLimits.MaxItems - live;
        var day = new DateTimeOffset(2027, 3, 1, 9, 0, 0, TimeSpan.Zero);
        object Event(string summary) => new { summary, start = day, end = day.AddHours(1), allDay = false };
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO cal.events (tenant_id, user_id, uid, sequence, summary, start_at, end_at, all_day, time_zone, exception_dates, is_organizer, attendees, status)
                SELECT {tenant}, {user}, 'bug327-' || g, 0, 'filler', {day}, {day.AddHours(1)}, false, 'UTC', ARRAY[]::timestamptz[], true, '[]', 'CONFIRMED'
                FROM generate_series(1, {fill}) g
                """);
            var refused = await sofia.PostAsJsonAsync("/api/v1/calendar/events", Event("one too many"));
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, await refused.Content.ReadAsStringAsync());
            (await refused.Content.ReadAsStringAsync()).Should().Contain("too_many_events");

            // BUG-737: neither could an invitation be declined, and the organizer waited for an answer.
            var invited = "Full " + Guid.NewGuid().ToString("N")[..8];
            await SendMeetingMail("lucas@acme.test", "sofia@acme.test", "REQUEST", invited,
                $"UID:{invited[5..]}@outside.test\r\nORGANIZER:mailto:lucas@acme.test\r\nATTENDEE:mailto:sofia@acme.test\r\nDTSTART:20270302T090000Z\r\nDTEND:20270302T100000Z\r\nSUMMARY:{invited}\r\n");
            var invitation = await LatestMessage(sofia, invited);
            Task<HttpResponseMessage> Respond(string response) => sofia.PostAsJsonAsync($"/api/v1/mail/messages/{invitation}/invite/respond", new { response, sendReply = false });
            (await Respond("ACCEPTED")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await Data(await Respond("DECLINED"))).GetProperty("myResponse").GetString().Should().Be("DECLINED");

            // A deleted item frees its place at once and leaves the database after DeletedKept.
            var oldest = await db.CalendarItems.IgnoreQueryFilters().Where(x => x.UserId == user && x.Uid == "bug327-1").Select(x => x.Id).SingleAsync();
            (await sofia.DeleteAsync($"/api/v1/calendar/events/{oldest}")).IsSuccessStatusCode.Should().BeTrue();
            var created = await sofia.PostAsJsonAsync("/api/v1/calendar/events", Event("fits again"));
            created.IsSuccessStatusCode.Should().BeTrue(await created.Content.ReadAsStringAsync());

            await db.CalendarItems.IgnoreQueryFilters().Where(x => x.Id == oldest)
                .ExecuteUpdateAsync(x => x.SetProperty(e => e.DeletedAt, DateTimeOffset.UtcNow - Application.Features.Calendar.CalendarLimits.DeletedKept - TimeSpan.FromDays(1)));
            var recent = await db.CalendarItems.IgnoreQueryFilters().Where(x => x.UserId == user && x.Uid == "bug327-2").Select(x => x.Id).SingleAsync();
            await db.CalendarItems.IgnoreQueryFilters().Where(x => x.Id == recent).ExecuteUpdateAsync(x => x.SetProperty(e => e.DeletedAt, DateTimeOffset.UtcNow.AddDays(-1)));
            await stack.Api.Services.GetRequiredService<Application.Jobs.PeriodicJobs>().PurgeTrashAndSpamAsync(default);
            (await db.CalendarItems.IgnoreQueryFilters().AnyAsync(x => x.Id == oldest)).Should().BeFalse("deleted over DeletedKept ago");
            (await db.CalendarItems.IgnoreQueryFilters().AnyAsync(x => x.Id == recent)).Should().BeTrue("deleted a day ago");
        }
        finally
        {
            await db.CalendarItems.IgnoreQueryFilters().Where(x => x.UserId == user && (x.Uid.StartsWith("bug327-") || x.Summary == "fits again")).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task Deleted_lists_groups_and_merged_contacts_leave_the_database()
    {
        // BUG-328: rows people add and delete themselves were only marked deleted, so a loop of add and delete grew them for ever,
        // and a merged duplicate contact kept its details, hidden, for ever.
        using var sofia = await Client("sofia@acme.test");
        var tag = Guid.NewGuid().ToString("N")[..6];
        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();

        var contact = new { emails = new[] { new { value = $"dup-{tag}@example.test", label = "work" } }, phones = Array.Empty<object>() };
        foreach (var name in new[] { "Dup " + tag, "Dup copy " + tag })
        {
            (await sofia.PostAsJsonAsync("/api/v1/contacts", new { displayName = name, contact.emails, contact.phones })).IsSuccessStatusCode.Should().BeTrue();
        }

        (await sofia.PostAsync("/api/v1/contacts/merge-duplicates", null)).IsSuccessStatusCode.Should().BeTrue();
        (await db.Contacts.IgnoreQueryFilters().CountAsync(c => c.DisplayName.Contains(tag))).Should().Be(1, "the merged copy is removed, not hidden");

        var blocked = await Data(await sofia.PostAsJsonAsync("/api/v1/mail/blocked", new { addressOrDomain = $"b{tag}.example.test" }));
        var group = await Data(await sofia.PostAsJsonAsync("/api/v1/contacts/groups", new { name = "G " + tag }));
        var other = await Data(await sofia.PostAsJsonAsync("/api/v1/contacts/groups", new { name = "H " + tag }));
        (await sofia.DeleteAsync($"/api/v1/mail/blocked/{blocked.GetGuid()}")).IsSuccessStatusCode.Should().BeTrue();
        (await sofia.DeleteAsync($"/api/v1/contacts/groups/{group.GetGuid()}")).IsSuccessStatusCode.Should().BeTrue();
        (await sofia.DeleteAsync($"/api/v1/contacts/groups/{other.GetGuid()}")).IsSuccessStatusCode.Should().BeTrue();
        var old = DateTimeOffset.UtcNow - Application.Features.Calendar.CalendarLimits.DeletedKept - TimeSpan.FromDays(1);
        await db.BlockedSenders.IgnoreQueryFilters().Where(b => b.Id == blocked.GetGuid()).ExecuteUpdateAsync(b => b.SetProperty(x => x.DeletedAt, old));
        await db.ContactGroups.IgnoreQueryFilters().Where(g => g.Id == group.GetGuid()).ExecuteUpdateAsync(g => g.SetProperty(x => x.DeletedAt, old));

        await stack.Api.Services.GetRequiredService<Application.Jobs.PeriodicJobs>().PurgeTrashAndSpamAsync(default);
        (await db.BlockedSenders.IgnoreQueryFilters().AnyAsync(b => b.Id == blocked.GetGuid())).Should().BeFalse();
        (await db.ContactGroups.IgnoreQueryFilters().AnyAsync(g => g.Id == group.GetGuid())).Should().BeFalse();
        (await db.ContactGroups.IgnoreQueryFilters().AnyAsync(g => g.Id == other.GetGuid())).Should().BeTrue("deleted just now");
        await db.Contacts.IgnoreQueryFilters().Where(c => c.DisplayName.Contains(tag)).ExecuteDeleteAsync();
        await db.ContactGroups.IgnoreQueryFilters().Where(g => g.Id == other.GetGuid()).ExecuteDeleteAsync();
    }

    [Fact]
    public async Task Ended_snoozes_and_finished_jobs_leave_the_database_after_a_while()
    {
        // BUG-330: every snooze and every filter or bulk job added a row for good.
        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
        var (user, tenant) = await db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "sofia@acme.test").Select(u => new ValueTuple<Guid, Guid>(u.Id, u.TenantId)).SingleAsync();
        var mailbox = await db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == user).Select(m => m.Id).FirstAsync();
        var old = DateTimeOffset.UtcNow - Application.Jobs.PeriodicJobs.HistoryKept - TimeSpan.FromDays(1);
        var ids = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToArray();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO mail.snoozes (id, tenant_id, user_id, mailbox_id, thread_id, until_at, status, created_at, woken_at) VALUES
              ({ids[0]}, {tenant}, {user}, {mailbox}, {Guid.NewGuid()}, {old}, 'CANCELLED', {old}, NULL),
              ({ids[1]}, {tenant}, {user}, {mailbox}, {Guid.NewGuid()}, {old}, 'WOKEN', {old}, now()),
              ({ids[2]}, {tenant}, {user}, {mailbox}, {Guid.NewGuid()}, {DateTimeOffset.UtcNow.AddDays(400)}, 'ACTIVE', {old}, NULL)
            """);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO mail.bulk_jobs (id, tenant_id, user_id, mailbox_id, action, status, total, done, created_at, finished_at) VALUES
              ({ids[3]}, {tenant}, {user}, {mailbox}, 'archive', 'DONE', 1, 1, {old}, {old}),
              ({ids[4]}, {tenant}, {user}, {mailbox}, 'archive', 'DONE', 1, 1, {old}, now())
            """);
        try
        {
            await stack.Api.Services.GetRequiredService<Application.Jobs.PeriodicJobs>().PurgeTrashAndSpamAsync(default);
            var snoozes = await db.Snoozes.IgnoreQueryFilters().Where(x => ids.Contains(x.Id)).Select(x => x.Id).ToListAsync();
            snoozes.Should().BeEquivalentTo([ids[1], ids[2]], "an old cancelled snooze goes; one woken lately and an active one stay");
            var jobs = await db.BulkMailJobs.IgnoreQueryFilters().Where(x => ids.Contains(x.Id)).Select(x => x.Id).ToListAsync();
            jobs.Should().BeEquivalentTo([ids[4]], "a job finished long ago goes");
        }
        finally
        {
            await db.Snoozes.IgnoreQueryFilters().Where(x => ids.Contains(x.Id)).ExecuteDeleteAsync();
            await db.BulkMailJobs.IgnoreQueryFilters().Where(x => ids.Contains(x.Id)).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task Validation_ownership_and_all_day_events()
    {
        using var sofia = await Client("sofia@acme.test");
        var day = new DateTimeOffset(2026, 12, 24, 0, 0, 0, TimeSpan.Zero);
        (await sofia.PostAsJsonAsync("/api/v1/calendar/events", new { summary = "x", start = day, end = day.AddHours(-1), allDay = false }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await sofia.PostAsJsonAsync("/api/v1/calendar/events", new { summary = "x", start = day, end = day.AddHours(1), allDay = false, recurrenceRule = "FREQ=SECONDLY" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await sofia.GetAsync(Range(day, day.AddDays(500)))).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var holiday = await Data(await sofia.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = "Christmas Eve", start = day, end = day.AddDays(1), allDay = true, timeZone = "Europe/Madrid",
        }));
        holiday.GetProperty("allDay").GetBoolean().Should().BeTrue();
        holiday.GetProperty("start").GetDateTimeOffset().Should().Be(day);

        // Someone else's event can be neither seen nor changed.
        using var jonas = await Client("jonas@acme.test");
        (await Data(await jonas.GetAsync(Range(day.AddDays(-1), day.AddDays(2))))).EnumerateArray()
            .Should().NotContain(e => e.GetProperty("summary").GetString() == "Christmas Eve");
        (await jonas.DeleteAsync($"/api/v1/calendar/events/{holiday.GetProperty("id").GetGuid()}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Free_busy_shows_times_without_details_and_only_inside_the_organisation()
    {
        using var joao = await Client("joao@acme.test");
        var day = new DateTimeOffset(2027, 1, 12, 0, 0, 0, TimeSpan.Zero);
        await Data(await joao.PostAsJsonAsync("/api/v1/calendar/events", new { summary = "Secret 1:1", start = day.AddHours(9), end = day.AddHours(10), allDay = false, timeZone = "UTC" }));
        await Data(await joao.PostAsJsonAsync("/api/v1/calendar/events", new { summary = "Overlap", start = day.AddHours(9.5), end = day.AddHours(11), allDay = false, timeZone = "UTC" }));
        await Data(await joao.PostAsJsonAsync("/api/v1/calendar/events", new { summary = "Daily", start = day.AddHours(14), end = day.AddHours(14.25), allDay = false, timeZone = "UTC",
            recurrenceRule = "FREQ=DAILY;COUNT=3" }));

        using var lucas = await Client("lucas@acme.test");
        var url = $"/api/v1/calendar/freebusy?address=JOAO@acme.test&address=someone@doitac.test&address=minh@bluemail.test&from={Uri.EscapeDataString(day.ToString("O"))}&to={Uri.EscapeDataString(day.AddDays(1).ToString("O"))}";
        var body = await (await lucas.GetAsync(url)).Content.ReadAsStringAsync();
        body.Should().NotContain("Secret").And.NotContain("Overlap");
        var list = JsonDocument.Parse(body).RootElement.GetProperty("data").EnumerateArray().ToList();
        var joaoBusy = list.Single(x => x.GetProperty("address").GetString() == "joao@acme.test");
        joaoBusy.GetProperty("known").GetBoolean().Should().BeTrue();
        joaoBusy.GetProperty("busy").EnumerateArray().Select(b => (b.GetProperty("start").GetDateTimeOffset(), b.GetProperty("end").GetDateTimeOffset()))
            .Should().Equal((day.AddHours(9), day.AddHours(11)), (day.AddHours(14), day.AddHours(14.25)));
        list.Single(x => x.GetProperty("address").GetString() == "someone@doitac.test").GetProperty("known").GetBoolean().Should().BeFalse();
        list.Single(x => x.GetProperty("address").GetString() == "minh@bluemail.test").GetProperty("known").GetBoolean().Should().BeFalse("another organisation");

        // BUG-744: someone without a mailbox here (no licence, or at another mail system) was "free" all day; nobody knows that.
        const string joaosBox = "UPDATE mail.mailboxes SET locked_at = {0} WHERE owner_id = (SELECT id FROM identity.users WHERE primary_email = 'joao@acme.test')";
        await stack.SqlAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, joaosBox, "now()"));
        try
        {
            (await Data(await lucas.GetAsync(url))).EnumerateArray().Single(x => x.GetProperty("address").GetString() == "joao@acme.test")
                .GetProperty("known").GetBoolean().Should().BeFalse("no mailbox in use here");
        }
        finally
        {
            await stack.SqlAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, joaosBox, "NULL"));
        }

        // An address left empty is bound as null: it was a 500 (BUG-487).
        (await lucas.GetAsync(url + "&address=%20&address=")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await lucas.GetAsync($"/api/v1/calendar/freebusy?address=joao@acme.test&from={Uri.EscapeDataString(day.ToString("O"))}&to={Uri.EscapeDataString(day.AddDays(40).ToString("O"))}"))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task An_assistant_opens_a_colleagues_mailbox_and_answers_a_meeting_for_them()
    {
        // P-MAIL-19: what an administrator lets a person do with a colleague's own mailbox, and nothing more.
        using var lucas = await Client("lucas@acme.test");
        using var priya = await Client("priya@acme.test");
        using var david = await Client("david@acme.test");
        var tag = Guid.NewGuid().ToString("N")[..6];
        var title = "Họp ban " + tag;
        var start = new DateTimeOffset(2027, 5, 18, 9, 0, 0, TimeSpan.Zero);
        await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = title, start, end = start.AddHours(1), allDay = false, timeZone = "UTC", attendees = new[] { new { name = "Priya", address = "priya@acme.test" } },
        }));
        var box = (await Data(await priya.GetAsync("/api/v1/mail/mailboxes")))[0].GetProperty("id").GetGuid();
        var invite = await LatestMessage(priya, "Invitation: " + title);
        async Task<HttpStatusCode> Opens() => (await david.GetAsync($"/api/v1/mail/messages/{invite}/invite?mailboxId={box}")).StatusCode;
        const string who = "(SELECT id FROM identity.users WHERE primary_email = '{0}')";
        var (owner, assistant) = (who.Replace("{0}", "priya@acme.test", StringComparison.Ordinal), who.Replace("{0}", "david@acme.test", StringComparison.Ordinal));
        try
        {
            (await Opens()).Should().Be(HttpStatusCode.NotFound, "nobody let David in");
            await stack.SqlAsync($"INSERT INTO identity.mailbox_delegates (owner_user_id, user_id, can_read, can_send_as, can_send_on_behalf, tenant_id) SELECT id, {assistant}, true, false, false, tenant_id FROM identity.users WHERE primary_email = 'priya@acme.test'");
            (await Opens()).Should().Be(HttpStatusCode.OK);
            (await Data(await david.GetAsync("/api/v1/mail/mailboxes"))).EnumerateArray().Single(b => b.GetProperty("id").GetGuid() == box).GetProperty("kind").GetString().Should().Be("delegated");
            (await david.PostAsJsonAsync($"/api/v1/mail/messages/{invite}/invite/respond?mailboxId={box}", new { response = "ACCEPTED" })).StatusCode
                .Should().Be(HttpStatusCode.Forbidden, "reading is not answering in someone's name");

            await stack.SqlAsync($"UPDATE identity.mailbox_delegates SET can_send_as = true WHERE owner_user_id = {owner}");
            var card = await Data(await david.PostAsJsonAsync($"/api/v1/mail/messages/{invite}/invite/respond?mailboxId={box}", new { response = "ACCEPTED" }));
            card.GetProperty("myResponse").GetString().Should().Be("ACCEPTED");
            async Task<string?> Mine(HttpClient c) => (await Data(await c.GetAsync(Range(start, start.AddDays(1))))).EnumerateArray()
                .Where(e => e.GetProperty("summary").GetString() == title).Select(e => e.GetProperty("myResponse").GetString()).SingleOrDefault();
            (await Mine(priya), await Mine(david)).Should().Be(("ACCEPTED", null), "the meeting is Priya's, in Priya's calendar");
            (await Data(await lucas.GetAsync(Range(start, start.AddDays(1))))).EnumerateArray().Single(e => e.GetProperty("summary").GetString() == title)
                .GetProperty("attendees").EnumerateArray().Single(a => a.GetProperty("address").GetString() == "priya@acme.test").GetProperty("response").GetString()
                .Should().Be("ACCEPTED", "the answer is Priya's");

            await stack.SqlAsync($"UPDATE mail.mailboxes SET locked_at = now() WHERE owner_id = {owner}");
            (await Opens()).Should().Be(HttpStatusCode.NotFound, "a mailbox its owner may not use is closed to others too");
            (await Data(await david.GetAsync("/api/v1/mail/mailboxes"))).EnumerateArray().Should().NotContain(b => b.GetProperty("id").GetGuid() == box);
        }
        finally
        {
            await stack.SqlAsync($"UPDATE mail.mailboxes SET locked_at = NULL WHERE owner_id = {owner}; DELETE FROM identity.mailbox_delegates WHERE owner_user_id = {owner}");
        }
    }

    [Fact]
    public async Task Tasks_and_shares_go_to_colleagues_who_can_open_them_also_by_an_alias()
    {
        // BUG-745: a task given to someone without a mailbox here was never seen by anybody, and a colleague's alias was "not found".
        var tag = Guid.NewGuid().ToString("N")[..8];
        var alias = $"giao-{tag}@acme.test";
        using var lucas = await Client("lucas@acme.test");
        const string box = "UPDATE mail.mailboxes SET locked_at = {0} WHERE owner_id = (SELECT id FROM identity.users WHERE primary_email = 'priya@acme.test')";
        async Task Lock(bool on) => await stack.SqlAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, box, on ? "now()" : "NULL"));
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            var u = await db.Users.IgnoreQueryFilters().SingleAsync(x => x.PrimaryEmail == "priya@acme.test");
            db.UserAliases.Add(new BlueMail.Domain.Identity.UserAlias { Id = Guid.NewGuid(), TenantId = u.TenantId, UserId = u.Id, Email = alias });
            await db.SaveChangesAsync();
        }

        async Task<HttpResponseMessage> Assign(string to)
        {
            var id = (await Data(await lucas.PostAsJsonAsync("/api/v1/tasks", new { title = "Việc " + tag }))).GetProperty("id").GetGuid();
            return await lucas.PostAsJsonAsync($"/api/v1/tasks/{id}/assign", new { email = to });
        }

        Task<HttpResponseMessage> ShareCalendar(string permission) => lucas.PutAsJsonAsync("/api/v1/calendar/shares", new { email = alias, permission });
        Task<HttpResponseMessage> ShareContacts(bool shared) => lucas.PutAsJsonAsync("/api/v1/contacts/shares", new { email = alias, shared });
        try
        {
            await Lock(true);
            foreach (var refused in new[] { await Assign("priya@acme.test"), await ShareCalendar("VIEW"), await ShareContacts(true) })
            {
                refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
                (await refused.Content.ReadAsStringAsync()).Should().Contain("colleague_without_mailbox");
            }

            await Lock(false);
            foreach (var done in new[] { await Assign(alias), await ShareCalendar("VIEW"), await ShareContacts(true) })
            {
                done.StatusCode.Should().Be(HttpStatusCode.OK, await done.Content.ReadAsStringAsync());
            }

            await Lock(true); // what was shared can be taken back all the same
            (await ShareCalendar("NONE")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await ShareContacts(false)).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            await Lock(false);
            await stack.SqlAsync($"DELETE FROM identity.user_aliases WHERE email = '{alias}'; DELETE FROM cal.tasks WHERE title = 'Việc {tag}'");
        }
    }

    [Fact]
    public async Task Sharing_a_calendar_to_view_or_edit_and_stopping()
    {
        using var sofia = await Client("sofia@acme.test");
        using var tomas = await Client("tomas@acme.test");
        var tomasId = (await Data(await tomas.GetAsync("/api/v1/me"))).GetProperty("id").GetGuid();
        var sofiaId = (await Data(await sofia.GetAsync("/api/v1/me"))).GetProperty("id").GetGuid();
        var day = new DateTimeOffset(2027, 2, 3, 0, 0, 0, TimeSpan.Zero);
        var title = "Dentist " + Guid.NewGuid().ToString("N")[..5];
        await Data(await sofia.PostAsJsonAsync("/api/v1/calendar/events", new { summary = title, start = day.AddHours(15), end = day.AddHours(16), allDay = false, timeZone = "UTC" }));
        var range = Range(day, day.AddDays(1));

        // Not shared: tomas cannot open it (looks like "not found").
        (await tomas.GetAsync(range + $"&owner={sofiaId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // VIEW: tomas sees the details but cannot add.
        var shares = await Data(await sofia.PutAsJsonAsync("/api/v1/calendar/shares", new { email = "TOMAS@acme.test", permission = "VIEW" }));
        shares.GetProperty("mine").EnumerateArray().Should().ContainSingle(x => x.GetProperty("userId").GetGuid() == tomasId && x.GetProperty("permission").GetString() == "VIEW");
        (await Data(await tomas.GetAsync("/api/v1/calendar/shares"))).GetProperty("withMe").EnumerateArray().Should().Contain(x => x.GetProperty("userId").GetGuid() == sofiaId);
        (await Data(await tomas.GetAsync(range + $"&owner={sofiaId}"))).EnumerateArray().Should().Contain(e => e.GetProperty("summary").GetString() == title);
        (await tomas.PostAsJsonAsync($"/api/v1/calendar/events?owner={sofiaId}", new { summary = "x", start = day.AddHours(9), end = day.AddHours(10), allDay = false }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);

        // EDIT: tomas adds to sofia's calendar, but not a meeting with guests.
        await Data(await sofia.PutAsJsonAsync("/api/v1/calendar/shares", new { email = "tomas@acme.test", permission = "EDIT" }));
        var added = await Data(await tomas.PostAsJsonAsync($"/api/v1/calendar/events?owner={sofiaId}", new { summary = "Booked by Tomas", start = day.AddHours(9), end = day.AddHours(10), allDay = false, timeZone = "UTC" }));
        (await Data(await sofia.GetAsync(range))).EnumerateArray().Should().Contain(e => e.GetProperty("summary").GetString() == "Booked by Tomas");
        (await tomas.PostAsJsonAsync($"/api/v1/calendar/events?owner={sofiaId}", new { summary = "m", start = day.AddHours(11), end = day.AddHours(12), allDay = false,
            attendees = new[] { new { address = "jonas@acme.test" } } })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Data(await tomas.DeleteAsync($"/api/v1/calendar/events/{added.GetProperty("id").GetGuid()}?owner={sofiaId}"))).GetBoolean().Should().BeTrue();

        // BUG-415: "Open this occurrence" of Sofia's weekly meeting sent a new invitation from her to every guest, as often as asked.
        var meeting = (await Data(await sofia.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = "Weekly " + title, start = day.AddHours(13), end = day.AddHours(14), allDay = false, timeZone = "UTC", recurrenceRule = "FREQ=WEEKLY;COUNT=4",
            attendees = new[] { new { address = "jonas@acme.test" } },
        }))).GetProperty("id").GetGuid();
        var at = Uri.EscapeDataString(day.AddDays(7).AddHours(13).ToString("O"));
        (await tomas.PutAsJsonAsync($"/api/v1/calendar/events/{meeting}?owner={sofiaId}&occurrence={at}", new
        {
            summary = "Moved", start = day.AddDays(7).AddHours(15), end = day.AddDays(7).AddHours(16), allDay = false, timeZone = "UTC",
        })).StatusCode.Should().Be(HttpStatusCode.BadRequest, "a meeting with guests stays with its organizer");
        (await Data(await sofia.DeleteAsync($"/api/v1/calendar/events/{meeting}"))).GetBoolean().Should().BeTrue();

        // A private event of Sofia's: Tomas sees only the time, so he neither changes nor deletes it (BUG-194).
        var secret = (await Data(await sofia.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = "Private " + title, start = day.AddHours(17), end = day.AddHours(18), allDay = false, timeZone = "UTC", @private = true,
        }))).GetProperty("id").GetGuid();
        (await tomas.PutAsJsonAsync($"/api/v1/calendar/events/{secret}?owner={sofiaId}", new { summary = "Moved", start = day.AddHours(7), end = day.AddHours(8), allDay = false, timeZone = "UTC" }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await tomas.DeleteAsync($"/api/v1/calendar/events/{secret}?owner={sofiaId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Data(await sofia.GetAsync(range))).EnumerateArray().Should().ContainSingle(e => e.GetProperty("id").GetGuid() == secret && e.GetProperty("summary").GetString() == "Private " + title);
        (await Data(await tomas.GetAsync(range + $"&owner={sofiaId}"))).EnumerateArray().Single(e => e.GetProperty("id").GetGuid() == secret)
            .GetProperty("uid").GetString().Should().BeEmpty("the time only: not the meeting's UID either (BUG-416)");

        // Stop sharing: closed again; nobody outside the organisation can be given access.
        await Data(await sofia.PutAsJsonAsync("/api/v1/calendar/shares", new { email = "tomas@acme.test", permission = "NONE" }));
        (await tomas.GetAsync(range + $"&owner={sofiaId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await sofia.PutAsJsonAsync("/api/v1/calendar/shares", new { email = "minh@bluemail.test", permission = "VIEW" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        await using (var scope = stack.ApiScope())
        {
            // BUG-523: who let whom into a calendar was in no log.
            (await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().AuditLogs.IgnoreQueryFilters()
                    .Where(a => a.Action == "calendar.share" && a.UserId == sofiaId && a.EntityId == tomasId.ToString()).OrderByDescending(a => a.Id).Take(3).Select(a => a.NewValue).ToListAsync())
                .Select(v => JsonDocument.Parse(v!).RootElement.GetProperty("permission").GetString()).Should().Equal("NONE", "EDIT", "VIEW");
        }

        (await sofia.PutAsJsonAsync("/api/v1/calendar/shares", new { email = "sofia@acme.test", permission = "VIEW" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task A_calendar_view_returns_a_bounded_number_of_occurrences_and_text()
    {
        // BUG-374: a view expanded every series without a total: each series up to 1000 occurrences with its notes, 5000 series
        // made one answer of millions of occurrences.
        Guid tenant;
        await using (var scope = stack.ApiScope())
        {
            tenant = await scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>().Users.IgnoreQueryFilters()
                .Where(u => u.PrimaryEmail == "priya@acme.test").Select(u => u.TenantId).SingleAsync();
        }

        var email = "view-" + Guid.NewGuid().ToString("N")[..8] + "@acme.test";
        var sub = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(sub.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        var start = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(1), TimeSpan.Zero);
        for (var i = 0; i < 6; i++) // a series expands to at most 1000 occurrences; six of them pass the view's bounds
        await Data(await api.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = "Hourly", description = new string('d', 1000), start, end = start.AddMinutes(30), allDay = false, timeZone = "UTC", recurrenceRule = "FREQ=HOURLY",
        }));

        var view = (await Data(await api.GetAsync(Range(start, start.AddDays(300))))).EnumerateArray().ToList();
        view.Should().HaveCountLessThanOrEqualTo(BlueMail.Application.Features.Calendar.CalendarLimits.MaxViewOccurrences).And.NotBeEmpty();
        view.Sum(o => o.GetProperty("description").GetString()?.Length ?? 0).Should().BeLessThanOrEqualTo(BlueMail.Application.Features.Calendar.CalendarLimits.MaxViewChars);
        view[0].GetProperty("start").GetDateTimeOffset().Should().Be(start, "the earliest occurrences are kept");
    }

    [Fact]
    public async Task A_published_calendar_serves_a_bounded_amount_of_text()
    {
        // BUG-372: a feed served up to 5000 events with 8000-character notes (about 48 MB, held twice in memory) to anyone with
        // the link, 600 times a minute: a few calls at once took the API past its memory.
        Guid tenant;
        await using (var scope = stack.ApiScope())
        {
            tenant = await scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>().Users.IgnoreQueryFilters()
                .Where(u => u.PrimaryEmail == "priya@acme.test").Select(u => u.TenantId).SingleAsync();
        }

        var email = "feed-" + Guid.NewGuid().ToString("N")[..8] + "@acme.test";
        var sub = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(sub.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        (await api.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        var max = BlueMail.Application.Features.Calendar.CalendarFeedRules.MaxFeedChars;
        var notes = new string('n', 7900);
        var count = max / notes.Length + 50;
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            var user = await db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == email).Select(u => u.Id).SingleAsync();
            var start = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(1), TimeSpan.Zero);
            db.CalendarItems.AddRange(Enumerable.Range(0, count).Select(i => new BlueMail.Domain.Calendar.CalendarItem
            {
                Id = Guid.NewGuid(), TenantId = tenant, UserId = user, Uid = $"{Guid.NewGuid():N}@feed.test", Summary = "Event " + i,
                Description = notes, StartAt = start.AddHours(i), EndAt = start.AddHours(i).AddMinutes(30), TimeZone = "UTC",
            }));
            await db.SaveChangesAsync();
            await db.Policies.IgnoreQueryFilters().Where(p => p.TenantId == tenant && p.OrgUnitId == null && p.Key == "calendar_publishing_details").ExecuteDeleteAsync();
            db.Policies.Add(new BlueMail.Domain.Tenants.Policy { TenantId = tenant, Key = "calendar_publishing_details", Value = "true" });
            await db.SaveChangesAsync();
        }

        try
        {
            var published = await CountAudit("calendar.publish");
            var full = await Data(await api.PutAsJsonAsync("/api/v1/calendar/feed", new { detail = "FULL" }));
            (await CountAudit("calendar.publish")).Should().Be(published + 1, "a link anyone can read with is recorded (BUG-405)");
            using var anon = stack.Api.CreateClient();
            var ics = await anon.GetStringAsync(new Uri(full.GetProperty("url").GetString()!).PathAndQuery);
            ics.Should().Contain("SUMMARY:Event 0", "the first events are served");
            ics.Length.Should().BeLessThan(max + max / 4, "the text of the events is bounded");
            ics.Should().NotContain($"SUMMARY:Event {count - 1}\r\n");

            // BUG-373: "E-mail Calendar" built the same file (up to 2000 events) for the signed-in person, as often as asked.
            var from = Uri.EscapeDataString(DateTimeOffset.UtcNow.ToString("O"));
            var to = Uri.EscapeDataString(DateTimeOffset.UtcNow.AddDays(60).ToString("O"));
            var exported = await (await api.GetAsync($"/api/v1/calendar/export.ics?from={from}&to={to}&detail=FULL")).Content.ReadAsStringAsync();
            exported.Should().Contain("SUMMARY:Event 0");
            exported.Length.Should().BeLessThan(max + max / 4, "the text of the events is bounded");
        }
        finally
        {
            await using var scope = stack.ApiScope();
            await scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>().Policies.IgnoreQueryFilters()
                .Where(p => p.TenantId == tenant && p.OrgUnitId == null && p.Key == "calendar_publishing_details").ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task Published_calendar_link_serves_ics_and_can_be_replaced_or_removed()
    {
        using var priya = await Client("priya@acme.test");
        var day = DateTimeOffset.UtcNow.Date.AddDays(3);
        var title = "Board prep " + Guid.NewGuid().ToString("N")[..5];
        var boardUid = (await Data(await priya.PostAsJsonAsync("/api/v1/calendar/events", new { summary = title, location = "Room 9", start = new DateTimeOffset(day.AddHours(9), TimeSpan.Zero),
            end = new DateTimeOffset(day.AddHours(10), TimeSpan.Zero), allDay = false, timeZone = "Asia/Kolkata", recurrenceRule = "FREQ=WEEKLY;COUNT=3" }))).GetProperty("uid").GetString()!;

        var busy = await Data(await priya.PutAsJsonAsync("/api/v1/calendar/feed", new { detail = "BUSY" }));
        var busyUrl = new Uri(busy.GetProperty("url").GetString()!);
        (await Data(await priya.GetAsync("/api/v1/calendar/feed"))).GetProperty("url").ValueKind.Should().Be(JsonValueKind.Null, "the link is shown once");

        using var anon = stack.Api.CreateClient();
        var res = await anon.GetAsync(busyUrl.PathAndQuery);
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        res.Content.Headers.ContentType!.MediaType.Should().Be("text/calendar");
        var ics = await res.Content.ReadAsStringAsync();
        ics.Should().Contain("METHOD:PUBLISH").And.Contain("SUMMARY:Busy").And.Contain("RRULE:FREQ=WEEKLY;COUNT=3").And.Contain("TZID:Asia/Kolkata")
            .And.NotContain(title).And.NotContain("Room 9").And.NotContain("ATTENDEE");
        ics.Should().NotContain(boardUid, "a busy time carries no handle on the meeting (BUG-416)");

        // BUG-345: details go out only when the organisation allows them (free/busy by default, as Microsoft 365).
        static IEnumerable<string?> Allowed(JsonElement f) => f.GetProperty("allowed").EnumerateArray().Select(x => x.GetString());
        Allowed(await Data(await priya.GetAsync("/api/v1/calendar/feed"))).Should().Equal("BUSY");
        (await priya.PutAsJsonAsync("/api/v1/calendar/feed", new { detail = "FULL" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await anon.GetAsync(busyUrl.PathAndQuery)).StatusCode.Should().Be(HttpStatusCode.OK, "a refused publish leaves the link as it was");
        Guid tenant;
        await using (var scope = stack.ApiScope())
        {
            tenant = await scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>().Users.IgnoreQueryFilters()
                .Where(u => u.PrimaryEmail == "priya@acme.test").Select(u => u.TenantId).SingleAsync();
        }

        async Task Policy(string key, string? value)
        {
            await using var scope = stack.ApiScope();
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            await db.Policies.IgnoreQueryFilters().Where(p => p.TenantId == tenant && p.OrgUnitId == null && p.Key == key).ExecuteDeleteAsync();
            if (value is not null)
            {
                db.Policies.Add(new BlueMail.Domain.Tenants.Policy { TenantId = tenant, Key = key, Value = value });
                await db.SaveChangesAsync();
            }
        }

        await Policy("calendar_publishing_details", "true");
        try
        {
            // A FULL link replaces the old one; the old one stops working.
            // BUG-720: what is shown as free was left out of the link with all details too.
            await Data(await priya.PostAsJsonAsync("/api/v1/calendar/events", new { summary = title + " free", start = new DateTimeOffset(day.AddHours(12), TimeSpan.Zero),
                end = new DateTimeOffset(day.AddHours(13), TimeSpan.Zero), allDay = false, timeZone = "UTC", showAs = "FREE" }));
            var full = await Data(await priya.PutAsJsonAsync("/api/v1/calendar/feed", new { detail = "FULL" }));
            (await anon.GetStringAsync(new Uri(full.GetProperty("url").GetString()!).PathAndQuery)).Should().Contain($"SUMMARY:{title} free");
            Allowed(full).Should().Equal("BUSY", "FULL");
            (await anon.GetAsync(busyUrl.PathAndQuery)).StatusCode.Should().Be(HttpStatusCode.NotFound);
            var fullPath = new Uri(full.GetProperty("url").GetString()!).PathAndQuery;
            var fullIcs = await anon.GetStringAsync(fullPath);
            fullIcs.Should().Contain("SUMMARY:" + title).And.Contain("LOCATION:Room 9");
            BlueMail.Application.Features.Calendar.ICalendar.Parse(fullIcs)!.Summary.Should().Be(title);

            // The organisation narrows it later: the link made before follows the policy of now.
            await Policy("calendar_publishing_details", "false");
            (await anon.GetStringAsync(fullPath)).Should().Contain("SUMMARY:Busy").And.NotContain(title).And.NotContain("Room 9");
            await Policy("calendar_publishing", "false");
            (await anon.GetAsync(fullPath)).StatusCode.Should().Be(HttpStatusCode.NotFound);
            Allowed(await Data(await priya.GetAsync("/api/v1/calendar/feed"))).Should().BeEmpty();
            (await priya.PutAsJsonAsync("/api/v1/calendar/feed", new { detail = "BUSY" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            await Policy("calendar_publishing", null);
            (await anon.GetAsync(fullPath)).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        finally
        {
            await Policy("calendar_publishing_details", null);
            await Policy("calendar_publishing", null);
        }

        var last = await Data(await priya.PutAsJsonAsync("/api/v1/calendar/feed", new { detail = "BUSY" }));
        await Data(await priya.PutAsJsonAsync("/api/v1/calendar/feed", new { detail = (string?)null }));
        (await anon.GetAsync(new Uri(last.GetProperty("url").GetString()!).PathAndQuery)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await anon.GetAsync("/api/v1/calendar/feed/not-a-real-token-at-all-xxxxxxxx.ics")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // "E-mail Calendar": the signed-in user's days as a file (busy only or full), limited range, never anonymous.
        string Export(DateTime from, DateTime to, string detail) =>
            $"/api/v1/calendar/export.ics?from={Uri.EscapeDataString(new DateTimeOffset(from, TimeSpan.Zero).ToString("O"))}&to={Uri.EscapeDataString(new DateTimeOffset(to, TimeSpan.Zero).ToString("O"))}&detail={detail}";
        var exported = await priya.GetAsync(Export(day, day.AddDays(1), "BUSY"));
        exported.StatusCode.Should().Be(HttpStatusCode.OK);
        exported.Content.Headers.ContentType!.MediaType.Should().Be("text/calendar");
        (await exported.Content.ReadAsStringAsync()).Should().Contain("SUMMARY:Busy").And.NotContain(title);
        (await priya.GetStringAsync(Export(day, day.AddDays(1), "FULL"))).Should().Contain("SUMMARY:" + title).And.Contain("LOCATION:Room 9");
        (await priya.GetStringAsync(Export(day.AddDays(30), day.AddDays(31), "FULL"))).Should().NotContain(title, "outside the chosen days");
        (await priya.GetAsync(Export(day, day.AddDays(90), "FULL"))).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await anon.GetAsync(Export(day, day.AddDays(1), "FULL"))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        using var amara = await Client("amara@acme.test");
        (await amara.GetStringAsync(Export(day, day.AddDays(1), "FULL"))).Should().NotContain(title, "only one's own calendar");
    }

    [Fact]
    public async Task Show_as_free_does_not_block_time_and_private_events_show_only_their_time_to_others()
    {
        using var sofia = await Client("sofia@acme.test");
        using var tomas = await Client("tomas@acme.test");
        var sofiaId = (await Data(await sofia.GetAsync("/api/v1/me"))).GetProperty("id").GetGuid();
        var day = new DateTimeOffset(2027, 3, 9, 0, 0, 0, TimeSpan.Zero);
        var tag = Guid.NewGuid().ToString("N")[..5];
        (await sofia.PostAsJsonAsync("/api/v1/calendar/events", new { summary = "x", start = day.AddHours(8), end = day.AddHours(9), allDay = false, showAs = "LAZY" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var free = await Data(await sofia.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = "Lunch " + tag, start = day.AddHours(12), end = day.AddHours(13), allDay = false, timeZone = "UTC", showAs = "FREE",
        }));
        free.GetProperty("showAs").GetString().Should().Be("FREE");
        await Data(await sofia.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = "Doctor " + tag, location = "Clinic", description = "Blood test", start = day.AddHours(15), end = day.AddHours(16), allDay = false,
            timeZone = "UTC", showAs = "OOF", @private = true,
        }));

        // Free/busy: the free lunch is not busy, the private appointment is.
        var url = $"/api/v1/calendar/freebusy?address=sofia@acme.test&from={Uri.EscapeDataString(day.ToString("O"))}&to={Uri.EscapeDataString(day.AddDays(1).ToString("O"))}";
        var busy = (await Data(await tomas.GetAsync(url))).EnumerateArray().Single().GetProperty("busy").EnumerateArray()
            .Select(b => b.GetProperty("start").GetDateTimeOffset()).ToList();
        busy.Should().Contain(day.AddHours(15)).And.NotContain(day.AddHours(12));

        // A colleague with a VIEW share sees when, not what.
        await Data(await sofia.PutAsJsonAsync("/api/v1/calendar/shares", new { email = "tomas@acme.test", permission = "VIEW" }));
        var range = Range(day, day.AddDays(1)) + $"&owner={sofiaId}";
        var body = await (await tomas.GetAsync(range)).Content.ReadAsStringAsync();
        body.Should().NotContain("Doctor").And.NotContain("Clinic").And.NotContain("Blood test").And.Contain("Lunch " + tag);
        var hidden = JsonDocument.Parse(body).RootElement.GetProperty("data").EnumerateArray().Single(e => e.GetProperty("private").GetBoolean());
        hidden.GetProperty("summary").GetString().Should().BeEmpty();
        hidden.GetProperty("showAs").GetString().Should().Be("OOF");

        // The owner still sees everything.
        (await (await sofia.GetAsync(Range(day, day.AddDays(1)))).Content.ReadAsStringAsync()).Should().Contain("Doctor " + tag).And.Contain("Clinic");
        await Data(await sofia.PutAsJsonAsync("/api/v1/calendar/shares", new { email = "tomas@acme.test", permission = "NONE" }));
    }

    [Fact]
    public async Task A_meeting_a_guest_marked_private_stays_private_when_the_organizer_changes_it()
    {
        // The organizer's next version made it public again: everybody the guest shares the calendar with read it.
        using var lucas = await Client("lucas@acme.test");
        using var sofia = await Client("sofia@acme.test");
        using var tomas = await Client("tomas@acme.test");
        var sofiaId = (await Data(await sofia.GetAsync("/api/v1/me"))).GetProperty("id").GetGuid();
        var title = "Quiet " + Guid.NewGuid().ToString("N")[..8];
        var start = new DateTimeOffset(2027, 4, 13, 9, 0, 0, TimeSpan.Zero);
        object Body(string location, bool hidden = false) => new
        {
            summary = title, location, start, end = start.AddHours(1), allDay = false, timeZone = "UTC", attendees = new[] { new { name = "Sofia", address = "sofia@acme.test" } }, @private = hidden,
        };
        async Task<JsonElement> Mine() => (await Data(await sofia.GetAsync(Range(start.AddDays(-1), start.AddDays(1))))).EnumerateArray().Single(e => e.GetProperty("summary").GetString() == title);
        var id = (await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", Body("Room 1")))).GetProperty("id").GetGuid();
        await Data(await sofia.PostAsJsonAsync($"/api/v1/mail/messages/{await LatestMessage(sofia, "Invitation: " + title)}/invite/respond", new { response = "ACCEPTED", sendReply = false }));
        (await Mine()).GetProperty("private").GetBoolean().Should().BeFalse();
        await Data(await sofia.PutAsJsonAsync($"/api/v1/calendar/events/{(await Mine()).GetProperty("id").GetGuid()}", Body("Room 1", hidden: true)));

        await Data(await lucas.PutAsJsonAsync($"/api/v1/calendar/events/{id}", Body("Room 2")));
        (await Mine()).GetProperty("location").GetString().Should().Be("Room 2");
        (await Mine()).GetProperty("private").GetBoolean().Should().BeTrue();
        await Data(await sofia.PutAsJsonAsync("/api/v1/calendar/shares", new { email = "tomas@acme.test", permission = "VIEW" }));
        try
        {
            (await (await tomas.GetAsync(Range(start.AddDays(-1), start.AddDays(1)) + $"&owner={sofiaId}")).Content.ReadAsStringAsync()).Should().NotContain(title).And.NotContain("Room 2");
        }
        finally
        {
            await Data(await sofia.PutAsJsonAsync("/api/v1/calendar/shares", new { email = "tomas@acme.test", permission = "NONE" }));
        }
    }

    [Fact]
    public async Task A_guest_proposes_a_new_time_and_the_organizer_accepts_it()
    {
        using var lucas = await Client("lucas@acme.test");
        using var priya = await Client("priya@acme.test");
        var title = "Budget review " + Guid.NewGuid().ToString("N")[..6];
        var start = new DateTimeOffset(2027, 4, 6, 9, 0, 0, TimeSpan.Zero);
        var created = await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = title, start, end = start.AddHours(1), allDay = false, timeZone = "UTC",
            attendees = new[] { new { name = "Priya", address = "priya@acme.test" } },
        }));
        var id = created.GetProperty("id").GetGuid();

        // Priya: "Tentative and propose new time" 14:00-15:00; a series or a broken time is refused.
        var invite = await LatestMessage(priya, "Invitation: " + title);
        (await priya.PostAsJsonAsync($"/api/v1/mail/messages/{invite}/invite/respond",
            new { response = "ACCEPTED", proposedStart = start.AddHours(5), proposedEnd = start.AddHours(6) })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await priya.PostAsJsonAsync($"/api/v1/mail/messages/{invite}/invite/respond",
            new { response = "TENTATIVE", proposedStart = start.AddHours(6), proposedEnd = start.AddHours(5) })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await Data(await priya.PostAsJsonAsync($"/api/v1/mail/messages/{invite}/invite/respond",
            new { response = "TENTATIVE", proposedStart = start.AddHours(5), proposedEnd = start.AddHours(6) }));

        // Lucas opens the proposal: who, when, not yet accepted; his event shows Priya as tentative.
        var counter = await LatestMessage(lucas, "New time proposed: " + title);
        var card = await Data(await lucas.GetAsync($"/api/v1/mail/messages/{counter}/invite"));
        card.GetProperty("method").GetString().Should().Be("COUNTER");
        card.GetProperty("proposedBy").GetProperty("address").GetString().Should().Be("priya@acme.test");
        card.GetProperty("start").GetDateTimeOffset().Should().Be(start.AddHours(5));
        card.GetProperty("proposalAccepted").GetBoolean().Should().BeFalse();
        card.GetProperty("canRespond").GetBoolean().Should().BeFalse();
        var his = (await Data(await lucas.GetAsync(Range(start.AddDays(-1), start.AddDays(1))))).EnumerateArray().Single(e => e.GetProperty("id").GetGuid() == id);
        his.GetProperty("attendees")[0].GetProperty("response").GetString().Should().Be("TENTATIVE");

        // Only the organizer can accept; accepting moves the meeting and sends the update.
        (await priya.PostAsync($"/api/v1/mail/messages/{counter}/invite/accept-proposal", null)).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var accepted = await Data(await lucas.PostAsync($"/api/v1/mail/messages/{counter}/invite/accept-proposal", null));
        accepted.GetProperty("proposalAccepted").GetBoolean().Should().BeTrue();
        his = (await Data(await lucas.GetAsync(Range(start.AddDays(-1), start.AddDays(1))))).EnumerateArray().Single(e => e.GetProperty("id").GetGuid() == id);
        his.GetProperty("start").GetDateTimeOffset().Should().Be(start.AddHours(5));
        his.GetProperty("end").GetDateTimeOffset().Should().Be(start.AddHours(6));

        // Priya gets the updated invitation at the new time (a second accept does not send again).
        await Data(await lucas.PostAsync($"/api/v1/mail/messages/{counter}/invite/accept-proposal", null));
        var list = await Data(await priya.GetAsync("/api/v1/mail/conversations?view=all&limit=100&threads=false"));
        list.GetProperty("items").EnumerateArray().Count(c => c.GetProperty("subject").GetString() == "Invitation: " + title).Should().Be(2);
        var update = await LatestMessage(priya, "Invitation: " + title);
        (await Data(await priya.GetAsync($"/api/v1/mail/messages/{update}/invite"))).GetProperty("start").GetDateTimeOffset().Should().Be(start.AddHours(5));
    }

    [Fact]
    public async Task The_organizer_declines_a_proposed_time_and_the_guest_is_told()
    {
        using var lucas = await Client("lucas@acme.test");
        using var priya = await Client("priya@acme.test");
        var title = "Roadmap " + Guid.NewGuid().ToString("N")[..6];
        var start = new DateTimeOffset(2027, 5, 4, 9, 0, 0, TimeSpan.Zero);
        var created = await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = title, start, end = start.AddHours(1), allDay = false, timeZone = "UTC",
            attendees = new[] { new { name = "Priya", address = "priya@acme.test" } },
        }));
        var id = created.GetProperty("id").GetGuid();
        var invite = await LatestMessage(priya, "Invitation: " + title);
        await Data(await priya.PostAsJsonAsync($"/api/v1/mail/messages/{invite}/invite/respond",
            new { response = "TENTATIVE", proposedStart = start.AddHours(5), proposedEnd = start.AddHours(6) }));
        var counter = await LatestMessage(lucas, "New time proposed: " + title);

        // Only the organizer can decline; declining keeps the meeting where it was and marks the proposal.
        (await priya.PostAsJsonAsync($"/api/v1/mail/messages/{counter}/invite/decline-proposal", new { comment = "x" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await lucas.PostAsJsonAsync($"/api/v1/mail/messages/{invite}/invite/decline-proposal", new { })).StatusCode.Should().Be(HttpStatusCode.NotFound,
            "lucas has no copy of priya's invitation");
        var declined = await Data(await lucas.PostAsJsonAsync($"/api/v1/mail/messages/{counter}/invite/decline-proposal", new { comment = "Buổi chiều kín lịch rồi." }));
        declined.GetProperty("proposalDeclined").GetBoolean().Should().BeTrue();
        declined.GetProperty("proposalAccepted").GetBoolean().Should().BeFalse();
        (await Data(await lucas.GetAsync($"/api/v1/mail/messages/{counter}/invite"))).GetProperty("proposalDeclined").GetBoolean().Should().BeTrue();
        var his = (await Data(await lucas.GetAsync(Range(start.AddDays(-1), start.AddDays(1))))).EnumerateArray().Single(e => e.GetProperty("id").GetGuid() == id);
        his.GetProperty("start").GetDateTimeOffset().Should().Be(start);

        // Priya gets one DECLINECOUNTER (declining twice sends nothing more), with Lucas's note.
        await Data(await lucas.PostAsJsonAsync($"/api/v1/mail/messages/{counter}/invite/decline-proposal", new { }));
        var list = await Data(await priya.GetAsync("/api/v1/mail/conversations?view=all&limit=100&threads=false"));
        list.GetProperty("items").EnumerateArray().Count(c => c.GetProperty("subject").GetString() == "New time declined: " + title).Should().Be(1);
        var answer = await LatestMessage(priya, "New time declined: " + title);
        var card = await Data(await priya.GetAsync($"/api/v1/mail/messages/{answer}/invite"));
        card.GetProperty("method").GetString().Should().Be("DECLINECOUNTER");
        card.GetProperty("summary").GetString().Should().Be(title, "the answer names no summary: the card shows priya's copy of the meeting");
        card.GetProperty("start").GetDateTimeOffset().Should().Be(start);
        card.GetProperty("canRespond").GetBoolean().Should().BeFalse();
        var text = await Data(await priya.GetAsync($"/api/v1/mail/messages/{answer}/body"));
        text.GetRawText().Should().Contain("Buổi chiều kín lịch rồi.");
    }

    [Fact]
    public async Task A_guest_proposes_a_new_time_for_one_meeting_of_a_series()
    {
        using var lucas = await Client("lucas@acme.test");
        using var priya = await Client("priya@acme.test");
        var title = "Standup " + Guid.NewGuid().ToString("N")[..6];
        var start = new DateTimeOffset(2027, 5, 3, 9, 0, 0, TimeSpan.Zero);
        await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = title, start, end = start.AddMinutes(30), allDay = false, timeZone = "UTC", recurrenceRule = "FREQ=DAILY;COUNT=5",
            attendees = new[] { new { name = "Priya", address = "priya@acme.test" } },
        }));

        // Outlook proposes for one occurrence: without a day, or on a day without a meeting, it is refused.
        var invite = await LatestMessage(priya, "Invitation: " + title);
        var wednesday = start.AddDays(2);
        (await priya.PostAsJsonAsync($"/api/v1/mail/messages/{invite}/invite/respond",
            new { response = "TENTATIVE", proposedStart = wednesday.AddHours(5), proposedEnd = wednesday.AddHours(6) })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await priya.PostAsJsonAsync($"/api/v1/mail/messages/{invite}/invite/respond",
            new { response = "TENTATIVE", proposedStart = wednesday.AddHours(5), proposedEnd = wednesday.AddHours(6), occurrenceDate = "2027-05-20" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await priya.PostAsJsonAsync($"/api/v1/mail/messages/{invite}/invite/respond",
            new { response = "ACCEPTED", occurrenceDate = "2027-05-05" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await Data(await priya.PostAsJsonAsync($"/api/v1/mail/messages/{invite}/invite/respond",
            new { response = "TENTATIVE", proposedStart = wednesday.AddHours(5), proposedEnd = wednesday.AddHours(6), occurrenceDate = "2027-05-05" }));

        // Lucas sees which meeting the proposal is for.
        var counter = await LatestMessage(lucas, "New time proposed: " + title);
        var card = await Data(await lucas.GetAsync($"/api/v1/mail/messages/{counter}/invite"));
        card.GetProperty("method").GetString().Should().Be("COUNTER");
        card.GetProperty("occurrence").GetDateTimeOffset().Should().Be(wednesday);
        card.GetProperty("start").GetDateTimeOffset().Should().Be(wednesday.AddHours(5));
        card.GetProperty("proposalAccepted").GetBoolean().Should().BeFalse();

        // Accepting moves that meeting only; the other days keep their time.
        var accepted = await Data(await lucas.PostAsync($"/api/v1/mail/messages/{counter}/invite/accept-proposal", null));
        accepted.GetProperty("proposalAccepted").GetBoolean().Should().BeTrue();
        var week = (await Data(await lucas.GetAsync(Range(start, start.AddDays(7))))).EnumerateArray()
            .Where(e => e.GetProperty("summary").GetString() == title).Select(e => e.GetProperty("start").GetDateTimeOffset()).Order().ToList();
        week.Should().Equal(start, start.AddDays(1), wednesday.AddHours(5), start.AddDays(3), start.AddDays(4));

        // Priya gets one mail about the moved meeting (BUG-1027); accepting again sends nothing.
        await Data(await lucas.PostAsync($"/api/v1/mail/messages/{counter}/invite/accept-proposal", null));
        var list = await Data(await priya.GetAsync("/api/v1/mail/conversations?view=all&limit=100&threads=false"));
        list.GetProperty("items").EnumerateArray().Count(c => c.GetProperty("subject").GetString() == "Invitation: " + title).Should().Be(2);
    }

    [Fact]
    public async Task Lunar_dates_for_the_calendar_view()
    {
        using var sofia = await Client("sofia@acme.test");
        var days = (await Data(await sofia.GetAsync("/api/v1/calendar/lunar?from=2026-02-16&to=2026-02-18"))).EnumerateArray().ToList();
        days.Select(d => (d.GetProperty("date").GetString(), d.GetProperty("day").GetInt32(), d.GetProperty("month").GetInt32()))
            .Should().Equal(("2026-02-16", 29, 12), ("2026-02-17", 1, 1), ("2026-02-18", 2, 1));
        (await Data(await sofia.GetAsync("/api/v1/calendar/lunar?from=2025-07-25&to=2025-07-25")))[0].GetProperty("leap").GetBoolean().Should().BeTrue();
        (await sofia.GetAsync("/api/v1/calendar/lunar?from=2026-01-01&to=2026-03-31")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await sofia.GetAsync("/api/v1/calendar/lunar?from=2026-03-01&to=2026-02-01")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Declined_meetings_show_on_my_calendar_only_when_asked_and_never_make_me_busy()
    {
        using var lucas = await Client("lucas@acme.test");
        using var priya = await Client("priya@acme.test");
        var title = "Declined " + Guid.NewGuid().ToString("N")[..6];
        var start = new DateTimeOffset(2027, 6, 8, 10, 0, 0, TimeSpan.Zero);
        await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = title, start, end = start.AddHours(1), allDay = false, timeZone = "UTC",
            attendees = new[] { new { name = "Priya", address = "priya@acme.test" } },
        }));
        var invite = await LatestMessage(priya, "Invitation: " + title);
        await Data(await priya.PostAsJsonAsync($"/api/v1/mail/messages/{invite}/invite/respond", new { response = "DECLINED" }));

        async Task<List<JsonElement>> Mine(HttpClient c) =>
            (await Data(await c.GetAsync(Range(start.AddHours(-1), start.AddHours(2))))).EnumerateArray().Where(e => e.GetProperty("summary").GetString() == title).ToList();

        (await Mine(priya)).Should().BeEmpty("declined meetings are hidden by default");
        (await priya.PutAsJsonAsync("/api/v1/me/settings", new { showDeclinedEvents = true })).EnsureSuccessStatusCode();
        try
        {
            (await Mine(priya)).Single().GetProperty("myResponse").GetString().Should().Be("DECLINED");
            // Still free for anyone planning a meeting.
            var url = $"/api/v1/calendar/freebusy?address=priya@acme.test&from={Uri.EscapeDataString(start.AddHours(-1).ToString("O"))}&to={Uri.EscapeDataString(start.AddHours(2).ToString("O"))}";
            var busy = (await Data(await lucas.GetAsync(url))).EnumerateArray().Single().GetProperty("busy").EnumerateArray()
                .Select(b => b.GetProperty("start").GetDateTimeOffset()).ToList();
            busy.Should().NotContain(start);
        }
        finally
        {
            (await priya.PutAsJsonAsync("/api/v1/me/settings", new { showDeclinedEvents = false })).EnsureSuccessStatusCode();
        }
    }

    [Fact]
    public async Task A_guest_asking_for_the_latest_version_gets_the_invitation_again_and_nobody_else_does()
    {
        using var lucas = await Client("lucas@acme.test");
        using var priya = await Client("priya@acme.test");
        using var david = await Client("david@acme.test");
        var title = "Refresh " + Guid.NewGuid().ToString("N")[..6];
        var start = new DateTimeOffset(2027, 8, 3, 9, 0, 0, TimeSpan.Zero);
        var id = (await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = title, start, end = start.AddHours(1), allDay = false, timeZone = "UTC",
            attendees = new[] { new { name = "Priya", address = "priya@acme.test" } },
        }))).GetProperty("id").GetGuid();
        var uid = (await Data(await priya.GetAsync($"/api/v1/mail/messages/{await LatestMessage(priya, "Invitation: " + title)}/invite"))).GetProperty("uid").GetString()!;

        async Task<int> Invitations(HttpClient c) => (await Data(await c.GetAsync("/api/v1/mail/conversations?view=all&limit=100&threads=false")))
            .GetProperty("items").EnumerateArray().Count(x => x.GetProperty("subject").GetString() == "Invitation: " + title);

        async Task RefreshFrom(string address, string? sender = null)
        {
            // iTIP REFRESH (RFC 5546 3.2.6) as a calendar program writes it: UID, ORGANIZER and the asking ATTENDEE, no times.
            var ics = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Test//EN\r\nMETHOD:REFRESH\r\nBEGIN:VEVENT\r\n" +
                      $"UID:{uid}\r\nDTSTAMP:20270801T000000Z\r\nORGANIZER:mailto:lucas@acme.test\r\nATTENDEE:mailto:{address}\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";
            var bytes = new BlueMail.Mime.MessageBuilder
            {
                From = new BlueMail.Mime.MailboxAddress(null, sender ?? address), To = [new BlueMail.Mime.MailboxAddress(null, "lucas@acme.test")],
                Subject = "Refresh: " + title, MessageId = BlueMail.Mime.MessageBuilder.NewMessageId("acme.test"), Date = DateTimeOffset.UtcNow,
                TextBody = "Please send the latest version.", Calendar = ("REFRESH", ics),
            }.ToBytes();
            await using var scope = stack.ApiScope();
            var tenant = await scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>().Users.IgnoreQueryFilters()
                .Where(u => u.PrimaryEmail == "lucas@acme.test").Select(u => u.TenantId).SingleAsync();
            (await scope.ServiceProvider.GetRequiredService<BlueMail.Application.Features.Rules.SystemMail>()
                .SendAsync(tenant, null, sender ?? address, "lucas@acme.test", bytes, notification: false, null, null, default)).Should().BeTrue();
        }

        (await Invitations(priya)).Should().Be(1);
        // Someone else asking in Priya's name sends her nothing: any number of such mails would flood her from Lucas (BUG-184).
        await RefreshFrom("priya@acme.test", sender: "david@acme.test");
        (await Invitations(priya)).Should().Be(1, "only the guest asks for their own copy");
        await RefreshFrom("priya@acme.test");
        (await Invitations(priya)).Should().Be(2, "the invited guest gets the meeting as it stands");
        var again = await Data(await priya.GetAsync($"/api/v1/mail/messages/{await LatestMessage(priya, "Invitation: " + title)}/invite"));
        (again.GetProperty("method").GetString(), again.GetProperty("uid").GetString()).Should().Be(("REQUEST", uid));
        // BUG-339: every REFRESH was answered, each against the organisation's sending limit; the same version goes once an hour.
        await RefreshFrom("priya@acme.test");
        (await Invitations(priya)).Should().Be(2, "the same version again within the hour is not sent again");

        await RefreshFrom("david@acme.test");
        (await Invitations(david)).Should().Be(0, "someone not invited learns nothing by asking");
        (await Invitations(priya)).Should().Be(2);

        // A cancelled meeting answers with its cancellation.
        async Task<int> Cancellations() => (await Data(await priya.GetAsync("/api/v1/mail/conversations?view=all&limit=100&threads=false")))
            .GetProperty("items").EnumerateArray().Count(x => x.GetProperty("subject").GetString() is { } t && t.EndsWith(title, StringComparison.Ordinal)
                                                             && !t.StartsWith("Invitation", StringComparison.Ordinal));
        (await lucas.DeleteAsync($"/api/v1/calendar/events/{id}")).IsSuccessStatusCode.Should().BeTrue();
        var before = await Cancellations();
        before.Should().Be(1, "deleting the meeting told Priya");
        await RefreshFrom("priya@acme.test");
        (await Cancellations()).Should().Be(2, "asking again gets the cancellation");
        (await Invitations(priya)).Should().Be(2);
    }

    [Fact]
    public async Task Updated_invitations_and_answers_move_the_outdated_ones_to_trash_when_asked()
    {
        using var lucas = await Client("lucas@acme.test");
        using var priya = await Client("priya@acme.test");
        var title = "Updated " + Guid.NewGuid().ToString("N")[..6];
        var start = new DateTimeOffset(2027, 7, 6, 9, 0, 0, TimeSpan.Zero);
        object Body(DateTimeOffset at) => new
        {
            summary = title, start = at, end = at.AddHours(1), allDay = false, timeZone = "UTC",
            attendees = new[] { new { name = "Priya", address = "priya@acme.test" } },
        };

        async Task<Guid> Trash(HttpClient c) => (await Data(await c.GetAsync("/api/v1/mail/labels"))).GetProperty("labels").EnumerateArray()
            .First(l => l.GetProperty("systemKey").GetString() == "TRASH").GetProperty("id").GetGuid();
        async Task<List<Guid>> Messages(HttpClient c, string subject, Guid? label = null) =>
            (await Data(await c.GetAsync($"/api/v1/mail/conversations?{(label is { } l ? $"labelId={l}" : "view=all")}&limit=100&threads=false")))
            .GetProperty("items").EnumerateArray().Where(x => x.GetProperty("subject").GetString() == subject)
            .Select(x => x.GetProperty("latestMessageId").GetGuid()).ToList();

        (await priya.PutAsJsonAsync("/api/v1/me/settings", new { deleteUpdatedInvitations = true })).EnsureSuccessStatusCode();
        (await lucas.PutAsJsonAsync("/api/v1/me/settings", new { deleteUpdatedInvitations = true })).EnsureSuccessStatusCode();
        try
        {
            var id = (await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", Body(start)))).GetProperty("id").GetGuid();
            var first = await LatestMessage(priya, "Invitation: " + title);
            await Data(await lucas.PutAsJsonAsync($"/api/v1/calendar/events/{id}", Body(start.AddHours(2))));

            // The first invitation went to Trash ("all mail" leaves Trash out); the update stays.
            var update = (await Messages(priya, "Invitation: " + title)).Single();
            update.Should().NotBe(first);
            (await Messages(priya, "Invitation: " + title, await Trash(priya))).Should().Equal(first);

            // Priya answers Yes, then Maybe: Lucas keeps only her latest answer outside Trash.
            await Data(await priya.PostAsJsonAsync($"/api/v1/mail/messages/{update}/invite/respond", new { response = "ACCEPTED" }));
            var yes = await LatestMessage(lucas, "Accepted: " + title);
            await Data(await priya.PostAsJsonAsync($"/api/v1/mail/messages/{update}/invite/respond", new { response = "TENTATIVE" }));
            await LatestMessage(lucas, "Tentative: " + title);
            var lucasTrash = await Trash(lucas);
            (await Messages(lucas, "Accepted: " + title, lucasTrash)).Should().Equal(yes);
            (await Messages(lucas, "Tentative: " + title, lucasTrash)).Should().BeEmpty();
        }
        finally
        {
            (await priya.PutAsJsonAsync("/api/v1/me/settings", new { deleteUpdatedInvitations = false })).EnsureSuccessStatusCode();
            (await lucas.PutAsJsonAsync("/api/v1/me/settings", new { deleteUpdatedInvitations = false })).EnsureSuccessStatusCode();
        }

        // Off (the default): nothing is moved.
        var other = "Kept " + Guid.NewGuid().ToString("N")[..6];
        var keptId = (await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = other, start, end = start.AddHours(1), allDay = false, timeZone = "UTC",
            attendees = new[] { new { name = "Priya", address = "priya@acme.test" } },
        }))).GetProperty("id").GetGuid();
        await LatestMessage(priya, "Invitation: " + other);
        await Data(await lucas.PutAsJsonAsync($"/api/v1/calendar/events/{keptId}", new
        {
            summary = other, start = start.AddHours(3), end = start.AddHours(4), allDay = false, timeZone = "UTC",
            attendees = new[] { new { name = "Priya", address = "priya@acme.test" } },
        }));
        (await Messages(priya, "Invitation: " + other)).Should().HaveCount(2);
        (await Messages(priya, "Invitation: " + other, await Trash(priya))).Should().BeEmpty();
    }

    [Fact]
    public async Task Contact_details_are_kept_and_birthdays_show_on_the_owners_calendar_only()
    {
        using var sofia = await Client("sofia@acme.test");
        var tag = Guid.NewGuid().ToString("N")[..5];
        (await sofia.PostAsJsonAsync("/api/v1/contacts", new { displayName = "x", emails = Array.Empty<object>(), phones = Array.Empty<object>(), birthday = "1990-02-30" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        // Only http(s) links are kept; another one is refused, not dropped without a word (BUG-690).
        (await sofia.PostAsJsonAsync("/api/v1/contacts", new { displayName = "x", emails = Array.Empty<object>(), phones = Array.Empty<object>(), website = "javascript:alert(1)" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var id = (await Data(await sofia.PostAsJsonAsync("/api/v1/contacts", new
        {
            displayName = "Birthday " + tag, emails = Array.Empty<object>(), phones = Array.Empty<object>(), birthday = "--02-29", department = "Sales",
            website = "example.test", addresses = new[] { new { value = "1 Le Loi, HCM", label = "work" } },
            nickname = "  Bin  ", manager = "Lê Thị Hoa", anniversary = "2015-10-20",
        }))).GetGuid();
        var saved = (await Data(await sofia.GetAsync($"/api/v1/contacts?q={tag}"))).GetProperty("items").EnumerateArray().Single();
        saved.GetProperty("birthday").GetString().Should().Be("--02-29");
        saved.GetProperty("department").GetString().Should().Be("Sales");
        saved.GetProperty("website").GetString().Should().Be("https://example.test/");
        saved.GetProperty("addresses")[0].GetProperty("value").GetString().Should().Be("1 Le Loi, HCM");

        // Outlook People "Favorites": its own list; only the owner's saved contacts.
        (await sofia.PutAsJsonAsync($"/api/v1/contacts/{id}/favorite", new { favorite = true })).EnsureSuccessStatusCode();
        (await Data(await sofia.GetAsync("/api/v1/contacts?favorites=true"))).GetProperty("items").EnumerateArray()
            .Should().Contain(c => c.GetProperty("id").GetGuid() == id && c.GetProperty("isFavorite").GetBoolean());
        using (var other = await Client("tomas@acme.test"))
        {
            (await other.PutAsJsonAsync($"/api/v1/contacts/{id}/favorite", new { favorite = true })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        (await sofia.PutAsJsonAsync($"/api/v1/contacts/{id}/favorite", new { favorite = false })).EnsureSuccessStatusCode();
        (await Data(await sofia.GetAsync("/api/v1/contacts?favorites=true"))).GetProperty("items").EnumerateArray().Should().NotContain(c => c.GetProperty("id").GetGuid() == id);
        (saved.GetProperty("nickname").GetString(), saved.GetProperty("manager").GetString(), saved.GetProperty("anniversary").GetString())
            .Should().Be(("Bin", "Lê Thị Hoa", "2015-10-20"));

        var day = new DateTimeOffset(2027, 2, 28, 0, 0, 0, TimeSpan.Zero);
        var events = (await Data(await sofia.GetAsync(Range(day.AddDays(-1), day.AddDays(2))))).EnumerateArray()
            .Where(e => e.GetProperty("kind").GetString() == "BIRTHDAY" && e.GetProperty("id").GetGuid() == id).ToList();
        events.Should().ContainSingle();
        events[0].GetProperty("start").GetDateTimeOffset().Should().Be(day);
        events[0].GetProperty("allDay").GetBoolean().Should().BeTrue();
        events[0].GetProperty("summary").GetString().Should().Contain("Birthday " + tag);

        // The contact's anniversary shows too, every year on its day.
        var anniversary = (await Data(await sofia.GetAsync(Range(new DateTimeOffset(2027, 10, 19, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2027, 10, 22, 0, 0, 0, TimeSpan.Zero)))))
            .EnumerateArray().Where(e => e.GetProperty("kind").GetString() == "ANNIVERSARY" && e.GetProperty("id").GetGuid() == id).ToList();
        anniversary.Should().ContainSingle().Which.GetProperty("start").GetDateTimeOffset().Should().Be(new DateTimeOffset(2027, 10, 20, 0, 0, 0, TimeSpan.Zero));

        // Someone viewing her shared calendar does not get her contacts' birthdays.
        using var tomas = await Client("tomas@acme.test");
        var sofiaId = (await Data(await sofia.GetAsync("/api/v1/me"))).GetProperty("id").GetGuid();
        await Data(await sofia.PutAsJsonAsync("/api/v1/calendar/shares", new { email = "tomas@acme.test", permission = "VIEW" }));
        (await Data(await tomas.GetAsync(Range(day.AddDays(-1), day.AddDays(2)) + $"&owner={sofiaId}"))).EnumerateArray()
            .Should().NotContain(e => e.GetProperty("kind").GetString() == "BIRTHDAY");
        await Data(await sofia.PutAsJsonAsync("/api/v1/calendar/shares", new { email = "tomas@acme.test", permission = "NONE" }));
    }

    [Fact]
    public async Task Public_holidays_of_the_chosen_country_show_on_the_owners_calendar()
    {
        using var sofia = await Client("sofia@acme.test");
        var tet = new DateTimeOffset(2026, 2, 17, 0, 0, 0, TimeSpan.Zero);
        static bool Holiday(JsonElement e) => e.GetProperty("kind").GetString() == "HOLIDAY";
        (await Data(await sofia.GetAsync(Range(tet.AddDays(-3), tet.AddDays(4))))).EnumerateArray().Count(Holiday).Should().Be(0, "none chosen");
        try
        {
            (await sofia.PutAsJsonAsync("/api/v1/me/settings", new { holidayCountry = "VN" })).EnsureSuccessStatusCode();
            var holidays = (await Data(await sofia.GetAsync(Range(tet.AddDays(-3), tet.AddDays(4))))).EnumerateArray().Where(Holiday).ToList();
            holidays.Select(h => h.GetProperty("start").GetDateTimeOffset()).Should().Equal(tet.AddDays(-1), tet, tet.AddDays(1), tet.AddDays(2));
            holidays.Should().OnlyContain(h => h.GetProperty("allDay").GetBoolean() && !h.GetProperty("summary").GetString()!.StartsWith("calendar.", StringComparison.Ordinal));
            holidays.Select(h => h.GetProperty("id").GetGuid()).Should().OnlyHaveUniqueItems();

            (await sofia.PutAsJsonAsync("/api/v1/me/settings", new { holidayCountry = "XX" })).EnsureSuccessStatusCode();
            (await Data(await sofia.GetAsync(Range(tet.AddDays(-3), tet.AddDays(4))))).EnumerateArray().Count(Holiday).Should().Be(0, "unknown country ignored");
        }
        finally
        {
            (await sofia.PutAsJsonAsync("/api/v1/me/settings", new { holidayCountry = (string?)null })).EnsureSuccessStatusCode();
        }
    }

    [Fact]
    public async Task A_guest_invited_by_an_alias_is_the_same_person()
    {
        // BUG-688: the busy times of an alias were unknown, the people its owner brought were not on the organizer's list, one could invite
        // one's own alias, and mail could be forwarded to it.
        using var lucas = await Client("lucas@acme.test");
        using var priya = await Client("priya@acme.test");
        var tag = Guid.NewGuid().ToString("N")[..6];
        var (alias, own) = ($"p-{tag}@acme.test", $"l-{tag}@acme.test");
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            foreach (var (email, address) in new[] { ("priya@acme.test", alias), ("lucas@acme.test", own) })
            {
                var u = await db.Users.IgnoreQueryFilters().SingleAsync(x => x.PrimaryEmail == email);
                db.UserAliases.Add(new BlueMail.Domain.Identity.UserAlias { Id = Guid.NewGuid(), TenantId = u.TenantId, UserId = u.Id, Email = address });
            }

            await db.SaveChangesAsync();
        }

        try
        {
            using var all = new FluentAssertions.Execution.AssertionScope(); // each of the four on its own
            var title = "Alias meeting " + tag;
            var start = new DateTimeOffset(2027, 2, 16, 9, 0, 0, TimeSpan.Zero);
            var id = (await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", new
            {
                summary = title, start, end = start.AddHours(1), allDay = false, timeZone = "UTC",
                attendees = new[] { new { name = "Priya", address = alias }, new { name = "Lucas", address = own } }, reminderMinutes = (int?)null,
            }))).GetProperty("id").GetGuid();
            async Task<List<string?>> Guests() => (await Data(await lucas.GetAsync(Range(start, start.AddDays(1))))).EnumerateArray()
                .Single(e => e.GetProperty("id").GetGuid() == id).GetProperty("attendees").EnumerateArray().Select(a => a.GetProperty("address").GetString()).ToList();
            (await Guests()).Should().Equal(alias);

            var invite = await LatestMessage(priya, "Invitation: " + title);
            await Data(await priya.PostAsJsonAsync($"/api/v1/mail/messages/{invite}/invite/respond", new { response = "ACCEPTED" }));
            var hers = (await Data(await priya.GetAsync(Range(start.AddDays(-1), start.AddDays(1))))).EnumerateArray().Single(e => e.GetProperty("summary").GetString() == title);
            await Data(await priya.PostAsJsonAsync($"/api/v1/calendar/events/{hers.GetProperty("id").GetGuid()}/forward", new { addresses = new[] { "jonas@acme.test" } }));
            (await Guests()).Should().BeEquivalentTo(alias, "jonas@acme.test");

            var fb = (await Data(await lucas.GetAsync($"/api/v1/calendar/freebusy?address={alias}&from={Uri.EscapeDataString(start.AddHours(-1).ToString("O"))}&to={Uri.EscapeDataString(start.AddHours(2).ToString("O"))}")))[0];
            fb.GetProperty("known").GetBoolean().Should().BeTrue();
            fb.GetProperty("busy").GetArrayLength().Should().Be(1);

            var forward = await priya.PostAsJsonAsync("/api/v1/mail/forwarding", new { targetEmail = alias });
            (await forward.Content.ReadAsStringAsync()).Should().Contain("forward_to_self");
            (await lucas.DeleteAsync($"/api/v1/calendar/events/{id}")).EnsureSuccessStatusCode();
        }
        finally
        {
            await using var scope = stack.ApiScope();
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            await db.UserAliases.IgnoreQueryFilters().Where(a => a.Email == alias || a.Email == own).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task A_guest_or_organizer_who_cannot_get_the_mail_is_named_to_the_one_who_sent_it()
    {
        using var lucas = await Client("lucas@acme.test");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var gone = $"nobody-{tag}@acme.test"; // our domain, nobody there: the meeting was saved and no one was told
        var start = new DateTimeOffset(2027, 11, 2, 9, 0, 0, TimeSpan.Zero);
        var id = (await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = "Gone " + tag, start, end = start.AddHours(1), allDay = false, timeZone = "UTC",
            attendees = new[] { new { name = (string?)null, address = "sofia@acme.test" }, new { name = (string?)null, address = gone } },
        }))).GetProperty("id").GetGuid();
        async Task<string> Notice()
        {
            var notice = await LatestMessage(lucas, "Delivery Status Notification (Failure)");
            return await (await lucas.GetAsync($"/api/v1/mail/messages/{notice}/original")).Content.ReadAsStringAsync();
        }

        (await Notice()).Should().Contain(gone).And.Contain("5.1.1").And.NotContain("sofia@acme.test");

        // A guest who brings somebody: the organizer who left does not hear of it, and the guest is told so.
        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var left = $"left-{tag}@acme.test";
        await db.CalendarItems.IgnoreQueryFilters().Where(x => x.Id == id)
            .ExecuteUpdateAsync(x => x.SetProperty(e => e.IsOrganizer, false).SetProperty(e => e.OrganizerEmail, left));
        await Data(await lucas.PostAsJsonAsync($"/api/v1/calendar/events/{id}/forward", new { addresses = new[] { "jonas@acme.test" } }));
        (await Notice()).Should().Contain(left).And.NotContain(gone);
    }

    [Fact]
    public async Task Forwarding_a_meeting_as_a_guest_invites_them_and_tells_the_organizer()
    {
        using var lucas = await Client("lucas@acme.test");
        using var priya = await Client("priya@acme.test");
        using var jonas = await Client("jonas@acme.test");
        var title = "Forwarded " + Guid.NewGuid().ToString("N")[..6];
        var start = new DateTimeOffset(2027, 1, 12, 9, 0, 0, TimeSpan.Zero);
        var created = await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = title, start, end = start.AddHours(1), allDay = false, timeZone = "UTC",
            attendees = new[] { new { name = "Priya", address = "priya@acme.test" } }, reminderMinutes = (int?)null,
        }));
        var invite = await LatestMessage(priya, "Invitation: " + title);
        await Data(await priya.PostAsJsonAsync($"/api/v1/mail/messages/{invite}/invite/respond", new { response = "ACCEPTED" }));
        var hers = (await Data(await priya.GetAsync(Range(start.AddDays(-1), start.AddDays(1))))).EnumerateArray().Single(e => e.GetProperty("summary").GetString() == title);

        // Priya forwards it to Jonas: he gets the invitation, Lucas is told and lists him.
        (await priya.PostAsJsonAsync($"/api/v1/calendar/events/{hers.GetProperty("id").GetGuid()}/forward", new { addresses = new[] { "not an address" } }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await Data(await priya.PostAsJsonAsync($"/api/v1/calendar/events/{hers.GetProperty("id").GetGuid()}/forward", new { addresses = new[] { "Jonas@acme.test", "priya@acme.test" } }));
        var forwarded = await LatestMessage(jonas, "Invitation: " + title);
        var card = await Data(await jonas.GetAsync($"/api/v1/mail/messages/{forwarded}/invite"));
        card.GetProperty("canRespond").GetBoolean().Should().BeTrue();
        await LatestMessage(lucas, "Meeting Forward Notification: " + title);
        var his = (await Data(await lucas.GetAsync(Range(start, start.AddDays(1))))).EnumerateArray().Single(e => e.GetProperty("id").GetGuid() == created.GetProperty("id").GetGuid());
        his.GetProperty("attendees").EnumerateArray().Select(a => a.GetProperty("address").GetString()).Should().BeEquivalentTo("priya@acme.test", "jonas@acme.test");

        // Jonas accepts: the organizer's event takes his answer.
        await Data(await jonas.PostAsJsonAsync($"/api/v1/mail/messages/{forwarded}/invite/respond", new { response = "ACCEPTED" }));
        var reply = await LatestMessage(lucas, "Accepted: " + title);
        await Data(await lucas.GetAsync($"/api/v1/mail/messages/{reply}/invite"));
        his = (await Data(await lucas.GetAsync(Range(start, start.AddDays(1))))).EnumerateArray().Single(e => e.GetProperty("id").GetGuid() == created.GetProperty("id").GetGuid());
        his.GetProperty("attendees").EnumerateArray().Single(a => a.GetProperty("address").GetString() == "jonas@acme.test").GetProperty("response").GetString().Should().Be("ACCEPTED");

        // BUG-414: Jonas, not on Lucas's list, with a copy of his own under the same UID (an invitation he wrote himself and accepted,
        // BUG-391 only guards a copy that exists) forwarded it, and the address went into Lucas's meeting: a stranger there gets the
        // whole meeting by REFRESH and every later update.
        var lucasItem = created.GetProperty("id").GetGuid();
        Guid forged;
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            var original = await db.CalendarItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.Id == lucasItem);
            var ivanId = await db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "ivan@acme.test").Select(u => u.Id).SingleAsync();
            var copy = new BlueMail.Domain.Calendar.CalendarItem
            {
                TenantId = original.TenantId, UserId = ivanId, Uid = original.Uid, Sequence = original.Sequence, Summary = original.Summary, StartAt = original.StartAt,
                EndAt = original.EndAt, TimeZone = original.TimeZone, OrganizerEmail = original.OrganizerEmail, OrganizerName = original.OrganizerName, IsOrganizer = false,
                Attendees = "[{\"address\":\"ivan@acme.test\"}]", MyResponse = "ACCEPTED",
            };
            db.CalendarItems.Add(copy);
            await db.SaveChangesAsync();
            forged = copy.Id;
        }

        using var ivan = await Client("ivan@acme.test");
        (await ivan.PostAsJsonAsync($"/api/v1/calendar/events/{forged}/forward", new { addresses = new[] { "spy@doitac.test" } })).IsSuccessStatusCode.Should().BeTrue();
        his = (await Data(await lucas.GetAsync(Range(start, start.AddDays(1))))).EnumerateArray().Single(e => e.GetProperty("id").GetGuid() == lucasItem);
        his.GetProperty("attendees").EnumerateArray().Select(a => a.GetProperty("address").GetString()).Should().NotContain("spy@doitac.test",
            "only someone on the organizer's own list adds guests to it");

        // The organizer forwarding adds a guest the usual way.
        var updated = await Data(await lucas.PostAsJsonAsync($"/api/v1/calendar/events/{created.GetProperty("id").GetGuid()}/forward", new { addresses = new[] { "ivan@acme.test" } }));
        updated.GetProperty("attendees").EnumerateArray().Should().Contain(a => a.GetProperty("address").GetString() == "ivan@acme.test");
    }

    [Fact]
    public async Task New_invitations_during_an_away_period_are_declined_for_the_guest()
    {
        using var lucas = await Client("lucas@acme.test");
        using var olivia = await Client("olivia@acme.test");
        var tag = Guid.NewGuid().ToString("N")[..6];
        var away = DateTimeOffset.UtcNow.Date.AddDays(10);
        (await olivia.PutAsJsonAsync("/api/v1/mail/vacation", new
        {
            enabled = true, startAt = new DateTimeOffset(away, TimeSpan.Zero), endAt = new DateTimeOffset(away.AddDays(5), TimeSpan.Zero), subject = "Away",
            html = "<p>Away</p>", onlyContacts = false, onlyOrganization = false, declineInvitations = true,
        })).EnsureSuccessStatusCode();
        try
        {
            async Task Invite(string title, DateTimeOffset start, string? recurrenceRule = null) => await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", new
            {
                summary = title, start, end = start.AddHours(1), allDay = false, timeZone = "UTC", recurrenceRule,
                attendees = new[] { new { name = "Olivia", address = "olivia@acme.test" } }, reminderMinutes = (int?)null,
            }));

            await Invite("During " + tag, new DateTimeOffset(away.AddDays(1).AddHours(9), TimeSpan.Zero));
            await LatestMessage(lucas, "Declined: During " + tag);

            // BUG-724: a series that goes on after the period was declined as a whole; one that ends within it still is.
            foreach (var (title, rule) in new[] { ("Weekly", "FREQ=WEEKLY;COUNT=10"), ("Endless", "FREQ=WEEKLY") })
            {
                await Invite($"{title} {tag}", new DateTimeOffset(away.AddDays(1).AddHours(11), TimeSpan.Zero), rule);
                var series = await LatestMessage(olivia, $"Invitation: {title} {tag}");
                (await Data(await olivia.GetAsync($"/api/v1/mail/messages/{series}/invite"))).GetProperty("myResponse").ValueKind.Should().Be(JsonValueKind.Null, title);
            }

            await Invite("Daily " + tag, new DateTimeOffset(away.AddDays(1).AddHours(12), TimeSpan.Zero), "FREQ=DAILY;COUNT=3");
            await LatestMessage(lucas, "Declined: Daily " + tag);

            // An invitation that names Lucas as organizer but comes from Priya gets no answer: it would go to Lucas,
            // who never sent it (BUG-184).
            var at = away.AddDays(2).AddHours(9);
            await SendMeetingMail("priya@acme.test", "olivia@acme.test", "REQUEST", "Named " + tag,
                $"UID:named-{tag}\r\nSEQUENCE:0\r\nORGANIZER:mailto:lucas@acme.test\r\nATTENDEE;RSVP=TRUE:mailto:olivia@acme.test\r\n"
                + $"DTSTART:{at:yyyyMMdd'T'HHmmss'Z'}\r\nDTEND:{at.AddHours(1):yyyyMMdd'T'HHmmss'Z'}\r\nSUMMARY:Named {tag}\r\n");
            await LatestMessage(olivia, "Named " + tag);

            // Spam gets no answer: it would tell the sender the address is read and the person away (BUG-197).
            var spamAt = away.AddDays(3).AddHours(9);
            await ReceiveMeetingSpam("lucas@acme.test", "olivia@acme.test", "REQUEST", "Spam " + tag,
                $"UID:spam-{tag}\r\nSEQUENCE:0\r\nORGANIZER:mailto:lucas@acme.test\r\nATTENDEE;RSVP=TRUE:mailto:olivia@acme.test\r\n"
                + $"DTSTART:{spamAt:yyyyMMdd'T'HHmmss'Z'}\r\nDTEND:{spamAt.AddHours(1):yyyyMMdd'T'HHmmss'Z'}\r\nSUMMARY:Spam {tag}\r\n");

            // A meeting after the period is left for her to answer.
            await Invite("After " + tag, new DateTimeOffset(away.AddDays(8).AddHours(9), TimeSpan.Zero));
            var invite = await LatestMessage(olivia, "Invitation: After " + tag);
            (await Data(await olivia.GetAsync($"/api/v1/mail/messages/{invite}/invite"))).GetProperty("myResponse").ValueKind.Should().Be(JsonValueKind.Null);
            (await Data(await lucas.GetAsync("/api/v1/mail/conversations?view=all&limit=100"))).GetProperty("items").EnumerateArray()
                .Should().NotContain(c => c.GetProperty("subject").GetString()!.Contains("Named " + tag), "the answer goes only to an organizer who sent the invitation");
            (await Data(await lucas.GetAsync("/api/v1/mail/conversations?view=all&limit=100"))).GetProperty("items").EnumerateArray()
                .Should().NotContain(c => c.GetProperty("subject").GetString()!.Contains("Spam " + tag), "spam is not answered");
        }
        finally
        {
            await olivia.PutAsJsonAsync("/api/v1/mail/vacation", new { enabled = false, subject = "", html = "" });
        }
    }

    [Fact]
    public async Task All_day_invitations_are_declined_by_the_days_of_the_away_period_where_the_person_is()
    {
        // The day was taken as midnight UTC: in New York the day one is back was declined, and the first day away was not.
        Guid tenant;
        await using (var scope = stack.ApiScope())
        {
            tenant = await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().Users.IgnoreQueryFilters()
                .Where(u => u.PrimaryEmail == "lucas@acme.test").Select(u => u.TenantId).SingleAsync();
        }

        var tag = Guid.NewGuid().ToString("N")[..8];
        var email = $"west-{tag}@acme.test";
        var sub = await stack.SignInNewPersonAsync(tenant, email);
        using var guest = stack.BlueIdClient(stack.BlueId.UserToken(sub.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        using var lucas = await Client("lucas@acme.test");
        (await guest.PutAsJsonAsync("/api/v1/me/profile", new { locale = "en", timeZone = "America/New_York" })).EnsureSuccessStatusCode();
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var first = DateTime.SpecifyKind(DateTimeOffset.UtcNow.Date.AddDays(10), DateTimeKind.Unspecified);
        var back = first.AddDays(5);
        (await guest.PutAsJsonAsync("/api/v1/mail/vacation", new
        {
            enabled = true, startAt = new DateTimeOffset(first, zone.GetUtcOffset(first)), endAt = new DateTimeOffset(back, zone.GetUtcOffset(back)), subject = "Away",
            html = "<p>Away</p>", onlyContacts = false, onlyOrganization = false, declineInvitations = true,
        })).EnsureSuccessStatusCode();
        async Task Invite(string title, DateTime day, string? recurrenceRule = null) => await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = $"{title} {tag}", start = new DateTimeOffset(day, TimeSpan.Zero), end = new DateTimeOffset(day.AddDays(1), TimeSpan.Zero), allDay = true, timeZone = "UTC", recurrenceRule,
            attendees = new[] { new { name = "West", address = email } },
        }));
        await Invite("First", first);
        await Invite("Last", back.AddDays(-1));
        await Invite("Back", back);
        await Invite("Until back", back.AddDays(-1), "FREQ=DAILY;COUNT=2");
        await Invite("Before", first.AddDays(-1));

        (await Data(await lucas.GetAsync("/api/v1/mail/conversations?view=all&limit=100"))).GetProperty("items").EnumerateArray().Select(c => c.GetProperty("subject").GetString()!)
            .Where(s => s.StartsWith("Declined: ", StringComparison.Ordinal) && s.Contains(tag)).Should().BeEquivalentTo($"Declined: First {tag}", $"Declined: Last {tag}");
    }

    [Fact]
    public async Task The_record_of_meeting_mail_goes_with_the_message_deleted_for_good()
    {
        // BUG-337: mail.invite_messages kept the UID and a guest's address of meeting mail long after the message was expunged.
        using var olivia = await Client("olivia@acme.test");
        var tag = Guid.NewGuid().ToString("N")[..6];
        var at = new DateTimeOffset(2027, 3, 2, 9, 0, 0, TimeSpan.Zero);
        string Event(string uid) => $"UID:{uid}-{tag}\r\nSEQUENCE:0\r\nORGANIZER:mailto:lucas@acme.test\r\nATTENDEE;RSVP=TRUE:mailto:olivia@acme.test\r\n"
            + $"DTSTART:{at:yyyyMMdd'T'HHmmss'Z'}\r\nDTEND:{at.AddHours(1):yyyyMMdd'T'HHmmss'Z'}\r\nSUMMARY:Record {uid} {tag}\r\n";
        await SendMeetingMail("lucas@acme.test", "olivia@acme.test", "REQUEST", "Record gone " + tag, Event("gone"));
        await SendMeetingMail("lucas@acme.test", "olivia@acme.test", "REQUEST", "Record kept " + tag, Event("kept"));
        var gone = await LatestMessage(olivia, "Record gone " + tag);
        var kept = await LatestMessage(olivia, "Record kept " + tag);

        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
        (await db.InviteMessages.IgnoreQueryFilters().CountAsync(x => x.MessageId == gone || x.MessageId == kept)).Should().Be(2);
        await db.Messages.IgnoreQueryFilters().Where(m => m.Id == gone).ExecuteUpdateAsync(m => m.SetProperty(x => x.ExpungedAt, DateTimeOffset.UtcNow));

        await stack.Api.Services.GetRequiredService<BlueMail.Application.Jobs.PeriodicJobs>().PruneLogsAsync(default);
        (await db.InviteMessages.IgnoreQueryFilters().Where(x => x.MessageId == gone || x.MessageId == kept).Select(x => x.MessageId).ToListAsync())
            .Should().Equal([kept], "only the row of the message deleted for good goes");
    }

    [Fact]
    public async Task The_daily_bound_of_away_declines_holds_for_invitations_arriving_at_once()
    {
        // BUG-393: counted, then answered without a lock: invitations delivered at once all saw a decline left and all were declined.
        using var olivia = await Client("olivia@acme.test");
        var tag = Guid.NewGuid().ToString("N")[..6];
        var away = DateTimeOffset.UtcNow.Date.AddDays(20);
        Guid mailbox;
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            var user = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == "olivia@acme.test");
            mailbox = await db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == user.Id).Select(m => m.Id).SingleAsync();
            var have = await db.InviteResponses.IgnoreQueryFilters().CountAsync(r => r.MailboxId == mailbox && r.RespondedAt > DateTimeOffset.UtcNow.AddDays(-1));
            db.InviteResponses.AddRange(Enumerable.Range(0, Math.Max(0, BlueMail.Application.Features.Rules.AwayDecliner.MaxDeclinesPerDay - 1 - have)).Select(i => new BlueMail.Domain.Mail.InviteResponse
            {
                Id = Guid.NewGuid(), TenantId = user.TenantId, MailboxId = mailbox, Uid = $"filler-{i}-{tag}", Response = "DECLINED", RespondedAt = DateTimeOffset.UtcNow,
            }));
            await db.SaveChangesAsync();
        }

        (await olivia.PutAsJsonAsync("/api/v1/mail/vacation", new
        {
            enabled = true, startAt = new DateTimeOffset(away, TimeSpan.Zero), endAt = new DateTimeOffset(away.AddDays(5), TimeSpan.Zero), subject = "Away",
            html = "<p>Away</p>", onlyContacts = false, onlyOrganization = false, declineInvitations = true,
        })).EnsureSuccessStatusCode();
        try
        {
            var at = new DateTimeOffset(away.AddDays(1).AddHours(9), TimeSpan.Zero);
            await Task.WhenAll(Enumerable.Range(0, 10).Select(i => Task.Run(() => SendMeetingMail("lucas@acme.test", "olivia@acme.test", "REQUEST", $"At once {i} {tag}",
                $"UID:once-{i}-{tag}\r\nSEQUENCE:0\r\nORGANIZER:mailto:lucas@acme.test\r\nATTENDEE;RSVP=TRUE:mailto:olivia@acme.test\r\n"
                + $"DTSTART:{at:yyyyMMdd'T'HHmmss'Z'}\r\nDTEND:{at.AddHours(1):yyyyMMdd'T'HHmmss'Z'}\r\nSUMMARY:At once {i} {tag}\r\n"))));
            await using var scope = stack.ApiScope();
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            (await db.InviteResponses.IgnoreQueryFilters().CountAsync(r => r.MailboxId == mailbox && r.Uid.StartsWith("once-") && r.Uid.EndsWith(tag)))
                .Should().BeLessThanOrEqualTo(1, "one decline was left for the day");
        }
        finally
        {
            await olivia.PutAsJsonAsync("/api/v1/mail/vacation", new { enabled = false, subject = "", html = "", onlyContacts = false, onlyOrganization = false, declineInvitations = false });
            await using var scope = stack.ApiScope();
            await scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>().InviteResponses.IgnoreQueryFilters()
                .Where(r => r.MailboxId == mailbox && r.Uid.EndsWith(tag)).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task Away_declines_stop_after_a_bounded_number_a_day()
    {
        // BUG-336: every new meeting UID from a domain with DMARC was declined, each answer against the organisation's sending limit.
        using var lucas = await Client("lucas@acme.test");
        using var olivia = await Client("olivia@acme.test");
        var tag = Guid.NewGuid().ToString("N")[..6];
        var away = DateTimeOffset.UtcNow.Date.AddDays(10);
        Guid mailbox;
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            var user = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == "olivia@acme.test");
            mailbox = await db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == user.Id).Select(m => m.Id).SingleAsync();
            db.InviteResponses.AddRange(Enumerable.Range(0, BlueMail.Application.Features.Rules.AwayDecliner.MaxDeclinesPerDay).Select(i => new BlueMail.Domain.Mail.InviteResponse
            {
                Id = Guid.NewGuid(), TenantId = user.TenantId, MailboxId = mailbox, Uid = $"filler-{i}-{tag}", Response = "DECLINED", RespondedAt = DateTimeOffset.UtcNow,
            }));
            await db.SaveChangesAsync();
        }

        (await olivia.PutAsJsonAsync("/api/v1/mail/vacation", new
        {
            enabled = true, startAt = new DateTimeOffset(away, TimeSpan.Zero), endAt = new DateTimeOffset(away.AddDays(5), TimeSpan.Zero), subject = "Away",
            html = "<p>Away</p>", onlyContacts = false, onlyOrganization = false, declineInvitations = true,
        })).EnsureSuccessStatusCode();
        try
        {
            var start = new DateTimeOffset(away.AddDays(1).AddHours(9), TimeSpan.Zero);
            await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", new
            {
                summary = "Bound " + tag, start, end = start.AddHours(1), allDay = false, timeZone = "UTC",
                attendees = new[] { new { name = "Olivia", address = "olivia@acme.test" } }, reminderMinutes = (int?)null,
            }));
            var invite = await LatestMessage(olivia, "Invitation: Bound " + tag);
            (await Data(await olivia.GetAsync($"/api/v1/mail/messages/{invite}/invite"))).GetProperty("myResponse").ValueKind
                .Should().Be(JsonValueKind.Null, "past the day's answers the invitation waits for her");
            (await Data(await lucas.GetAsync("/api/v1/mail/conversations?view=all&limit=100"))).GetProperty("items").EnumerateArray()
                .Should().NotContain(c => c.GetProperty("subject").GetString()!.Contains("Declined: Bound " + tag));
        }
        finally
        {
            await olivia.PutAsJsonAsync("/api/v1/mail/vacation", new { enabled = false, subject = "", html = "" });
            await using var scope = stack.ApiScope();
            await scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>().InviteResponses.IgnoreQueryFilters()
                .Where(r => r.MailboxId == mailbox && r.Uid.EndsWith("-" + tag)).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task An_answer_can_carry_a_note_or_go_unsent()
    {
        using var lucas = await Client("lucas@acme.test");
        using var priya = await Client("priya@acme.test");
        var tag = Guid.NewGuid().ToString("N")[..6];
        var start = new DateTimeOffset(2027, 2, 9, 9, 0, 0, TimeSpan.Zero);
        async Task<Guid> Invite(string title)
        {
            await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", new
            {
                summary = title, start, end = start.AddHours(1), allDay = false, timeZone = "UTC",
                attendees = new[] { new { name = "Priya", address = "priya@acme.test" } }, reminderMinutes = (int?)null,
            }));
            return await LatestMessage(priya, "Invitation: " + title);
        }

        // "Edit the response before sending": the note reaches the organizer.
        var first = await Invite("Note " + tag);
        await Data(await priya.PostAsJsonAsync($"/api/v1/mail/messages/{first}/invite/respond", new { response = "DECLINED", comment = "Busy that morning " + tag }));
        var list = await Data(await lucas.GetAsync("/api/v1/mail/conversations?view=all&limit=100"));
        list.GetProperty("items").EnumerateArray().Single(c => c.GetProperty("subject").GetString() == "Declined: Note " + tag)
            .GetProperty("snippet").GetString().Should().Contain("Busy that morning " + tag);

        // "Don't send a response": recorded, nothing mailed.
        var second = await Invite("Silent " + tag);
        (await Data(await priya.PostAsJsonAsync($"/api/v1/mail/messages/{second}/invite/respond", new { response = "ACCEPTED", sendReply = false })))
            .GetProperty("myResponse").GetString().Should().Be("ACCEPTED");
        (await Data(await lucas.GetAsync("/api/v1/mail/conversations?view=all&limit=100"))).GetProperty("items").EnumerateArray()
            .Should().NotContain(c => c.GetProperty("subject").GetString() == "Accepted: Silent " + tag);
    }

    [Fact]
    public async Task Adding_a_guest_can_notify_only_the_new_guest()
    {
        using var lucas = await Client("lucas@acme.test");
        using var priya = await Client("priya@acme.test");
        using var jonas = await Client("jonas@acme.test");
        var title = "Only added " + Guid.NewGuid().ToString("N")[..6];
        var start = new DateTimeOffset(2027, 3, 2, 9, 0, 0, TimeSpan.Zero);
        object Body(params string[] guests) => new
        {
            summary = title, start, end = start.AddHours(1), allDay = false, timeZone = "UTC", updateOnlyChanged = true,
            attendees = guests.Select(g => new { name = (string?)null, address = g }).ToArray(), reminderMinutes = (int?)null,
        };
        var created = await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", Body("priya@acme.test")));
        await LatestMessage(priya, "Invitation: " + title);
        int Count(JsonElement list) => list.GetProperty("items").EnumerateArray().Count(c => c.GetProperty("subject").GetString() == "Invitation: " + title);
        var before = Count(await Data(await priya.GetAsync("/api/v1/mail/conversations?view=all&limit=100&threads=false")));

        await Data(await lucas.PutAsJsonAsync($"/api/v1/calendar/events/{created.GetProperty("id").GetGuid()}", Body("priya@acme.test", "jonas@acme.test")));
        await LatestMessage(jonas, "Invitation: " + title);
        Count(await Data(await priya.GetAsync("/api/v1/mail/conversations?view=all&limit=100&threads=false"))).Should().Be(before, "only the added guest is mailed");
    }

    [Fact]
    public async Task Cancelling_or_moving_one_meeting_of_a_series_leaves_the_guests_other_meetings()
    {
        // BUG-550: Outlook and Google name the one meeting by RECURRENCE-ID; it was not read, so the guest's whole series was cancelled, or
        // became that one meeting.
        using var priya = await Client("priya@acme.test");
        const string organizer = "lucas@acme.test";
        var tag = Guid.NewGuid().ToString("N")[..8];
        var title = "Series from outside " + tag;
        var start = new DateTimeOffset(2027, 8, 2, 9, 0, 0, TimeSpan.Zero);
        static string At(DateTimeOffset t) => t.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        string Event(int sequence, DateTimeOffset at, string extra) =>
            $"UID:series-{tag}@outside.test\r\nSEQUENCE:{sequence}\r\nORGANIZER:mailto:{organizer}\r\nATTENDEE:mailto:priya@acme.test\r\nDTSTART:{At(at)}\r\nDTEND:{At(at.AddHours(1))}\r\nSUMMARY:{title}\r\n{extra}";
        async Task<Guid> Open(string method, string subject, string vevent)
        {
            await SendMeetingMail(organizer, "priya@acme.test", method, subject + tag, vevent);
            var message = await LatestMessage(priya, subject + tag);
            await Data(await priya.GetAsync($"/api/v1/mail/messages/{message}/invite"));
            return message;
        }

        async Task Answer(Guid message, string response) =>
            await Data(await priya.PostAsJsonAsync($"/api/v1/mail/messages/{message}/invite/respond", new { response, sendReply = false }));
        async Task<List<DateTimeOffset>> Times() => (await Data(await priya.GetAsync(Range(start.AddDays(-1), start.AddDays(10))))).EnumerateArray()
            .Where(e => e.GetProperty("summary").GetString() == title).Select(e => e.GetProperty("start").GetDateTimeOffset()).Order().ToList();
        DateTimeOffset Day(int n) => start.AddDays(n);

        const string daily = "RRULE:FREQ=DAILY;COUNT=6\r\n";
        await Answer(await Open("REQUEST", "S1 ", Event(1, start, daily)), "ACCEPTED");
        (await Times()).Should().Equal(Day(0), Day(1), Day(2), Day(3), Day(4), Day(5));

        await Open("CANCEL", "S2 ", Event(2, Day(1), $"RECURRENCE-ID:{At(Day(1))}\r\nSTATUS:CANCELLED\r\n"));
        (await Times()).Should().Equal(Day(0), Day(2), Day(3), Day(4), Day(5));

        var moved = await Open("REQUEST", "S3 ", Event(2, Day(2).AddHours(4), $"RECURRENCE-ID:{At(Day(2))}\r\n"));
        (await Times()).Should().Equal(Day(0), Day(2).AddHours(4), Day(3), Day(4), Day(5));

        // Answering for that one meeting is not an answer for the series.
        await Answer(moved, "DECLINED");
        (await Times()).Should().Equal(Day(0), Day(3), Day(4), Day(5));
        await Answer(moved, "TENTATIVE");
        (await Times()).Should().Equal(Day(0), Day(2).AddHours(4), Day(3), Day(4), Day(5));

        // An occurrence never seen before, accepted from its own invitation.
        await Answer(await Open("REQUEST", "S4 ", Event(2, Day(3).AddHours(2), $"RECURRENCE-ID:{At(Day(3))}\r\n")), "ACCEPTED");
        (await Times()).Should().Equal(Day(0), Day(2).AddHours(4), Day(3).AddHours(2), Day(4), Day(5));

        // A new version of the series (only its place): it does not name the meetings changed before, and they stay as they are.
        await Open("REQUEST", "S5 ", Event(3, start, daily + "LOCATION:Room 9\r\n"));
        (await Times()).Should().Equal(Day(0), Day(2).AddHours(4), Day(3).AddHours(2), Day(4), Day(5));

        // The moved meeting is cancelled, then the whole series.
        await Open("CANCEL", "S6 ", Event(4, Day(2).AddHours(4), $"RECURRENCE-ID:{At(Day(2))}\r\nSTATUS:CANCELLED\r\n"));
        (await Times()).Should().Equal(Day(0), Day(3).AddHours(2), Day(4), Day(5));
        await Open("CANCEL", "S7 ", Event(5, start, daily + "STATUS:CANCELLED\r\n"));
        (await Times()).Should().BeEmpty();
    }

    [Fact]
    public async Task An_invitation_without_a_time_zone_is_at_the_readers_own_time()
    {
        // BUG-717
        await using var scope = stack.ApiScope();
        var users = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>().Users.IgnoreQueryFilters();
        var tenant = await users.Where(u => u.PrimaryEmail == "lucas@acme.test").Select(u => u.TenantId).SingleAsync();
        var tag = Guid.NewGuid().ToString("N")[..8];
        var email = $"floating-{tag}@acme.test";
        var sub = await stack.SignInNewPersonAsync(tenant, email);
        await users.Where(u => u.Id == sub).ExecuteUpdateAsync(u => u.SetProperty(x => x.TimeZone, "Asia/Ho_Chi_Minh"));
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(sub.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        await SendMeetingMail("lucas@acme.test", email, "REQUEST", "Floating " + tag,
            $"UID:floating-{tag}@outside.test\r\nORGANIZER:mailto:lucas@acme.test\r\nATTENDEE:mailto:{email}\r\nDTSTART:20271101T090000\r\nDTEND:20271101T100000\r\nSUMMARY:Floating {tag}\r\n");
        var invite = await Data(await api.GetAsync($"/api/v1/mail/messages/{await LatestMessage(api, "Floating " + tag)}/invite"));
        invite.GetProperty("start").GetDateTimeOffset().Should().Be(new DateTimeOffset(2027, 11, 1, 2, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public async Task An_invitation_the_organizer_changed_or_cancelled_since_cannot_be_answered()
    {
        // BUG-728: answering the old one put the meeting at its old time, or failed and still replaced the answer to the new one.
        await using var scope = stack.ApiScope();
        var tenant = await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().Users.IgnoreQueryFilters()
            .Where(u => u.PrimaryEmail == "lucas@acme.test").Select(u => u.TenantId).SingleAsync();
        var tag = Guid.NewGuid().ToString("N")[..8];
        var email = $"outdated-{tag}@acme.test";
        var sub = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(sub.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        async Task<Guid> Mail(string uid, int sequence, int hour, string method = "REQUEST", string from = "lucas@acme.test", string organizer = "lucas@acme.test")
        {
            var subject = $"{uid} {method} {sequence} {from[..5]} {tag}";
            await SendMeetingMail(from, email, method, subject, $"UID:{uid}-{tag}@outside.test\r\nSEQUENCE:{sequence}\r\nORGANIZER:mailto:{organizer}\r\nATTENDEE:mailto:{email}\r\n"
                + $"DTSTART:20271102T{hour:00}0000Z\r\nDTEND:20271102T{hour + 1:00}0000Z\r\nSUMMARY:{uid} {tag}\r\n");
            return await LatestMessage(api, subject);
        }

        Task<HttpResponseMessage> Answer(Guid message, string response) => api.PostAsJsonAsync($"/api/v1/mail/messages/{message}/invite/respond", new { response, sendReply = false });
        async Task<JsonElement> Card(Guid message) => await Data(await api.GetAsync($"/api/v1/mail/messages/{message}/invite"));
        async Task Refused(Guid message, string response, string code)
        {
            var r = await Answer(message, response);
            r.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await r.Content.ReadAsStringAsync()).Should().Contain(code);
        }

        // Moved from 9 to 14: the first invitation says so and takes no answer, before and after the second was answered.
        var first = await Mail("moved", 0, 9);
        (await Card(first)).GetProperty("canRespond").GetBoolean().Should().BeTrue();
        var second = await Mail("moved", 1, 14);
        await Refused(first, "ACCEPTED", "invite_outdated");
        (await Card(first)).GetProperty("outdated").GetBoolean().Should().BeTrue();
        (await Card(first)).GetProperty("canRespond").GetBoolean().Should().BeFalse();
        await Data(await Answer(second, "ACCEPTED"));
        await Refused(first, "DECLINED", "invite_outdated");
        (await Card(second)).GetProperty("myResponse").GetString().Should().Be("ACCEPTED");

        // Cancelled with the same version number.
        var gone = await Mail("gone", 0, 10);
        await Mail("gone", 0, 10, "CANCEL");
        await Refused(gone, "ACCEPTED", "invite_outdated");

        // A colleague who names the organizer blocks nothing, and one with a meeting of their own under the UID replaces no answer.
        var real = await Mail("real", 0, 11);
        await Mail("real", 7, 16, from: "priya@acme.test");
        await Data(await Answer(real, "ACCEPTED"));
        await Refused(await Mail("real", 8, 17, from: "tomas@acme.test", organizer: "tomas@acme.test"), "DECLINED", "invite_not_from_organizer");
        (await Card(real)).GetProperty("myResponse").GetString().Should().Be("ACCEPTED");
    }

    [Theory]
    [InlineData("taken")]
    [InlineData("moved")]
    [InlineData("reopened")]
    [InlineData("asked again")]
    public async Task Meeting_mail_brings_the_calendar_up_to_date_when_it_arrives(string what)
    {
        // BUG-731: only opening the mail did, so people were reminded of meetings moved or cancelled long ago. BUG-732: a moved meeting
        // went on saying that everybody had accepted.
        await using var scope = stack.ApiScope();
        var tenant = await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().Users.IgnoreQueryFilters()
            .Where(u => u.PrimaryEmail == "lucas@acme.test").Select(u => u.TenantId).SingleAsync();
        var tag = Guid.NewGuid().ToString("N")[..8];
        var email = $"arrives-{tag}@acme.test";
        var sub = await stack.SignInNewPersonAsync(tenant, email);
        using var guest = stack.BlueIdClient(stack.BlueId.UserToken(sub.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        using var lucas = await Client("lucas@acme.test");
        var day = new DateTimeOffset(DateTimeOffset.UtcNow.Date.AddDays(5).AddHours(9), TimeSpan.Zero);
        var title = "Arrives " + tag;
        object Body(int hour, string? location = null) => new
        {
            summary = title, location, start = day.AddHours(hour), end = day.AddHours(hour + 1), allDay = false, timeZone = "UTC", attendees = new[] { new { name = "Guest", address = email } },
        };
        async Task<List<JsonElement>> Events(HttpClient api) =>
            [.. (await Data(await api.GetAsync(Range(day.AddDays(-1), day.AddDays(2))))).EnumerateArray().Where(e => e.GetProperty("summary").GetString() == title)];
        async Task<string?> Listed() => (await Events(lucas)).Single().GetProperty("attendees")[0].GetProperty("response").GetString();
        async Task Respond(Guid message, string response) => await Data(await guest.PostAsJsonAsync($"/api/v1/mail/messages/{message}/invite/respond", new { response, sendReply = true }));
        async Task Open(string subject) => await Data(await lucas.GetAsync($"/api/v1/mail/messages/{await LatestMessage(lucas, subject)}/invite"));

        var id = (await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", Body(0)))).GetProperty("id").GetGuid();
        var invitation = await LatestMessage(guest, "Invitation: " + title);
        await Respond(invitation, "ACCEPTED");
        if (what == "taken")
        {
            (await Listed()).Should().Be("ACCEPTED");
            await Data(await lucas.PutAsJsonAsync($"/api/v1/calendar/events/{id}", Body(4)));
            (await Events(guest)).Single().GetProperty("start").GetDateTimeOffset().Should().Be(day.AddHours(4));
            await Data(await lucas.DeleteAsync($"/api/v1/calendar/events/{id}"));
            (await Events(guest)).Should().BeEmpty();
            return;
        }

        if (what == "asked again")
        {
            // BUG-733: the guest's own calendar went on saying "you are going" to a time they had not answered.
            async Task<string?> Mine() => (await Events(guest)).Single().GetProperty("myResponse").GetString();
            await Data(await lucas.PutAsJsonAsync($"/api/v1/calendar/events/{id}", Body(0, "Room 2")));
            (await Events(guest)).Single().GetProperty("location").GetString().Should().Be("Room 2");
            (await Mine()).Should().Be("ACCEPTED", "another place is not another time");
            await Data(await lucas.PutAsJsonAsync($"/api/v1/calendar/events/{id}", Body(4, "Room 2")));
            (await Mine()).Should().Be("NEEDS-ACTION");
            await Respond(await LatestMessage(guest, "Invitation: " + title), "ACCEPTED");
            (await Mine()).Should().Be("ACCEPTED");
            (await Listed()).Should().Be("ACCEPTED");
            return;
        }

        await Open("Đã chấp nhận: " + title); // a new person here writes Vietnamese
        (await Listed()).Should().Be("ACCEPTED");
        if (what == "moved")
        {
            await Data(await lucas.PutAsJsonAsync($"/api/v1/calendar/events/{id}", Body(4)));
            (await Listed()).Should().Be("NEEDS-ACTION");
            await Open("Đã chấp nhận: " + title); // the answer to the old time
            (await Listed()).Should().Be("NEEDS-ACTION");
            return;
        }

        await Respond(invitation, "DECLINED");
        await Open("Đã từ chối: " + title);
        await Open("Đã chấp nhận: " + title); // the older answer, read again
        (await Listed()).Should().Be("DECLINED");
    }

    [Fact]
    public async Task A_cancellation_that_cannot_be_recorded_still_reaches_the_calendar()
    {
        // The record is only for tidying up old invitations; when it failed, the meeting stayed in the calendar.
        using var lucas = await Client("lucas@acme.test");
        using var priya = await Client("priya@acme.test");
        var title = "Unrecorded " + Guid.NewGuid().ToString("N")[..8];
        var start = new DateTimeOffset(2027, 4, 20, 9, 0, 0, TimeSpan.Zero);
        var id = (await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = title, start, end = start.AddHours(1), allDay = false, timeZone = "UTC", attendees = new[] { new { name = "Priya", address = "priya@acme.test" } },
        }))).GetProperty("id").GetGuid();
        await Data(await priya.PostAsJsonAsync($"/api/v1/mail/messages/{await LatestMessage(priya, "Invitation: " + title)}/invite/respond", new { response = "ACCEPTED", sendReply = false }));
        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var mine = db.CalendarItems.IgnoreQueryFilters().AsNoTracking().Where(x => x.Summary == title && !x.IsOrganizer);
        var mailbox = await db.Mailboxes.IgnoreQueryFilters().Where(m => db.Users.IgnoreQueryFilters().Any(u => u.Id == m.OwnerId && u.PrimaryEmail == "priya@acme.test")).Select(m => m.Id).SingleAsync();
        (await mine.SingleAsync()).Status.Should().Be("CONFIRMED");
        await stack.SqlAsync($$"""
            CREATE FUNCTION mail.refuse_record() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN RAISE EXCEPTION 'refused'; END $f$;
            CREATE TRIGGER refuse_record BEFORE INSERT ON mail.invite_messages FOR EACH ROW WHEN (NEW.mailbox_id = '{{mailbox}}') EXECUTE FUNCTION mail.refuse_record();
            """);
        try
        {
            await Data(await lucas.DeleteAsync($"/api/v1/calendar/events/{id}"));
        }
        finally
        {
            await stack.SqlAsync("DROP TRIGGER refuse_record ON mail.invite_messages; DROP FUNCTION mail.refuse_record();");
        }

        (await mine.SingleAsync()).Status.Should().Be("CANCELLED");
    }

    [Fact]
    public async Task A_guest_who_deletes_a_meeting_can_tell_its_organizer()
    {
        // BUG-730: it was gone from the guest's calendar and the organizer went on counting on them.
        await using var scope = stack.ApiScope();
        var tenant = await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().Users.IgnoreQueryFilters()
            .Where(u => u.PrimaryEmail == "lucas@acme.test").Select(u => u.TenantId).SingleAsync();
        var tag = Guid.NewGuid().ToString("N")[..8];
        var email = $"leaves-{tag}@acme.test";
        var sub = await stack.SignInNewPersonAsync(tenant, email);
        using var guest = stack.BlueIdClient(stack.BlueId.UserToken(sub.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        using var lucas = await Client("lucas@acme.test");
        var day = new DateTimeOffset(DateTimeOffset.UtcNow.Date.AddDays(5).AddHours(9), TimeSpan.Zero);

        async Task<(Guid Mine, Guid Theirs, Guid Invitation)> Meeting(string title, string? rule = null)
        {
            var mine = (await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", new
            {
                summary = title, start = day, end = day.AddHours(1), allDay = false, timeZone = "UTC", recurrenceRule = rule,
                attendees = new[] { new { name = "Guest", address = email } },
            }))).GetProperty("id").GetGuid();
            var invitation = await LatestMessage(guest, "Invitation: " + title);
            await Data(await guest.PostAsJsonAsync($"/api/v1/mail/messages/{invitation}/invite/respond", new { response = "ACCEPTED", sendReply = true }));
            return (mine, (await Events(guest)).First(e => e.GetProperty("summary").GetString() == title).GetProperty("id").GetGuid(), invitation);
        }

        async Task<List<JsonElement>> Events(HttpClient api) => [.. (await Data(await api.GetAsync(Range(day.AddDays(-1), day.AddDays(20))))).EnumerateArray()];
        async Task<string?> Answer(Guid id) =>
            (await Events(lucas)).First(e => e.GetProperty("id").GetGuid() == id).GetProperty("attendees")[0].GetProperty("response").GetString();
        async Task<List<string?>> Subjects() => [.. (await Data(await lucas.GetAsync("/api/v1/mail/conversations?view=all&limit=100"))).GetProperty("items").EnumerateArray()
            .Select(c => c.GetProperty("subject").GetString())];

        // Told: the guest list and a mail say so, and the invitation shows the answer.
        var told = await Meeting("Told " + tag);
        (await Answer(told.Mine)).Should().Be("ACCEPTED");
        await Data(await guest.DeleteAsync($"/api/v1/calendar/events/{told.Theirs}?decline=true"));
        (await Answer(told.Mine)).Should().Be("DECLINED");
        (await Subjects()).Should().Contain("Đã từ chối: Told " + tag);
        (await Events(guest)).Should().NotContain(e => e.GetProperty("id").GetGuid() == told.Theirs);
        (await Data(await guest.GetAsync($"/api/v1/mail/messages/{told.Invitation}/invite"))).GetProperty("myResponse").GetString().Should().Be("DECLINED");

        // Not told, as asked.
        var quiet = await Meeting("Quiet " + tag);
        await Data(await guest.DeleteAsync($"/api/v1/calendar/events/{quiet.Theirs}"));
        (await Answer(quiet.Mine)).Should().Be("ACCEPTED");

        // One meeting of a series: the answer names that one, and the series stays accepted.
        var series = await Meeting("Series " + tag, "FREQ=WEEKLY;COUNT=3");
        var second = Uri.EscapeDataString(day.AddDays(7).ToString("O"));
        await Data(await guest.DeleteAsync($"/api/v1/calendar/events/{series.Theirs}?occurrence={second}&decline=true"));
        (await Answer(series.Mine)).Should().Be("ACCEPTED");
        (await Events(guest)).Count(e => e.GetProperty("id").GetGuid() == series.Theirs).Should().Be(2);
        var card = await Data(await lucas.GetAsync($"/api/v1/mail/messages/{await LatestMessage(lucas, "Đã từ chối: Series " + tag)}/invite"));
        card.GetProperty("occurrence").GetDateTimeOffset().Should().Be(day.AddDays(7));
    }

    [Fact]
    public async Task An_accepted_invitation_is_reminded_of_as_the_person_chose()
    {
        // BUG-723: it came without a reminder, whatever "Default reminders" said.
        await using var scope = stack.ApiScope();
        var tenant = await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().Users.IgnoreQueryFilters()
            .Where(u => u.PrimaryEmail == "lucas@acme.test").Select(u => u.TenantId).SingleAsync();
        var tag = Guid.NewGuid().ToString("N")[..8];
        var email = $"remind-{tag}@acme.test";
        var sub = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(sub.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        async Task<int?> Accepted(string name, int day)
        {
            await SendMeetingMail("lucas@acme.test", email, "REQUEST", $"{name} {tag}",
                $"UID:{name}-{tag}@outside.test\r\nORGANIZER:mailto:lucas@acme.test\r\nATTENDEE:mailto:{email}\r\nDTSTART:2027110{day}T090000Z\r\nDTEND:2027110{day}T100000Z\r\nSUMMARY:{name} {tag}\r\n");
            var message = await LatestMessage(api, $"{name} {tag}");
            await Data(await api.PostAsJsonAsync($"/api/v1/mail/messages/{message}/invite/respond", new { response = "ACCEPTED", sendReply = false }));
            var e = (await Data(await api.GetAsync(Range(new DateTimeOffset(2027, 11, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2027, 11, 9, 0, 0, 0, TimeSpan.Zero)))))
                .EnumerateArray().Single(x => x.GetProperty("summary").GetString() == $"{name} {tag}").GetProperty("reminderMinutes");
            return e.ValueKind == JsonValueKind.Null ? null : e.GetInt32();
        }

        (await Accepted("Default", 2)).Should().Be(10);
        await Data(await api.PatchAsJsonAsync("/api/v1/me/settings", new { defaultReminderMinutes = 30 }));
        (await Accepted("Chosen", 3)).Should().Be(30);
        await Data(await api.PatchAsJsonAsync("/api/v1/me/settings", new { defaultReminderMinutes = (int?)null }));
        (await Accepted("None", 4)).Should().BeNull();
    }

    [Fact]
    public async Task An_invitation_to_a_series_brings_its_moved_and_cancelled_meetings()
    {
        // BUG-713: Google sends the series and its changed meetings in one calendar object; only the series was read.
        using var priya = await Client("priya@acme.test");
        const string organizer = "lucas@acme.test";
        var tag = Guid.NewGuid().ToString("N")[..8];
        var title = "Series with changes " + tag;
        var start = new DateTimeOffset(2027, 10, 4, 9, 0, 0, TimeSpan.Zero);
        static string At(DateTimeOffset t) => t.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        DateTimeOffset Day(int n) => start.AddDays(n);
        string Event(int sequence, DateTimeOffset at, string extra) =>
            $"UID:changes-{tag}@outside.test\r\nSEQUENCE:{sequence}\r\nORGANIZER:mailto:{organizer}\r\nATTENDEE:mailto:priya@acme.test\r\nDTSTART:{At(at)}\r\nDTEND:{At(at.AddHours(1))}\r\nSUMMARY:{title}\r\n{extra}";
        string Moved(int sequence, int day, int hours) => "END:VEVENT\r\nBEGIN:VEVENT\r\n" + Event(sequence, Day(day).AddHours(hours), $"RECURRENCE-ID:{At(Day(day))}\r\n");
        async Task<Guid> Open(string subject, string vevent)
        {
            await SendMeetingMail(organizer, "priya@acme.test", "REQUEST", subject + tag, vevent);
            var message = await LatestMessage(priya, subject + tag);
            await Data(await priya.GetAsync($"/api/v1/mail/messages/{message}/invite"));
            return message;
        }

        async Task Answer(Guid message, string response) =>
            await Data(await priya.PostAsJsonAsync($"/api/v1/mail/messages/{message}/invite/respond", new { response, sendReply = false }));
        async Task<List<DateTimeOffset>> Times() => (await Data(await priya.GetAsync(Range(start.AddDays(-1), start.AddDays(10))))).EnumerateArray()
            .Where(e => e.GetProperty("summary").GetString() == title).Select(e => e.GetProperty("start").GetDateTimeOffset()).Order().ToList();

        const string daily = "RRULE:FREQ=DAILY;COUNT=5\r\n";
        var invitation = await Open("C1 ", Event(1, start, daily) + Moved(1, 2, 4) + Moved(1, 3, 0) + "STATUS:CANCELLED\r\n");
        await Answer(invitation, "ACCEPTED");
        (await Times()).Should().Equal(Day(0), Day(1), Day(2).AddHours(4), Day(4));

        // Another answer to the invitation is the answer to its moved meeting too.
        await Answer(invitation, "DECLINED");
        (await Times()).Should().BeEmpty();
        await Answer(invitation, "ACCEPTED");
        (await Times()).Should().Equal(Day(0), Day(1), Day(2).AddHours(4), Day(4));

        // A new version moves one more.
        await Open("C2 ", Event(2, start, daily) + Moved(2, 1, 2) + Moved(1, 2, 4));
        (await Times()).Should().Equal(Day(0), Day(1).AddHours(2), Day(2).AddHours(4), Day(4));
    }

    [Fact]
    public async Task A_guest_answering_one_meeting_of_a_series_does_not_answer_the_series()
    {
        // BUG-550: "no" to one meeting showed the guest as declining all of them.
        using var lucas = await Client("lucas@acme.test");
        var title = "One no " + Guid.NewGuid().ToString("N")[..6];
        var start = new DateTimeOffset(2027, 9, 6, 9, 0, 0, TimeSpan.Zero);
        var id = (await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = title, start, end = start.AddHours(1), allDay = false, timeZone = "UTC", recurrenceRule = "FREQ=DAILY;COUNT=3", reminderMinutes = (int?)null,
            attendees = new[] { new { name = "Priya", address = "priya@acme.test" } },
        }))).GetProperty("id").GetGuid();
        string uid;
        await using (var scope = stack.ApiScope())
        {
            uid = await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().CalendarItems.IgnoreQueryFilters().Where(x => x.Id == id).Select(x => x.Uid).SingleAsync();
        }

        async Task<string?> AfterReply(string subject, string extra)
        {
            await SendMeetingMail("priya@acme.test", "lucas@acme.test", "REPLY", subject + title,
                $"UID:{uid}\r\nORGANIZER:mailto:lucas@acme.test\r\nATTENDEE;PARTSTAT=DECLINED:mailto:priya@acme.test\r\n{extra}");
            await Data(await lucas.GetAsync($"/api/v1/mail/messages/{await LatestMessage(lucas, subject + title)}/invite"));
            await using var scope = stack.ApiScope();
            return Application.Features.Calendar.Calendars.People(await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().CalendarItems.IgnoreQueryFilters()
                .Where(x => x.Id == id).Select(x => x.Attendees).SingleAsync()).Single().Response;
        }

        (await AfterReply("One: ", "RECURRENCE-ID:20270907T090000Z\r\n")).Should().NotBe("DECLINED");
        (await AfterReply("All: ", "")).Should().Be("DECLINED");
    }

    [Fact]
    public async Task Answers_of_guests_arriving_at_once_are_all_kept_also_while_the_organizer_edits()
    {
        // BUG-543: each answer read the guest list, changed one name and wrote the whole list back; the last one written won.
        using var lucas = await Client("lucas@acme.test");
        var title = "Many answers " + Guid.NewGuid().ToString("N")[..6];
        var start = new DateTimeOffset(2027, 5, 3, 9, 0, 0, TimeSpan.Zero);
        var guests = Enumerable.Range(1, 12).Select(i => $"guest{i}@doitac.test").ToArray();
        object Body(string location) => new
        {
            summary = title, location, start, end = start.AddHours(1), allDay = false, timeZone = "UTC", reminderMinutes = (int?)null, updateOnlyChanged = true,
            attendees = guests.Select(g => new { name = (string?)null, address = g }).ToArray(),
        };
        var id = (await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", Body("A")))).GetProperty("id").GetGuid();
        string uid;
        Guid tenant, user;
        await using (var scope = stack.ApiScope())
        {
            (uid, tenant, user) = await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().CalendarItems.IgnoreQueryFilters().Where(x => x.Id == id)
                .Select(x => new ValueTuple<string, Guid, Guid>(x.Uid, x.TenantId, x.UserId)).SingleAsync();
        }

        async Task Answer(string guest)
        {
            await using var scope = stack.ApiScope();
            await scope.ServiceProvider.GetRequiredService<Application.Features.Calendar.Calendars>().ApplyFromMailAsync(tenant, user,
                new Application.Features.Calendar.CalendarEvent("REPLY", uid, 0, title, null, null, start, start.AddHours(1), false, "UTC", null, null, null,
                    [new Application.Features.Calendar.CalendarPerson(null, guest, "ACCEPTED", null)], null), guest, default);
        }

        await Task.WhenAll(guests.Select(g => Task.Run(() => Answer(g)))
            .Append(Task.Run(async () => await Data(await lucas.PutAsJsonAsync($"/api/v1/calendar/events/{id}", Body("B"))))));
        await using var check = stack.ApiScope();
        var item = await check.ServiceProvider.GetRequiredService<BlueMailDbContext>().CalendarItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.Id == id);
        item.Location.Should().Be("B");
        Application.Features.Calendar.Calendars.People(item.Attendees).Select(p => (p.Address, p.Response)).Should().BeEquivalentTo(guests.Select(g => (g, "ACCEPTED")));
    }

    [Fact]
    public async Task Occurrences_deleted_at_once_all_stay_deleted()
    {
        // BUG-544: the list of removed times was read and written back whole: a deleted meeting came back.
        using var lucas = await Client("lucas@acme.test");
        var title = "Daily " + Guid.NewGuid().ToString("N")[..6];
        var start = new DateTimeOffset(2027, 6, 7, 9, 0, 0, TimeSpan.Zero);
        var id = (await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = title, start, end = start.AddHours(1), allDay = false, timeZone = "UTC", recurrenceRule = "FREQ=DAILY;COUNT=10", reminderMinutes = (int?)null,
        }))).GetProperty("id").GetGuid();
        await Task.WhenAll(Enumerable.Range(1, 8).Select(i => Task.Run(async () =>
            await Data(await lucas.DeleteAsync($"/api/v1/calendar/events/{id}?occurrence={Uri.EscapeDataString(start.AddDays(i).ToString("O"))}")))));
        var left = (await Data(await lucas.GetAsync(Range(start.AddDays(-1), start.AddDays(20))))).EnumerateArray().Where(e => e.GetProperty("summary").GetString() == title)
            .Select(e => e.GetProperty("start").GetDateTimeOffset()).ToList();
        left.Should().BeEquivalentTo(new[] { start, start.AddDays(9) });
    }

    [Fact]
    public async Task Changing_one_occurrence_in_a_full_calendar_or_twice_loses_and_doubles_nothing()
    {
        // BUG-545: the occurrence left the series (and the guests were told) before the copy was refused; asked twice, it was copied twice.
        using var sofia = await Client("sofia@acme.test");
        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var (user, tenant) = await db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "sofia@acme.test").Select(u => new ValueTuple<Guid, Guid>(u.Id, u.TenantId)).SingleAsync();
        var title = "Full " + Guid.NewGuid().ToString("N")[..6];
        var start = new DateTimeOffset(2027, 7, 5, 9, 0, 0, TimeSpan.Zero);
        var id = (await Data(await sofia.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = title, start, end = start.AddHours(1), allDay = false, timeZone = "UTC", recurrenceRule = "FREQ=WEEKLY;COUNT=3", reminderMinutes = (int?)null,
        }))).GetProperty("id").GetGuid();
        var second = start.AddDays(7);
        Task<HttpResponseMessage> Move() => sofia.PutAsJsonAsync($"/api/v1/calendar/events/{id}?occurrence={Uri.EscapeDataString(second.ToString("O"))}", new
        {
            summary = title, start = second.AddHours(5), end = second.AddHours(6), allDay = false, timeZone = "UTC", reminderMinutes = (int?)null,
        });
        async Task<List<DateTimeOffset>> Times() => (await Data(await sofia.GetAsync(Range(start.AddDays(-1), start.AddDays(20))))).EnumerateArray()
            .Where(e => e.GetProperty("summary").GetString() == title).Select(e => e.GetProperty("start").GetDateTimeOffset()).ToList();
        try
        {
            var fill = Application.Features.Calendar.CalendarLimits.MaxItems - await db.CalendarItems.IgnoreQueryFilters().CountAsync(x => x.UserId == user && x.DeletedAt == null);
            var day = new DateTimeOffset(2028, 3, 1, 9, 0, 0, TimeSpan.Zero);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO cal.events (tenant_id, user_id, uid, sequence, summary, start_at, end_at, all_day, time_zone, exception_dates, is_organizer, attendees, status)
                SELECT {tenant}, {user}, 'bug545-' || g, 0, 'filler', {day}, {day.AddHours(1)}, false, 'UTC', ARRAY[]::timestamptz[], true, '[]', 'CONFIRMED'
                FROM generate_series(1, {fill}) g
                """);
            var refused = await Move();
            (await refused.Content.ReadAsStringAsync()).Should().Contain("too_many_events");
            (await Times()).Should().BeEquivalentTo(new[] { start, second, start.AddDays(14) });
        }
        finally
        {
            await db.CalendarItems.IgnoreQueryFilters().Where(x => x.UserId == user && x.Uid.StartsWith("bug545-")).ExecuteDeleteAsync();
        }

        var twice = await Task.WhenAll(Move(), Move());
        twice.Count(r => r.IsSuccessStatusCode).Should().Be(1);
        (await Times()).Should().BeEquivalentTo(new[] { start, second.AddHours(5), start.AddDays(14) });
    }

    [Fact]
    public async Task A_meeting_whose_guests_cannot_be_told_past_the_days_sending_limit_stays_as_it_is()
    {
        // The change was saved and only its mail refused: a new event was there once more at every click, a deleted meeting was gone
        // without a word to its guests, a changed one stood in their calendars at the old time.
        var tag = Guid.NewGuid().ToString("N")[..8];
        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var tenant = await db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "somchai@bluemail.test").Select(u => u.TenantId).SingleAsync();
        var me = $"occ-{tag}@bluemail.test";
        var sub = await stack.SignInNewPersonAsync(tenant, me);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(sub.ToString(), tenant.ToString(), me, licenses: ["mail.standard"]));
        var start = new DateTimeOffset(2027, 8, 2, 9, 0, 0, TimeSpan.Zero);
        var second = start.AddDays(7);
        object Body(DateTimeOffset at, string? recurrenceRule, bool updateOnlyChanged, params string[] guests) => new
        {
            summary = "Limit " + tag, start = at, end = at.AddHours(1), allDay = false, timeZone = "UTC", recurrenceRule, updateOnlyChanged,
            attendees = guests.Select(address => new { name = (string?)null, address }),
        };
        const string somchai = "somchai@bluemail.test";
        var person = await db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == me).Select(u => u.Id).SingleAsync();
        var valkey = scope.ServiceProvider.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>().GetDatabase();
        var key = $"bm:sendlimit:person:{DateTime.UtcNow:yyyyMMdd}:{person:N}";
        Task Left(int recipients) => valkey.StringSetAsync(key, BlueMail.Application.Features.Sending.TenantSendingLimit.MaxRecipientsPerPersonPerDay - recipients, TimeSpan.FromHours(1));
        async Task<List<DateTimeOffset>> Times() => (await Data(await api.GetAsync(Range(start.AddDays(-1), start.AddDays(20))))).EnumerateArray()
            .Select(e => e.GetProperty("start").GetDateTimeOffset()).Order().ToList();

        var id = (await Data(await api.PostAsJsonAsync("/api/v1/calendar/events", Body(start, "FREQ=WEEKLY;COUNT=3", false, somchai)))).GetProperty("id").GetGuid();
        var one = $"/api/v1/calendar/events/{id}?occurrence={Uri.EscapeDataString(second.ToString("O"))}";
        await Left(0);
        foreach (var refused in new[]
                 {
                     await api.PostAsJsonAsync("/api/v1/calendar/events", Body(start.AddDays(1), null, false, somchai)),
                     await api.PutAsJsonAsync($"/api/v1/calendar/events/{id}", Body(start.AddHours(2), "FREQ=WEEKLY;COUNT=3", false, somchai)),
                     await api.PutAsJsonAsync($"/api/v1/calendar/events/{id}", Body(start.AddHours(2), "FREQ=WEEKLY;COUNT=3", false)), // the guest gets a cancellation
                     await api.PutAsJsonAsync(one, Body(second.AddHours(5), null, false, somchai)),
                     await api.PutAsJsonAsync(one, Body(second.AddHours(5), null, false)),
                     await api.PostAsJsonAsync($"/api/v1/calendar/events/{id}/forward", new { addresses = new[] { "mei@bluemail.test" } }),
                     await api.DeleteAsync(one),
                     await api.DeleteAsync($"/api/v1/calendar/events/{id}"),
                 })
        {
            refused.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, refused.RequestMessage!.Method + " " + refused.RequestMessage.RequestUri);
            (await Times()).Should().Equal(start, second, start.AddDays(14));
        }

        var kept = await db.CalendarItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.Id == id);
        (kept.Sequence, Application.Features.Calendar.Calendars.People(kept.Attendees).Select(p => p.Address).Single()).Should().Be((0, somchai));
        await Data(await api.PostAsJsonAsync("/api/v1/calendar/events", Body(start.AddDays(1), null, false))); // nobody to tell

        // The mail of one change needs as much as is left, or none of it goes; what is known only on the way (here the series' changed
        // meeting) is told to the organizer.
        await Left(1);
        (await api.PutAsJsonAsync(one, Body(second.AddHours(5), null, false, somchai, "mei@bluemail.test"))).StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "two people to tell");
        await Data(await api.PutAsJsonAsync(one, Body(second.AddHours(5), null, false, somchai)));
        await Left(1);
        await Data(await api.PutAsJsonAsync($"/api/v1/calendar/events/{id}", Body(start, "FREQ=WEEKLY;COUNT=3", true, somchai, "mei@bluemail.test")));
        var notice = await LatestMessage(api, "Delivery Status Notification (Failure)");
        (await (await api.GetAsync($"/api/v1/mail/messages/{notice}/original")).Content.ReadAsStringAsync()).Should().Contain("mei@bluemail.test").And.Contain("sending limit").And.NotContain(somchai);
        await valkey.KeyDeleteAsync(key);
        await Data(await api.DeleteAsync($"/api/v1/calendar/events/{id}"));
        (await Times()).Should().Equal(start.AddDays(1));
    }

    [Fact]
    public async Task Changes_of_one_meeting_made_at_once_reach_the_guests_under_numbers_of_their_own()
    {
        // The number was read, raised and written back: two changes at once went out under one, and guests ignored the second.
        using var lucas = await Client("lucas@acme.test");
        var title = "Numbers " + Guid.NewGuid().ToString("N")[..6];
        var start = new DateTimeOffset(2027, 5, 3, 9, 0, 0, TimeSpan.Zero);
        object Body(int minutes) => new
        {
            summary = title, start = start.AddMinutes(minutes), end = start.AddHours(1), allDay = false, timeZone = "UTC", recurrenceRule = "FREQ=DAILY;COUNT=30", reminderMinutes = (int?)null,
            attendees = new[] { new { name = (string?)null, address = "sofia@acme.test" } },
        };
        var id = (await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", Body(0)))).GetProperty("id").GetGuid();
        for (var round = 0; round < 3; round++)
        {
            await Task.WhenAll(Enumerable.Range(1, 6).Select(i => Task.Run(async () =>
                await Data(i % 3 == 0
                    ? await lucas.DeleteAsync($"/api/v1/calendar/events/{id}?occurrence={Uri.EscapeDataString(start.AddDays((round * 6) + i).ToString("O"))}")
                    : await lucas.PutAsJsonAsync($"/api/v1/calendar/events/{id}", Body(0))))));
        }

        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var item = await db.CalendarItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.Id == id);
        var sent = await db.InviteMessages.IgnoreQueryFilters().Where(x => x.Uid == item.Uid && x.Method == "REQUEST"
            && db.Mailboxes.IgnoreQueryFilters().Any(m => m.Id == x.MailboxId && db.Users.IgnoreQueryFilters().Any(u => u.Id == m.OwnerId && u.PrimaryEmail == "sofia@acme.test")))
            .Select(x => x.Sequence).ToListAsync();
        sent.Should().BeEquivalentTo(Enumerable.Range(0, 19), "one invitation and 18 changes, to a guest who has not answered");
        item.Sequence.Should().Be(18);
        item.ExceptionDates.Should().HaveCount(6);
        await Data(await lucas.DeleteAsync($"/api/v1/calendar/events/{id}"));
    }

    [Fact]
    public async Task Moving_a_whole_series_keeps_its_deleted_and_changed_meetings_out()
    {
        // BUG-721: they stayed out at the old time of day only: the deleted meeting came back, and the changed one stood there twice.
        using var lucas = await Client("lucas@acme.test");
        var title = "Series moves " + Guid.NewGuid().ToString("N")[..6];
        var start = new DateTimeOffset(2028, 1, 3, 9, 0, 0, TimeSpan.Zero);
        object Body(DateTimeOffset at, string? rule) => new { summary = title, start = at, end = at.AddHours(1), allDay = false, timeZone = "UTC", recurrenceRule = rule, reminderMinutes = (int?)null };
        const string weekly = "FREQ=WEEKLY;COUNT=4";
        var id = (await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", Body(start, weekly)))).GetProperty("id").GetGuid();
        string One(int week) => $"/api/v1/calendar/events/{id}?occurrence={Uri.EscapeDataString(start.AddDays(7 * week).ToString("O"))}";
        await Data(await lucas.DeleteAsync(One(1)));
        await Data(await lucas.PutAsJsonAsync(One(2), Body(start.AddDays(14).AddHours(6), null)));

        await Data(await lucas.PutAsJsonAsync($"/api/v1/calendar/events/{id}", Body(start.AddHours(1), weekly)));
        (await Data(await lucas.GetAsync(Range(start.AddDays(-1), start.AddDays(30))))).EnumerateArray().Where(e => e.GetProperty("summary").GetString() == title)
            .Select(e => e.GetProperty("start").GetDateTimeOffset()).Should().BeEquivalentTo(new[] { start.AddHours(1), start.AddDays(14).AddHours(6), start.AddDays(21).AddHours(1) });
        await Data(await lucas.DeleteAsync($"/api/v1/calendar/events/{id}"));
    }

    [Fact]
    public async Task Deleting_a_whole_series_takes_its_changed_meetings_along()
    {
        // BUG-719: the meeting moved to another time stayed on the calendar, and its guest was never told.
        using var lucas = await Client("lucas@acme.test");
        using var priya = await Client("priya@acme.test");
        var title = "Series gone " + Guid.NewGuid().ToString("N")[..6];
        var start = new DateTimeOffset(2027, 11, 8, 9, 0, 0, TimeSpan.Zero);
        var second = start.AddDays(7);
        object Body(string summary, DateTimeOffset at, string? rule) => new
        {
            summary, start = at, end = at.AddHours(1), allDay = false, timeZone = "UTC", recurrenceRule = rule, reminderMinutes = (int?)null,
            attendees = new[] { new { name = (string?)null, address = "priya@acme.test" } },
        };
        var id = (await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", Body(title, start, "FREQ=WEEKLY;COUNT=3")))).GetProperty("id").GetGuid();
        await Data(await lucas.PutAsJsonAsync($"/api/v1/calendar/events/{id}?occurrence={Uri.EscapeDataString(second.ToString("O"))}", Body(title + " moved", second.AddHours(5), null)));
        var other = (await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", Body(title + " other", second.AddHours(8), null)))).GetProperty("id").GetGuid();
        async Task<List<string?>> Mine() => (await Data(await lucas.GetAsync(Range(start.AddDays(-1), start.AddDays(20))))).EnumerateArray()
            .Select(e => e.GetProperty("summary").GetString()).Where(s => s!.StartsWith(title, StringComparison.Ordinal)).ToList();
        (await Mine()).Should().BeEquivalentTo(title, title + " moved", title, title + " other");

        await Data(await lucas.DeleteAsync($"/api/v1/calendar/events/{id}"));
        (await Mine()).Should().Equal(title + " other");
        await LatestMessage(priya, "Cancelled: " + title);
        await LatestMessage(priya, "Cancelled: " + title + " moved");
        await Data(await lucas.DeleteAsync($"/api/v1/calendar/events/{other}"));
    }

    [Fact]
    public async Task Guests_added_to_or_removed_from_a_series_are_told_about_its_changed_meetings()
    {
        // BUG-726: the series leaves the moved meeting out, and only its first guests knew of it.
        using var lucas = await Client("lucas@acme.test");
        using var priya = await Client("priya@acme.test");
        using var tomas = await Client("tomas@acme.test");
        var title = "Series guests " + Guid.NewGuid().ToString("N")[..6];
        var start = new DateTimeOffset(2027, 10, 4, 9, 0, 0, TimeSpan.Zero);
        var second = start.AddDays(7);
        object Body(string summary, DateTimeOffset at, string? rule, params string[] guests) => new
        {
            summary, start = at, end = at.AddHours(1), allDay = false, timeZone = "UTC", recurrenceRule = rule, reminderMinutes = (int?)null,
            attendees = guests.Select(address => new { name = (string?)null, address }),
        };
        async Task<string[]> GuestsOf(string summary) => (await Data(await lucas.GetAsync(Range(start.AddDays(-1), start.AddDays(20))))).EnumerateArray()
            .First(e => e.GetProperty("summary").GetString() == summary).GetProperty("attendees").EnumerateArray().Select(a => a.GetProperty("address").GetString()!).ToArray();

        var id = (await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", Body(title, start, "FREQ=WEEKLY;COUNT=3", "priya@acme.test")))).GetProperty("id").GetGuid();
        await Data(await lucas.PutAsJsonAsync($"/api/v1/calendar/events/{id}?occurrence={Uri.EscapeDataString(second.ToString("O"))}", Body(title + " moved", second.AddHours(5), null, "priya@acme.test")));
        await Data(await lucas.PutAsJsonAsync($"/api/v1/calendar/events/{id}", Body(title, start, "FREQ=WEEKLY;COUNT=3", "tomas@acme.test")));

        (await GuestsOf(title)).Should().Equal("tomas@acme.test");
        (await GuestsOf(title + " moved")).Should().Equal("tomas@acme.test");
        var invite = await LatestMessage(tomas, $"Invitation: {title} moved");
        (await Data(await tomas.GetAsync($"/api/v1/mail/messages/{invite}/invite"))).GetProperty("start").GetDateTimeOffset().Should().Be(second.AddHours(5));
        await LatestMessage(priya, $"Cancelled: {title} moved");

        // The organizer forwarding the series adds guests too.
        await Data(await lucas.PostAsJsonAsync($"/api/v1/calendar/events/{id}/forward", new { addresses = new[] { "ivan@acme.test" } }));
        (await GuestsOf(title + " moved")).Should().BeEquivalentTo("tomas@acme.test", "ivan@acme.test");
        await Data(await lucas.DeleteAsync($"/api/v1/calendar/events/{id}"));
    }

    [Fact]
    public async Task Changed_meetings_of_a_series_keep_the_version_they_were_sent_with_when_a_guests_mailbox_fails()
    {
        // After one failed mail the number of the next meeting was sent but not stored: its next change had the same one, and guests ignored it.
        using var lucas = await Client("lucas@acme.test");
        var title = "Versions " + Guid.NewGuid().ToString("N")[..6];
        var start = new DateTimeOffset(2027, 11, 1, 9, 0, 0, TimeSpan.Zero);
        object Body(DateTimeOffset at, string? rule, params string[] guests) => new
        {
            summary = title, start = at, end = at.AddHours(1), allDay = false, timeZone = "UTC", recurrenceRule = rule, reminderMinutes = (int?)null,
            attendees = guests.Select(address => new { name = (string?)null, address }),
        };
        var id = (await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", Body(start, "FREQ=WEEKLY;COUNT=4", "sofia@acme.test")))).GetProperty("id").GetGuid();
        foreach (var at in new[] { start.AddDays(7), start.AddDays(14) })
        {
            await Data(await lucas.PutAsJsonAsync($"/api/v1/calendar/events/{id}?occurrence={Uri.EscapeDataString(at.ToString("O"))}", Body(at.AddHours(3), null, "sofia@acme.test")));
        }

        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var apart = db.CalendarItems.IgnoreQueryFilters().Where(x => x.Summary == title && x.IsOrganizer && x.RecurrenceRule == null).OrderBy(x => x.StartAt).Select(x => x.Sequence);
        var sent = await apart.ToListAsync();
        var mailbox = await db.Mailboxes.IgnoreQueryFilters().Where(m => db.Users.IgnoreQueryFilters().Any(u => u.Id == m.OwnerId && u.PrimaryEmail == "tomas@acme.test")).Select(m => m.Id).SingleAsync();
        await using (await stack.RefuseWritesAsync(mailbox))
        {
            await Data(await lucas.PutAsJsonAsync($"/api/v1/calendar/events/{id}", Body(start, "FREQ=WEEKLY;COUNT=4", "sofia@acme.test", "tomas@acme.test")));
        }

        (await apart.ToListAsync()).Should().Equal(sent.Select(n => n + 1));
        await Data(await lucas.DeleteAsync($"/api/v1/calendar/events/{id}"));
    }

    [Fact]
    public async Task Moving_one_meeting_of_a_series_moves_it_in_the_guests_calendar_with_one_mail()
    {
        // BUG-1027: the guest got the series without that meeting and a new invitation: the meeting was gone from their calendar until
        // they answered. As in Outlook: one mail about that meeting, which moves and asks again; deleting one sends its cancellation.
        using var lucas = await Client("lucas@acme.test");
        using var priya = await Client("priya@acme.test");
        using var tomas = await Client("tomas@acme.test");
        var title = "One moves " + Guid.NewGuid().ToString("N")[..6];
        var start = new DateTimeOffset(2028, 2, 7, 9, 0, 0, TimeSpan.Zero);
        object Body(string summary, DateTimeOffset at, string? rule, params string[] guests) => new
        {
            summary, start = at, end = at.AddHours(1), allDay = false, timeZone = "Asia/Ho_Chi_Minh", recurrenceRule = rule, reminderMinutes = (int?)null,
            attendees = guests.Select(address => new { name = (string?)null, address }),
        };
        async Task<int> Mails(HttpClient who) => (await Data(await who.GetAsync("/api/v1/mail/conversations?view=all&limit=100&threads=false"))).GetProperty("items").EnumerateArray()
            .Count(m => m.GetProperty("subject").GetString()!.Contains(title, StringComparison.Ordinal));
        async Task<List<(string, DateTimeOffset, string?)>> Theirs() => [.. (await Data(await priya.GetAsync(Range(start.AddDays(-1), start.AddDays(40))))).EnumerateArray()
            .Where(e => e.GetProperty("summary").GetString()!.StartsWith(title, StringComparison.Ordinal))
            .Select(e => (e.GetProperty("summary").GetString()!, e.GetProperty("start").GetDateTimeOffset(), e.GetProperty("myResponse").GetString())).OrderBy(e => e.Item2)];

        var id = (await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", Body(title, start, "FREQ=WEEKLY;COUNT=4", "priya@acme.test", "tomas@acme.test")))).GetProperty("id").GetGuid();
        await Data(await priya.PostAsJsonAsync($"/api/v1/mail/messages/{await LatestMessage(priya, "Invitation: " + title)}/invite/respond", new { response = "ACCEPTED", sendReply = true }));
        var (before, tomasBefore) = (await Mails(priya), await Mails(tomas));

        // The second one moves by five hours, and Tomas no longer comes to it.
        var second = start.AddDays(7);
        string One(int week) => $"/api/v1/calendar/events/{id}?occurrence={Uri.EscapeDataString(start.AddDays(7 * week).ToString("O"))}";
        var moved = (await Data(await lucas.PutAsJsonAsync(One(1), Body(title + " moved", second.AddHours(5), null, "priya@acme.test")))).GetProperty("id").GetGuid();
        (await Mails(priya)).Should().Be(before + 1);
        (await Mails(tomas)).Should().Be(tomasBefore + 1);
        var again = await LatestMessage(tomas, "Invitation: " + title); // not answered yet: the series, without that meeting for him
        (await (await tomas.GetAsync($"/api/v1/mail/messages/{again}/original")).Content.ReadAsStringAsync()).Should().NotContain(title + " moved");
        (await Theirs()).Should().Equal((title, start, "ACCEPTED"), (title + " moved", second.AddHours(5), "NEEDS-ACTION"), (title, start.AddDays(14), "ACCEPTED"), (title, start.AddDays(21), "ACCEPTED"));

        // Their answer is for that meeting, in the organizer's list too.
        await Data(await priya.PostAsJsonAsync($"/api/v1/mail/messages/{await LatestMessage(priya, "Invitation: " + title + " moved")}/invite/respond", new { response = "ACCEPTED", sendReply = true }));
        var mine = (await Data(await lucas.GetAsync(Range(start.AddDays(-1), start.AddDays(40))))).EnumerateArray().Where(e => e.GetProperty("id").GetGuid() == moved).Single();
        mine.GetProperty("attendees")[0].GetProperty("response").GetString().Should().Be("ACCEPTED");

        // A change of the whole series says that this one is elsewhere; it stays there, once.
        await Data(await lucas.PutAsJsonAsync($"/api/v1/calendar/events/{id}", Body(title + " again", start, "FREQ=WEEKLY;COUNT=4", "priya@acme.test", "tomas@acme.test")));
        (await Theirs()).Should().Equal((title + " again", start, "ACCEPTED"), (title + " moved", second.AddHours(5), "ACCEPTED"), (title + " again", start.AddDays(14), "ACCEPTED"), (title + " again", start.AddDays(21), "ACCEPTED"));

        // Moved once more: the same meeting, not another.
        await Data(await lucas.PutAsJsonAsync($"/api/v1/calendar/events/{moved}", Body(title + " moved", second.AddHours(6), null, "priya@acme.test")));
        (await Theirs()).Should().HaveCount(4).And.Contain((title + " moved", second.AddHours(6), "NEEDS-ACTION"));

        before = await Mails(priya);
        await Data(await lucas.DeleteAsync(One(2)));
        (await Mails(priya)).Should().Be(before + 1);
        await LatestMessage(priya, "Cancelled: " + title + " again");
        (await Theirs()).Select(e => e.Item2).Should().Equal(start, second.AddHours(6), start.AddDays(21));
        await Data(await lucas.DeleteAsync($"/api/v1/calendar/events/{id}"));
    }

    [Fact]
    public async Task A_guest_who_answers_a_series_late_gets_its_meetings_as_they_are_now()
    {
        // BUG-1027: told of the moved and the deleted meeting alone, their "yes" to the series brought both back at the old time.
        using var lucas = await Client("lucas@acme.test");
        using var priya = await Client("priya@acme.test");
        var title = "Late yes " + Guid.NewGuid().ToString("N")[..6];
        var start = new DateTimeOffset(2028, 3, 6, 9, 0, 0, TimeSpan.Zero);
        object Body(string summary, DateTimeOffset at, string? rule) => new
        {
            summary, start = at, end = at.AddHours(1), allDay = false, timeZone = "UTC", recurrenceRule = rule, reminderMinutes = (int?)null,
            attendees = new[] { new { name = (string?)null, address = "priya@acme.test" } },
        };
        var id = (await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", Body(title, start, "FREQ=WEEKLY;COUNT=4")))).GetProperty("id").GetGuid();
        string One(int week) => $"/api/v1/calendar/events/{id}?occurrence={Uri.EscapeDataString(start.AddDays(7 * week).ToString("O"))}";
        await Data(await lucas.PutAsJsonAsync(One(1), Body(title + " moved", start.AddDays(7).AddHours(5), null)));
        await Data(await lucas.DeleteAsync(One(2)));
        await Data(await priya.PostAsJsonAsync($"/api/v1/mail/messages/{await LatestMessage(priya, "Invitation: " + title)}/invite/respond", new { response = "ACCEPTED", sendReply = true }));
        (await Data(await priya.GetAsync(Range(start.AddDays(-1), start.AddDays(40))))).EnumerateArray()
            .Where(e => e.GetProperty("summary").GetString()!.StartsWith(title, StringComparison.Ordinal))
            .Select(e => (e.GetProperty("summary").GetString(), e.GetProperty("start").GetDateTimeOffset())).OrderBy(e => e.Item2)
            .Should().Equal((title, start), (title + " moved", start.AddDays(7).AddHours(5)), (title, start.AddDays(21)));
        await Data(await lucas.DeleteAsync($"/api/v1/calendar/events/{id}"));
    }

    [Fact]
    public async Task A_guest_who_deletes_one_meeting_still_gets_the_organizers_next_change()
    {
        // BUG-718: deleting it raised the version of the guest's copy, so the organizer's next one looked old.
        using var priya = await Client("priya@acme.test");
        const string organizer = "lucas@acme.test";
        var tag = Guid.NewGuid().ToString("N")[..8];
        var title = "Guest skips " + tag;
        var start = new DateTimeOffset(2027, 12, 6, 9, 0, 0, TimeSpan.Zero);
        static string At(DateTimeOffset t) => t.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        async Task<Guid> Open(int sequence, string place)
        {
            var subject = $"G{sequence} {tag}";
            await SendMeetingMail(organizer, "priya@acme.test", "REQUEST", subject,
                $"UID:skips-{tag}@outside.test\r\nSEQUENCE:{sequence}\r\nORGANIZER:mailto:{organizer}\r\nATTENDEE:mailto:priya@acme.test\r\nDTSTART:{At(start)}\r\nDTEND:{At(start.AddHours(1))}\r\nSUMMARY:{title}\r\nLOCATION:{place}\r\nRRULE:FREQ=DAILY;COUNT=3\r\n");
            var message = await LatestMessage(priya, subject);
            await Data(await priya.GetAsync($"/api/v1/mail/messages/{message}/invite"));
            return message;
        }

        async Task<List<JsonElement>> Mine() => (await Data(await priya.GetAsync(Range(start.AddDays(-1), start.AddDays(10))))).EnumerateArray()
            .Where(e => e.GetProperty("summary").GetString() == title).ToList();
        await Data(await priya.PostAsJsonAsync($"/api/v1/mail/messages/{await Open(0, "Room 1")}/invite/respond", new { response = "ACCEPTED", sendReply = false }));
        var id = (await Mine())[0].GetProperty("id").GetGuid();
        await Data(await priya.DeleteAsync($"/api/v1/calendar/events/{id}?occurrence={Uri.EscapeDataString(start.AddDays(1).ToString("O"))}"));

        await Open(1, "Room 2");
        var after = await Mine();
        after.Select(e => e.GetProperty("start").GetDateTimeOffset()).Should().BeEquivalentTo(new[] { start, start.AddDays(2) }, "what the guest deleted stays deleted");
        after.Should().OnlyContain(e => e.GetProperty("location").GetString() == "Room 2");
    }

    [Fact]
    public async Task One_occurrence_can_be_changed_on_its_own()
    {
        using var lucas = await Client("lucas@acme.test");
        var title = "Weekly one-off " + Guid.NewGuid().ToString("N")[..6];
        var start = new DateTimeOffset(2027, 4, 5, 9, 0, 0, TimeSpan.Zero);
        var series = await Data(await lucas.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = title, start, end = start.AddHours(1), allDay = false, timeZone = "UTC", recurrenceRule = "FREQ=WEEKLY;COUNT=3", reminderMinutes = (int?)null,
        }));
        var id = series.GetProperty("id").GetGuid();
        var second = start.AddDays(7);
        var moved = await Data(await lucas.PutAsJsonAsync($"/api/v1/calendar/events/{id}?occurrence={Uri.EscapeDataString(second.ToString("O"))}", new
        {
            summary = title + " (moved)", start = second.AddHours(5), end = second.AddHours(6), allDay = false, timeZone = "UTC", reminderMinutes = (int?)null,
        }));
        moved.GetProperty("id").GetGuid().Should().NotBe(id);
        moved.GetProperty("recurring").GetBoolean().Should().BeFalse();

        var items = (await Data(await lucas.GetAsync(Range(start.AddDays(-1), start.AddDays(20))))).EnumerateArray()
            .Where(e => e.GetProperty("summary").GetString()!.StartsWith(title, StringComparison.Ordinal)).ToList();
        items.Select(e => e.GetProperty("start").GetDateTimeOffset()).Should().BeEquivalentTo(new[] { start, second.AddHours(5), start.AddDays(14) });

        // A single event has no occurrences to split.
        (await lucas.PutAsJsonAsync($"/api/v1/calendar/events/{moved.GetProperty("id").GetGuid()}?occurrence={Uri.EscapeDataString(second.ToString("O"))}", new
        {
            summary = "x", start = second, end = second.AddHours(1), allDay = false, timeZone = "UTC",
        })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact] // BUG-607
    public async Task All_day_series_keeps_its_day_in_the_west()
    {
        // Kept at midnight UTC, which is Sunday evening in New York: "every Monday" showed on Tuesdays.
        using var c = await Client("sofia@acme.test");
        var monday = new DateTimeOffset(2027, 3, 1, 0, 0, 0, TimeSpan.Zero);
        var made = await c.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = "Duty in the west", start = monday, end = monday.AddDays(1), allDay = true, timeZone = "America/New_York",
            recurrenceRule = "FREQ=WEEKLY;BYDAY=MO;UNTIL=20270322T235959Z", attendees = Array.Empty<object>(),
        });
        made.StatusCode.Should().Be(HttpStatusCode.OK, await made.Content.ReadAsStringAsync());
        var list = await Data(await c.GetAsync(Range(monday.AddDays(-9), monday.AddDays(50))));
        list.EnumerateArray().Where(e => e.GetProperty("summary").GetString() == "Duty in the west").Select(e => e.GetProperty("start").GetDateTimeOffset())
            .Should().Equal(Enumerable.Range(0, 4).Select(w => monday.AddDays(7 * w))); // over the change to summer time too
    }

    [Fact] // BUG-608
    public async Task Export_leaves_free_time_out_of_busy_times()
    {
        using var c = await Client("sofia@acme.test");
        var day = new DateTimeOffset(2027, 5, 11, 0, 0, 0, TimeSpan.Zero);
        foreach (var (title, hour, showAs) in new[] { ("Lunch walk", 12, "FREE"), ("Review", 14, "BUSY") })
        {
            await Data(await c.PostAsJsonAsync("/api/v1/calendar/events", new { summary = title, start = day.AddHours(hour), end = day.AddHours(hour + 1), allDay = false, timeZone = "UTC", showAs }));
        }

        Task<string> Export(string detail) => c.GetStringAsync(
            $"/api/v1/calendar/export.ics?from={Uri.EscapeDataString(day.ToString("O"))}&to={Uri.EscapeDataString(day.AddDays(1).ToString("O"))}&detail={detail}");
        (await Export("BUSY")).Should().Contain("DTSTART:20270511T140000Z").And.NotContain("DTSTART:20270511T120000Z");
        (await Export("FULL")).Should().Contain("SUMMARY:Lunch walk").And.Contain("SUMMARY:Review");
    }
}

