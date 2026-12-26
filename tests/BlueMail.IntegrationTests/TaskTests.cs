using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BlueMail.IntegrationTests.Infrastructure;

namespace BlueMail.IntegrationTests;

/// <summary>To-dos (Outlook To Do): smart lists, completing, making a task from a message, ownership.</summary>
[Collection(StackCollection.Name)]
public class TaskTests(StackFixture stack)
{
    private async Task<HttpClient> Client(string email) => OidcLogin.ApiClient(stack, await OidcLogin.LoginAsync(stack, email, StackFixture.UserPassword));

    private static async Task<JsonElement> Data(HttpResponseMessage r)
    {
        var body = await r.Content.ReadAsStringAsync();
        r.IsSuccessStatusCode.Should().BeTrue(body);
        return JsonDocument.Parse(body).RootElement.GetProperty("data").Clone();
    }

    private static async Task<List<string>> Titles(HttpClient api, string view) =>
        (await Data(await api.GetAsync($"/api/v1/tasks?view={view}"))).EnumerateArray().Select(t => t.GetProperty("title").GetString()!).ToList();

    [Fact]
    public async Task A_task_list_carries_a_bounded_amount_of_text()
    {
        // BUG-376: a list answer held up to 2000 tasks with 8000-character notes and 50 steps each (about 90 MB in memory).
        Guid tenant;
        await using (var scope = stack.ApiScope())
        {
            tenant = await scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>().Users.IgnoreQueryFilters()
                .Where(u => u.PrimaryEmail == "joao@acme.test").Select(u => u.TenantId).SingleAsync();
        }

        var email = $"notes-{Guid.NewGuid():N}"[..14] + "@acme.test";
        using var api = stack.BlueIdClient(stack.BlueId.UserToken((await stack.SignInNewPersonAsync(tenant, email)).ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        (await api.GetAsync("/api/v1/me")).EnsureSuccessStatusCode();
        var max = BlueMail.Application.Features.Calendar.TaskViews.MaxListChars;
        var notes = new string('n', 8000);
        await using (var scope = stack.ApiScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            var user = await db.Users.IgnoreQueryFilters().Where(u => u.PrimaryEmail == email).Select(u => u.Id).SingleAsync();
            db.Tasks.AddRange(Enumerable.Range(0, max / notes.Length + 100).Select(i => new BlueMail.Domain.Calendar.TaskItem
            {
                Id = Guid.NewGuid(), TenantId = tenant, UserId = user, Title = "Task " + i, Notes = notes,
            }));
            await db.SaveChangesAsync();
        }

        var list = (await Data(await api.GetAsync("/api/v1/tasks?view=my"))).EnumerateArray().ToList();
        list.Should().NotBeEmpty();
        list.Sum(t => t.GetProperty("notes").GetString()?.Length ?? 0).Should().BeLessThanOrEqualTo(max);
    }

    [Fact]
    public async Task The_series_goes_on_when_the_assignee_completes_a_repeating_task()
    {
        // BUG-709
        using var joao = await Client("joao@acme.test");
        using var amara = await Client("amara@acme.test");
        var title = "Weekly report " + Guid.NewGuid().ToString("N")[..8];
        async Task<List<JsonElement>> Open(HttpClient who) => (await Data(await who.GetAsync("/api/v1/tasks?view=my"))).EnumerateArray()
            .Where(t => t.GetProperty("title").GetString() == title).ToList();
        var id = (await Data(await joao.PostAsJsonAsync("/api/v1/tasks", new { title, dueDate = "2026-12-07", recurrence = "WEEKLY" }))).GetProperty("id").GetGuid();
        await Data(await joao.PostAsJsonAsync($"/api/v1/tasks/{id}/assign", new { email = "amara@acme.test" }));
        var copy = (await Open(amara)).Single().GetProperty("id").GetGuid();
        await Data(await amara.PutAsJsonAsync($"/api/v1/tasks/{copy}", new { title, dueDate = "2026-12-07", completed = true }));
        var next = (await Open(joao)).Should().ContainSingle("the next week is the assigner's to do or to assign").Subject;
        next.GetProperty("id").GetGuid().Should().NotBe(id);
        next.GetProperty("dueDate").GetString().Should().Be("2026-12-14");
        next.GetProperty("assignedTo").ValueKind.Should().Be(JsonValueKind.Null);

        // Reopened and completed again: no second one, and no failure.
        await Data(await amara.PutAsJsonAsync($"/api/v1/tasks/{copy}", new { title, dueDate = "2026-12-07", completed = false }));
        await Data(await amara.PutAsJsonAsync($"/api/v1/tasks/{copy}", new { title, dueDate = "2026-12-07", completed = true }));
        (await Open(joao)).Should().ContainSingle();
    }

    [Fact]
    public async Task The_flag_of_the_assigners_message_follows_the_assignees_progress()
    {
        // The assigner's task was completed with the assignee's, its message stayed flagged; completing it oneself clears the flag.
        using var joao = await Client("joao@acme.test");
        using var amara = await Client("amara@acme.test");
        var subject = "Flagged " + Guid.NewGuid().ToString("N")[..8];
        await Data(await joao.PostAsJsonAsync("/api/v1/mail/drafts", new
        {
            state = new { to = new[] { new { address = "amara@acme.test" } }, subject, html = "<p>x</p>", attachments = Array.Empty<object>() },
        }));
        await using var scope = stack.ApiScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
        var m = await db.Messages.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.Subject == subject);
        await scope.ServiceProvider.GetRequiredService<BlueMail.MailStore.PgMailStore>()
            .ApplyAsync(BlueMail.MailStore.PgMailStore.SystemAccess(m.TenantId, m.MailboxId), [m.Id], new BlueMail.MailStore.MessageChange { Starred = true });
        Task<bool> Flagged() => db.Messages.IgnoreQueryFilters().Where(x => x.Id == m.Id).Select(x => x.Flagged).SingleAsync();
        var id = (await Data(await joao.PostAsJsonAsync("/api/v1/tasks", new { messageId = m.Id }))).GetProperty("id").GetGuid();
        await Data(await joao.PostAsJsonAsync($"/api/v1/tasks/{id}/assign", new { email = "amara@acme.test" }));
        var copy = (await Data(await amara.GetAsync("/api/v1/tasks?view=my"))).EnumerateArray().Single(t => t.GetProperty("title").GetString() == subject).GetProperty("id").GetGuid();
        (await Flagged()).Should().BeTrue();
        await Data(await amara.PutAsJsonAsync($"/api/v1/tasks/{copy}", new { title = subject, completed = true }));
        (await Flagged()).Should().BeFalse();
        await Data(await amara.PutAsJsonAsync($"/api/v1/tasks/{copy}", new { title = subject, completed = false }));
        (await Flagged()).Should().BeTrue("the assigner's task is open again");
    }

    [Fact]
    public async Task One_person_assigns_another_a_bounded_number_of_open_tasks()
    {
        // BUG-365: assigned tasks go straight into the assignee's list and count for its bound (2000 open): one colleague filled it, and
        // the assignee could add no task of their own.
        Guid tenant;
        await using (var scope = stack.ApiScope())
        {
            tenant = await scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>().Users.IgnoreQueryFilters()
                .Where(u => u.PrimaryEmail == "joao@acme.test").Select(u => u.TenantId).SingleAsync();
        }

        var tag = Guid.NewGuid().ToString("N")[..8];
        async Task<HttpClient> Person(string email) =>
            stack.BlueIdClient(stack.BlueId.UserToken((await stack.SignInNewPersonAsync(tenant, email)).ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
        using var boss = await Person($"boss-{tag}@acme.test");
        using var worker = await Person($"worker-{tag}@acme.test");
        async Task<HttpResponseMessage> AssignNew(int i)
        {
            var id = (await Data(await boss.PostAsJsonAsync("/api/v1/tasks", new { title = $"Job {i} {tag}" }))).GetProperty("id").GetGuid();
            return await boss.PostAsJsonAsync($"/api/v1/tasks/{id}/assign", new { email = $"worker-{tag}@acme.test" });
        }

        for (var i = 0; i < BlueMail.Application.Features.Calendar.TaskViews.MaxAssignedByOne; i++)
        {
            await Data(await AssignNew(i));
        }

        var refused = await AssignNew(-1);
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("too_many_assigned_tasks");
        await Data(await worker.PostAsJsonAsync("/api/v1/tasks", new { title = "Mine " + tag }));
    }

    [Fact]
    public async Task Smart_lists_completion_from_a_message_and_ownership()
    {
        using var joao = await Client("joao@acme.test");
        var tag = Guid.NewGuid().ToString("N")[..6];
        var plain = await Data(await joao.PostAsJsonAsync("/api/v1/tasks", new { title = "Call the bank " + tag }));
        var due = await Data(await joao.PostAsJsonAsync("/api/v1/tasks", new { title = "Send report " + tag, dueDate = "2026-12-01", important = true }));
        (await joao.PostAsJsonAsync("/api/v1/tasks", new { title = "  " })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await joao.GetAsync("/api/v1/tasks?view=nope")).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var my = await Titles(joao, "my");
        my.IndexOf("Send report " + tag).Should().BeLessThan(my.IndexOf("Call the bank " + tag), "important first");
        (await Titles(joao, "important")).Should().Contain("Send report " + tag).And.NotContain("Call the bank " + tag);
        (await Titles(joao, "planned")).Should().Contain("Send report " + tag).And.NotContain("Call the bank " + tag);

        // Completing moves it to "completed"; un-completing brings it back.
        var id = plain.GetProperty("id").GetGuid();
        var done = await Data(await joao.PutAsJsonAsync($"/api/v1/tasks/{id}", new { title = "Call the bank " + tag, completed = true }));
        done.GetProperty("completedAt").ValueKind.Should().Be(JsonValueKind.String);
        (await Titles(joao, "my")).Should().NotContain("Call the bank " + tag);
        (await Titles(joao, "completed")).Should().Contain("Call the bank " + tag);
        await Data(await joao.PutAsJsonAsync($"/api/v1/tasks/{id}", new { title = "Call the bank " + tag, completed = false }));
        (await Titles(joao, "my")).Should().Contain("Call the bank " + tag);

        // From a message: the subject becomes the title and the task links to the conversation.
        await Data(await joao.PostAsJsonAsync("/api/v1/mail/drafts", new
        {
            state = new { to = new[] { new { address = "amara@acme.test" } }, subject = "Budget " + tag, html = "<p>x</p>", attachments = Array.Empty<object>() },
        }));
        var inbox = await Data(await joao.GetAsync("/api/v1/mail/conversations?view=all&limit=100"));
        var first = inbox.GetProperty("items").EnumerateArray().First(c => c.GetProperty("subject").GetString() == "Budget " + tag);
        var fromMail = await Data(await joao.PostAsJsonAsync("/api/v1/tasks", new { messageId = first.GetProperty("latestMessageId").GetGuid() }));
        fromMail.GetProperty("title").GetString().Should().Be(first.GetProperty("subject").GetString() is { Length: > 0 } s ? s : "(?)");
        fromMail.GetProperty("threadId").GetGuid().Should().Be(first.GetProperty("threadId").GetGuid());

        // Another user can neither see, change, delete, nor make tasks from joao's mail.
        using var amara = await Client("amara@acme.test");
        (await Titles(amara, "my")).Should().NotContain("Send report " + tag);
        (await amara.PutAsJsonAsync($"/api/v1/tasks/{due.GetProperty("id").GetGuid()}", new { title = "x" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await amara.DeleteAsync($"/api/v1/tasks/{due.GetProperty("id").GetGuid()}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await amara.PostAsJsonAsync("/api/v1/tasks", new { messageId = first.GetProperty("latestMessageId").GetGuid() })).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Categorize (a colour of the calendar palette).
        var coloured = await Data(await joao.PutAsJsonAsync($"/api/v1/tasks/{id}", new { title = "Call the bank " + tag, category = "green" }));
        coloured.GetProperty("category").GetString().Should().Be("green");
        // Reminder time (kept as UTC); clearing it.
        var reminded = await Data(await joao.PutAsJsonAsync($"/api/v1/tasks/{id}", new { title = "Call the bank " + tag, category = "green", reminderAt = "2026-12-01T09:30:00+07:00" }));
        DateTimeOffset.Parse(reminded.GetProperty("reminderAt").GetString()!, System.Globalization.CultureInfo.InvariantCulture)
            .Should().Be(new DateTimeOffset(2026, 12, 1, 2, 30, 0, TimeSpan.Zero));
        (await Data(await joao.PutAsJsonAsync($"/api/v1/tasks/{id}", new { title = "Call the bank " + tag, category = "green" })))
            .GetProperty("reminderAt").ValueKind.Should().Be(JsonValueKind.Null);
        (await joao.PutAsJsonAsync($"/api/v1/tasks/{id}", new { title = "x", category = "pink" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Assign (same organisation): amara gets a copy; completing it completes joao's task.
        var dueId = due.GetProperty("id").GetGuid();
        (await joao.PostAsJsonAsync($"/api/v1/tasks/{dueId}/assign", new { email = "joao@acme.test" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await joao.PostAsJsonAsync($"/api/v1/tasks/{dueId}/assign", new { email = "nobody@acme.test" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        var assigned = await Data(await joao.PostAsJsonAsync($"/api/v1/tasks/{dueId}/assign", new { email = "amara@acme.test" }));
        assigned.GetProperty("assignedTo").GetString().Should().NotBeNullOrEmpty();
        (await joao.PostAsJsonAsync($"/api/v1/tasks/{dueId}/assign", new { email = "amara@acme.test" })).StatusCode.Should().Be(HttpStatusCode.BadRequest, "already assigned");
        var theirs = (await Data(await amara.GetAsync("/api/v1/tasks?view=my"))).EnumerateArray().Single(x => x.GetProperty("title").GetString() == "Send report " + tag);
        theirs.GetProperty("assignedBy").GetString().Should().NotBeNullOrEmpty();
        theirs.GetProperty("dueDate").GetString().Should().Be("2026-12-01");
        // Progress reaches the assigner too (Outlook status report).
        await Data(await amara.PutAsJsonAsync($"/api/v1/tasks/{theirs.GetProperty("id").GetGuid()}", new { title = "Send report " + tag, dueDate = "2026-12-01", status = "IN_PROGRESS", percentComplete = 60 }));
        var mine = (await Data(await joao.GetAsync("/api/v1/tasks?view=my"))).EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == due.GetProperty("id").GetGuid());
        (mine.GetProperty("status").GetString(), mine.GetProperty("percentComplete").GetInt32()).Should().Be(("IN_PROGRESS", 60));
        await Data(await amara.PutAsJsonAsync($"/api/v1/tasks/{theirs.GetProperty("id").GetGuid()}", new { title = "Send report " + tag, dueDate = "2026-12-01", completed = true }));
        (await Titles(joao, "completed")).Should().Contain("Send report " + tag, "the assigner's task completes with the assignee's");
        await Data(await amara.DeleteAsync($"/api/v1/tasks/{theirs.GetProperty("id").GetGuid()}"));

        await Data(await joao.DeleteAsync($"/api/v1/tasks/{due.GetProperty("id").GetGuid()}"));
        (await Titles(joao, "completed")).Should().NotContain("Send report " + tag);
    }

    [Fact]
    public async Task Completing_a_repeating_task_makes_one_next_occurrence_even_when_completed_twice_at_once()
    {
        using var joao = await Client("joao@acme.test");
        var title = "Báo cáo tuần " + Guid.NewGuid().ToString("N")[..6];
        (await joao.PostAsJsonAsync("/api/v1/tasks", new { title, recurrence = "WEEKLY" })).StatusCode.Should().Be(HttpStatusCode.BadRequest, "repeat needs a due date");
        (await joao.PostAsJsonAsync("/api/v1/tasks", new { title, dueDate = "2026-12-04", recurrence = "HOURLY" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var task = await Data(await joao.PostAsJsonAsync("/api/v1/tasks", new
        {
            title, dueDate = "2026-12-04", recurrence = "WEEKDAYS", important = true, reminderAt = "2026-12-04T02:00:00Z",
        }));
        var id = task.GetProperty("id").GetGuid();
        task.GetProperty("recurrence").GetString().Should().Be("WEEKDAYS");

        // Two windows complete it at the same moment.
        var body = new { title, dueDate = "2026-12-04", recurrence = "WEEKDAYS", important = true, completed = true, reminderAt = "2026-12-04T02:00:00Z" };
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => joao.PutAsJsonAsync($"/api/v1/tasks/{id}", body)));
        results.Should().OnlyContain(r => r.IsSuccessStatusCode);

        var open = (await Data(await joao.GetAsync("/api/v1/tasks?view=my"))).EnumerateArray().Where(t => t.GetProperty("title").GetString() == title).ToList();
        open.Should().ContainSingle("one next occurrence");
        open[0].GetProperty("dueDate").GetString().Should().Be("2026-12-07", "Friday's next weekday is Monday");
        open[0].GetProperty("reminderAt").GetDateTimeOffset().Should().Be(DateTimeOffset.Parse("2026-12-07T02:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        open[0].GetProperty("important").GetBoolean().Should().BeTrue();
        open[0].GetProperty("recurrence").GetString().Should().Be("WEEKDAYS");

        // Reopening and completing the first one again does not make another.
        await Data(await joao.PutAsJsonAsync($"/api/v1/tasks/{id}", body with { completed = false }));
        await Data(await joao.PutAsJsonAsync($"/api/v1/tasks/{id}", body));
        (await Data(await joao.GetAsync("/api/v1/tasks?view=my"))).EnumerateArray().Count(t => t.GetProperty("title").GetString() == title).Should().Be(1);
    }

    [Fact]
    public async Task Steps_are_kept_cleaned_and_start_unticked_on_the_next_occurrence()
    {
        using var joao = await Client("joao@acme.test");
        var title = "Chuẩn bị họp " + Guid.NewGuid().ToString("N")[..6];
        var task = await Data(await joao.PostAsJsonAsync("/api/v1/tasks", new
        {
            title, dueDate = "2026-12-07", recurrence = "WEEKLY",
            steps = new object[] { new { id = "", title = "  Đặt phòng  ", done = true }, new { id = "", title = "   ", done = false }, new { id = "", title = "Gửi tài liệu", done = false } },
        }));
        var id = task.GetProperty("id").GetGuid();
        var steps = task.GetProperty("steps").EnumerateArray().ToList();
        steps.Select(x => x.GetProperty("title").GetString()).Should().Equal("Đặt phòng", "Gửi tài liệu");
        steps[0].GetProperty("done").GetBoolean().Should().BeTrue();
        steps.Should().OnlyContain(x => x.GetProperty("id").GetString()!.Length > 0);

        // Saving without steps leaves them; too many is refused.
        var kept = await Data(await joao.PutAsJsonAsync($"/api/v1/tasks/{id}", new { title, dueDate = "2026-12-07", recurrence = "WEEKLY", important = true }));
        kept.GetProperty("steps").GetArrayLength().Should().Be(2);
        (await joao.PutAsJsonAsync($"/api/v1/tasks/{id}", new { title, dueDate = "2026-12-07", steps = Enumerable.Range(0, 51).Select(i => new { id = "", title = "s" + i, done = false }) }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Completing the weekly task: the next one has the same steps, none ticked.
        await Data(await joao.PutAsJsonAsync($"/api/v1/tasks/{id}", new { title, dueDate = "2026-12-07", recurrence = "WEEKLY", completed = true }));
        var next = (await Data(await joao.GetAsync("/api/v1/tasks?view=my"))).EnumerateArray().Single(t => t.GetProperty("title").GetString() == title);
        next.GetProperty("steps").EnumerateArray().Select(x => (x.GetProperty("title").GetString(), x.GetProperty("done").GetBoolean()))
            .Should().Equal(("Đặt phòng", false), ("Gửi tài liệu", false));
    }

    [Fact]
    public async Task A_custom_rule_repeats_every_two_weeks_on_chosen_days_and_stops_at_its_end_date()
    {
        using var joao = await Client("joao@acme.test");
        var title = "Trực ca " + Guid.NewGuid().ToString("N")[..6];
        (await joao.PostAsJsonAsync("/api/v1/tasks", new { title, dueDate = "2026-12-04", recurrence = "DAILY;BYDAY=MO" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // Friday 4 Dec, every 2 weeks on Monday and Friday, until 18 Dec (written in another order: stored one way).
        const string rule = "WEEKLY;UNTIL=2026-12-18;BYDAY=FR,MO;INTERVAL=2";
        var task = await Data(await joao.PostAsJsonAsync("/api/v1/tasks", new { title, dueDate = "2026-12-04", recurrence = rule }));
        task.GetProperty("recurrence").GetString().Should().Be("WEEKLY;INTERVAL=2;BYDAY=MO,FR;UNTIL=2026-12-18");
        var stored = task.GetProperty("recurrence").GetString();

        async Task<JsonElement?> CompleteAsync(Guid id, string due)
        {
            await Data(await joao.PutAsJsonAsync($"/api/v1/tasks/{id}", new { title, dueDate = due, recurrence = stored, completed = true }));
            var open = (await Data(await joao.GetAsync("/api/v1/tasks?view=my"))).EnumerateArray().Where(t => t.GetProperty("title").GetString() == title).ToList();
            return open.Count == 0 ? null : open.Single();
        }

        var second = await CompleteAsync(task.GetProperty("id").GetGuid(), "2026-12-04");
        second!.Value.GetProperty("dueDate").GetString().Should().Be("2026-12-14", "the Monday two weeks on");
        var third = await CompleteAsync(second.Value.GetProperty("id").GetGuid(), "2026-12-14");
        third!.Value.GetProperty("dueDate").GetString().Should().Be("2026-12-18");
        (await CompleteAsync(third.Value.GetProperty("id").GetGuid(), "2026-12-18")).Should().BeNull("the series ended on 18 Dec");

        // "End after 2 occurrences": the next task carries one left, and completing that one ends the series.
        title = "Đếm lần " + Guid.NewGuid().ToString("N")[..6];
        var counted = await Data(await joao.PostAsJsonAsync("/api/v1/tasks", new { title, dueDate = "2026-12-04", recurrence = "DAILY;COUNT=2" }));
        stored = counted.GetProperty("recurrence").GetString();
        var last = await CompleteAsync(counted.GetProperty("id").GetGuid(), "2026-12-04");
        last!.Value.GetProperty("dueDate").GetString().Should().Be("2026-12-05");
        last.Value.GetProperty("recurrence").GetString().Should().Be("DAILY;COUNT=1");
        stored = "DAILY;COUNT=1";
        (await CompleteAsync(last.Value.GetProperty("id").GetGuid(), "2026-12-05")).Should().BeNull("two occurrences done");

        // "Regenerate new task 3 days after each task is completed": counted from today (the user's day), not the old due date.
        title = "Tưới cây " + Guid.NewGuid().ToString("N")[..6];
        var regen = await Data(await joao.PostAsJsonAsync("/api/v1/tasks", new { title, dueDate = "2026-01-02", recurrence = "DAILY;INTERVAL=3;FROM=COMPLETION" }));
        stored = regen.GetProperty("recurrence").GetString();
        var regenerated = await CompleteAsync(regen.GetProperty("id").GetGuid(), "2026-01-02");
        var nextDue = DateOnly.Parse(regenerated!.Value.GetProperty("dueDate").GetString()!, System.Globalization.CultureInfo.InvariantCulture);
        var utcToday = DateOnly.FromDateTime(DateTime.UtcNow);
        nextDue.DayNumber.Should().BeInRange(utcToday.DayNumber + 2, utcToday.DayNumber + 4, "three days after today in the user's zone");

        // "The last Friday of every month".
        title = "Họp cuối tháng " + Guid.NewGuid().ToString("N")[..6];
        var monthly = await Data(await joao.PostAsJsonAsync("/api/v1/tasks", new { title, dueDate = "2026-12-25", recurrence = "MONTHLY;BYDAY=-1FR" }));
        stored = monthly.GetProperty("recurrence").GetString();
        stored.Should().Be("MONTHLY;BYDAY=-1FR");
        (await CompleteAsync(monthly.GetProperty("id").GetGuid(), "2026-12-25"))!.Value.GetProperty("dueDate").GetString().Should().Be("2027-01-29");
    }

    [Fact]
    public async Task Start_date_status_and_percent_complete_follow_outlook()
    {
        using var joao = await Client("joao@acme.test");
        var title = "Báo cáo quý " + Guid.NewGuid().ToString("N")[..6];
        (await joao.PostAsJsonAsync("/api/v1/tasks", new { title, dueDate = "2026-12-04", startDate = "2026-12-10" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await joao.PostAsJsonAsync("/api/v1/tasks", new { title, status = "SLEEPING" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await joao.PostAsJsonAsync("/api/v1/tasks", new { title, percentComplete = 101 })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var task = await Data(await joao.PostAsJsonAsync("/api/v1/tasks", new { title, dueDate = "2026-12-11", startDate = "2026-12-07", status = "IN_PROGRESS", percentComplete = 40 }));
        var id = task.GetProperty("id").GetGuid();
        (task.GetProperty("startDate").GetString(), task.GetProperty("status").GetString(), task.GetProperty("percentComplete").GetInt32())
            .Should().Be(("2026-12-07", "IN_PROGRESS", 40));

        // 100 % completes it; reopening starts again from 0 %, not started.
        var done = await Data(await joao.PutAsJsonAsync($"/api/v1/tasks/{id}", new { title, dueDate = "2026-12-11", startDate = "2026-12-07", status = "IN_PROGRESS", percentComplete = 100 }));
        done.GetProperty("completedAt").ValueKind.Should().NotBe(JsonValueKind.Null);
        done.GetProperty("status").GetString().Should().Be("COMPLETED");
        var reopened = await Data(await joao.PutAsJsonAsync($"/api/v1/tasks/{id}", new { title, dueDate = "2026-12-11", completed = false, percentComplete = 100 }));
        reopened.GetProperty("completedAt").ValueKind.Should().NotBe(JsonValueKind.Null, "100 % is complete");
        var open = await Data(await joao.PutAsJsonAsync($"/api/v1/tasks/{id}", new { title, dueDate = "2026-12-11", completed = false, percentComplete = 0, status = "WAITING" }));
        (open.GetProperty("completedAt").ValueKind, open.GetProperty("status").GetString(), open.GetProperty("percentComplete").GetInt32())
            .Should().Be((JsonValueKind.Null, "WAITING", 0));

        // A repeating task's next occurrence moves its start date with the due date and starts not started.
        var weekly = await Data(await joao.PostAsJsonAsync("/api/v1/tasks", new { title = title + " (tuần)", dueDate = "2026-12-11", startDate = "2026-12-09", recurrence = "WEEKLY", status = "IN_PROGRESS", percentComplete = 50 }));
        await Data(await joao.PutAsJsonAsync($"/api/v1/tasks/{weekly.GetProperty("id").GetGuid()}", new { title = title + " (tuần)", dueDate = "2026-12-11", startDate = "2026-12-09", recurrence = "WEEKLY", completed = true }));
        var next = (await Data(await joao.GetAsync("/api/v1/tasks?view=my"))).EnumerateArray().Single(t => t.GetProperty("title").GetString() == title + " (tuần)");
        (next.GetProperty("startDate").GetString(), next.GetProperty("status").ValueKind, next.GetProperty("percentComplete").GetInt32())
            .Should().Be(("2026-12-16", JsonValueKind.Null, 0));
    }

    [Fact]
    public async Task Changing_one_field_of_a_task_leaves_what_was_changed_elsewhere()
    {
        // BUG-546: a tick on a list opened long ago sent the whole task back and undid the notes and the date changed on another device.
        using var joao = await Client("joao@acme.test");
        var title = "Shared state " + Guid.NewGuid().ToString("N")[..6];
        var id = (await Data(await joao.PostAsJsonAsync("/api/v1/tasks", new { title, notes = "old", important = false, completed = false }))).GetProperty("id").GetGuid();
        var url = $"/api/v1/tasks/{id}";
        try
        {
            for (var round = 0; round < 5; round++)
            {
                object[] changes = [new { notes = "new " + round }, new { dueDate = $"2027-03-0{round + 1}" }, new { important = round % 2 == 0 }, new { category = round % 2 == 0 ? "green" : "red" }];
                await Task.WhenAll(changes.Select(c => Task.Run(async () => await Data(await joao.PatchAsJsonAsync(url, c)))));
                var now = (await Data(await joao.GetAsync("/api/v1/tasks?view=my"))).EnumerateArray().Single(t => t.GetProperty("id").GetGuid() == id);
                (now.GetProperty("title").GetString(), now.GetProperty("notes").GetString(), now.GetProperty("dueDate").GetString(), now.GetProperty("important").GetBoolean(), now.GetProperty("category").GetString())
                    .Should().Be((title, "new " + round, $"2027-03-0{round + 1}", round % 2 == 0, round % 2 == 0 ? "green" : "red"));
            }

            (await Data(await joao.PatchAsJsonAsync(url, new { completed = true }))).GetProperty("percentComplete").GetInt32().Should().Be(100);
            var open = await Data(await joao.PatchAsJsonAsync(url, new { completed = false }));
            (open.GetProperty("completedAt").ValueKind, open.GetProperty("percentComplete").GetInt32(), open.GetProperty("notes").GetString()).Should().Be((JsonValueKind.Null, 0, "new 4"));
            (await Data(await joao.PatchAsJsonAsync(url, new { notes = (string?)null }))).GetProperty("notes").ValueKind.Should().Be(JsonValueKind.Null);

            (await joao.PatchAsJsonAsync(url, new { important = "yes" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await joao.PatchAsJsonAsync(url, new { percentComplete = 400 })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
            using var other = await Client("amara@acme.test");
            (await other.PatchAsJsonAsync(url, new { notes = "mine" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        }
        finally
        {
            await joao.DeleteAsync(url);
        }
    }

    [Fact]
    public async Task A_task_assigned_twice_at_once_reaches_one_person_once()
    {
        // BUG-548: "not assigned yet" was looked at before the lock: a double click gave the colleague two copies, or two colleagues one each.
        using var joao = await Client("joao@acme.test");
        for (var round = 0; round < 4; round++)
        {
            var title = "Assign once " + Guid.NewGuid().ToString("N")[..6];
            var id = (await Data(await joao.PostAsJsonAsync("/api/v1/tasks", new { title, important = false, completed = false }))).GetProperty("id").GetGuid();
            var answers = await Task.WhenAll(new[] { "amara@acme.test", "sofia@acme.test", "amara@acme.test", "sofia@acme.test" }
                .Select(email => Task.Run(() => joao.PostAsJsonAsync($"/api/v1/tasks/{id}/assign", new { email }))));
            answers.Count(r => r.StatusCode == HttpStatusCode.OK).Should().Be(1);
            answers.Count(r => r.StatusCode == HttpStatusCode.BadRequest).Should().Be(3);
            await using var scope = stack.ApiScope();
            var db = scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>();
            var copies = await db.Tasks.IgnoreQueryFilters().Where(x => x.OriginTaskId == id).Select(x => x.UserId).ToListAsync();
            copies.Should().ContainSingle().Which.Should().Be((await db.Tasks.IgnoreQueryFilters().SingleAsync(x => x.Id == id)).AssignedToId!.Value);
            await db.Tasks.IgnoreQueryFilters().Where(x => x.OriginTaskId == id || x.Id == id).ExecuteDeleteAsync();
        }
    }

    [Fact]
    public async Task Every_two_weeks_counts_weeks_from_the_day_the_persons_week_starts_on()
    {
        Guid tenant;
        await using (var scope = stack.ApiScope())
        {
            tenant = await scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>().Users.IgnoreQueryFilters()
                .Where(u => u.PrimaryEmail == "joao@acme.test").Select(u => u.TenantId).SingleAsync();
        }

        async Task<string?[]> Dues(int? weekStart)
        {
            var email = $"week-{Guid.NewGuid().ToString("N")[..8]}@acme.test";
            using var api = stack.BlueIdClient(stack.BlueId.UserToken((await stack.SignInNewPersonAsync(tenant, email)).ToString(), tenant.ToString(), email, licenses: ["mail.standard"]));
            (await api.PutAsJsonAsync("/api/v1/me/profile", new { locale = "en", timeZone = "UTC", weekStart })).EnsureSuccessStatusCode();
            const string recurrence = "WEEKLY;INTERVAL=2;BYDAY=MO,SU";
            var task = await Data(await api.PostAsJsonAsync("/api/v1/tasks", new { title = "Shift", dueDate = "2026-12-06", recurrence })); // a Sunday
            var dues = new string?[2];
            for (var i = 0; i < dues.Length; i++)
            {
                await Data(await api.PutAsJsonAsync($"/api/v1/tasks/{task.GetProperty("id").GetGuid()}",
                    new { title = "Shift", dueDate = task.GetProperty("dueDate").GetString(), recurrence, completed = true }));
                task = (await Data(await api.GetAsync("/api/v1/tasks?view=my"))).EnumerateArray().Single();
                dues[i] = task.GetProperty("dueDate").GetString();
            }

            return dues;
        }

        (await Dues(0)).Should().Equal(["2026-12-07", "2026-12-20"], "the Monday after is in the same week, the next Sunday begins the week after next");
        (await Dues(1)).Should().Equal("2026-12-14", "2026-12-20");
        (await Dues(null)).Should().Equal("2026-12-14", "2026-12-20");
    }
}
