using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BlueMail.Application.Features.Rules;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Persistence;
using BlueMail.IntegrationTests.Infrastructure;
using BlueMail.MailStore;
using BlueMail.MailStore.Search;
using BlueMail.Mime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BlueMail.IntegrationTests;

/// <summary>Phase 7: search operators, filters in the delivery path, blocking, forwarding, vacation.</summary>
[Collection(StackCollection.Name)]
public partial class RulesTests(StackFixture stack)
{
    private async Task<(Guid Tenant, Guid Mailbox, Guid User)> MailboxOf(string email)
    {
        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var user = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == email);
        return (user.TenantId, await db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == user.Id).Select(m => m.Id).SingleAsync(), user.Id);
    }

    /// <summary>Delivers like BlueMail.Mx does after scoring: mailbox rules, store, then forwards and vacation.</summary>
    private async Task<Guid> Receive(string to, string raw, string? envelopeFrom = "sender@partner.test", bool spam = false,
        string auth = "spf=pass smtp.mailfrom=partner.test")
    {
        var (tenant, mailbox, _) = await MailboxOf(to);
        await using var scope = stack.ApiScope();
        var bytes = Encoding.UTF8.GetBytes(raw.ReplaceLineEndings("\r\n"));
        var s = new MemoryStream(bytes);
        var facts = MessageFacts.Extract(MimeMessage.Parse(s), s);
        var rules = scope.ServiceProvider.GetRequiredService<MailboxRules>();
        var incoming = new IncomingMessage(facts, bytes, envelopeFrom, DateTimeOffset.UtcNow, spam, false, "mx.bluemail.test", auth,
            Dkim.ArcStatus.None);
        var plan = await rules.PlanAsync(tenant, mailbox, [to], incoming, default);
        s.Position = 0;
        var copy = (await scope.ServiceProvider.GetRequiredService<PgMailStore>()
            .DeliverAsync(new DeliveryRequest(tenant, s, facts, [plan.Delivery], incoming.ReceivedAt)))[0];
        await rules.AfterDeliveryAsync(tenant, mailbox, plan, incoming, copy.ThreadId, copy.MessageId);
        return copy.MessageId;
    }

    private async Task<HttpClient> Client(string email) => OidcLogin.ApiClient(stack, await OidcLogin.LoginAsync(stack, email, StackFixture.UserPassword));

    [Fact]
    public async Task Bookings_from_mail_fill_a_calendar_only_a_few_a_day()
    {
        // BUG-186: any domain with DMARC can send booking mail; each could add ten events, with no end.
        var tenant = (await MailboxOf("quang@bluemail.test")).Tenant;
        var tag = Guid.NewGuid().ToString("N")[..6];
        var email = $"booker-{tag}@bluemail.test";
        var userId = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(userId.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        (await api.PutAsJsonAsync("/api/v1/me/settings", new { eventsFromEmail = true })).EnsureSuccessStatusCode();
        string Event(int n) =>
            "{\"@context\":\"http://schema.org\",\"@type\":\"EventReservation\",\"reservationNumber\":\"R" + n + "-" + tag + "\","
            + "\"reservationFor\":{\"@type\":\"Event\",\"name\":\"Show " + n + "\",\"startDate\":\"2027-09-" + ((n % 28) + 1).ToString("00") + "T19:00:00+07:00\","
            + "\"location\":{\"@type\":\"Place\",\"name\":\"Hall\"}}}";
        // BUG-587: one flight for the whole family names it once for each passenger; the same event twice failed and none was added.
        await Receive(email, $"From: Tickets <t@tickets-{tag}.test>\nTo: {email}\nSubject: Family\nMessage-ID: <f{tag}@t>\nMIME-Version: 1.0\n"
            + $"Content-Type: text/html; charset=utf-8\n\n<html><body><script type=\"application/ld+json\">[{Event(50)},{Event(50)},{Event(51)}]</script></body></html>\n",
            auth: "spf=pass dkim=pass dmarc=pass header.from=tickets.test");
        await using (var family = stack.ApiScope())
        {
            (await family.ServiceProvider.GetRequiredService<BlueMailDbContext>().CalendarItems.IgnoreQueryFilters().Where(x => x.UserId == userId).Select(x => x.Summary).ToListAsync())
                .Should().HaveCount(2).And.OnlyHaveUniqueItems();
        }

        // BUG-394: the room left was counted, then filled without a lock: messages delivered at once each saw the whole day's room.
        await Task.WhenAll(Enumerable.Range(0, 4).Select(i => Task.Run(async () =>
        {
            var blocks = "<script type=\"application/ld+json\">[" + string.Join(",", Enumerable.Range(i * 10, 10).Select(Event)) + "]</script>";
            await Receive(email, $"From: Tickets <t@tickets-{tag}.test>\nTo: {email}\nSubject: Tickets {i}\nMessage-ID: <t{i}{tag}@t>\nMIME-Version: 1.0\n"
                + $"Content-Type: text/html; charset=utf-8\n\n<html><body>{blocks}</body></html>\n", auth: "spf=pass dkim=pass dmarc=pass header.from=tickets.test");
        })));

        await using var scope = stack.ApiScope();
        var count = await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().CalendarItems.IgnoreQueryFilters()
            .CountAsync(x => x.UserId == userId && x.Uid.StartsWith("reservation-") && x.DeletedAt == null);
        count.Should().Be(BlueMail.Application.Features.Calendar.ReservationImporter.MaxPerDay);
    }

    [Fact]
    public async Task Bookings_in_authenticated_mail_go_on_the_calendar_when_asked()
    {
        var tag = Guid.NewGuid().ToString("N")[..6];
        string Booking(string id) => $$$"""
            From: Vietnam Airlines <booking@airline-{{{tag}}}.test>
            To: quang@bluemail.test
            Subject: Xác nhận đặt chỗ {{{id}}}
            Message-ID: <{{{id}}}{{{tag}}}@t>
            MIME-Version: 1.0
            Content-Type: text/html; charset=utf-8

            <html><body><p>Cảm ơn quý khách.</p>
            <script type="application/ld+json">{"@context":"http://schema.org","@type":"FlightReservation","reservationNumber":"PNR{{{tag}}}",
            "reservationFor":{"@type":"Flight","flightNumber":"213","airline":{"@type":"Airline","iataCode":"VN"},
            "departureAirport":{"@type":"Airport","name":"Nội Bài","iataCode":"HAN"},"departureTime":"2027-08-02T08:30:00+07:00",
            "arrivalAirport":{"@type":"Airport","name":"Tân Sơn Nhất","iataCode":"SGN"},"arrivalTime":"2027-08-02T10:40:00+07:00"}}</script>
            </body></html>
            """;
        using var api = await Client("quang@bluemail.test");
        var day = new DateTimeOffset(2027, 8, 2, 0, 0, 0, TimeSpan.Zero);
        async Task<List<JsonElement>> Flights() => (await Data(await api.GetAsync(
                $"/api/v1/calendar/events?from={Uri.EscapeDataString(day.ToString("O"))}&to={Uri.EscapeDataString(day.AddDays(1).ToString("O"))}")))
            .EnumerateArray().Where(e => e.GetProperty("description").GetString()?.Contains("PNR" + tag) == true).ToList();
        const string pass = "spf=pass dkim=pass dmarc=pass header.from=airline.test";

        await Receive("quang@bluemail.test", Booking("off"), auth: pass);
        (await Flights()).Should().BeEmpty("the option is off by default");

        (await api.PutAsJsonAsync("/api/v1/me/settings", new { eventsFromEmail = true })).EnsureSuccessStatusCode();
        try
        {
            await Receive("quang@bluemail.test", Booking("fail"), auth: "spf=fail dmarc=fail header.from=airline.test");
            await Receive("quang@bluemail.test", Booking("spam"), auth: pass, spam: true);
            (await Flights()).Should().BeEmpty("only mail whose domain vouches for it, never spam");

            await Receive("quang@bluemail.test", Booking("ok"), auth: pass);
            await Receive("quang@bluemail.test", Booking("again"), auth: pass);
            var flight = (await Flights()).Should().ContainSingle("a resent confirmation is the same booking").Which;
            flight.GetProperty("summary").GetString().Should().Be("Chuyến bay VN213 HAN → SGN");
            flight.GetProperty("location").GetString().Should().Be("Nội Bài");
            flight.GetProperty("start").GetDateTimeOffset().Should().Be(new DateTimeOffset(2027, 8, 2, 1, 30, 0, TimeSpan.Zero));
            flight.GetProperty("private").GetBoolean().Should().BeTrue();
        }
        finally
        {
            (await api.PutAsJsonAsync("/api/v1/me/settings", new { eventsFromEmail = false })).EnsureSuccessStatusCode();
        }
    }

    [Fact]
    public async Task Select_all_of_a_search_runs_as_a_background_job_with_progress()
    {
        // PROMPT 6.3 / 8.3: "select all N" beyond one request's limit becomes a bulk job over the list or search.
        var tag = "bulk" + Guid.NewGuid().ToString("N")[..8];
        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            ids.Add(await Receive("quang@bluemail.test", $"From: tin@partner.test\nTo: quang@bluemail.test\nSubject: {tag} {i}\nMessage-ID: <{tag}{i}@t>\n\nx\n"));
        }

        using var api = await Client("quang@bluemail.test");
        var job = await Data(await api.PostAsJsonAsync("/api/v1/mail/bulk-jobs", new { action = "star", scopeLabelId = (Guid?)null, query = $"subject:{tag}" }));
        job.GetProperty("status").GetString().Should().Be("QUEUED");
        var id = job.GetProperty("id").GetGuid();

        using var other = await Client("minh@bluemail.test");
        (await other.GetAsync($"/api/v1/mail/bulk-jobs/{id}")).StatusCode.Should().Be(HttpStatusCode.NotFound, "a job is visible to its owner only");

        // The API's own background worker may take the job first: run one too, then wait for the outcome.
        var worker = stack.Api.Services.GetRequiredService<Application.Features.Mail.BulkMailJobWorker>();
        await worker.RunOnceAsync(default);
        var status = await WaitForJob(api, id);
        status.GetProperty("status").GetString().Should().Be("DONE");
        status.GetProperty("total").GetInt32().Should().Be(3);
        status.GetProperty("done").GetInt32().Should().Be(3);
        foreach (var m in ids)
        {
            (await Labels(m)).Should().Contain(SystemLabels.Starred);
        }

        // At most a few waiting jobs per user; an unknown action is refused before anything is queued.
        (await api.PostAsJsonAsync("/api/v1/mail/bulk-jobs", new { action = "explode", query = tag })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        // Fill the limit with running jobs that hold their lease (no worker can take them), then one more is refused.
        var quang = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "quang@bluemail.test").Select(u => new { u.Id, u.TenantId }).SingleAsync());
        var mailbox = await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == quang.Id).Select(m => m.Id).SingleAsync());
        var holders = Enumerable.Range(0, Application.Features.Mail.StartBulkJobHandler.MaxActivePerUser).Select(_ => Guid.NewGuid()).ToList();
        await Db(async db =>
        {
            db.BulkMailJobs.AddRange(holders.Select(h => new Domain.Mail.BulkMailJob
            {
                Id = h, TenantId = quang.TenantId, UserId = quang.Id, MailboxId = mailbox, Action = "markRead", Status = Domain.Mail.FilterJobStatus.Running,
                CreatedAt = DateTimeOffset.UtcNow, LockedUntil = DateTimeOffset.UtcNow.AddHours(1),
            }));
            return await db.SaveChangesAsync();
        });
        var refused = await api.PostAsJsonAsync("/api/v1/mail/bulk-jobs", new { action = "markRead", query = $"subject:{tag}" });
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("too_many_jobs");
        await Db(db => db.BulkMailJobs.IgnoreQueryFilters().Where(j => holders.Contains(j.Id)).ExecuteDeleteAsync());

        var read = await Data(await api.PostAsJsonAsync("/api/v1/mail/bulk-jobs", new { action = "markRead", query = $"subject:{tag}" }));
        await worker.RunOnceAsync(default);
        (await WaitForJob(api, read.GetProperty("id").GetGuid())).GetProperty("status").GetString().Should().Be("DONE");

        (await Db(db => db.Messages.IgnoreQueryFilters().Where(m => ids.Contains(m.Id)).AllAsync(m => m.Seen))).Should().BeTrue();
    }

    /// <summary>Polls a bulk job until it is no longer waiting or running (at most 20 s).</summary>
    private static async Task<JsonElement> WaitForJob(HttpClient api, Guid id)
    {
        for (var i = 0; ; i++)
        {
            var s = await Data(await api.GetAsync($"/api/v1/mail/bulk-jobs/{id}"));
            if (s.GetProperty("status").GetString() is not ("QUEUED" or "RUNNING") || i >= 200)
            {
                return s;
            }

            await Task.Delay(100);
        }
    }

    [Fact]
    public async Task Requests_at_once_still_start_only_a_few_jobs()
    {
        // BUG-306: the jobs were counted, then one added: requests at once all saw none and each queued one.
        Guid tenant;
        await using (var scope = stack.ApiScope())
        {
            tenant = await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().Users.IgnoreQueryFilters()
                .Where(x => x.PrimaryEmail == "lan@bluemail.test").Select(x => x.TenantId).SingleAsync();
        }

        var sub = Guid.NewGuid();
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(sub.ToString(), tenant.ToString(), $"par-{sub.ToString("N")[..8]}@bluemail.test",
            licenses: ["mail.standard"]));
        (await api.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        var filterId = (await Data(await api.PostAsJsonAsync("/api/v1/mail/filters", new { criteria = "from:ai@x.test", actions = new { markRead = true } }))).GetGuid();
        try
        {
            using var go = new SemaphoreSlim(0);
            var filters = Enumerable.Range(0, 16).Select(async _ => { await go.WaitAsync(); return await api.PostAsync($"/api/v1/mail/filters/{filterId}/apply", null); }).ToList();
            var bulk = Enumerable.Range(0, 16).Select(async _ =>
            {
                await go.WaitAsync();
                return await api.PostAsJsonAsync("/api/v1/mail/bulk-jobs", new { action = "markRead", query = "subject:nothing-" + sub.ToString("N") });
            }).ToList();
            go.Release(32);
            var answers = await Task.WhenAll(filters.Concat(bulk));
            answers.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.OK || r.StatusCode == HttpStatusCode.BadRequest);
            // The worker runs meanwhile: a job it finished made room for another, so what counts is how many existed at one moment.
            static int AtOnce(List<(DateTimeOffset Created, DateTimeOffset? Finished)> jobs) =>
                jobs.Max(j => jobs.Count(o => o.Created <= j.Created && (o.Finished is null || o.Finished > j.Created)));
            AtOnce((await Db(db => db.FilterJobs.IgnoreQueryFilters().Where(j => j.UserId == sub).Select(j => new { j.CreatedAt, j.FinishedAt }).ToListAsync()))
                .ConvertAll(j => (j.CreatedAt, j.FinishedAt))).Should().BeLessThanOrEqualTo(ApplyFilterHandler.MaxActivePerUser);
            AtOnce((await Db(db => db.BulkMailJobs.IgnoreQueryFilters().Where(j => j.UserId == sub).Select(j => new { j.CreatedAt, j.FinishedAt }).ToListAsync()))
                .ConvertAll(j => (j.CreatedAt, j.FinishedAt))).Should().BeLessThanOrEqualTo(Application.Features.Mail.StartBulkJobHandler.MaxActivePerUser);
        }
        finally
        {
            await Db(db => db.FilterJobs.IgnoreQueryFilters().Where(j => j.UserId == sub).ExecuteDeleteAsync());
            await Db(db => db.BulkMailJobs.IgnoreQueryFilters().Where(j => j.UserId == sub).ExecuteDeleteAsync());
        }
    }

    [Fact]
    public async Task Filters_blocked_senders_and_labels_added_at_once_stay_within_their_bounds()
    {
        // BUG-312: filters (run on every delivered message), blocked senders and labels were counted, then one added: requests
        // at once with one place left each took it.
        Guid tenant;
        await using (var scope = stack.ApiScope())
        {
            tenant = await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().Users.IgnoreQueryFilters()
                .Where(x => x.PrimaryEmail == "lan@bluemail.test").Select(x => x.TenantId).SingleAsync();
        }

        var sub = Guid.NewGuid();
        var tag = sub.ToString("N")[..8];
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(sub.ToString(), tenant.ToString(), $"bound-{tag}@bluemail.test", licenses: ["mail.standard"]));
        (await api.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        var mailbox = await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == sub).Select(m => m.Id).SingleAsync());
        var systemLabels = await Db(db => db.Labels.IgnoreQueryFilters().CountAsync(l => l.MailboxId == mailbox && l.SystemKey != null));
        await Db(async db =>
        {
            db.Filters.AddRange(Enumerable.Range(0, FilterRules.MaxFilters - 1).Select(i => new BlueMail.Domain.Mail.MailFilter
            {
                TenantId = tenant, UserId = sub, MailboxId = mailbox, SortOrder = i, Criteria = $"from:f{i}@x.test", Actions = "{\"markRead\":true}", IsEnabled = false,
            }));
            db.BlockedSenders.AddRange(Enumerable.Range(0, AddSafeSenderHandler.Max - 1).Select(i => new BlueMail.Domain.Mail.BlockedSender
            {
                TenantId = tenant, UserId = sub, AddressOrDomain = $"b{i}.x.test",
            }));
            db.Labels.AddRange(Enumerable.Range(0, BlueMail.MailStore.PgMailStore.MaxLabels - 1).Select(i => new BlueMail.Domain.Mail.Label
            {
                TenantId = tenant, MailboxId = mailbox, Name = $"L{i}", UidValidity = i + 1, UidNext = 1,
            }));
            var saved = await db.SaveChangesAsync();
            // Made over days: MaxLabels is the bound under test, not MaxNewLabelsPerDay (BUG-329).
            await db.Labels.IgnoreQueryFilters().Where(l => l.MailboxId == mailbox && l.SystemKey == null)
                .ExecuteUpdateAsync(l => l.SetProperty(x => x.CreatedAt, DateTimeOffset.UtcNow.AddDays(-2)));
            return saved;
        });

        using var go = new SemaphoreSlim(0);
        Task<HttpResponseMessage> At(Func<Task<HttpResponseMessage>> send) => Task.Run(async () => { await go.WaitAsync(); return await send(); });
        var calls = Enumerable.Range(0, 12).SelectMany(i => new[]
        {
            At(() => api.PostAsJsonAsync("/api/v1/mail/filters", new { criteria = $"from:new{i}@x.test", actions = new { markRead = true } })),
            At(() => api.PostAsJsonAsync("/api/v1/mail/blocked", new { addressOrDomain = $"new{i}.x.test" })),
            At(() => api.PostAsJsonAsync("/api/v1/mail/labels", new { name = $"New{i}" })),
        }).ToList();
        go.Release(calls.Count);
        var answers = await Task.WhenAll(calls);
        answers.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.OK || r.StatusCode == HttpStatusCode.BadRequest);
        (await Db(db => db.Filters.IgnoreQueryFilters().CountAsync(f => f.MailboxId == mailbox))).Should().Be(FilterRules.MaxFilters);
        (await Db(db => db.BlockedSenders.IgnoreQueryFilters().CountAsync(b => b.UserId == sub))).Should().Be(AddSafeSenderHandler.Max);
        (await Db(db => db.Labels.IgnoreQueryFilters().CountAsync(l => l.MailboxId == mailbox && l.SystemKey == null && l.DeletedAt == null)))
            .Should().Be(BlueMail.MailStore.PgMailStore.MaxLabels);
        systemLabels.Should().BePositive();
    }

    [Fact]
    public async Task A_person_keeps_only_a_few_filter_jobs_in_the_shared_queue()
    {
        // BUG-177: every "apply to existing mail" queued a job, without end, in the one queue all tenants wait in.
        Guid tenant;
        await using (var scope = stack.ApiScope())
        {
            tenant = await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().Users.IgnoreQueryFilters()
                .Where(x => x.PrimaryEmail == "lan@bluemail.test").Select(x => x.TenantId).SingleAsync();
        }

        var sub = Guid.NewGuid();
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(sub.ToString(), tenant.ToString(), $"loc-{sub.ToString("N")[..8]}@bluemail.test",
            licenses: ["mail.standard"]));
        (await api.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        var filterId = (await Data(await api.PostAsJsonAsync("/api/v1/mail/filters", new { criteria = "from:ai@x.test", actions = new { markRead = true } }))).GetGuid();

        // Jobs another worker holds: the API's own worker leaves them alone while their lease lasts.
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            var mailbox = await db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == sub).Select(m => m.Id).SingleAsync();
            db.FilterJobs.AddRange(Enumerable.Range(0, ApplyFilterHandler.MaxActivePerUser).Select(_ => new FilterJob
            {
                Id = Guid.NewGuid(), TenantId = tenant, UserId = sub, MailboxId = mailbox, FilterId = filterId, Status = FilterJobStatus.Running,
                CreatedAt = DateTimeOffset.UtcNow, StartedAt = DateTimeOffset.UtcNow, LockedUntil = DateTimeOffset.UtcNow.AddHours(1),
            }));
            await db.SaveChangesAsync();
        }

        var more = await api.PostAsync($"/api/v1/mail/filters/{filterId}/apply", null);
        more.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await more.Content.ReadAsStringAsync()).Should().Contain("too_many_jobs");

        await using (var scope = stack.ApiScope())
        {
            await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().FilterJobs.IgnoreQueryFilters().Where(j => j.UserId == sub).ExecuteDeleteAsync();
        }

        (await api.PostAsync($"/api/v1/mail/filters/{filterId}/apply", null)).StatusCode.Should().Be(HttpStatusCode.OK, "a person with no job running may start one");
    }

    [Fact]
    public async Task The_blocked_senders_list_has_the_same_limit_as_the_safe_list()
    {
        // BUG-176: the safe list stopped at 1000 entries, the blocked list grew without end.
        Guid tenant;
        await using (var scope = stack.ApiScope())
        {
            tenant = await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().Users.IgnoreQueryFilters()
                .Where(x => x.PrimaryEmail == "lan@bluemail.test").Select(x => x.TenantId).SingleAsync();
        }

        var sub = Guid.NewGuid();
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(sub.ToString(), tenant.ToString(), $"chan-{sub.ToString("N")[..8]}@bluemail.test",
            licenses: ["mail.standard"]));
        (await api.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        await Data(await api.PostAsJsonAsync("/api/v1/mail/blocked", new { addressOrDomain = "first@spam-1.test" }));
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            db.BlockedSenders.AddRange(Enumerable.Range(1, AddSafeSenderHandler.Max - 1)
                .Select(i => new BlockedSender { TenantId = tenant, UserId = sub, AddressOrDomain = $"spam-{i}.test" }));
            await db.SaveChangesAsync();
        }

        var more = await api.PostAsJsonAsync("/api/v1/mail/blocked", new { addressOrDomain = "one-more.test" });
        more.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await more.Content.ReadAsStringAsync()).Should().Contain("too_many");
        (await Data(await api.PostAsJsonAsync("/api/v1/mail/blocked", new { addressOrDomain = "spam-7.test" }))).GetGuid().Should().NotBeEmpty("blocking again what is blocked still answers");
    }

    private static async Task<JsonElement> Data(HttpResponseMessage r)
    {
        var body = await r.Content.ReadAsStringAsync();
        r.IsSuccessStatusCode.Should().BeTrue(body);
        return JsonDocument.Parse(body).RootElement.GetProperty("data").Clone();
    }

    [Fact]
    public async Task Bounces_to_a_forwarding_address_go_back_to_the_original_sender_a_bounded_number_of_times()
    {
        // BUG-364: whoever receives forwarded mail sees its SRS return path, valid for 21 days. Every message from the null sender
        // to it was sent on, unchanged, to the original sender outside: any content, as often as they liked, from our servers.
        var tenant = await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "somchai@bluemail.test").Select(u => u.TenantId).SingleAsync());
        var original = "orig-" + Guid.NewGuid().ToString("N")[..8] + "@partner.test";
        var raw = Encoding.ASCII.GetBytes("From: MAILER-DAEMON@mx.partner.test\r\nTo: x@partner.test\r\nSubject: Undelivered\r\n"
                                          + "Message-ID: <srs-bounce@mx.partner.test>\r\n\r\nMailbox full.\r\n");
        var relayed = 0;
        await using (var scope = stack.ApiScope())
        {
            var bounces = scope.ServiceProvider.GetRequiredService<SrsBounces>();
            for (var i = 0; i < SrsBounces.MaxPerDay + 5; i++)
            {
                relayed += await bounces.RelayAsync(tenant, original, raw, null, default) ? 1 : 0;
            }
        }

        relayed.Should().Be(SrsBounces.MaxPerDay);
        (await Db(db => db.OutboundRecipients.IgnoreQueryFilters().CountAsync(r => r.Rcpt == original))).Should().Be(SrsBounces.MaxPerDay);
    }

    private async Task<T> Db<T>(Func<BlueMailDbContext, Task<T>> f)
    {
        await using var scope = stack.ApiScope();
        return await f(scope.ServiceProvider.GetRequiredService<BlueMailDbContext>());
    }

    private Task<List<string?>> Labels(Guid messageId) => Db(db => (from ml in db.MessageLabels.IgnoreQueryFilters()
                                                                    join l in db.Labels.IgnoreQueryFilters() on ml.LabelId equals l.Id
                                                                    where ml.MessageId == messageId select l.SystemKey ?? l.Name).ToListAsync());

    private Task<List<(string EnvelopeFrom, string Rcpt, byte[] Sha, Guid Tenant)>> Queued(string rcpt) => Db(async db =>
        (await (from m in db.OutboundMessages.IgnoreQueryFilters()
                join r in db.OutboundRecipients.IgnoreQueryFilters() on m.Id equals r.OutboundMessageId
                where r.Rcpt == rcpt
                orderby m.CreatedAt
                select new { m.EnvelopeFrom, r.Rcpt, m.BlobSha256, m.TenantId }).ToListAsync())
        .Select(x => (x.EnvelopeFrom, x.Rcpt, x.BlobSha256, x.TenantId)).ToList());

    private async Task<string> Blob(Guid tenant, byte[] sha)
    {
        await using var scope = stack.ApiScope();
        var ms = new MemoryStream();
        await scope.ServiceProvider.GetRequiredService<BlobStore>().ReadAsync(tenant, sha, ms);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    [Fact]
    public async Task Text_of_scripts_without_spaces_is_found_for_a_mail_program_too()
    {
        // SEARCH BODY/TEXT in a folder too large to read every message: the words went to the index unprepared.
        var (tenant, mailbox, user) = await MailboxOf("ngoc@bluemail.test");
        var id = await Receive("ngoc@bluemail.test", $"From: a@example.jp\nTo: ngoc@bluemail.test\nSubject: x\nMessage-ID: <z{Guid.NewGuid():N}@t>\nContent-Type: text/plain; charset=utf-8\n\nHợp đồng 合同已经签署\n");
        await using var scope = stack.ApiScope();
        var store = scope.ServiceProvider.GetRequiredService<PgMailStore>();
        var access = await store.OpenAsync(tenant, user, mailbox);
        foreach (var (text, found) in new[] { ("合同已经", true), ("署", true), ("hop dong", true), ("hop dong 合", true), ("合同签署", false), ("猫", false), ("***", false) })
        {
            (await store.ImapTextMatchAsync(access, [id], text)).Contains(id).Should().Be(found, text);
        }
    }

    [Fact]
    public async Task Search_in_sql_and_the_filter_matcher_agree_on_every_operator()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var raws = new[]
        {
            $"From: \"Nguyễn Văn An\" <an@acme.test>\nTo: ngoc@bluemail.test\nCc: Hoa <hoa@bluemail.test>\nSubject: Hợp đồng số 12 {tag}\nMessage-ID: <a{tag}@t>\n\nKính gửi chị Ngọc, bên em gửi báo giá và hợp đồng.\n",
            $"From: news@shop.test\nTo: ngoc@bluemail.test\nList-Id: <news.shop.test>\nSubject: Khuyến mãi {tag}\nMessage-ID: <b{tag}@t>\n\nGiảm giá 50% cuối tuần\n",
            $"From: 田中 <tanaka@example.jp>\nTo: ngoc@bluemail.test\nSubject: 契約書 {tag}\nMessage-ID: <c{tag}@t>\nMIME-Version: 1.0\nContent-Type: multipart/mixed; boundary=b\n\n--b\nContent-Type: text/plain; charset=utf-8\n\n合同已经签署 请查收\n--b\nContent-Type: application/pdf; name=\"BaoCao_Q4.pdf\"\nContent-Disposition: attachment; filename=\"BaoCao_Q4.pdf\"\n\n%PDF-1.4\n--b--\n",
            $"From: Łukasz <lukasz@firma.test>\nTo: ngoc@bluemail.test\nSubject: Zażółć gęślą jaźń {tag}\nMessage-ID: <d{tag}@t>\n\nStraße, café, naïve\n",
            // Not an@acme.test, although the address or the name contains it (BUG-612).
            $"From: Lan <lan@acme.test>\nTo: Kim Ngoc <kimngoc@bluemail.test>\nCc: khoa@bluemail.test\nSubject: Khac {tag}\nMessage-ID: <e{tag}@t>\n\nx\n",
            $"From: \"an@acme.test\" <mallory@acme.test.evil.example>\nTo: \"ngoc@bluemail.test\" <x@y.example>\nSubject: Gia {tag}\nMessage-ID: <f{tag}@t>\n\nx\n",
        };
        var (tenant, mailbox, user) = await MailboxOf("ngoc@bluemail.test");
        var subjects = new List<(Guid Id, SearchSubject Subject)>();
        foreach (var raw in raws)
        {
            var id = await Receive("ngoc@bluemail.test", raw);
            if (raw.Contains("Łukasz", StringComparison.Ordinal))
            {
                // As imported mail or mail moved back to the inbox: in the inbox with no tab label (Primary all the same).
                using var labelScope = stack.Api.Services.CreateScope();
                await labelScope.ServiceProvider.GetRequiredService<PgMailStore>()
                    .ApplyAsync(PgMailStore.SystemAccess(tenant, mailbox), [id], new MessageChange { RemoveSystem = [SystemLabels.CategoryPrimary] });
            }

            var bytes = Encoding.UTF8.GetBytes(raw.ReplaceLineEndings("\r\n"));
            var s = new MemoryStream(bytes);
            var facts = MessageFacts.Extract(MimeMessage.Parse(s), s);
            var at = await Db(db => db.Messages.IgnoreQueryFilters().Where(m => m.Id == id).Select(m => m.ReceivedAt).SingleAsync());
            var size = await Db(db => db.Messages.IgnoreQueryFilters().Where(m => m.Id == id).Select(m => m.Size).SingleAsync());
            var system = await Db(db => (from ml in db.MessageLabels.IgnoreQueryFilters() join l in db.Labels.IgnoreQueryFilters() on ml.LabelId equals l.Id
                                         where ml.MessageId == id && l.SystemKey != null select l.SystemKey!).ToListAsync());
            subjects.Add((id, SearchSubject.FromFacts(facts, at, size, ["ngoc@bluemail.test"], system)));
        }

        var queries = new[]
        {
            "契", "書", "署", "同", "\"同\"", "请 署", "契 " + tag, "猫", "hop dong", "HỢP ĐỒNG", "\"bao gia va hop dong\"", "\"hop dong bao gia\"", "签署", "合同", "契約", "khuyen mai -giam", "{giam khuyen} 50",
            "from:an@acme", "from:nguyen", "from:tanaka", "to:me", "cc:hoa", "subject:\"hop dong\"", "subject:zazolc", "subject:(gesla jazn)",
            "filename:pdf", "filename:baocao_q4", "has:attachment", "-has:attachment", "list:shop", "rfc822msgid:a" + tag + "@t",
            "in:inbox", "category:primary", "is:unread", "larger:1", "smaller:1K", "lukasz OR tanaka", "strasse cafe naive", "deliveredto:me",
            "newer_than:1d", "older_than:1d", "is:pinned", "-is:pinned",
            "from:AN@acme.test", "from:@acme.test", "to:ngoc@bluemail.test", "cc:hoa@bluemail.test", "to:@bluemail.test", "from:@acme",
            "subject:％", "subject:＿", "subject:%", "filename:baocao_q4", "filename:baocao＿q4", "from:\\", "subject:＼", // BUG-427: full-width signs are no wildcards
        };
        var ids = subjects.Select(x => x.Id).ToHashSet();
        await using var scope = stack.ApiScope();
        var store = scope.ServiceProvider.GetRequiredService<PgMailStore>();
        var access = await store.OpenAsync(tenant, user, mailbox);
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        await db.Database.OpenConnectionAsync();
        foreach (var q in queries)
        {
            // Only this test's messages count (the mailbox has others from other tests).
            var node = SearchParser.Parse(q, SearchContext.Utc())!;
            var sql = (await store.SearchMessagesAsync(access, node, ["ngoc@bluemail.test"], null, 5000)).Select(x => x.Id).Where(ids.Contains).ToHashSet();
            var folder = await PgTextFolder.CreateAsync((NpgsqlConnection)db.Database.GetDbConnection(),
                subjects.SelectMany(x => SearchMatcher.TextsToFold(x.Subject, [node])), default);
            var matcher = new SearchMatcher(folder, ["ngoc@bluemail.test"]);
            var memory = subjects.Where(x => matcher.Matches(node, x.Subject)).Select(x => x.Id).ToHashSet();
            memory.Should().BeEquivalentTo(sql, $"query {q}: SQL and filter matcher must agree");
        }

        // BUG-612: a whole address is that person only. "Sweep" of an@ put the mail of lan@ in the Trash, and a stranger named "an@acme.test"
        // passed the filter "from an@acme.test: never spam".
        foreach (var (q, expected) in new[] { ("from:AN@acme.test", new[] { 0 }), ("from:@acme.test", [0, 4]), ("cc:hoa@bluemail.test", [0]), ("to:ngoc@bluemail.test", [0, 1, 2, 3]),
                                      // One character of a script without spaces: the index has pairs of them.
                                      ("契", [2]), ("書", [2]), ("署", [2]), ("\"同\"", [2]), ("请 署", [2]), ("猫", []) })
        {
            (await store.SearchMessagesAsync(access, SearchParser.Parse(q, SearchContext.Utc())!, [], null, 5000)).Select(x => x.Id).Where(ids.Contains)
                .Should().BeEquivalentTo(expected.Select(i => subjects[i].Id), q);
        }

        // A sanity anchor: the two agree on non-trivial results, not only on "nothing".
        (await store.SearchMessagesAsync(access, SearchParser.Parse("hop dong " + tag, SearchContext.Utc())!, [], null, 10)).Should().ContainSingle();
        var untabbed = subjects.Single(x => x.Subject.Subject!.StartsWith("Zażółć", StringComparison.Ordinal)).Id;
        (await store.SearchMessagesAsync(access, SearchParser.Parse("category:primary", SearchContext.Utc())!, [], null, 5000)).Select(x => x.Id)
            .Should().Contain(untabbed, "inbox mail without a tab label is in Primary");
    }

    [Fact]
    public async Task Search_api_returns_matches_and_explains_broken_queries()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        await Receive("hoa@bluemail.test", $"From: an@acme.test\nTo: hoa@bluemail.test\nSubject: Báo giá {tag}\nMessage-ID: <s{tag}@t>\n\nnội dung\n");
        using var api = await Client("hoa@bluemail.test");
        var page = await Data(await api.GetAsync($"/api/v1/mail/conversations?view=all&q={Uri.EscapeDataString("bao gia " + tag)}"));
        page.GetProperty("items").EnumerateArray().Should().ContainSingle();
        var empty = await Data(await api.GetAsync($"/api/v1/mail/conversations?view=all&q={Uri.EscapeDataString("in:spam " + tag)}"));
        empty.GetProperty("total").GetInt64().Should().Be(0);

        var bad = await api.GetAsync($"/api/v1/mail/conversations?view=all&q={Uri.EscapeDataString("(bao gia")}");
        bad.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var problem = JsonDocument.Parse(await bad.Content.ReadAsStringAsync()).RootElement;
        problem.GetProperty("code").GetString().Should().Be("search_unbalanced_parenthesis");
        problem.GetProperty("title").GetString().Should().Be("Dấu ngoặc tròn không khớp.", "errors come in the user's language (BUG-035)");
        var reversed = await api.GetAsync($"/api/v1/mail/conversations?view=all&q={Uri.EscapeDataString("after:2026/03/01 before:2026/02/01")}");
        (await reversed.Content.ReadAsStringAsync()).Should().Contain("search_date_range_reversed");
    }

    [Fact]
    public async Task A_filter_whose_label_was_deleted_still_does_the_rest_to_existing_mail()
    {
        // BUG-564: at delivery a deleted label is left out; on existing mail it failed the whole job after the first messages.
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var api = await Client("quang@bluemail.test");
        var labelIds = new List<Guid>();
        foreach (var name in new[] { "Kept " + tag, "Gone " + tag })
        {
            labelIds.Add((await Data(await api.PostAsJsonAsync("/api/v1/mail/labels", new { name }))).GetGuid());
        }

        var filterId = (await Data(await api.PostAsJsonAsync("/api/v1/mail/filters", new { criteria = $"subject:{tag}", actions = new { star = true, labelIds } }))).GetGuid();
        (await api.DeleteAsync($"/api/v1/mail/labels/{labelIds[1]}")).EnsureSuccessStatusCode();
        try
        {
            await Db(db => db.Filters.IgnoreQueryFilters().Where(f => f.Id == filterId).ExecuteUpdateAsync(f => f.SetProperty(x => x.IsEnabled, false)));
            var old = await Receive("quang@bluemail.test", $"From: a@evn.test\nTo: quang@bluemail.test\nSubject: Old {tag}\nMessage-ID: <g{tag}@t>\n\nx\n");
            var job = (await Data(await api.PostAsync($"/api/v1/mail/filters/{filterId}/apply", null))).GetProperty("id").GetGuid();
            await stack.Api.Services.GetRequiredService<FilterJobWorker>().RunOnceAsync(default);
            var deadline = DateTime.UtcNow.AddSeconds(30);
            string? status;
            while ((status = (await Data(await api.GetAsync($"/api/v1/mail/filter-jobs/{job}"))).GetProperty("status").GetString()) is "QUEUED" or "RUNNING")
            {
                DateTime.UtcNow.Should().BeBefore(deadline, "the filter job finishes");
                await Task.Delay(200);
            }

            status.Should().Be("DONE");
            (await Labels(old)).Should().Contain([SystemLabels.Starred, "Kept " + tag]);

            // The form shows the labels there are: with the deleted one in it, saving the filter again was refused.
            var shown = (await Data(await api.GetAsync("/api/v1/mail/filters"))).EnumerateArray().Single(f => f.GetProperty("id").GetGuid() == filterId);
            shown.GetProperty("actions").GetProperty("labelIds").EnumerateArray().Select(l => l.GetGuid()).Should().Equal(labelIds[0]);
        }
        finally
        {
            await api.DeleteAsync($"/api/v1/mail/filters/{filterId}");
        }
    }

    [Fact]
    public async Task Filters_act_at_delivery_and_can_be_applied_to_existing_mail()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var api = await Client("quang@bluemail.test");
        var old = await Receive("quang@bluemail.test", $"From: hoadon@evn.test\nTo: quang@bluemail.test\nSubject: Hoá đơn tháng 10 {tag}\nMessage-ID: <o{tag}@t>\n\nx\n");
        var labelId = (await Data(await api.PostAsJsonAsync("/api/v1/mail/labels", new { name = "Hoá đơn " + tag }))).GetGuid();

        (await api.PostAsJsonAsync("/api/v1/mail/filters", new { criteria = "from:(", actions = new { markRead = true } })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        // BUG-571: a word of signs only finds every message; a filter of it moved all incoming mail to Trash.
        foreach (var criteria in new[] { "***", "🎉", "\"!?\"", "from:x@y.test OR ***" })
        {
            var refused = await api.PostAsJsonAsync("/api/v1/mail/filters", new { criteria, actions = new { trash = true } });
            refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, criteria);
            (await refused.Content.ReadAsStringAsync()).Should().Contain("search_no_words");
        }
        var twice = Guid.NewGuid();
        (await api.PutAsJsonAsync("/api/v1/mail/filters/order", new { ids = new[] { twice, twice } })).StatusCode.Should().Be(HttpStatusCode.BadRequest, "an id twice (BUG-296)");
        (await api.PutAsJsonAsync("/api/v1/mail/filters/order", new { ids = Enumerable.Range(0, 1001).Select(_ => Guid.NewGuid()) })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await api.PostAsJsonAsync("/api/v1/contacts/delete", new { ids = Enumerable.Range(0, 1001).Select(_ => Guid.NewGuid()) })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await api.PostAsJsonAsync("/api/v1/mail/filters", new { criteria = "from:x", actions = new { forwardTo = "nobody@doitac.test" } }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest, "forwarding needs a verified address");
        var filterId = await Data(await api.PostAsJsonAsync("/api/v1/mail/filters", new
        {
            criteria = $"from:hoadon@evn.test subject:{tag}",
            actions = new { skipInbox = true, markRead = true, star = true, labelIds = new[] { labelId } },
        }));

        var fresh = await Receive("quang@bluemail.test", $"From: Hoá đơn EVN <hoadon@evn.test>\nTo: quang@bluemail.test\nSubject: Hoá đơn tháng 11 {tag}\nMessage-ID: <n{tag}@t>\n\nx\n");
        var labels = await Labels(fresh);
        labels.Should().Contain([SystemLabels.Starred, "Hoá đơn " + tag]).And.NotContain(SystemLabels.Inbox);
        (await Db(db => db.Messages.IgnoreQueryFilters().SingleAsync(m => m.Id == fresh))).Should().Match<Message>(m => m.Seen && m.Flagged);
        var other = await Receive("quang@bluemail.test", $"From: khac@evn.test\nTo: quang@bluemail.test\nSubject: Khác {tag}\nMessage-ID: <k{tag}@t>\n\nx\n");
        (await Labels(other)).Should().Contain(SystemLabels.Inbox, "a filter only acts on what it matches");

        // Existing mail: in the background, with progress.
        (await Data(await api.GetAsync($"/api/v1/mail/filters/matches?q={Uri.EscapeDataString($"from:hoadon@evn.test subject:{tag}")}"))).GetInt32().Should().Be(2);
        var job = await Data(await api.PostAsync($"/api/v1/mail/filters/{filterId.GetGuid()}/apply", null));
        // The API's own worker may claim the job first (it runs in the test host too): run one round, then wait for DONE.
        await stack.Api.Services.GetRequiredService<FilterJobWorker>().RunOnceAsync(default);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        JsonElement status;
        while ((status = await Data(await api.GetAsync($"/api/v1/mail/filter-jobs/{job.GetProperty("id").GetGuid()}"))).GetProperty("status").GetString() != "DONE")
        {
            DateTime.UtcNow.Should().BeBefore(deadline, "the filter job finishes");
            await Task.Delay(200);
        }
        status.GetProperty("total").GetInt32().Should().Be(2);
        (await Labels(old)).Should().Contain("Hoá đơn " + tag).And.NotContain(SystemLabels.Inbox);

        // Gmail export / import round trip.
        var xml = await (await api.GetAsync("/api/v1/mail/filters/export")).Content.ReadAsStringAsync();
        xml.Should().Contain("hasTheWord").And.Contain("Hoá đơn " + tag);
        using var form = new MultipartFormDataContent { { new ByteArrayContent(Encoding.UTF8.GetBytes(xml)), "file", "mailFilters.xml" } };
        var imported = await Data(await api.PostAsync("/api/v1/mail/filters/import", form));
        imported.GetProperty("imported").GetInt32().Should().BeGreaterThan(0);
        var all = await Data(await api.GetAsync("/api/v1/mail/filters"));
        all.EnumerateArray().Count(f => f.GetProperty("criteria").GetString()!.Contains(tag, StringComparison.Ordinal)).Should().Be(2);

        // An import keeps to the limit of filters made one at a time: every filter runs on every incoming message (BUG-236).
        var have = all.GetArrayLength();
        var many = new StringBuilder("<?xml version='1.0' encoding='UTF-8'?><feed xmlns='http://www.w3.org/2005/Atom' xmlns:apps='http://schemas.google.com/apps/2006'>");
        for (var i = 0; i < BlueMail.Application.Features.Rules.FilterRules.MaxFilters - have + 3; i++)
        {
            many.Append($"<entry><category term='filter'/><apps:property name='hasTheWord' value='{tag}n{i}'/><apps:property name='shouldStar' value='true'/></entry>");
        }

        using var bulk = new MultipartFormDataContent { { new ByteArrayContent(Encoding.UTF8.GetBytes(many.Append("</feed>").ToString())), "file", "mailFilters.xml" } };
        var capped = await Data(await api.PostAsync("/api/v1/mail/filters/import", bulk));
        capped.GetProperty("imported").GetInt32().Should().Be(BlueMail.Application.Features.Rules.FilterRules.MaxFilters - have);
        capped.GetProperty("problems").EnumerateArray().Count(p => p.GetProperty("code").GetString() == "too_many_filters").Should().Be(3);
        (await Data(await api.GetAsync("/api/v1/mail/filters"))).GetArrayLength().Should().Be(BlueMail.Application.Features.Rules.FilterRules.MaxFilters);
        await Db(db => db.Filters.IgnoreQueryFilters().Where(f => f.Criteria.Contains(tag + "n")).ExecuteDeleteAsync());
    }

    [Fact]
    public async Task Imported_filters_keep_their_sub_labels_and_do_not_delete_without_their_forward()
    {
        // BUG-692
        var (tenant, _, _) = await MailboxOf("quang@bluemail.test");
        var email = "filters-" + Guid.NewGuid().ToString("N")[..8] + "@bluemail.test";
        var sub = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(sub.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        var (_, mailbox, _) = await MailboxOf(email);
        const string xml = "<?xml version='1.0' encoding='UTF-8'?><feed xmlns='http://www.w3.org/2005/Atom' xmlns:apps='http://schemas.google.com/apps/2006'>"
            + "<entry><apps:property name='shouldStar' value='true'/></entry>"
            + "<entry><apps:property name='from' value='shop@x.test'/><apps:property name='shouldTrash' value='true'/><apps:property name='forwardTo' value='boss@doitac.test'/></entry>"
            + "<entry><apps:property name='from' value='evn@x.test'/><apps:property name='label' value='Work/Bills'/></entry></feed>";
        async Task<JsonElement> Import(string content)
        {
            using var form = new MultipartFormDataContent { { new ByteArrayContent(Encoding.UTF8.GetBytes(content)), "file", "mailFilters.xml" } };
            return await Data(await api.PostAsync("/api/v1/mail/filters/import", form));
        }

        var first = await Import(xml);
        first.GetProperty("imported").GetInt32().Should().Be(2);
        first.GetProperty("problems").EnumerateArray().Select(p => (p.GetProperty("entry").GetInt32(), p.GetProperty("code").GetString()))
            .Should().Equal((1, "no_criteria"), (2, "forward_not_verified"), (2, "forward_rule_off"));
        var shop = await Db(db => db.Filters.IgnoreQueryFilters().SingleAsync(f => f.MailboxId == mailbox && f.Criteria.Contains("shop")));
        shop.IsEnabled.Should().BeFalse("it would only delete");
        var labels = await Db(db => db.Labels.IgnoreQueryFilters().Where(l => l.MailboxId == mailbox && l.SystemKey == null).ToListAsync());
        var work = labels.Single(l => l.Name == "Work");
        labels.Should().HaveCount(2).And.ContainSingle(l => l.Name == "Bills" && l.ParentId == work.Id);

        // Out and in again: the same labels, and what was off stays off.
        var again = await (await api.GetAsync("/api/v1/mail/filters/export")).Content.ReadAsStringAsync();
        again.Should().Contain("Work/Bills");
        (await Import(again)).GetProperty("problems").GetArrayLength().Should().Be(0);
        (await Db(db => db.Filters.IgnoreQueryFilters().CountAsync(f => f.MailboxId == mailbox && !f.IsEnabled))).Should().Be(2);
        (await Db(db => db.Labels.IgnoreQueryFilters().CountAsync(l => l.MailboxId == mailbox && l.SystemKey == null))).Should().Be(2);
    }

    [Fact]
    public async Task Filter_imports_at_once_keep_to_the_limit_of_filters()
    {
        // BUG-352: an import counted the room once and added without the mailbox's lock (BUG-312 took it for one filter at a time):
        // imports sent at once each filled the same room.
        var (tenant, _, _) = await MailboxOf("quang@bluemail.test");
        var email = "filters-" + Guid.NewGuid().ToString("N")[..8] + "@bluemail.test";
        var sub = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(sub.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        var (_, mailbox, _) = await MailboxOf(email);
        var xml = new StringBuilder("<?xml version='1.0' encoding='UTF-8'?><feed xmlns='http://www.w3.org/2005/Atom' xmlns:apps='http://schemas.google.com/apps/2006'>");
        for (var i = 0; i < 400; i++)
        {
            xml.Append($"<entry><category term='filter'/><apps:property name='hasTheWord' value='w{i}'/><apps:property name='shouldStar' value='true'/></entry>");
        }

        var bytes = Encoding.UTF8.GetBytes(xml.Append("</feed>").ToString());
        var answers = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            using var form = new MultipartFormDataContent { { new ByteArrayContent(bytes), "file", "mailFilters.xml" } };
            return await api.PostAsync("/api/v1/mail/filters/import", form);
        })));
        answers.Should().OnlyContain(r => r.IsSuccessStatusCode);
        (await Db(db => db.Filters.IgnoreQueryFilters().CountAsync(f => f.MailboxId == mailbox))).Should().Be(BlueMail.Application.Features.Rules.FilterRules.MaxFilters);
    }

    [Fact]
    public async Task Mail_whose_forward_did_not_go_comes_back_to_the_inbox()
    {
        // BUG-340: with "don't keep a copy" the mail went to Trash for the forward; a forward that did not go (the daily limit, a loop,
        // an address nobody has here) left it there unseen until Trash was emptied.
        var (tenant, _, _) = await MailboxOf("quang@bluemail.test");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var email = $"fwd-back-{tag}@bluemail.test";
        var user = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(user.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        (await api.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        var nobody = $"nobody-{tag}@bluemail.test";
        await Db(async db =>
        {
            db.ForwardingAddresses.Add(new BlueMail.Domain.Mail.ForwardingAddress
            {
                TenantId = tenant, UserId = user, TargetEmail = nobody, VerifiedAt = DateTimeOffset.UtcNow, IsActive = true, KeepCopy = false,
            });
            return await db.SaveChangesAsync();
        });

        var lost = await Receive(email, $"From: x@partner.test\nTo: {email}\nSubject: lost {tag}\nMessage-ID: <l{tag}@t>\n\nx\n", "x@partner.test");
        (await Labels(lost)).Should().Contain(SystemLabels.Inbox).And.NotContain(SystemLabels.Trash, "the forward did not go: the mail stays in sight");

        await Db(db => db.ForwardingAddresses.IgnoreQueryFilters().Where(f => f.UserId == user)
            .ExecuteUpdateAsync(f => f.SetProperty(x => x.TargetEmail, "tuan@bluemail.test")));
        var forwarded = await Receive(email, $"From: x@partner.test\nTo: {email}\nSubject: gone {tag}\nMessage-ID: <g{tag}@t>\n\nx\n", "x@partner.test");
        (await Labels(forwarded)).Should().Contain(SystemLabels.Trash, "a forward that went keeps \"don't keep a copy\"");

        // BUG-401: the forward was dropped by the policy only after the mail had gone to Trash, where nothing brought it back; and a
        // domain added to the tenant but never verified counted as inside for that policy (mail is not routed to it as ours).
        var unverified = $"unverified-{tag}.test";
        await Db(async db =>
        {
            db.Domains.Add(new BlueMail.Domain.Tenants.TenantDomain { TenantId = tenant, Domain = unverified });
            return await db.SaveChangesAsync();
        });
        using var admin = await Client("lan@bluemail.test");
        (await admin.PutAsJsonAsync("/api/v1/admin/policies/allow_external_forwarding", new { value = false })).EnsureSuccessStatusCode();
        try
        {
            foreach (var (target, n) in new[] { ("out@partner.test", "a"), ($"out@{unverified}", "b") })
            {
                await Db(db => db.ForwardingAddresses.IgnoreQueryFilters().Where(f => f.UserId == user)
                    .ExecuteUpdateAsync(f => f.SetProperty(x => x.TargetEmail, target)));
                var kept = await Receive(email, $"From: x@partner.test\nTo: {email}\nSubject: kept {n} {tag}\nMessage-ID: <k{n}{tag}@t>\n\nx\n", "x@partner.test");
                (await Labels(kept)).Should().Contain(SystemLabels.Inbox, $"forwarding to {target} is not allowed: the mail stays in sight")
                    .And.NotContain(SystemLabels.Trash);
            }
        }
        finally
        {
            (await admin.PutAsJsonAsync("/api/v1/admin/policies/allow_external_forwarding", new { value = (bool?)null })).EnsureSuccessStatusCode();
            await Db(db => db.Domains.IgnoreQueryFilters().Where(d => d.Domain == unverified).ExecuteDeleteAsync());
        }
    }

    [Fact]
    public async Task A_filter_does_not_forward_mail_that_stays_in_spam()
    {
        // BUG-196: automatic forwarding skipped spam, a filter's "forward to" did not: phishing went on to the address.
        var (tenant, _, _) = await MailboxOf("quang@bluemail.test");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var email = $"fwd-{tag}@bluemail.test";
        var user = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(user.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        await Db(async db =>
        {
            db.ForwardingAddresses.Add(new BlueMail.Domain.Mail.ForwardingAddress { TenantId = tenant, UserId = user, TargetEmail = "tuan@bluemail.test", VerifiedAt = DateTimeOffset.UtcNow });
            return await db.SaveChangesAsync();
        });
        await Data(await api.PostAsJsonAsync("/api/v1/mail/filters", new { criteria = "subject:" + tag, actions = new { forwardTo = "tuan@bluemail.test" } }));
        var mailbox = await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == user).Select(m => m.Id).SingleAsync());

        async Task<MailboxPlan> Plan(bool spam, string? actions = null)
        {
            await using var scope = stack.ApiScope();
            var bytes = Encoding.UTF8.GetBytes($"From: x@partner.test\r\nTo: {email}\r\nSubject: {tag}\r\nMessage-ID: <{Guid.NewGuid():N}@t>\r\n\r\nx\r\n");
            var s = new MemoryStream(bytes);
            var incoming = new IncomingMessage(MessageFacts.Extract(MimeMessage.Parse(s), s), bytes, "x@partner.test", DateTimeOffset.UtcNow, spam, false);
            return await scope.ServiceProvider.GetRequiredService<MailboxRules>().PlanAsync(tenant, mailbox, [email], incoming, default);
        }

        (await Plan(spam: false)).ForwardTo.Should().Equal("tuan@bluemail.test");
        var spam = await Plan(spam: true);
        spam.Delivery.SystemLabels.Should().Contain(SystemLabels.Spam);
        spam.ForwardTo.Should().BeEmpty("spam stays here");

        // Forwarded inside the organisation, the copy keeps what the MX found: with no results it would pass for mail from inside,
        // a forged sender made a colleague by one forward (BUG-209).
        await using (var scope = stack.ApiScope())
        {
            var bytes = Encoding.UTF8.GetBytes($"From: boss@bluemail.test\r\nTo: {email}\r\nSubject: {tag} forged\r\nMessage-ID: <f{tag}@t>\r\n\r\nx\r\n");
            var s = new MemoryStream(bytes);
            var facts = MessageFacts.Extract(MimeMessage.Parse(s), s);
            var incoming = new IncomingMessage(facts, bytes, "x@partner.test", DateTimeOffset.UtcNow, false, false, "mx.bluemail.test",
                "mx.bluemail.test; spf=fail smtp.mailfrom=partner.test; dkim=none; dmarc=fail header.from=bluemail.test", BlueMail.Dkim.ArcStatus.None);
            var rules = scope.ServiceProvider.GetRequiredService<MailboxRules>();
            var plan = await rules.PlanAsync(tenant, mailbox, [email], incoming, default);
            plan.ForwardTo.Should().Equal("tuan@bluemail.test");
            s.Position = 0;
            var copy = (await scope.ServiceProvider.GetRequiredService<PgMailStore>().DeliverAsync(new DeliveryRequest(tenant, s, facts, [plan.Delivery], incoming.ReceivedAt)))[0];
            await rules.AfterDeliveryAsync(tenant, mailbox, plan, incoming, copy.ThreadId, copy.MessageId);
        }

        var (_, tuanMailbox, _) = await MailboxOf("tuan@bluemail.test");
        var forwarded = await Db(db => db.Messages.IgnoreQueryFilters().Where(m => m.MailboxId == tuanMailbox && m.Subject == tag + " forged").Select(m => m.AuthResults).SingleAsync());
        MailboxRules.Dmarc(forwarded).Should().Be("fail");
    }

    [Fact]
    public async Task Stop_processing_more_rules_keeps_later_filters_from_running()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var api = await Client("tuan@bluemail.test");
        var first = await Data(await api.PostAsJsonAsync("/api/v1/mail/filters", new { criteria = "dừng" + tag, actions = new { star = true, stopProcessing = true } }));
        var second = await Data(await api.PostAsJsonAsync("/api/v1/mail/filters", new { criteria = "dừng" + tag, actions = new { markRead = true, skipInbox = true } }));
        try
        {
            var id = await Receive("tuan@bluemail.test", $"From: a@partner.test\nTo: tuan@bluemail.test\nSubject: dừng{tag}\nMessage-ID: <s{tag}@t>\n\nx\n");
            (await Labels(id)).Should().Contain(SystemLabels.Starred).And.Contain(SystemLabels.Inbox, "the second filter did not run");
        }
        finally
        {
            await api.DeleteAsync($"/api/v1/mail/filters/{first.GetGuid()}");
            await api.DeleteAsync($"/api/v1/mail/filters/{second.GetGuid()}");
        }
    }

    [Fact]
    public async Task The_list_of_filters_says_which_one_is_skipped_because_its_condition_cannot_be_read()
    {
        // Saved when "OR a" in braces was still taken: no mail met it any more, and only the server's log said so.
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var api = await Client("tuan@bluemail.test");
        var id = (await Data(await api.PostAsJsonAsync("/api/v1/mail/filters", new { criteria = "keep" + tag, actions = new { star = true } }))).GetGuid();
        async Task<string?> Problem() => (await Data(await api.GetAsync("/api/v1/mail/filters"))).EnumerateArray().Single(f => f.GetProperty("id").GetGuid() == id).GetProperty("problem").GetString();
        try
        {
            (await Problem()).Should().BeNull();
            await Db(db => db.Filters.IgnoreQueryFilters().Where(f => f.Id == id).ExecuteUpdateAsync(f => f.SetProperty(x => x.Criteria, "{OR keep" + tag + "}")));
            (await Problem()).Should().Be("dangling_or");
        }
        finally
        {
            await api.DeleteAsync($"/api/v1/mail/filters/{id}");
        }
    }

    [Fact]
    public async Task Never_spam_does_not_undo_what_a_filter_before_it_did()
    {
        // "Never send to Spam" put the mail in the Inbox and a second category on it, after the first filter had said otherwise.
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var api = await Client("tuan@bluemail.test");
        var first = await Data(await api.PostAsJsonAsync("/api/v1/mail/filters", new { criteria = "keep" + tag, actions = new { skipInbox = true, category = "SOCIAL" } }));
        var second = await Data(await api.PostAsJsonAsync("/api/v1/mail/filters", new { criteria = "keep" + tag, actions = new { neverSpam = true } }));
        try
        {
            var id = await Receive("tuan@bluemail.test", $"From: a@partner.test\nTo: tuan@bluemail.test\nSubject: keep{tag}\nMessage-ID: <n{tag}@t>\n\nx\n", spam: true);
            (await Labels(id)).Should().Contain(SystemLabels.CategorySocial).And.NotContain([SystemLabels.Inbox, SystemLabels.Spam, SystemLabels.CategoryPrimary]);
        }
        finally
        {
            await api.DeleteAsync($"/api/v1/mail/filters/{first.GetGuid()}");
            await api.DeleteAsync($"/api/v1/mail/filters/{second.GetGuid()}");
        }
    }

    [Fact]
    public async Task AutoArchive_moves_old_read_inbox_mail_but_not_unread_starred_or_new_mail()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var api = await Client("hoa@bluemail.test");
        var (tenant, mailbox, _) = await MailboxOf("hoa@bluemail.test");

        async Task<Guid> Put(string id, int daysAgo, bool seen, bool starred)
        {
            var raw = Encoding.UTF8.GetBytes($"From: a@partner.test\r\nTo: hoa@bluemail.test\r\nSubject: cũ {id} {tag}\r\nMessage-ID: <{id}{tag}@t>\r\n\r\nx\r\n");
            var stream = new MemoryStream(raw);
            var facts = MessageFacts.Extract(MimeMessage.Parse(stream), stream);
            stream.Position = 0;
            await using var scope = stack.ApiScope();
            List<string> labels = starred ? [SystemLabels.Inbox, SystemLabels.CategoryPrimary, SystemLabels.Starred] : [SystemLabels.Inbox, SystemLabels.CategoryPrimary];
            return (await scope.ServiceProvider.GetRequiredService<PgMailStore>().DeliverAsync(new DeliveryRequest(tenant, stream, facts,
                [new MailboxDelivery(mailbox, labels, Seen: seen)], DateTimeOffset.UtcNow.AddDays(-daysAgo))))[0].MessageId;
        }

        var oldRead = await Put("a", 40, seen: true, starred: false);
        var oldUnread = await Put("b", 40, seen: false, starred: false);
        var oldStarred = await Put("c", 40, seen: true, starred: true);
        var newRead = await Put("d", 5, seen: true, starred: false);
        try
        {
            (await api.PutAsJsonAsync("/api/v1/me/settings", new { autoArchiveDays = 30 })).EnsureSuccessStatusCode();
            await using (var scope = stack.ApiScope())
            {
                await scope.ServiceProvider.GetRequiredService<BlueMail.Application.Jobs.PeriodicJobs>().AutoArchiveAsync(default);
            }

            (await Labels(oldRead)).Should().NotContain(SystemLabels.Inbox, "old and read");
            (await Labels(oldUnread)).Should().Contain(SystemLabels.Inbox, "not read yet");
            (await Labels(oldStarred)).Should().Contain(SystemLabels.Inbox, "starred");
            (await Labels(newRead)).Should().Contain(SystemLabels.Inbox, "newer than 30 days");
        }
        finally
        {
            (await api.PutAsJsonAsync("/api/v1/me/settings", new { autoArchiveDays = (int?)null })).EnsureSuccessStatusCode();
        }
    }

    [Fact]
    public async Task Empty_trash_deletes_forever_only_what_is_in_trash()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var kept = await Receive("quang@bluemail.test", $"From: a@partner.test\nTo: quang@bluemail.test\nSubject: rỗng {tag} giữ\nMessage-ID: <k{tag}@t>\n\nx\n");
        var trashed = await Receive("quang@bluemail.test", $"From: a@partner.test\nTo: quang@bluemail.test\nSubject: rỗng {tag} xoá\nMessage-ID: <d{tag}@t>\n\nx\n");
        using var api = await Client("quang@bluemail.test");
        await Data(await api.PostAsJsonAsync("/api/v1/mail/actions", new { action = "trash", messageIds = new[] { trashed } }));
        var trashLabel = (await Data(await api.GetAsync("/api/v1/mail/labels"))).GetProperty("labels").EnumerateArray()
            .Single(l => l.GetProperty("systemKey").GetString() == "TRASH").GetProperty("id").GetGuid();

        // Outlook "Empty Folder" on Deleted Items: a background job over the whole Trash list.
        var job = await Data(await api.PostAsJsonAsync("/api/v1/mail/bulk-jobs", new { action = "deleteForever", scopeLabelId = trashLabel, query = $"rỗng {tag}" }));
        await stack.Api.Services.GetRequiredService<Application.Features.Mail.BulkMailJobWorker>().RunOnceAsync(default);
        (await WaitForJob(api, job.GetProperty("id").GetGuid())).GetProperty("status").GetString().Should().Be("DONE");
        (await Labels(trashed)).Should().BeEmpty("deleted forever");
        (await Labels(kept)).Should().Contain(SystemLabels.Inbox, "only Trash was emptied");
    }

    /// <summary>A conversation of messages of the given ages (days), oldest first: each one answers the first.</summary>
    private async Task<List<(Guid Thread, Guid Message)>> Conversation(string email, string tag, params int[] daysAgo)
    {
        var (tenant, mailbox, _) = await MailboxOf(email);
        var result = new List<(Guid, Guid)>();
        for (var i = 0; i < daysAgo.Length; i++)
        {
            var reply = i == 0 ? "" : $"In-Reply-To: <v0{tag}@t>\r\nReferences: <v0{tag}@t>\r\n";
            var raw = Encoding.UTF8.GetBytes($"From: a@partner.test\r\nTo: {email}\r\nSubject: {(i == 0 ? "" : "Re: ")}chuỗi {tag}\r\nMessage-ID: <v{i}{tag}@t>\r\n{reply}\r\nx\r\n");
            var stream = new MemoryStream(raw);
            var facts = MessageFacts.Extract(MimeMessage.Parse(stream), stream);
            stream.Position = 0;
            await using var scope = stack.ApiScope();
            var d = (await scope.ServiceProvider.GetRequiredService<PgMailStore>().DeliverAsync(new DeliveryRequest(tenant, stream, facts,
                [new MailboxDelivery(mailbox, [SystemLabels.Inbox, SystemLabels.CategoryPrimary])], DateTimeOffset.UtcNow.AddDays(-daysAgo[i]))))[0];
            result.Add((d.ThreadId, d.MessageId));
        }

        result.Select(r => r.Item1).Distinct().Should().ContainSingle("they are one conversation");
        return result;
    }

    private static async Task<Guid> SystemLabel(HttpClient api, string key) =>
        (await Data(await api.GetAsync("/api/v1/mail/labels"))).GetProperty("labels").EnumerateArray()
        .Single(l => l.GetProperty("systemKey").GetString() == key).GetProperty("id").GetGuid();

    [Fact]
    public async Task Without_conversations_every_row_is_a_message_with_its_own_conversation()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var c = await Conversation("quang@bluemail.test", tag, 5, 1);
        using var api = await Client("quang@bluemail.test");
        var rows = (await Data(await api.GetAsync($"/api/v1/mail/conversations?view=all&threads=false&q={tag}"))).GetProperty("items").EnumerateArray().ToList();
        rows.Should().HaveCount(2);
        rows.Select(r => r.GetProperty("threadId").GetGuid()).Should().AllBeEquivalentTo(c[0].Thread, "BUG-618: the message's id was given as the conversation's, which opens nothing");
        rows.Select(r => r.GetProperty("messageId").GetGuid()).Should().Equal(c[1].Message, c[0].Message);
        var row = (await Data(await api.GetAsync($"/api/v1/mail/conversations?view=all&q={tag}"))).GetProperty("items").EnumerateArray().Single();
        row.GetProperty("messageId").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null, "a whole conversation");
    }

    [Fact]
    public async Task Deleting_older_mail_leaves_the_newer_messages_of_the_same_conversation()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var c = await Conversation("quang@bluemail.test", tag, 500, 1);
        using var api = await Client("quang@bluemail.test");
        var inbox = await SystemLabel(api, "INBOX");
        var job = await Data(await api.PostAsJsonAsync("/api/v1/mail/bulk-jobs", new { action = "trash", scopeLabelId = inbox, query = $"older_than:1y {tag}", messagesOnly = true }));
        await stack.Api.Services.GetRequiredService<Application.Features.Mail.BulkMailJobWorker>().RunOnceAsync(default);
        (await WaitForJob(api, job.GetProperty("id").GetGuid())).GetProperty("status").GetString().Should().Be("DONE");
        (await Labels(c[0].Message)).Should().Contain(SystemLabels.Trash);
        (await Labels(c[1].Message)).Should().Contain(SystemLabels.Inbox, "BUG-619: yesterday's answer went to Trash with the old message").And.NotContain(SystemLabels.Trash);
    }

    [Fact]
    public async Task Imported_folder_names_keep_their_length_and_have_no_slash()
    {
        // BUG-708
        var (tenant, mailbox, user) = await MailboxOf("quang@bluemail.test");
        await using var scope = stack.ApiScope();
        var store = scope.ServiceProvider.GetRequiredService<PgMailStore>();
        var access = await store.OpenAsync(tenant, user, mailbox, default);
        var labels = new Application.Features.Migration.ImportLabels(store, access);
        var tag = Guid.NewGuid().ToString("N")[..8];
        var one = await labels.ResolveAsync([tag, new string('a', 110) + "1"], default);
        var two = await labels.ResolveAsync([tag, new string('a', 110) + "2"], default);
        var years = await labels.ResolveAsync([tag, "Hợp đồng 2023/2024"], default);
        (await labels.ResolveAsync([tag, "Hợp đồng 2023/2024"], default)).Should().Be(years);
        two!.Value.Should().NotBe(one!.Value, "they are two folders");
        (await store.GetLabelsAsync(access, default)).Single(l => l.Id == years).Name.Should().Be("Hợp đồng 2023-2024");
    }

    [Fact]
    public async Task Mail_that_comes_while_a_job_waits_is_not_part_of_everything_that_was_selected()
    {
        // BUG-706: "select all" was listed when the job ran, so a message that came meanwhile went to Trash unseen.
        var tag = Guid.NewGuid().ToString("N")[..8];
        var old = await Conversation("quang@bluemail.test", tag + "a", 2);
        var (tenant, mailbox, user) = await MailboxOf("quang@bluemail.test");
        var job = new BulkMailJob
        {
            Id = Guid.NewGuid(), TenantId = tenant, UserId = user, MailboxId = mailbox, Action = "trash", Query = "subject:(" + tag + "a OR " + tag + "b)",
            Status = FilterJobStatus.Queued, CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
        };
        var late = await Conversation("quang@bluemail.test", tag + "b", 0);
        await Db(async db =>
        {
            db.BulkMailJobs.Add(job);
            return await db.SaveChangesAsync();
        });
        await stack.Api.Services.GetRequiredService<Application.Features.Mail.BulkMailJobWorker>().RunOnceAsync(default);
        using var api = await Client("quang@bluemail.test");
        var done = await WaitForJob(api, job.Id);
        (done.GetProperty("status").GetString(), done.GetProperty("done").GetInt32()).Should().Be(("DONE", 1), done.ToString());
        (await Labels(old[0].Message)).Should().Contain(SystemLabels.Trash);
        (await Labels(late[0].Message)).Should().Contain(SystemLabels.Inbox).And.NotContain(SystemLabels.Trash);
    }

    [Fact]
    public async Task Trash_and_spam_actions_on_a_conversation_touch_only_its_messages_there()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var c = await Conversation("quang@bluemail.test", tag, 9, 5, 1);
        using var api = await Client("quang@bluemail.test");
        async Task<HttpResponseMessage> Act(object body) => await api.PostAsJsonAsync("/api/v1/mail/actions", body);
        async Task Archive(Guid message) => await Data(await Act(new { action = "archive", messageIds = new[] { message } }));

        // Restore: the archived message of the conversation stays archived.
        await Archive(c[0].Message);
        await Data(await Act(new { action = "trash", messageIds = new[] { c[1].Message } }));
        await Data(await Act(new { action = "untrash", threadIds = new[] { c[0].Thread } }));
        (await Labels(c[1].Message)).Should().Contain(SystemLabels.Inbox).And.NotContain(SystemLabels.Trash);
        (await Labels(c[0].Message)).Should().NotContain(SystemLabels.Inbox, "it was not in Trash");

        // Not spam: the same.
        await Data(await Act(new { action = "spam", messageIds = new[] { c[1].Message } }));
        await Data(await Act(new { action = "notSpam", threadIds = new[] { c[0].Thread } }));
        (await Labels(c[1].Message)).Should().Contain(SystemLabels.Inbox).And.NotContain(SystemLabels.Spam);
        (await Labels(c[0].Message)).Should().NotContain(SystemLabels.Inbox, "it was not in Spam");

        // "Empty Trash" with one message of a conversation in it: was refused, and with it the whole folder.
        await Data(await Act(new { action = "trash", messageIds = new[] { c[1].Message } }));
        var job = await Data(await api.PostAsJsonAsync("/api/v1/mail/bulk-jobs", new { action = "deleteForever", scopeLabelId = await SystemLabel(api, "TRASH"), query = tag }));
        await stack.Api.Services.GetRequiredService<Application.Features.Mail.BulkMailJobWorker>().RunOnceAsync(default);
        (await WaitForJob(api, job.GetProperty("id").GetGuid())).GetProperty("status").GetString().Should().Be("DONE");
        (await Labels(c[1].Message)).Should().BeEmpty("deleted forever");
        (await Labels(c[0].Message)).Should().NotBeEmpty();
        (await Labels(c[2].Message)).Should().Contain(SystemLabels.Inbox);

        // A conversation with nothing in Trash or Spam, and a message named itself, are still refused.
        (await Act(new { action = "deleteForever", threadIds = new[] { c[0].Thread } })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Act(new { action = "deleteForever", messageIds = new[] { c[2].Message } })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Labels(c[2].Message)).Should().Contain(SystemLabels.Inbox);
    }

    [Fact]
    public async Task Applying_a_filter_to_existing_mail_leaves_what_the_person_wrote()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        const string me = "somchai@bluemail.test";
        var (tenant, mailbox, _) = await MailboxOf(me);
        async Task<Guid> Put(string id, params string[] labels)
        {
            var stream = new MemoryStream(Encoding.UTF8.GetBytes($"From: {me}\r\nTo: a@partner.test\r\nSubject: báo giá {tag}\r\nMessage-ID: <f{id}{tag}@t>\r\n\r\nx\r\n"));
            var facts = MessageFacts.Extract(MimeMessage.Parse(stream), stream);
            stream.Position = 0;
            await using var scope = stack.ApiScope();
            return (await scope.ServiceProvider.GetRequiredService<PgMailStore>().DeliverAsync(new DeliveryRequest(tenant, stream, facts,
                [new MailboxDelivery(mailbox, labels)], DateTimeOffset.UtcNow.AddDays(-1))))[0].MessageId;
        }

        var received = await Put("in", SystemLabels.Inbox);
        var archived = await Put("ar", SystemLabels.CategoryPrimary);
        var sent = await Put("se", SystemLabels.Sent);
        var draft = await Put("dr", SystemLabels.Drafts);
        var scheduled = await Put("sc", SystemLabels.Scheduled);
        var toMyself = await Put("me", SystemLabels.Sent, SystemLabels.Inbox);

        using var api = await Client(me);
        var filter = (await Data(await api.PostAsJsonAsync("/api/v1/mail/filters", new { criteria = $"subject:{tag}", actions = new { trash = true } }))).GetGuid();
        await Data(await api.PostAsync($"/api/v1/mail/filters/{filter}/apply", null));
        var worker = stack.Api.Services.GetRequiredService<FilterJobWorker>();
        while (await worker.RunOnceAsync(default))
        {
        }

        foreach (var id in new[] { received, archived, toMyself })
        {
            (await Labels(id)).Should().Contain(SystemLabels.Trash);
        }

        foreach (var id in new[] { sent, draft, scheduled })
        {
            (await Labels(id)).Should().NotContain(SystemLabels.Trash, "BUG-626: a filter is about mail that comes in");
        }

        (await api.DeleteAsync($"/api/v1/mail/filters/{filter}")).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Deleted_mail_leaves_every_list_but_trash()
    {
        // BUG-628: a message deleted in Sent, in Drafts or under a label stayed in that list and in its count.
        var tag = Guid.NewGuid().ToString("N")[..8];
        const string me = "somchai@bluemail.test";
        using var api = await Client(me);
        var label = await Data(await api.PostAsJsonAsync("/api/v1/mail/labels", new { name = "Du an " + tag }));
        var labelId = label.ValueKind == JsonValueKind.String ? label.GetGuid() : label.GetProperty("id").GetGuid();
        var one = await Receive(me, $"From: a@partner.test\nTo: {me}\nSubject: mot {tag}\nMessage-ID: <l1{tag}@t>\n\nx\n");
        var two = await Receive(me, $"From: a@partner.test\nTo: {me}\nSubject: hai {tag}\nMessage-ID: <l2{tag}@t>\n\nx\n");
        async Task Act(object body) => (await api.PostAsJsonAsync("/api/v1/mail/actions", body)).EnsureSuccessStatusCode();
        async Task<List<Guid>> List(Guid list, string more = "") => (await Data(await api.GetAsync($"/api/v1/mail/conversations?labelId={list}&threads=false&limit=100{more}")))
            .GetProperty("items").EnumerateArray().Select(i => i.GetProperty("messageId").GetGuid()).ToList();
        async Task<int> Total(Guid list) => (await Data(await api.GetAsync("/api/v1/mail/labels"))).GetProperty("labels").EnumerateArray()
            .Single(l => l.GetProperty("id").GetGuid() == list).GetProperty("total").GetInt32();
        await Act(new { action = "addLabel", labelId, messageIds = new[] { one, two } });
        (await List(labelId)).Should().BeEquivalentTo([one, two]);
        (await Total(labelId)).Should().Be(2);

        await Act(new { action = "trash", messageIds = new[] { one } });
        (await List(labelId)).Should().Equal(two);
        (await Total(labelId)).Should().Be(1);
        var trash = await SystemLabel(api, "TRASH");
        (await List(trash)).Should().Contain(one);
        (await List(labelId, "&q=in:trash")).Should().Equal([one], "asked for");
        (await Total(trash)).Should().BeGreaterThan(0);

        await Act(new { action = "untrash", messageIds = new[] { one } });
        (await List(labelId)).Should().BeEquivalentTo([one, two], "a restored message has its labels again");
        (await Total(labelId)).Should().Be(2);
    }

    [Fact]
    public async Task The_row_of_a_conversation_shows_none_of_its_spam_or_deleted_mail()
    {
        // BUG-630: a stranger's answer that went to Spam gave the conversation in the Inbox its subject and first lines.
        var tag = Guid.NewGuid().ToString("N")[..8];
        const string me = "somchai@bluemail.test";
        using var api = await Client(me);
        var good = await Receive(me, $"From: a@partner.test\nTo: {me}\nSubject: hop dong {tag}\nMessage-ID: <r1{tag}@t>\n\nnoi dung that\n");
        var bad = await Receive(me, $"From: evil@stranger.test\nTo: {me}\nSubject: Re: hop dong {tag}\nMessage-ID: <r2{tag}@t>\nIn-Reply-To: <r1{tag}@t>\n\nchuyen tien ngay\n", spam: true);
        async Task<JsonElement> Row(string key) => (await Data(await api.GetAsync($"/api/v1/mail/conversations?labelId={await SystemLabel(api, key)}&limit=100&q=subject:{tag}")))
            .GetProperty("items").EnumerateArray().Should().ContainSingle().Which;
        var threads = await Db(db => db.Messages.IgnoreQueryFilters().Where(m => m.Id == good || m.Id == bad).Select(m => m.ThreadId).Distinct().CountAsync());
        threads.Should().Be(1, "one conversation");
        (await Labels(bad)).Should().Contain(SystemLabels.Spam);

        var row = await Row("INBOX");
        row.GetProperty("latestMessageId").GetGuid().Should().Be(good);
        row.GetProperty("snippet").GetString().Should().Contain("noi dung that");
        row.GetProperty("participants").GetArrayLength().Should().Be(1);
        var inSpam = await Row("SPAM");
        inSpam.GetProperty("latestMessageId").GetGuid().Should().Be(bad);
        inSpam.GetProperty("snippet").GetString().Should().Contain("chuyen tien");
    }

    [Fact]
    public async Task Reporting_a_conversation_as_spam_keeps_what_the_person_wrote()
    {
        // BUG-631: one's own answers went to Spam with the rest (deleted for good after 30 days) and taught the filter one's own words.
        var tag = Guid.NewGuid().ToString("N")[..8];
        const string me = "somchai@bluemail.test";
        var (tenant, mailbox, _) = await MailboxOf(me);
        using var api = await Client(me);
        var spam = await Receive(me, $"From: x@stranger.test\nTo: {me}\nSubject: trung thuong {tag}\nMessage-ID: <q1{tag}@t>\n\nx\n");
        var stream = new MemoryStream(Encoding.UTF8.GetBytes($"From: {me}\r\nTo: x@stranger.test\r\nSubject: Re: trung thuong {tag}\r\nMessage-ID: <q2{tag}@t>\r\nIn-Reply-To: <q1{tag}@t>\r\n\r\nai day\r\n"));
        var facts = MessageFacts.Extract(MimeMessage.Parse(stream), stream);
        stream.Position = 0;
        Guid mine;
        await using (var scope = stack.ApiScope())
        {
            mine = (await scope.ServiceProvider.GetRequiredService<PgMailStore>().DeliverAsync(new DeliveryRequest(tenant, stream, facts,
                [new MailboxDelivery(mailbox, [SystemLabels.Sent], Seen: true)], DateTimeOffset.UtcNow)))[0].MessageId;
        }

        var threads = await Db(db => db.Messages.IgnoreQueryFilters().Where(m => m.Id == spam || m.Id == mine).Select(m => m.ThreadId).Distinct().ToListAsync());
        threads.Should().ContainSingle("one conversation");
        (await api.PostAsJsonAsync("/api/v1/mail/actions", new { action = "spam", threadIds = threads })).EnsureSuccessStatusCode();
        (await Labels(spam)).Should().Contain(SystemLabels.Spam);
        (await Labels(mine)).Should().Contain(SystemLabels.Sent).And.NotContain(SystemLabels.Spam);
        (await Db(db => db.SpamTrainings.IgnoreQueryFilters().Where(t => t.MessageId == spam || t.MessageId == mine).Select(t => t.MessageId).ToListAsync()))
            .Should().Equal(spam);
    }

    [Fact]
    public async Task An_auto_reply_needs_words()
    {
        // BUG-637: an empty editor sends "<p></p>", which was taken for a message: everybody got an empty answer.
        using var api = await Client("somchai@bluemail.test");
        Task<HttpResponseMessage> Save(string html, string? outside = null) => api.PutAsJsonAsync("/api/v1/mail/vacation", new { enabled = true, subject = "Away", html, externalHtml = outside });
        foreach (var r in new[] { await Save("<p></p>"), await Save("<p>&nbsp;<br></p>"), await Save("<p>Away</p>", "<p></p>") })
        {
            r.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await r.Content.ReadAsStringAsync()).Should().Contain("vacation_no_message");
        }

        (await Save("<p>Away</p>", "<p>Outside</p>")).EnsureSuccessStatusCode();
        (await Save("<p><img src=\"data:image/png;base64,iVBORw0KGgo=\"></p>")).EnsureSuccessStatusCode();
        (await api.PutAsJsonAsync("/api/v1/mail/vacation", new { enabled = false, subject = "", html = "<p></p>" })).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Moving_out_of_trash_takes_the_mail_out_of_trash()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var c = await Conversation("quang@bluemail.test", tag, 5, 1);
        using var api = await Client("quang@bluemail.test");
        var (inbox, trash) = (await SystemLabel(api, "INBOX"), await SystemLabel(api, "TRASH"));
        async Task Act(object body) => await Data(await api.PostAsJsonAsync("/api/v1/mail/actions", body));

        // Dropped on the Inbox (no list named): it stayed in Trash too, and was deleted for good 30 days later.
        await Act(new { action = "trash", threadIds = new[] { c[0].Thread } });
        await Act(new { action = "moveTo", threadIds = new[] { c[0].Thread }, labelId = inbox });
        (await Labels(c[0].Message)).Should().Contain(SystemLabels.Inbox).And.NotContain(SystemLabels.Trash);
        (await Labels(c[1].Message)).Should().Contain(SystemLabels.Inbox).And.NotContain(SystemLabels.Trash);

        // One message in Trash: moving the conversation from elsewhere leaves it there, moving it from Trash takes only that one.
        var label = (await Data(await api.PostAsJsonAsync("/api/v1/mail/labels", new { name = "Chuyển " + tag }))).GetGuid();
        await Act(new { action = "trash", messageIds = new[] { c[0].Message } });
        await Act(new { action = "moveTo", threadIds = new[] { c[0].Thread }, labelId = label });
        (await Labels(c[0].Message)).Should().Contain(SystemLabels.Trash);
        (await Labels(c[1].Message)).Should().NotContain(SystemLabels.Inbox);
        await Act(new { action = "moveTo", threadIds = new[] { c[0].Thread }, labelId = inbox, fromLabelId = trash });
        (await Labels(c[0].Message)).Should().Contain(SystemLabels.Inbox).And.NotContain(SystemLabels.Trash);
        (await Labels(c[1].Message)).Should().NotContain(SystemLabels.Inbox, "it was not in Trash");
        (await api.DeleteAsync($"/api/v1/mail/labels/{label}")).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task A_message_put_under_starred_or_important_gets_the_flag_itself()
    {
        // BUG-1023: it was in the list of starred messages without a star, and mail programs saw no flag.
        var tag = Guid.NewGuid().ToString("N")[..8];
        var id = await Receive("tuan@bluemail.test", $"From: a@partner.test\nTo: tuan@bluemail.test\nSubject: sao {tag}\nMessage-ID: <st{tag}@t>\n\nx\n");
        using var api = await Client("tuan@bluemail.test");
        Task<(bool Flagged, bool Important)> Flags() => Db(async db =>
        {
            var m = await db.Messages.IgnoreQueryFilters().AsNoTracking().Where(m => m.Id == id).Select(m => new { m.Flagged, m.IsImportant }).FirstAsync();
            return (m.Flagged, m.IsImportant);
        });
        var (starred, important) = (await SystemLabel(api, "STARRED"), await SystemLabel(api, "IMPORTANT"));
        foreach (var label in new[] { starred, important })
        {
            await Data(await api.PostAsJsonAsync("/api/v1/mail/actions", new { action = "addLabel", messageIds = new[] { id }, labelId = label }));
        }

        (await Flags()).Should().Be((true, true));
        await Data(await api.PostAsJsonAsync("/api/v1/mail/actions", new { action = "removeLabel", messageIds = new[] { id }, labelId = starred }));
        (await Flags()).Should().Be((false, true));
    }

    [Fact]
    public async Task Completing_a_follow_up_task_completes_the_flag_and_reopening_flags_again()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var id = await Receive("tuan@bluemail.test", $"From: a@partner.test\nTo: tuan@bluemail.test\nSubject: theo dõi {tag}\nMessage-ID: <fu{tag}@t>\n\nx\n");
        using var api = await Client("tuan@bluemail.test");
        await Data(await api.PostAsJsonAsync("/api/v1/mail/actions", new { action = "star", messageIds = new[] { id } }));
        var task = await Data(await api.PostAsJsonAsync("/api/v1/tasks", new { title = (string?)null, messageId = id, dueDate = "2027-01-04" }));
        var taskId = task.GetProperty("id").GetGuid();
        var title = task.GetProperty("title").GetString();

        await Data(await api.PutAsJsonAsync($"/api/v1/tasks/{taskId}", new { title, dueDate = "2027-01-04", completed = true }));
        (await Labels(id)).Should().NotContain(SystemLabels.Starred, "the flag is complete");
        await Data(await api.PutAsJsonAsync($"/api/v1/tasks/{taskId}", new { title, dueDate = "2027-01-04", completed = false }));
        (await Labels(id)).Should().Contain(SystemLabels.Starred, "reopened, flagged again");
        await Data(await api.DeleteAsync($"/api/v1/tasks/{taskId}"));
    }

    [Fact]
    public async Task Deleting_older_mail_of_a_folder_moves_only_old_messages_to_trash()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var (tenant, mailbox, _) = await MailboxOf("quang@bluemail.test");

        async Task<Guid> Put(string id, int daysAgo)
        {
            var raw = Encoding.UTF8.GetBytes($"From: a@partner.test\r\nTo: quang@bluemail.test\r\nSubject: dọn {id} {tag}\r\nMessage-ID: <c{id}{tag}@t>\r\n\r\nx\r\n");
            var stream = new MemoryStream(raw);
            var facts = MessageFacts.Extract(MimeMessage.Parse(stream), stream);
            stream.Position = 0;
            await using var scope = stack.ApiScope();
            return (await scope.ServiceProvider.GetRequiredService<PgMailStore>().DeliverAsync(new DeliveryRequest(tenant, stream, facts,
                [new MailboxDelivery(mailbox, [SystemLabels.Inbox, SystemLabels.CategoryPrimary])], DateTimeOffset.UtcNow.AddDays(-daysAgo))))[0].MessageId;
        }

        var old = await Put("old", 500);
        var recent = await Put("new", 10);
        using var api = await Client("quang@bluemail.test");
        var inbox = (await Data(await api.GetAsync("/api/v1/mail/labels"))).GetProperty("labels").EnumerateArray()
            .Single(l => l.GetProperty("systemKey").GetString() == "INBOX").GetProperty("id").GetGuid();
        var job = await Data(await api.PostAsJsonAsync("/api/v1/mail/bulk-jobs", new { action = "trash", scopeLabelId = inbox, query = $"older_than:1y dọn {tag}" }));
        await stack.Api.Services.GetRequiredService<Application.Features.Mail.BulkMailJobWorker>().RunOnceAsync(default);
        (await WaitForJob(api, job.GetProperty("id").GetGuid())).GetProperty("status").GetString().Should().Be("DONE");
        (await Labels(old)).Should().Contain(SystemLabels.Trash);
        (await Labels(recent)).Should().Contain(SystemLabels.Inbox).And.NotContain(SystemLabels.Trash);
    }

    [Fact]
    public async Task Blocked_sender_goes_to_spam_and_never_spam_filters_cannot_pull_it_back()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var api = await Client("tuan@bluemail.test");
        (await api.PostAsJsonAsync("/api/v1/mail/blocked", new { addressOrDomain = "not an address" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        await Data(await api.PostAsJsonAsync("/api/v1/mail/blocked", new { addressOrDomain = "@spammy-" + tag + ".test" }));
        await Data(await api.PostAsJsonAsync("/api/v1/mail/filters", new { criteria = "spammy", actions = new { neverSpam = true } }));
        var id = await Receive("tuan@bluemail.test", $"From: x@spammy-{tag}.test\nTo: tuan@bluemail.test\nSubject: spammy {tag}\nMessage-ID: <b{tag}@t>\n\nx\n");
        (await Labels(id)).Should().Contain(SystemLabels.Spam).And.NotContain(SystemLabels.Inbox);

        // never spam does rescue a message the scorer put in Spam.
        var scored = await Receive("tuan@bluemail.test", $"From: y@other-{tag}.test\nTo: tuan@bluemail.test\nSubject: spammy {tag}\nMessage-ID: <c{tag}@t>\n\nx\n", spam: true);
        (await Labels(scored)).Should().Contain(SystemLabels.Inbox).And.NotContain(SystemLabels.Spam);

        // ...but not when the From is forged (DMARC failed), nor our own domain from outside without DMARC (BUG-204).
        var forged = await Receive("tuan@bluemail.test", $"From: y@other-{tag}.test\nTo: tuan@bluemail.test\nSubject: spammy {tag}\nMessage-ID: <d{tag}@t>\n\nx\n",
            spam: true, auth: "spf=fail dmarc=fail header.from=other.test");
        (await Labels(forged)).Should().Contain(SystemLabels.Spam).And.NotContain(SystemLabels.Inbox);
        var colleague = await Receive("tuan@bluemail.test", $"From: boss@bluemail.test\nTo: tuan@bluemail.test\nSubject: spammy {tag}\nMessage-ID: <e{tag}@t>\n\nx\n",
            spam: true, auth: "spf=none dmarc=none header.from=bluemail.test");
        (await Labels(colleague)).Should().Contain(SystemLabels.Spam).And.NotContain(SystemLabels.Inbox);
    }

    [Fact]
    public async Task Safe_senders_and_authenticated_contacts_stay_out_of_spam_but_forged_mail_does_not()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        using var api = await Client("tuan@bluemail.test");
        string Mail(string from, string id) => $"From: {from}\nTo: tuan@bluemail.test\nSubject: tin {tag}\nMessage-ID: <{id}{tag}@t>\n\nx\n";

        // A safe domain: the scorer's Spam verdict is overruled, unless DMARC failed (forged From).
        await Data(await api.PostAsJsonAsync("/api/v1/mail/safe-senders", new { addressOrDomain = $"@trusted-{tag}.test" }));
        (await Labels(await Receive("tuan@bluemail.test", Mail($"a@trusted-{tag}.test", "s1"), spam: true))).Should().Contain(SystemLabels.Inbox).And.NotContain(SystemLabels.Spam);
        (await Labels(await Receive("tuan@bluemail.test", Mail($"a@trusted-{tag}.test", "s2"), spam: true, auth: "spf=fail dmarc=fail header.from=x")))
            .Should().Contain(SystemLabels.Spam);

        // A colleague as safe sender: from inside it is them; over the MX without DMARC it is anyone (BUG-203).
        var colleague = $"boss.{tag}@bluemail.test";
        await Data(await api.PostAsJsonAsync("/api/v1/mail/safe-senders", new { addressOrDomain = colleague }));
        (await Labels(await Receive("tuan@bluemail.test", Mail(colleague, "k1"), spam: true))).Should().Contain(SystemLabels.Inbox);
        (await Labels(await Receive("tuan@bluemail.test", Mail(colleague, "k2"), spam: true, auth: "spf=none dmarc=none header.from=bluemail.test")))
            .Should().Contain(SystemLabels.Spam).And.NotContain(SystemLabels.Inbox);
        // BUG-419: a subdomain of ours is ours too: without DMARC it is anyone, though only the exact domain was recognised.
        var sub = $"hr{tag}.bluemail.test";
        await Data(await api.PostAsJsonAsync("/api/v1/mail/safe-senders", new { addressOrDomain = "@" + sub }));
        (await Labels(await Receive("tuan@bluemail.test", Mail($"boss@{sub}", "k3"), spam: true, auth: $"spf=none dmarc=none header.from={sub}")))
            .Should().Contain(SystemLabels.Spam).And.NotContain(SystemLabels.Inbox);

        // People in the contacts: trusted only when DMARC passed.
        await Data(await api.PostAsJsonAsync("/api/v1/contacts", new { displayName = "Bạn " + tag, emails = new[] { new { value = $"ban@contact-{tag}.test" } }, phones = Array.Empty<object>() }));
        (await Labels(await Receive("tuan@bluemail.test", Mail($"ban@contact-{tag}.test", "c1"), spam: true, auth: "spf=pass dmarc=pass header.from=contact.test")))
            .Should().Contain(SystemLabels.Inbox);
        (await Labels(await Receive("tuan@bluemail.test", Mail($"ban@contact-{tag}.test", "c2"), spam: true))).Should().Contain(SystemLabels.Spam);

        // Blocking and trusting exclude each other.
        await Data(await api.PostAsJsonAsync("/api/v1/mail/blocked", new { addressOrDomain = $"trusted-{tag}.test" }));
        (await Data(await api.GetAsync("/api/v1/mail/safe-senders"))).EnumerateArray().Should().NotContain(x => x.GetProperty("addressOrDomain").GetString() == $"trusted-{tag}.test");
        (await Labels(await Receive("tuan@bluemail.test", Mail($"a@trusted-{tag}.test", "s3")))).Should().Contain(SystemLabels.Spam);
        await Data(await api.PostAsJsonAsync("/api/v1/mail/safe-senders", new { addressOrDomain = $"trusted-{tag}.test" }));
        (await Data(await api.GetAsync("/api/v1/mail/blocked"))).EnumerateArray().Should().NotContain(x => x.GetProperty("addressOrDomain").GetString() == $"trusted-{tag}.test");

        // "Also trust email from people I email": someone tuan wrote to (an auto-saved contact) only when that option is on;
        // "Also trust email from my contacts" off: saved contacts are not trusted either.
        var (tenant, _, user) = await MailboxOf("tuan@bluemail.test");
        await using (var scope = stack.ApiScope())
        {
            await scope.ServiceProvider.GetRequiredService<BlueMail.Application.Features.Contacts.ContactRecorder>()
                .RecordSentAsync(tenant, user, [new BlueMail.Mime.MailboxAddress(null, $"doitac@wrote-{tag}.test")], default);
        }

        const string pass = "spf=pass dmarc=pass header.from=wrote.test";
        (await Labels(await Receive("tuan@bluemail.test", Mail($"doitac@wrote-{tag}.test", "w1"), spam: true, auth: pass))).Should().Contain(SystemLabels.Spam);
        try
        {
            (await api.PutAsJsonAsync("/api/v1/me/settings", new { trustPeopleIEmail = true, trustContacts = false })).EnsureSuccessStatusCode();
            (await Labels(await Receive("tuan@bluemail.test", Mail($"doitac@wrote-{tag}.test", "w2"), spam: true, auth: pass))).Should().Contain(SystemLabels.Inbox);
            (await Labels(await Receive("tuan@bluemail.test", Mail($"ban@contact-{tag}.test", "c3"), spam: true, auth: pass))).Should().Contain(SystemLabels.Spam);
        }
        finally
        {
            (await api.PutAsJsonAsync("/api/v1/me/settings", new { trustPeopleIEmail = false, trustContacts = true })).EnsureSuccessStatusCode();
        }

        // Blocked top-level domain (Outlook "International"): Spam, even when the scorer liked it; a safe sender there is still let in.
        var tld = "t" + tag;
        try
        {
            (await api.PutAsJsonAsync("/api/v1/me/settings", new { blockedTopLevelDomains = new[] { "." + tld.ToUpperInvariant() } })).EnsureSuccessStatusCode();
            (await Labels(await Receive("tuan@bluemail.test", Mail($"shop@ban-hang.{tld}", "t1")))).Should().Contain(SystemLabels.Spam).And.NotContain(SystemLabels.Inbox);
            await Data(await api.PostAsJsonAsync("/api/v1/mail/safe-senders", new { addressOrDomain = $"ok@ban-hang.{tld}" }));
            (await Labels(await Receive("tuan@bluemail.test", Mail($"ok@ban-hang.{tld}", "t2")))).Should().Contain(SystemLabels.Inbox);
        }
        finally
        {
            (await api.PutAsJsonAsync("/api/v1/me/settings", new { blockedTopLevelDomains = Array.Empty<string>() })).EnsureSuccessStatusCode();
        }

        // "Blocked Encodings": a Cyrillic (KOI8-R) message goes to Spam; the same text in UTF-8 does not.
        string Encoded(string charset, string id) =>
            $"From: x@enc-{tag}.test\nTo: tuan@bluemail.test\nSubject: enc {tag}\nMessage-ID: <{id}{tag}@t>\nMIME-Version: 1.0\nContent-Type: text/plain; charset={charset}\n\nprivet\n";
        try
        {
            (await api.PutAsJsonAsync("/api/v1/me/settings", new { blockedEncodings = new[] { "CYRILLIC" } })).EnsureSuccessStatusCode();
            (await Labels(await Receive("tuan@bluemail.test", Encoded("\"KOI8-R\"", "e1")))).Should().Contain(SystemLabels.Spam);
            (await Labels(await Receive("tuan@bluemail.test", Encoded("utf-8", "e2")))).Should().Contain(SystemLabels.Inbox);
        }
        finally
        {
            (await api.PutAsJsonAsync("/api/v1/me/settings", new { blockedEncodings = Array.Empty<string>() })).EnsureSuccessStatusCode();
        }

        // "Flag for Recipients" from outside counts only when DMARC passed (nobody else fills the task list).
        string Flagged(string id) => $"From: boss@flag-{tag}.test\nTo: tuan@bluemail.test\nSubject: flag {id} {tag}\nMessage-ID: <{id}{tag}@t>\nX-Message-Flag: Reply\n\nx\n";
        (await Labels(await Receive("tuan@bluemail.test", Flagged("f1"), auth: "spf=pass dmarc=pass header.from=flag.test"))).Should().Contain(SystemLabels.Starred);
        (await Labels(await Receive("tuan@bluemail.test", Flagged("f2"), auth: "spf=fail dmarc=fail header.from=flag.test"))).Should().NotContain(SystemLabels.Starred);
        var flaggedTasks = (await Data(await api.GetAsync("/api/v1/tasks?view=my"))).EnumerateArray().Where(t => t.GetProperty("title").GetString()!.EndsWith(tag, StringComparison.Ordinal)
            && t.GetProperty("title").GetString()!.StartsWith("flag ", StringComparison.Ordinal)).ToList();
        flaggedTasks.Select(t => t.GetProperty("title").GetString()).Should().Equal("flag f1 " + tag);
        foreach (var ft in flaggedTasks)
        {
            await Data(await api.DeleteAsync($"/api/v1/tasks/{ft.GetProperty("id").GetGuid()}"));
        }

        // "Safe Recipients": mail to a mailing list on the list is let in; a forged one (DMARC fail) is not.
        var list = $"dev@lists-{tag}.test";
        string ToList(string id) => $"From: x@sender-{tag}.test\nTo: {list}\nCc: tuan@bluemail.test\nSubject: list {tag}\nMessage-ID: <{id}{tag}@t>\n\nx\n";
        try
        {
            (await api.PutAsJsonAsync("/api/v1/me/settings", new { safeRecipients = new[] { list.ToUpperInvariant() } })).EnsureSuccessStatusCode();
            (await Labels(await Receive("tuan@bluemail.test", ToList("r1"), spam: true))).Should().Contain(SystemLabels.Inbox);
            (await Labels(await Receive("tuan@bluemail.test", ToList("r2"), spam: true, auth: "dmarc=fail header.from=x"))).Should().Contain(SystemLabels.Spam);
        }
        finally
        {
            (await api.PutAsJsonAsync("/api/v1/me/settings", new { safeRecipients = Array.Empty<string>() })).EnsureSuccessStatusCode();
        }
    }

    [Fact]
    public async Task Flagged_mail_fills_at_most_half_of_a_persons_open_tasks()
    {
        // BUG-335: any domain with DMARC could flag mail, and each flag was an open task, past the person's own bound.
        var tenant = (await MailboxOf("quang@bluemail.test")).Tenant;
        var tag = Guid.NewGuid().ToString("N")[..6];
        var email = $"flagged-{tag}@bluemail.test";
        var userId = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(userId.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        (await api.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            db.Tasks.AddRange(Enumerable.Range(0, MailboxRules.MaxOpenTasksFromMail - 1).Select(i => new BlueMail.Domain.Calendar.TaskItem
            {
                Id = Guid.NewGuid(), TenantId = tenant, UserId = userId, Title = $"filler {i}",
            }));
            await db.SaveChangesAsync();
        }

        string Flagged(int i) => $"From: boss@flag-{tag}.test\nTo: {email}\nSubject: flag {i} {tag}\nMessage-ID: <f{i}{tag}@t>\nX-Message-Flag: Reply\n\nx\n";
        var last = Guid.Empty;
        for (var i = 0; i < 3; i++)
        {
            last = await Receive(email, Flagged(i), auth: "spf=pass dmarc=pass header.from=flag.test");
        }

        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            (await db.Tasks.IgnoreQueryFilters().CountAsync(t => t.UserId == userId && t.CompletedAt == null))
                .Should().Be(MailboxRules.MaxOpenTasksFromMail, "flagged mail stops at half of the bound");
        }

        (await Labels(last)).Should().Contain(SystemLabels.Starred, "the message keeps its flag");
        (await api.PostAsJsonAsync("/api/v1/tasks", new { title = "mine " + tag })).StatusCode.Should().Be(HttpStatusCode.OK, "the person still adds their own");
    }

    [Fact]
    public async Task Forwarding_codes_go_out_once_a_minute_and_a_few_new_addresses_a_day()
    {
        // BUG-182: every add of an unverified address mailed a new code, with no wait and in parallel; deleting and adding
        // again opened new addresses without end. Each code is a mail to an outside address.
        Guid tenant;
        await using (var scope = stack.ApiScope())
        {
            tenant = await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().Users.IgnoreQueryFilters()
                .Where(x => x.PrimaryEmail == "lan@bluemail.test").Select(x => x.TenantId).SingleAsync();
        }

        var sub = Guid.NewGuid();
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(sub.ToString(), tenant.ToString(), $"fw-{sub.ToString("N")[..8]}@bluemail.test",
            licenses: ["mail.standard"]));
        (await api.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        var target = $"fw.{sub:N}@partner.test";
        var adds = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => api.PostAsJsonAsync("/api/v1/mail/forwarding", new { targetEmail = target })));
        adds.Count(a => a.IsSuccessStatusCode).Should().Be(1, "one code mail, however the requests arrive");
        adds.Where(a => !a.IsSuccessStatusCode).Should().OnlyContain(a => a.StatusCode == HttpStatusCode.Conflict);
        (await api.PostAsJsonAsync("/api/v1/mail/forwarding", new { targetEmail = target })).StatusCode.Should().Be(HttpStatusCode.Conflict, "a new code after a minute");

        var id = (await Data(adds.Single(a => a.IsSuccessStatusCode))).GetGuid();

        // BUG-189: every new code reset the guesses, so a code a minute bought thousands of guesses a day at someone else's
        // address (and mailed them a code a minute). A few codes a day, then none.
        var sent = 1;
        for (; sent < AddForwardingHandler.MaxCodesPerDay + 2; sent++)
        {
            await using (var scope = stack.ApiScope())
            {
                await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().ForwardingAddresses.IgnoreQueryFilters().Where(f => f.Id == id)
                    .ExecuteUpdateAsync(s => s.SetProperty(f => f.CodeExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1))); // the minute has passed
            }

            var again = await api.PostAsJsonAsync("/api/v1/mail/forwarding", new { targetEmail = target });
            if (!again.IsSuccessStatusCode)
            {
                (await again.Content.ReadAsStringAsync()).Should().Contain("forwarding_code_limit");
                break;
            }
        }

        sent.Should().Be(AddForwardingHandler.MaxCodesPerDay, "codes stop at the day's limit");
        (await api.DeleteAsync($"/api/v1/mail/forwarding/{id}")).EnsureSuccessStatusCode();
        await using (var scope = stack.ApiScope())
        {
            (await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().AuditLogs.IgnoreQueryFilters()
                .CountAsync(a => a.Action == "forwarding.delete" && a.EntityId == target)).Should().Be(1, "the end of a forward is recorded as its start is (BUG-523)");
        }

        for (var i = 1; i < AddForwardingHandler.MaxNewPerDay; i++)
        {
            var other = (await Data(await api.PostAsJsonAsync("/api/v1/mail/forwarding", new { targetEmail = $"fw{i}.{sub:N}@partner.test" }))).GetGuid();
            (await api.DeleteAsync($"/api/v1/mail/forwarding/{other}")).EnsureSuccessStatusCode();
        }

        (await api.PostAsJsonAsync("/api/v1/mail/forwarding", new { targetEmail = $"one-more.{sub:N}@partner.test" })).StatusCode
            .Should().Be(HttpStatusCode.BadRequest, "deleting does not open new addresses without end");
    }

    [Fact]
    public async Task Forwarding_to_a_colleagues_address_that_does_not_exist_says_so()
    {
        // The page said the code was sent; nobody got one.
        using var api = await Client("tuan@bluemail.test");
        var target = $"nobody-{Guid.NewGuid():N}@bluemail.test";
        var add = await api.PostAsJsonAsync("/api/v1/mail/forwarding", new { targetEmail = target });
        add.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await add.Content.ReadAsStringAsync()).Should().Contain("forwarding_unreachable");
        (await (await api.GetAsync("/api/v1/mail/forwarding")).Content.ReadAsStringAsync()).Should().NotContain(target);
    }

    [Fact]
    public async Task Forwarding_codes_guessed_all_at_once_still_count_one_by_one()
    {
        // BUG-167: read-compare-save let parallel guesses all see the same count of failed attempts.
        var target = $"guess.{Guid.NewGuid():N}@partner.test";
        using var api = await Client("thao@bluemail.test");
        var id = (await Data(await api.PostAsJsonAsync("/api/v1/mail/forwarding", new { targetEmail = target }))).GetGuid();
        var answers = await Task.WhenAll(Enumerable.Range(0, 40).Select(i =>
            api.PostAsJsonAsync($"/api/v1/mail/forwarding/{id}/verify", new { code = (900000 + i).ToString(System.Globalization.CultureInfo.InvariantCulture) })));
        var checkedGuesses = 0;
        foreach (var a in answers)
        {
            checkedGuesses += (await a.Content.ReadAsStringAsync()).Contains("code_invalid", StringComparison.Ordinal) ? 1 : 0;
        }

        checkedGuesses.Should().BeLessThanOrEqualTo(VerifyForwardingHandler.MaxAttempts);
    }

    [Fact]
    public async Task Forwarding_needs_a_code_uses_srs_arc_and_stops_loops_and_admins_can_forbid_external()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var target = $"thao.{tag}@partner.test";
        using var api = await Client("thao@bluemail.test");
        var id = (await Data(await api.PostAsJsonAsync("/api/v1/mail/forwarding", new { targetEmail = target }))).GetGuid();
        (await api.PutAsJsonAsync("/api/v1/mail/forwarding/active", new { id, keepCopy = false })).StatusCode.Should().Be(HttpStatusCode.BadRequest, "not verified yet");

        // The code went to the target address, in the user's language.
        var codeMail = (await Queued(target)).Single();
        codeMail.EnvelopeFrom.Should().BeEmpty("verification mail uses the null sender");
        var raw = Encoding.UTF8.GetBytes(await Blob(codeMail.Tenant, codeMail.Sha));
        var parsed = MimeMessage.Parse(new MemoryStream(raw));
        var code = CodeRegex().Match(parsed.BodyText(new MemoryStream(raw))).Value;
        code.Should().HaveLength(6);
        (await api.PostAsJsonAsync($"/api/v1/mail/forwarding/{id}/verify", new { code = code == "000000" ? "111111" : "000000" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await api.PostAsJsonAsync($"/api/v1/mail/forwarding/{id}/verify", new { code })).EnsureSuccessStatusCode();
        (await api.PutAsJsonAsync("/api/v1/mail/forwarding/active", new { id, keepCopy = false })).EnsureSuccessStatusCode();

        var msg = await Receive("thao@bluemail.test", $"From: an@acme.test\nTo: thao@bluemail.test\nSubject: fw {tag}\nMessage-ID: <f{tag}@t>\n\nxin chào\n", "an@acme.test");
        (await Labels(msg)).Should().Contain(SystemLabels.Trash, "keep copy off").And.NotContain(SystemLabels.Inbox);
        var forwarded = (await Queued(target)).Last();
        forwarded.EnvelopeFrom.Should().StartWith("SRS0=").And.EndWith("=acme.test=an@bluemail.test");
        var content = await Blob(forwarded.Tenant, forwarded.Sha);
        content.Should().StartWith("ARC-Seal:").And.Contain("X-BlueMail-Loop: ").And.Contain("Subject: fw " + tag);
        await using (var scope = stack.ApiScope())
        {
            scope.ServiceProvider.GetRequiredService<Srs>().Reverse(forwarded.EnvelopeFrom).Should().Be("an@acme.test");
        }

        // The same message coming back through this mailbox is not forwarded again.
        var loopHeader = Regex.Match(content, "X-BlueMail-Loop: [0-9a-f]+").Value;
        var before = (await Queued(target)).Count;
        await Receive("thao@bluemail.test", $"{loopHeader}\nFrom: an@acme.test\nTo: thao@bluemail.test\nSubject: loop {tag}\nMessage-ID: <l{tag}@t>\n\nx\n", "an@acme.test");
        (await Queued(target)).Count.Should().Be(before);

        // Turned off at BlueID (a leaver): the mail stays here, nothing is forwarded (docs/00 D41).
        await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "thao@bluemail.test")
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, BlueMail.Domain.Identity.UserStatus.Suspended)));
        try
        {
            var kept = await Receive("thao@bluemail.test", $"From: an@acme.test\nTo: thao@bluemail.test\nSubject: left {tag}\nMessage-ID: <d{tag}@t>\n\nx\n", "an@acme.test");
            (await Queued(target)).Count.Should().Be(before);
            (await Labels(kept)).Should().Contain(SystemLabels.Inbox, "without the forward, keeping a copy is the only thing left");

            // ...unless an administrator set the forward (BlueAdmin's leaver steps, the card): it goes on (docs/00 D43).
            await Db(db => db.ForwardingAddresses.IgnoreQueryFilters().Where(f => f.Id == id)
                .ExecuteUpdateAsync(f => f.SetProperty(x => x.AdminSetAt, DateTimeOffset.UtcNow)));
            await Receive("thao@bluemail.test", $"From: an@acme.test\nTo: thao@bluemail.test\nSubject: handed {tag}\nMessage-ID: <h{tag}@t>\n\nx\n", "an@acme.test");
            (await Queued(target)).Count.Should().Be(before + 1);
            before++;
        }
        finally
        {
            await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "thao@bluemail.test")
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, BlueMail.Domain.Identity.UserStatus.Active)));
        }

        // Administrators forbid forwarding outside the organisation: existing forwards stop, new external addresses are refused.
        using var admin = await Client("lan@bluemail.test");
        (await admin.PutAsJsonAsync("/api/v1/admin/policies/allow_external_forwarding", new { value = false })).EnsureSuccessStatusCode();
        try
        {
            await Receive("thao@bluemail.test", $"From: an@acme.test\nTo: thao@bluemail.test\nSubject: blocked {tag}\nMessage-ID: <x{tag}@t>\n\nx\n", "an@acme.test");
            (await Queued(target)).Count.Should().Be(before);
            (await api.PostAsJsonAsync("/api/v1/mail/forwarding", new { targetEmail = "other@partner.test" })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
        finally
        {
            (await admin.PutAsJsonAsync("/api/v1/admin/policies/allow_external_forwarding", new { value = (bool?)null })).EnsureSuccessStatusCode();
            await api.PutAsJsonAsync("/api/v1/mail/forwarding/active", new { id = (Guid?)null, keepCopy = true });
        }
    }

    [Fact]
    public async Task An_away_message_answers_a_bounded_number_of_senders_a_day()
    {
        // BUG-336: a domain with DMARC has addresses without end, and each got the away message.
        var tenant = (await MailboxOf("quang@bluemail.test")).Tenant;
        var tag = Guid.NewGuid().ToString("N")[..6];
        var email = $"away-{tag}@bluemail.test";
        var userId = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(userId.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        (await api.PutAsJsonAsync("/api/v1/mail/vacation", new { enabled = true, subject = "Away", html = "<p>Away</p>" })).EnsureSuccessStatusCode();
        await Db(async db =>
        {
            db.VacationReplies.AddRange(Enumerable.Range(0, MailboxRules.MaxVacationRepliesPerDay - 1).Select(i => new BlueMail.Domain.Mail.VacationReply
            {
                TenantId = tenant, UserId = userId, Sender = $"s{i}.{tag}@partner.test", LastRepliedAt = DateTimeOffset.UtcNow,
            }));
            return await db.SaveChangesAsync();
        });

        var last = $"last.{tag}@partner.test";
        var over = $"over.{tag}@partner.test";
        await Receive(email, $"From: {last}\nTo: {email}\nSubject: Hi {tag}\nMessage-ID: <a1{tag}@t>\n\nx\n", last);
        await Receive(email, $"From: {over}\nTo: {email}\nSubject: Hi {tag}\nMessage-ID: <a2{tag}@t>\n\nx\n", over);
        (await Queued(last)).Should().ContainSingle("the last sender of the day's bound is answered");
        (await Queued(over)).Should().BeEmpty("past the bound nobody else is answered that day");
    }

    [Fact]
    public async Task Vacation_replies_once_per_sender_and_never_to_lists_or_automatic_mail()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var sender = $"khach.{tag}@partner.test";
        using var api = await Client("somchai@bluemail.test");
        (await api.PutAsJsonAsync("/api/v1/mail/vacation", new { enabled = true, subject = "Out of office", html = "<p>I am away</p><script>x</script>" })).EnsureSuccessStatusCode();
        (await Data(await api.GetAsync("/api/v1/mail/vacation"))).GetProperty("html").GetString().Should().NotContain("script");

        await Receive("somchai@bluemail.test", $"From: {sender}\nTo: somchai@bluemail.test\nSubject: Hello {tag}\nMessage-ID: <v1{tag}@t>\n\nx\n", sender);
        await Receive("somchai@bluemail.test", $"From: {sender}\nTo: somchai@bluemail.test\nSubject: Again {tag}\nMessage-ID: <v2{tag}@t>\n\nx\n", sender);
        var replies = await Queued(sender);
        replies.Should().ContainSingle("one reply per sender per interval");
        replies[0].EnvelopeFrom.Should().BeEmpty("RFC 3834 3.3: null return path");
        var reply = await Blob(replies[0].Tenant, replies[0].Sha);
        reply.Should().Contain("Auto-Submitted: auto-replied").And.Contain("In-Reply-To: <v1" + tag + "@t>").And.Contain("Subject: Out of office");

        var list = $"list.{tag}@partner.test";
        await Receive("somchai@bluemail.test", $"From: {list}\nTo: somchai@bluemail.test\nList-Id: <l.partner.test>\nSubject: News\nMessage-ID: <v3{tag}@t>\n\nx\n", list);
        var auto = $"auto.{tag}@partner.test";
        await Receive("somchai@bluemail.test", $"From: {auto}\nTo: somchai@bluemail.test\nAuto-Submitted: auto-replied\nSubject: Re\nMessage-ID: <v4{tag}@t>\n\nx\n", auto);
        (await Queued(list)).Should().BeEmpty();
        (await Queued(auto)).Should().BeEmpty();

        // A MAIL FROM nobody vouched for gets no reply: it would go to whoever was named (backscatter, BUG-198)...
        var named = $"victim.{tag}@elsewhere.test";
        await Receive("somchai@bluemail.test", $"From: {named}\nTo: somchai@bluemail.test\nSubject: Forged {tag}\nMessage-ID: <v7{tag}@t>\n\nx\n", named,
            auth: "spf=softfail smtp.mailfrom=elsewhere.test; dmarc=none header.from=elsewhere.test");
        (await Queued(named)).Should().BeEmpty();
        // ...but DMARC for a From of the same domain vouches for it (DKIM without SPF).
        var signed = $"signed.{tag}@partner.test";
        await Receive("somchai@bluemail.test", $"From: {signed}\nTo: somchai@bluemail.test\nSubject: Signed {tag}\nMessage-ID: <v8{tag}@t>\n\nx\n", signed,
            auth: "spf=none smtp.mailfrom=partner.test; dkim=pass header.d=partner.test; dmarc=pass header.from=partner.test");
        (await Queued(signed)).Should().ContainSingle();

        // Turned off at BlueID (a leaver): the mail still arrives, no automatic reply goes out in their name (docs/00 D41).
        var other = $"other.{tag}@partner.test";
        await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "somchai@bluemail.test")
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, BlueMail.Domain.Identity.UserStatus.Suspended)));
        try
        {
            var kept = await Receive("somchai@bluemail.test", $"From: {other}\nTo: somchai@bluemail.test\nSubject: Hi {tag}\nMessage-ID: <v5{tag}@t>\n\nx\n", other);
            (await Labels(kept)).Should().Contain(SystemLabels.Inbox);
            (await Queued(other)).Should().BeEmpty();

            // ...unless an administrator set the answer (BlueAdmin's leaver steps, the card): it goes on (docs/00 D43).
            await Db(db => db.Vacations.IgnoreQueryFilters().Where(v => v.UserId == db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "somchai@bluemail.test").Select(u => u.Id).First())
                .ExecuteUpdateAsync(v => v.SetProperty(x => x.AdminSetAt, DateTimeOffset.UtcNow)));
            var third = $"third.{tag}@partner.test";
            await Receive("somchai@bluemail.test", $"From: {third}\nTo: somchai@bluemail.test\nSubject: Hi {tag}\nMessage-ID: <v6{tag}@t>\n\nx\n", third);
            (await Queued(third)).Should().ContainSingle();
        }
        finally
        {
            await Db(db => db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == "somchai@bluemail.test")
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.Status, BlueMail.Domain.Identity.UserStatus.Active)));
        }

        await api.PutAsJsonAsync("/api/v1/mail/vacation", new { enabled = false, subject = "", html = "" });
    }

    [Fact]
    public async Task Mail_forwarded_without_a_copy_still_gets_the_automatic_reply()
    {
        // Leaver steps offer both together (docs/00 D43): the copy in Trash that the forward leaves was taken for a deleted message.
        var (tenant, _, _) = await MailboxOf("quang@bluemail.test");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var email = $"away-{tag}@bluemail.test";
        var user = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(user.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        (await api.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        (await api.PutAsJsonAsync("/api/v1/mail/vacation", new { enabled = true, subject = "Away", html = "<p>away</p>" })).EnsureSuccessStatusCode();
        var target = $"next.{tag}@partner.test";
        await Db(async db =>
        {
            db.ForwardingAddresses.Add(new BlueMail.Domain.Mail.ForwardingAddress
            {
                TenantId = tenant, UserId = user, TargetEmail = target, VerifiedAt = DateTimeOffset.UtcNow, IsActive = true, KeepCopy = false,
            });
            return await db.SaveChangesAsync();
        });
        var sender = $"asks.{tag}@partner.test";
        var id = await Receive(email, $"From: {sender}\nTo: {email}\nSubject: Hello {tag}\nMessage-ID: <a{tag}@t>\n\nx\n", sender);
        (await Labels(id)).Should().Contain(SystemLabels.Trash);
        (await Queued(target)).Should().ContainSingle("forwarded");
        (await Queued(sender)).Should().ContainSingle("the automatic reply goes");

        // Deleted by a filter: no reply, as before.
        (await api.PostAsJsonAsync("/api/v1/mail/filters", new { criteria = "subject:unwanted", actions = new { trash = true } })).EnsureSuccessStatusCode();
        var other = $"other.{tag}@partner.test";
        await Receive(email, $"From: {other}\nTo: {email}\nSubject: unwanted {tag}\nMessage-ID: <b{tag}@t>\n\nx\n", other);
        (await Queued(other)).Should().BeEmpty();
    }

    [Fact]
    public async Task A_snooze_that_cannot_wake_stops_neither_the_forward_nor_the_automatic_reply()
    {
        // BUG-551: the steps after a delivery ran one after the other, and the first one's failure left out all the others.
        var (tenant, _, _) = await MailboxOf("quang@bluemail.test");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var email = $"steps-{tag}@bluemail.test";
        var user = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(user.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        (await api.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        (await api.PutAsJsonAsync("/api/v1/mail/vacation", new { enabled = true, subject = "Away", html = "<p>away</p>" })).EnsureSuccessStatusCode();
        var (target, sender) = ($"copy-{tag}@partner.test", $"asks-{tag}@partner.test");
        var (_, mailbox, _) = await MailboxOf(email);
        var first = await Receive(email, $"From: news@partner.test\nTo: {email}\nSubject: talk {tag}\nMessage-ID: <a{tag}@t>\nPrecedence: bulk\n\nx\n", "news@partner.test");
        await Db(async db =>
        {
            var thread = await db.Messages.IgnoreQueryFilters().Where(m => m.Id == first).Select(m => m.ThreadId).SingleAsync();
            db.Snoozes.Add(new BlueMail.Domain.Mail.Snooze { TenantId = tenant, UserId = user, MailboxId = mailbox, ThreadId = thread, UntilAt = DateTimeOffset.UtcNow.AddDays(1) });
            db.ForwardingAddresses.Add(new BlueMail.Domain.Mail.ForwardingAddress
            {
                TenantId = tenant, UserId = user, TargetEmail = target, VerifiedAt = DateTimeOffset.UtcNow, IsActive = true, KeepCopy = true,
            });
            return await db.SaveChangesAsync();
        });

        var name = "stuck_" + tag;
        await stack.SqlAsync($$"""
            CREATE FUNCTION mail.{{name}}() RETURNS trigger LANGUAGE plpgsql AS $f$ BEGIN RAISE EXCEPTION 'refused'; END $f$;
            CREATE TRIGGER {{name}} BEFORE UPDATE OR DELETE ON mail.snoozes FOR EACH ROW WHEN (OLD.user_id = '{{user}}') EXECUTE FUNCTION mail.{{name}}();
            """);
        try
        {
            await Receive(email, $"From: {sender}\nTo: {email}\nSubject: Re: talk {tag}\nMessage-ID: <b{tag}@t>\nIn-Reply-To: <a{tag}@t>\nReferences: <a{tag}@t>\n\nx\n", sender);
        }
        finally
        {
            await stack.SqlAsync($"DROP TRIGGER {name} ON mail.snoozes; DROP FUNCTION mail.{name}();");
        }

        (await Queued(target)).Should().ContainSingle("the forward goes");
        (await Queued(sender)).Should().ContainSingle("the automatic reply goes");
    }

    [Fact]
    public async Task An_automatic_reply_treats_a_domain_not_yet_verified_as_outside()
    {
        // BUG-552: a domain only added to the organisation counted as inside: its real owners got the message meant for colleagues.
        var (tenant, _, _) = await MailboxOf("quang@bluemail.test");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var email = $"away-{tag}@bluemail.test";
        var user = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(user.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        (await api.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        (await api.PutAsJsonAsync("/api/v1/mail/vacation", new { enabled = true, subject = "Away", html = $"<p>INSIDE-{tag}</p>", externalHtml = $"<p>OUTSIDE-{tag}</p>" })).EnsureSuccessStatusCode();
        var domain = $"claimed-{tag}.test";
        await Db(async db =>
        {
            db.Domains.Add(new BlueMail.Domain.Tenants.TenantDomain { TenantId = tenant, Domain = domain });
            return await db.SaveChangesAsync();
        });
        try
        {
            await Receive(email, $"From: x@{domain}\nTo: {email}\nSubject: hello {tag}\nMessage-ID: <c{tag}@t>\n\nx\n", $"x@{domain}", auth: $"spf=pass smtp.mailfrom={domain}");
            var sent = (await Queued($"x@{domain}")).Should().ContainSingle().Subject;
            (await Blob(sent.Tenant, sent.Sha)).Should().Contain("OUTSIDE-" + tag).And.NotContain("INSIDE-" + tag);
        }
        finally
        {
            await Db(db => db.Domains.IgnoreQueryFilters().Where(d => d.Domain == domain).ExecuteDeleteAsync());
        }
    }

    [Fact]
    public async Task Automatic_replies_and_forwarding_saved_twice_at_once_do_not_fail()
    {
        // BUG-553: two saves at once (a double click, two tabs) ran into each other's row, and one ended in a 500.
        var (tenant, _, _) = await MailboxOf("quang@bluemail.test");
        for (var round = 0; round < 4; round++)
        {
            var tag = Guid.NewGuid().ToString("N")[..8];
            var email = $"twice-{tag}@bluemail.test";
            var user = await stack.SignInNewPersonAsync(tenant, email);
            using var api = stack.BlueIdClient(stack.BlueId.UserToken(user.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
            (await api.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
            var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
            await Db(async db =>
            {
                db.ForwardingAddresses.AddRange(ids.Select((id, i) => new BlueMail.Domain.Mail.ForwardingAddress
                {
                    Id = id, TenantId = tenant, UserId = user, TargetEmail = $"{i}-{tag}@partner.test", VerifiedAt = DateTimeOffset.UtcNow,
                }));
                return await db.SaveChangesAsync();
            });
            var saves = Enumerable.Range(0, 6).Select(i => Task.Run(() => i % 2 == 0
                ? api.PutAsJsonAsync("/api/v1/mail/vacation", new { enabled = true, subject = "Away", html = "<p>away</p>", startAt = DateTimeOffset.UtcNow, endAt = DateTimeOffset.UtcNow.AddDays(1), blockCalendar = true })
                : api.PutAsJsonAsync("/api/v1/mail/forwarding/active", new { id = ids[i / 2 % 2], keepCopy = true })));
            (await Task.WhenAll(saves)).Select(r => r.StatusCode).Should().AllBeEquivalentTo(HttpStatusCode.OK);
            (await Db(db => db.ForwardingAddresses.IgnoreQueryFilters().CountAsync(f => f.UserId == user && f.IsActive))).Should().Be(1);
        }
    }

    [Fact]
    public async Task Vacation_has_its_own_message_for_outside_senders_and_can_block_the_calendar()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var outsider = $"ngoai.{tag}@partner.test";
        using var api = await Client("somchai@bluemail.test");
        var start = DateTimeOffset.UtcNow.AddHours(-1);
        var end = DateTimeOffset.UtcNow.AddDays(3);
        (await api.PutAsJsonAsync("/api/v1/mail/vacation", new { enabled = true, subject = "Vắng mặt", html = "<p>Trong công ty</p>", blockCalendar = true }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest, "blocking the calendar needs the dates");
        (await api.PutAsJsonAsync("/api/v1/mail/vacation", new
        {
            enabled = true, startAt = start, endAt = end, subject = "Vắng mặt", html = $"<p>INSIDE-{tag}</p>", externalHtml = $"<p>OUTSIDE-{tag}</p>",
            onlyContacts = false, onlyOrganization = false, blockCalendar = true,
        })).EnsureSuccessStatusCode();

        await Receive("somchai@bluemail.test", $"From: {outsider}\nTo: somchai@bluemail.test\nSubject: Hỏi {tag}\nMessage-ID: <o1{tag}@t>\n\nx\n", outsider);
        var reply = await Blob((await Queued(outsider)).Single().Tenant, (await Queued(outsider)).Single().Sha);
        reply.Should().Contain("OUTSIDE-" + tag).And.NotContain("INSIDE-" + tag);

        // The calendar shows the time as Out of Office; turning the auto reply off takes it away.
        string Range(DateTimeOffset f, DateTimeOffset t) => $"/api/v1/calendar/events?from={Uri.EscapeDataString(f.ToString("O"))}&to={Uri.EscapeDataString(t.ToString("O"))}";
        var oof = (await Data(await api.GetAsync(Range(start, end)))).EnumerateArray().Where(e => e.GetProperty("showAs").GetString() == "OOF").ToList();
        oof.Should().ContainSingle().Which.GetProperty("summary").GetString().Should().Be("Vắng mặt");
        await api.PutAsJsonAsync("/api/v1/mail/vacation", new { enabled = false, subject = "", html = "" });
        (await Data(await api.GetAsync(Range(start, end)))).EnumerateArray().Count(e => e.GetProperty("showAs").GetString() == "OOF").Should().Be(0);
    }

    [Fact]
    public async Task An_absence_that_is_over_stays_in_the_calendar()
    {
        // BUG-725: planning the next absence moved the last one, and turning the auto reply off afterwards deleted it.
        var (tenant, _, _) = await MailboxOf("quang@bluemail.test");
        var email = $"absent-{Guid.NewGuid().ToString("N")[..8]}@bluemail.test";
        var user = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(user.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        var now = DateTimeOffset.UtcNow;
        async Task Away(string subject, double from, double to, bool enabled = true) => (await api.PutAsJsonAsync("/api/v1/mail/vacation", new
        {
            enabled, startAt = now.AddDays(from), endAt = now.AddDays(to), subject, html = "<p>away</p>", blockCalendar = true,
        })).EnsureSuccessStatusCode();
        async Task<List<string?>> Shown() => (await Data(await api.GetAsync(
                $"/api/v1/calendar/events?from={Uri.EscapeDataString(now.AddDays(-20).ToString("O"))}&to={Uri.EscapeDataString(now.AddDays(20).ToString("O"))}")))
            .EnumerateArray().Where(e => e.GetProperty("showAs").GetString() == "OOF").Select(e => e.GetProperty("summary").GetString()).Order().ToList();

        await Away("Last", -9, -5);
        await Away("Next", 5, 9);
        (await Shown()).Should().Equal("Last", "Next");
        await Away("Next", 6, 9);
        (await Shown()).Should().Equal(["Last", "Next"], "a planned absence still moves");
        await Away("Next", 6, 9, enabled: false);
        (await Shown()).Should().Equal(["Last"], "a planned one goes with the auto reply");
    }

    [GeneratedRegex("\\b\\d{6}\\b")]
    private static partial Regex CodeRegex();
}
