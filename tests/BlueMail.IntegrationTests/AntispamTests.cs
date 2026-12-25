using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BlueMail.Antispam;
using BlueMail.Application.Features.Antispam;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Persistence;
using BlueMail.IntegrationTests.Infrastructure;
using BlueMail.MailStore;
using BlueMail.Mime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BlueMail.IntegrationTests;

/// <summary>Phase 6: learning from users, phishing reports, tenant spam settings, quarantine, greylisting.</summary>
[Collection(StackCollection.Name)]
public class AntispamTests(StackFixture stack)
{
    private async Task<(Guid Tenant, Guid Mailbox, Guid User)> MailboxOf(string email)
    {
        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var user = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.PrimaryEmail == email);
        return (user.TenantId, await db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerId == user.Id).Select(m => m.Id).SingleAsync(), user.Id);
    }

    private async Task<Guid> Deliver(string to, string raw)
    {
        var (tenant, mailbox, _) = await MailboxOf(to);
        await using var scope = stack.ApiScope();
        var s = new MemoryStream(Encoding.UTF8.GetBytes(raw.ReplaceLineEndings("\r\n")));
        var facts = MessageFacts.Extract(MimeMessage.Parse(s), s);
        s.Position = 0;
        return (await scope.ServiceProvider.GetRequiredService<PgMailStore>()
            .DeliverAsync(new DeliveryRequest(tenant, s, facts, [new MailboxDelivery(mailbox, [SystemLabels.Inbox])], DateTimeOffset.UtcNow)))[0].MessageId;
    }

    private async Task<HttpClient> Client(string email) => OidcLogin.ApiClient(stack, await OidcLogin.LoginAsync(stack, email, StackFixture.UserPassword));

    [Fact]
    public async Task Lessons_learned_at_once_do_not_cancel_each_other()
    {
        // BUG-528: two people reporting mail with the same words locked the words in different orders; the database cancelled one of them.
        var tenant = Guid.NewGuid();
        var words = Enumerable.Range(0, 3000).Select(i => "w" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        const int people = 4, lessons = 6;
        using var start = new Barrier(people);
        await Task.WhenAll(Enumerable.Range(0, people).Select(p => Task.Run(async () =>
        {
            var mine = p % 2 == 0 ? words : words.Reverse().ToArray();
            start.SignalAndWait();
            for (var i = 0; i < lessons; i++)
            {
                await using var scope = stack.ApiScope();
                var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
                await using var tx = await db.Database.BeginTransactionAsync();
                await scope.ServiceProvider.GetRequiredService<BayesStore>().ApplyAsync(BayesScope.Tenant, tenant, mine, spam: true, 1, default);
                await tx.CommitAsync();
            }
        })));

        await using var check = stack.ApiScope();
        var data = check.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        (await data.BayesTotals.AsNoTracking().SingleAsync(t => t.ScopeId == tenant)).SpamMessages.Should().Be(people * lessons);
        (await data.BayesTokens.AsNoTracking().Where(t => t.ScopeId == tenant).Select(t => t.Spam).Distinct().ToListAsync()).Should().Equal(people * lessons);
    }

    [Fact]
    public async Task A_persons_model_keeps_a_bounded_number_of_tokens()
    {
        // BUG-326: every lesson added its message's new tokens (up to 3000), so stored random words grew the table without end.
        var person = Guid.NewGuid();
        var max = BayesStore.MaxUserTokens;
        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var bayes = scope.ServiceProvider.GetRequiredService<BayesStore>();
        long Rows() => db.BayesTokens.AsNoTracking().LongCount(t => t.Scope == (short)BayesScope.User && t.ScopeId == person);
        try
        {
            await bayes.ApplyAsync(BayesScope.User, person, ["known", "taken"], spam: true, 1, default);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO spam.bayes_tokens (scope, scope_id, token, spam, ham)
                SELECT {(short)BayesScope.User}, {person}, -g, 1, 0 FROM generate_series(1, {max - 2}) g
                """);
            Rows().Should().Be(max);

            var fresh = Enumerable.Range(0, 50).Select(i => $"fresh{i}").Append("known").ToList();
            await bayes.ApplyAsync(BayesScope.User, person, fresh, spam: true, 1, default);
            Rows().Should().Be(max, "a full model adds no tokens");
            var known = Tokenizer.Id("known");
            db.BayesTokens.AsNoTracking().Single(t => t.Scope == (short)BayesScope.User && t.ScopeId == person && t.Token == known).Spam
                .Should().Be(2, "the tokens it knows still count");

            await bayes.ApplyAsync(BayesScope.User, person, ["taken"], spam: true, -1, default);
            Rows().Should().Be(max - 1, "a token nothing counts any more is dropped");
            await bayes.ApplyAsync(BayesScope.User, person, ["new"], spam: false, 1, default);
            Rows().Should().Be(max, "room made is used");
        }
        finally
        {
            await db.BayesTokens.Where(t => t.Scope == (short)BayesScope.User && t.ScopeId == person).ExecuteDeleteAsync();
            await db.BayesTotals.Where(t => t.Scope == (short)BayesScope.User && t.ScopeId == person).ExecuteDeleteAsync();
        }
    }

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

    [Fact]
    public async Task Report_spam_trains_the_users_model_once_and_not_spam_undoes_it()
    {
        var (tenant, _, user) = await MailboxOf("yen@bluemail.test");
        using var api = await Client("yen@bluemail.test");
        var spamIds = new List<Guid>();
        var hamIds = new List<Guid>();
        for (var i = 0; i < 22; i++)
        {
            spamIds.Add(await Deliver("yen@bluemail.test", $"From: promo{i}@deals.test\nSubject: Siêu khuyến mãi {i}\nMessage-ID: <s{i}-{Guid.NewGuid()}@t>\n\nGiảm giá sốc voucher miễn phí bấm ngay {i}\n"));
            hamIds.Add(await Deliver("yen@bluemail.test", $"From: ketoan{i}@doitac.test\nSubject: Đối chiếu công nợ {i}\nMessage-ID: <h{i}-{Guid.NewGuid()}@t>\n\nGửi chị bảng đối chiếu công nợ quý {i}\n"));
        }

        (await api.PostAsJsonAsync("/api/v1/mail/actions", new { action = "spam", messageIds = spamIds })).EnsureSuccessStatusCode();
        (await api.PostAsJsonAsync("/api/v1/mail/actions", new { action = "spam", messageIds = spamIds })).EnsureSuccessStatusCode(); // twice: no double count
        (await api.PostAsJsonAsync("/api/v1/mail/actions", new { action = "notSpam", messageIds = hamIds })).EnsureSuccessStatusCode();

        var totals = await Db(db => db.BayesTotals.AsNoTracking().SingleAsync(t => t.Scope == (short)BayesScope.User && t.ScopeId == user));
        totals.SpamMessages.Should().Be(22);
        totals.HamMessages.Should().Be(22);

        // The model now separates the two kinds for this user.
        await using (var scope = stack.ApiScope())
        {
            var bayes = scope.ServiceProvider.GetRequiredService<BayesStore>();
            var spamTokens = Tokenizer.Tokens("Siêu khuyến mãi voucher miễn phí bấm ngay").ToList();
            var models = await bayes.LoadAsync(tenant, user, spamTokens, default);
            models.Should().Contain(m => m.Scope == BayesScope.User);
            Bayes.Classify(spamTokens, models)!.Probability.Should().BeGreaterThan(0.9);
        }

        // Changing one's mind moves the lesson instead of adding a second one.
        (await api.PostAsJsonAsync("/api/v1/mail/actions", new { action = "notSpam", messageIds = spamIds.Take(2) })).EnsureSuccessStatusCode();
        totals = await Db(db => db.BayesTotals.AsNoTracking().SingleAsync(t => t.Scope == (short)BayesScope.User && t.ScopeId == user));
        (totals.SpamMessages, totals.HamMessages).Should().Be((20, 24));
    }

    [Fact]
    public async Task One_person_teaches_the_organisations_model_only_a_bounded_number_of_lessons_a_day()
    {
        // BUG-195: every report also trained the organisation's model, without end: one account could make a sender spam for all.
        var (tenant, _, _) = await MailboxOf("yen@bluemail.test");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var email = $"bayes-{tag}@bluemail.test";
        var user = await stack.SignInNewPersonAsync(tenant, email);
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(user.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            ids.Add(await Deliver(email, $"From: shop@d{tag}.test\nSubject: Offer {i}\nMessage-ID: <b{i}-{tag}@t>\n\nOffer {i}\n"));
        }

        // 99 lessons of today already went to the organisation's model.
        await Db(async db =>
        {
            db.SpamTrainings.AddRange(Enumerable.Range(0, SpamLearning.MaxTenantLessonsPerDay - 1).Select(_ => new BlueMail.Domain.Mail.SpamTraining
            {
                TenantId = tenant, UserId = user, MessageId = Guid.NewGuid(), Spam = true, LearnedAt = DateTimeOffset.UtcNow,
            }));
            return await db.SaveChangesAsync();
        });
        (await api.PostAsJsonAsync("/api/v1/mail/actions", new { action = "spam", messageIds = ids })).EnsureSuccessStatusCode();

        var token = Tokenizer.Id($"from:d{tag}.test");
        Task<(int Spam, int Ham)> Count(BayesScope scope, Guid id) => Db(async db =>
            await db.BayesTokens.AsNoTracking().Where(t => t.Scope == (short)scope && t.ScopeId == id && t.Token == token).Select(t => new { t.Spam, t.Ham })
                .FirstOrDefaultAsync() is { } c ? (c.Spam, c.Ham) : (0, 0));
        (await Count(BayesScope.User, user)).Should().Be((3, 0), "the person's own model learns everything");
        (await Count(BayesScope.Tenant, tenant)).Should().Be((1, 0), "the organisation's model only up to the day's lessons");
        (await Db(db => db.SpamTrainings.IgnoreQueryFilters().AsNoTracking().CountAsync(t => t.UserId == user && !t.TenantLearned))).Should().Be(2);

        // Changing one's mind takes back only what went in; the corrected lesson of the one message the organisation learned takes
        // its place (BUG-311), the two others still find no room.
        (await api.PostAsJsonAsync("/api/v1/mail/actions", new { action = "notSpam", messageIds = ids })).EnsureSuccessStatusCode();
        (await Count(BayesScope.User, user)).Should().Be((0, 3));
        (await Count(BayesScope.Tenant, tenant)).Should().Be((0, 1));
        (await Db(db => db.SpamTrainings.IgnoreQueryFilters().AsNoTracking().CountAsync(t => t.UserId == user && t.TenantLearned)))
            .Should().Be(SpamLearning.MaxTenantLessonsPerDay);
    }

    [Fact]
    public async Task A_report_in_a_mailbox_opened_for_someone_teaches_the_owners_filter_and_not_the_helpers()
    {
        // BUG-747.
        var (tenant, _, _) = await MailboxOf("yen@bluemail.test");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var (boss, helper) = ($"boss-{tag}@bluemail.test", $"helper-{tag}@bluemail.test");
        var (bossId, helperId) = (await stack.SignInNewPersonAsync(tenant, boss), await stack.SignInNewPersonAsync(tenant, helper));
        var id = await Deliver(boss, $"From: shop@d{tag}.test\nSubject: Offer\nMessage-ID: <o-{tag}@t>\n\nOffer\n");
        var (_, box, _) = await MailboxOf(boss);
        await Db(async db =>
        {
            db.MailboxDelegates.Add(new BlueMail.Domain.Identity.MailboxDelegate { TenantId = tenant, OwnerUserId = bossId, UserId = helperId, CanRead = true });
            return await db.SaveChangesAsync();
        });
        var token = Tokenizer.Id($"from:d{tag}.test");
        Task<(int Spam, int Ham)> Learnt(Guid who) => Db(async db =>
            await db.BayesTokens.AsNoTracking().Where(t => t.Scope == (short)BayesScope.User && t.ScopeId == who && t.Token == token).Select(t => new { t.Spam, t.Ham })
                .FirstOrDefaultAsync() is { } c ? (c.Spam, c.Ham) : (0, 0));
        using var api = stack.BlueIdClient(stack.BlueId.UserToken(helperId.ToString(), tenant.ToString(), helper, licenses: ["mail.standard"]));
        (await api.PostAsJsonAsync($"/api/v1/mail/actions?mailboxId={box}", new { action = "spam", messageIds = new[] { id } })).EnsureSuccessStatusCode();
        (await Learnt(bossId), await Learnt(helperId)).Should().Be(((1, 0), (0, 0)));

        // The owner disagrees: one lesson about the message, not one of each.
        using var own = stack.BlueIdClient(stack.BlueId.UserToken(bossId.ToString(), tenant.ToString(), boss, licenses: ["mail.standard"]));
        (await own.PostAsJsonAsync("/api/v1/mail/actions", new { action = "notSpam", messageIds = new[] { id } })).EnsureSuccessStatusCode();
        (await Learnt(bossId), await Learnt(helperId)).Should().Be(((0, 1), (0, 0)));
    }

    [Fact]
    public async Task Reports_sent_at_once_still_teach_the_organisation_only_the_days_lessons()
    {
        // BUG-311: each report counted the day's lessons once at its start; reports sent all at once each saw the same room.
        var (tenant, _, _) = await MailboxOf("yen@bluemail.test");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var email = $"bayes-{tag}@bluemail.test";
        var user = await stack.SignInNewPersonAsync(tenant, email);
        var ids = new List<Guid>();
        for (var i = 0; i < 16; i++)
        {
            ids.Add(await Deliver(email, $"From: shop@d{tag}.test\nSubject: Offer {i}\nMessage-ID: <p{i}-{tag}@t>\n\nOffer {i}\n"));
        }

        const int left = 4;
        await Db(async db =>
        {
            db.SpamTrainings.AddRange(Enumerable.Range(0, SpamLearning.MaxTenantLessonsPerDay - left).Select(_ => new BlueMail.Domain.Mail.SpamTraining
            {
                TenantId = tenant, UserId = user, MessageId = Guid.NewGuid(), Spam = true, LearnedAt = DateTimeOffset.UtcNow,
            }));
            return await db.SaveChangesAsync();
        });
        var clients = ids.Select(_ => stack.BlueIdClient(stack.BlueId.UserToken(user.ToString(), tenant.ToString(), email, licenses: ["mail.standard"]))).ToList();
        try
        {
            var answers = await Task.WhenAll(ids.Select((id, i) => clients[i].PostAsJsonAsync("/api/v1/mail/actions", new { action = "spam", messageIds = new[] { id } })));
            answers.Should().OnlyContain(a => a.IsSuccessStatusCode);
        }
        finally
        {
            clients.ForEach(c => c.Dispose());
        }

        var token = Tokenizer.Id($"from:d{tag}.test");
        var tenantSpam = await Db(async db => await db.BayesTokens.AsNoTracking()
            .Where(t => t.Scope == (short)BayesScope.Tenant && t.ScopeId == tenant && t.Token == token).Select(t => (int?)t.Spam).FirstOrDefaultAsync() ?? 0);
        tenantSpam.Should().Be(left, "only the day's remaining lessons reach the organisation's model");
        (await Db(db => db.SpamTrainings.IgnoreQueryFilters().AsNoTracking().CountAsync(t => t.UserId == user && t.TenantLearned)))
            .Should().Be(SpamLearning.MaxTenantLessonsPerDay);
    }

    [Fact]
    public async Task Phishing_report_goes_to_spam_and_reaches_the_security_mailbox_settings_are_admin_only()
    {
        using var admin = await Client("lan@bluemail.test");
        using var user = await Client("ngoc@bluemail.test");
        (await user.GetAsync("/api/v1/admin/spam/settings")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var external = await admin.PutAsJsonAsync("/api/v1/admin/spam/settings",
            new { spamThreshold = 5.0, rejectThreshold = 15.0, greylisting = false, suspiciousAttachments = "SPAM", phishingReportAddress = "soc@elsewhere.test" });
        external.StatusCode.Should().Be(HttpStatusCode.BadRequest, "reports never leave the organisation");
        (await admin.PutAsJsonAsync("/api/v1/admin/spam/settings",
            new { spamThreshold = 6.0, rejectThreshold = 5.0, greylisting = false, suspiciousAttachments = "SPAM", phishingReportAddress = (string?)null }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest, "reject must be above spam");
        (await admin.PutAsJsonAsync("/api/v1/admin/spam/settings",
            new { spamThreshold = 5.0, rejectThreshold = 15.0, greylisting = false, suspiciousAttachments = "QUARANTINE", phishingReportAddress = "tuan@bluemail.test" }))
            .EnsureSuccessStatusCode();
        var settings = await Data(await admin.GetAsync("/api/v1/admin/spam/settings"));
        settings.GetProperty("suspiciousAttachments").GetString().Should().Be("QUARANTINE");
        settings.GetProperty("lists").EnumerateArray().Should().OnlyContain(l => !l.GetProperty("enabled").GetBoolean(), "block lists are off by default");

        var tag = Guid.NewGuid().ToString("N")[..8];
        var id = await Deliver("ngoc@bluemail.test", $"From: \"IT Support\" <it@bluemaiI.test>\nSubject: Verify your account {tag}\nMessage-ID: <{tag}@t>\n\nYour password expires today\n" + string.Concat(Enumerable.Repeat(new string('x', 998) + "\n", 1100)));
        // BUG-288: up to 50 reported messages are read and wrapped one by one; each waits for the API's memory budget.
        var held = await BlueMail.Application.Scanning.MessageMemory.ReserveAsync(long.MaxValue, default);
        Task<HttpResponseMessage> report;
        try
        {
            report = user.PostAsJsonAsync("/api/v1/mail/actions", new { action = "reportPhishing", messageIds = new[] { id } });
            await Task.Delay(1500);
            report.IsCompleted.Should().BeFalse("the report waits while the budget is held");
        }
        finally
        {
            held.Dispose();
        }

        (await report.WaitAsync(TimeSpan.FromSeconds(60))).EnsureSuccessStatusCode();

        var labels = await Db(db => (from ml in db.MessageLabels.IgnoreQueryFilters() join l in db.Labels.IgnoreQueryFilters() on ml.LabelId equals l.Id
                                     where ml.MessageId == id select l.SystemKey).ToListAsync());
        labels.Should().Contain(SystemLabels.Spam).And.NotContain(SystemLabels.Inbox);
        var (_, socMailbox, _) = await MailboxOf("tuan@bluemail.test");
        (await Db(db => db.Messages.IgnoreQueryFilters().CountAsync(m => m.MailboxId == socMailbox && m.Subject == "[Phishing report] Verify your account " + tag)))
            .Should().Be(1);

        await admin.PutAsJsonAsync("/api/v1/admin/spam/settings",
            new { spamThreshold = 5.0, rejectThreshold = 15.0, greylisting = false, suspiciousAttachments = "SPAM", phishingReportAddress = (string?)null });
    }

    [Fact]
    public async Task A_message_is_reported_as_phishing_once_and_a_person_sends_a_bounded_number_of_reports()
    {
        // BUG-359: every "report phishing" delivered copies of up to 50 messages (50 MB each) to the security mailbox, again for
        // the same messages and without end: one person filled the security team's mailbox until real reports bounced.
        using var admin = await Client("lan@bluemail.test");
        using var user = await Client("ngoc@bluemail.test");
        (await admin.PutAsJsonAsync("/api/v1/admin/spam/settings",
            new { spamThreshold = 5.0, rejectThreshold = 15.0, greylisting = false, suspiciousAttachments = "SPAM", phishingReportAddress = "tuan@bluemail.test" }))
            .EnsureSuccessStatusCode();
        try
        {
            var (_, socMailbox, _) = await MailboxOf("tuan@bluemail.test");
            var (tenant, _, ngoc) = await MailboxOf("ngoc@bluemail.test");
            Task<int> Reports(string tag) => Db(db => db.Messages.IgnoreQueryFilters().CountAsync(m => m.MailboxId == socMailbox && m.Subject == "[Phishing report] Lure " + tag));
            async Task Report(params Guid[] ids) =>
                (await user.PostAsJsonAsync("/api/v1/mail/actions", new { action = "reportPhishing", messageIds = ids })).EnsureSuccessStatusCode();

            var tag = Guid.NewGuid().ToString("N")[..8];
            var id = await Deliver("ngoc@bluemail.test", $"From: it@lure{tag}.test\nSubject: Lure {tag}\nMessage-ID: <{tag}@t>\n\nclick\n");
            for (var i = 0; i < 3; i++)
            {
                await Report(id);
            }

            (await Reports(tag)).Should().Be(1, "the same message reaches the security mailbox once");

            // The rest of the hour's reports spent: later ones still go to Spam, without a copy.
            var valkey = stack.Api.Services.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>();
            for (var i = 0; i < PhishingReports.MaxPerHour; i++) // other tests report as ngoc too: spend whatever is left
            {
                try
                {
                    await BlueMail.Application.Common.HourlyBudget.TakeAsync(valkey, PhishingReports.BudgetKind, tenant, ngoc, PhishingReports.MaxPerHour);
                }
                catch (BlueMail.Application.Common.AppException)
                {
                    break;
                }
            }

            var late = Guid.NewGuid().ToString("N")[..8];
            var lateId = await Deliver("ngoc@bluemail.test", $"From: it@lure{late}.test\nSubject: Lure {late}\nMessage-ID: <{late}@t>\n\nclick\n");
            await Report(lateId);
            (await Reports(late)).Should().Be(0, "past the hour's reports nothing more is copied");
            (await Db(db => (from ml in db.MessageLabels.IgnoreQueryFilters() join l in db.Labels.IgnoreQueryFilters() on ml.LabelId equals l.Id
                             where ml.MessageId == lateId select l.SystemKey).ToListAsync())).Should().Contain(SystemLabels.Spam);
        }
        finally
        {
            await admin.PutAsJsonAsync("/api/v1/admin/spam/settings",
                new { spamThreshold = 5.0, rejectThreshold = 15.0, greylisting = false, suspiciousAttachments = "SPAM", phishingReportAddress = (string?)null });
        }
    }

    [Fact]
    public async Task Quarantined_message_is_released_once_to_its_recipients()
    {
        var (tenant, mailbox, _) = await MailboxOf("mei@bluemail.test");
        var (_, locked, _) = await MailboxOf("hoa@bluemail.test"); // its licence goes while the message is held (BUG-110)
        var tag = Guid.NewGuid().ToString("N")[..8];
        var raw = Encoding.UTF8.GetBytes($"From: a@partner.test\r\nTo: mei@bluemail.test\r\nSubject: held {tag}\r\nMessage-ID: <{tag}@t>\r\n\r\nx\r\n");
        await using (var scope = stack.ApiScope())
        {
            var blobs = scope.ServiceProvider.GetRequiredService<BlobStore>();
            var sha = await BlobStore.HashAsync(new MemoryStream(raw), default);
            await blobs.PutAsync(tenant, sha, new MemoryStream(raw), default);
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            db.Quarantine.Add(new QuarantinedMessage
            {
                TenantId = tenant, BlobSha256 = sha, Size = raw.Length, Recipients = JsonSerializer.Serialize(new[] { mailbox, locked }), Subject = "held " + tag,
                FromAddress = "a@partner.test", Reason = "suspicious_attachment", Status = QuarantineStatus.Held,
                AuthResults = "{\"spf\":\"fail\",\"dmarc\":\"fail\"}",
            });
            await db.SaveChangesAsync();
        }

        using var admin = await Client("lan@bluemail.test");
        using var user = await Client("mei@bluemail.test");
        (await user.GetAsync("/api/v1/admin/quarantine")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var list = await Data(await admin.GetAsync("/api/v1/admin/quarantine?pageSize=200"));
        var item = list.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("subject").GetString() == "held " + tag);
        var itemId = item.GetProperty("id").GetGuid();

        await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.Id == locked).ExecuteUpdateAsync(m => m.SetProperty(x => x.LockedAt, DateTimeOffset.UtcNow)));
        try
        {
            var results = await Task.WhenAll(admin.PostAsync($"/api/v1/admin/quarantine/{itemId}/release", null), admin.PostAsync($"/api/v1/admin/quarantine/{itemId}/release", null));
            results.Count(r => r.IsSuccessStatusCode).Should().Be(1, "two administrators releasing at once deliver once");
            (await Db(db => db.Messages.IgnoreQueryFilters().CountAsync(m => m.MailboxId == mailbox && m.Subject == "held " + tag))).Should().Be(1);
            // It came over the MX: released, it is not internal mail (null results would make it so, BUG-208).
            (await Db(db => db.Messages.IgnoreQueryFilters().Where(m => m.MailboxId == mailbox && m.Subject == "held " + tag).Select(m => m.AuthResults).SingleAsync()))
                .Should().Contain("fail");
            (await Db(db => db.Messages.IgnoreQueryFilters().CountAsync(m => m.MailboxId == locked && m.Subject == "held " + tag))).Should().Be(0, "a locked mailbox receives nothing");
        }
        finally
        {
            await Db(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.Id == locked).ExecuteUpdateAsync(m => m.SetProperty(x => x.LockedAt, (DateTimeOffset?)null)));
        }
    }

    [Fact]
    public async Task Held_mail_that_a_mailbox_cannot_take_now_stays_held_for_that_mailbox_only()
    {
        // BUG-517: it was marked released first; the recipient who failed never got it, nobody could release it again, nothing was recorded.
        var (tenant, broken, _) = await MailboxOf("mei@bluemail.test");
        var (_, fine, _) = await MailboxOf("hoa@bluemail.test");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var raw = Encoding.UTF8.GetBytes($"From: a@partner.test\r\nTo: mei@bluemail.test\r\nSubject: held {tag}\r\nMessage-ID: <{tag}@t>\r\n\r\nx\r\n");
        var itemId = Guid.NewGuid();
        await using (var scope = stack.ApiScope())
        {
            var blobs = scope.ServiceProvider.GetRequiredService<BlobStore>();
            var sha = await BlobStore.HashAsync(new MemoryStream(raw), default);
            await blobs.PutAsync(tenant, sha, new MemoryStream(raw), default);
            var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
            db.Quarantine.Add(new QuarantinedMessage
            {
                Id = itemId, TenantId = tenant, BlobSha256 = sha, Size = raw.Length, Recipients = JsonSerializer.Serialize(new[] { broken, fine }), Subject = "held " + tag,
                FromAddress = "a@partner.test", Reason = "suspicious_attachment", Status = QuarantineStatus.Held, AuthResults = "{}",
            });
            await db.SaveChangesAsync();
        }

        using var admin = await Client("lan@bluemail.test");
        Task<int> In(Guid mailbox) => Db(db => db.Messages.IgnoreQueryFilters().CountAsync(m => m.MailboxId == mailbox && m.Subject == "held " + tag));
        await using (await stack.RefuseWritesAsync(broken))
        {
            var r = await admin.PostAsync($"/api/v1/admin/quarantine/{itemId}/release", null);
            r.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            (await r.Content.ReadAsStringAsync()).Should().Contain("quarantine_not_released");
        }

        (await In(broken), await In(fine)).Should().Be((0, 1));
        (await admin.PostAsync($"/api/v1/admin/quarantine/{itemId}/release", null)).EnsureSuccessStatusCode();
        (await In(broken), await In(fine)).Should().Be((1, 1), "released again for the one who did not get it");
        (await Db(db => db.AuditLogs.IgnoreQueryFilters().Where(a => a.Action == "quarantine.release" && a.EntityId == itemId.ToString()).OrderBy(a => a.Id)
            .Select(a => a.Result).ToListAsync())).Should().BeEquivalentTo([BlueMail.Domain.Audit.AuditResult.Failure, BlueMail.Domain.Audit.AuditResult.Success]);
    }

    [Fact]
    public async Task A_phishing_report_the_security_mailbox_did_not_get_can_be_sent_again()
    {
        // BUG-518: the message was remembered as reported before the report was delivered, so reporting it again did nothing.
        using var admin = await Client("lan@bluemail.test");
        using var user = await Client("mei@bluemail.test");
        (await admin.PutAsJsonAsync("/api/v1/admin/spam/settings",
            new { spamThreshold = 5.0, rejectThreshold = 15.0, greylisting = false, suspiciousAttachments = "SPAM", phishingReportAddress = "tuan@bluemail.test" }))
            .EnsureSuccessStatusCode();
        try
        {
            var (_, soc, _) = await MailboxOf("tuan@bluemail.test");
            var tag = Guid.NewGuid().ToString("N")[..8];
            var id = await Deliver("mei@bluemail.test", $"From: it@lure{tag}.test\nSubject: Lure {tag}\nMessage-ID: <{tag}@t>\n\nclick\n");
            Task<HttpResponseMessage> Report() => user.PostAsJsonAsync("/api/v1/mail/actions", new { action = "reportPhishing", messageIds = new[] { id } });
            await using (await stack.RefuseWritesAsync(soc))
            {
                var r = await Report();
                r.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
                (await r.Content.ReadAsStringAsync()).Should().Contain("phishing_report_not_sent");
            }

            (await Report()).EnsureSuccessStatusCode();
            (await Report()).EnsureSuccessStatusCode();
            (await Db(db => db.Messages.IgnoreQueryFilters().CountAsync(m => m.MailboxId == soc && m.Subject == "[Phishing report] Lure " + tag))).Should().Be(1);
        }
        finally
        {
            await admin.PutAsJsonAsync("/api/v1/admin/spam/settings",
                new { spamThreshold = 5.0, rejectThreshold = 15.0, greylisting = false, suspiciousAttachments = "SPAM", phishingReportAddress = (string?)null });
        }
    }

    [Fact]
    public async Task Greylisting_defers_a_new_triplet_and_lets_the_retry_through()
    {
        var (tenant, _, _) = await MailboxOf("hoa@bluemail.test");
        var ip = IPAddress.Parse("198.51.100." + Random.Shared.Next(1, 250));
        var sender = Guid.NewGuid().ToString("N")[..8] + "@sender.test";
        await using var scope = stack.ApiScope();
        var grey = scope.ServiceProvider.GetRequiredService<Greylisting>();
        (await grey.PassAsync(tenant, ip, sender, "hoa@bluemail.test", default)).Should().BeFalse("first attempt");
        (await grey.PassAsync(tenant, ip, sender, "hoa@bluemail.test", default)).Should().BeFalse("too early");
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        await db.Greylist.Where(g => g.Sender == sender).ExecuteUpdateAsync(g => g.SetProperty(x => x.FirstSeen, DateTimeOffset.UtcNow.AddMinutes(-6)));
        db.ChangeTracker.Clear();
        (await grey.PassAsync(tenant, ip, sender, "hoa@bluemail.test", default)).Should().BeTrue("retried after the delay");
        (await grey.PassAsync(tenant, IPAddress.Parse(ip.ToString()[..ip.ToString().LastIndexOf('.')] + ".7"), sender, "hoa@bluemail.test", default))
            .Should().BeTrue("same /24 network");

        // BUG-387: passed triples go after GreylistPassedDays unseen; a pass refreshes the row, so a sender who keeps writing stays.
        await db.Greylist.Where(g => g.Sender == sender).ExecuteUpdateAsync(g => g.SetProperty(x => x.PassedAt, DateTimeOffset.UtcNow.AddDays(-10)));
        db.ChangeTracker.Clear();
        (await grey.PassAsync(tenant, ip, sender, "hoa@bluemail.test", default)).Should().BeTrue();
        (await db.Greylist.AsNoTracking().Where(g => g.Sender == sender).Select(g => g.PassedAt).SingleAsync())
            .Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
    }
}
