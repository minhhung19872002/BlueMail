using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BlueMail.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BlueMail.IntegrationTests;

/// <summary>Meeting rooms (Outlook Room Finder / Exchange resource booking): admin, booking by invitation, never twice.</summary>
[Collection(StackCollection.Name)]
public class RoomTests(StackFixture stack)
{
    private async Task<HttpClient> Client(string email) => OidcLogin.ApiClient(stack, await OidcLogin.LoginAsync(stack, email, StackFixture.UserPassword));

    private static async Task<JsonElement> Data(HttpResponseMessage r)
    {
        var body = await r.Content.ReadAsStringAsync();
        r.IsSuccessStatusCode.Should().BeTrue(body);
        return JsonDocument.Parse(body).RootElement.GetProperty("data").Clone();
    }

    private static object Meeting(string summary, DateTimeOffset start, int minutes, params string[] guests) => new
    {
        summary, location = (string?)null, description = (string?)null, start, end = start.AddMinutes(minutes), allDay = false, timeZone = "Asia/Ho_Chi_Minh",
        recurrenceRule = (string?)null, attendees = guests.Select(g => new { name = (string?)null, address = g }).ToArray(), reminderMinutes = (int?)null,
    };

    private static string RoomAnswer(JsonElement e, string room) =>
        e.GetProperty("attendees").EnumerateArray().Single(a => a.GetProperty("address").GetString() == room).GetProperty("response").GetString()!;

    /// <summary>
    /// BUG-586: a series held its room for the year after it was saved and nothing went on from there, so a weekly meeting lost the room
    /// to anyone while its guests still read "accepted".
    /// </summary>
    [Fact]
    public async Task A_long_series_keeps_its_room_as_time_goes_by()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var room = $"dai-{tag}@bluemail.test";
        using var tuan = await Client("tuan@bluemail.test");
        using var hoa = await Client("hoa@bluemail.test");
        var tenant = (await Data(await tuan.GetAsync("/api/v1/me"))).GetProperty("tenantId").GetGuid();
        await stack.AddResourceAccountAsync(tenant, "ROOM", room, "Phòng dài " + tag, 8, null);
        var start = new DateTimeOffset(DateTimeOffset.UtcNow.UtcDateTime.Date.AddDays(2).AddHours(3), TimeSpan.Zero);
        var series = await Data(await tuan.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = "Giao ban " + tag, location = (string?)null, description = (string?)null, start, end = start.AddHours(1), allDay = false, timeZone = "Asia/Ho_Chi_Minh",
            recurrenceRule = "FREQ=WEEKLY", attendees = new[] { new { name = (string?)null, address = room } }, reminderMinutes = (int?)null,
        }));
        RoomAnswer(series, room).Should().Be("ACCEPTED");
        var id = series.GetProperty("id").GetGuid();

        async Task<T> Db<T>(Func<BlueMail.Infrastructure.Persistence.BlueMailDbContext, Task<T>> act)
        {
            await using var scope = stack.ApiScope();
            return await act(scope.ServiceProvider.GetRequiredService<BlueMail.Infrastructure.Persistence.BlueMailDbContext>());
        }

        Task<List<DateTimeOffset>> Held() => Db(db => db.RoomBookings.IgnoreQueryFilters().Where(b => b.EventId == id).OrderBy(b => b.StartAt).Select(b => b.StartAt).ToListAsync());
        var all = await Held();
        all.Count.Should().BeInRange(51, 53);

        // As if saved ten months ago; meanwhile someone booked the room for one of the later weeks.
        await Db(db => db.RoomBookings.IgnoreQueryFilters().Where(b => b.EventId == id && b.StartAt > start.AddDays(60)).ExecuteDeleteAsync());
        var taken = all[20];
        RoomAnswer(await Data(await hoa.PostAsJsonAsync("/api/v1/calendar/events", Meeting("Chen " + tag, taken, 60, room))), room).Should().Be("ACCEPTED");
        for (var i = 0; i < 2; i++)
        {
            await using var scope = stack.ApiScope();
            await scope.ServiceProvider.GetRequiredService<BlueMail.Application.Jobs.PeriodicJobs>().ExtendRoomBookingsAsync(default);
            (await Held()).Should().Equal(all.Where(t => t != taken), "every week again, but the one someone else has");
        }

        (await tuan.DeleteAsync($"/api/v1/calendar/events/{id}")).EnsureSuccessStatusCode();
        await using (var scope = stack.ApiScope())
        {
            await scope.ServiceProvider.GetRequiredService<BlueMail.Application.Jobs.PeriodicJobs>().ExtendRoomBookingsAsync(default);
        }

        (await Held()).Should().BeEmpty("a deleted meeting holds no room");
    }

    [Fact]
    public async Task A_room_accepts_when_free_declines_when_taken_and_is_never_booked_twice_at_once()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var room = $"phong-{tag}@bluemail.test";
        using var admin = await Client("lan@bluemail.test");
        using var tuan = await Client("tuan@bluemail.test");
        using var hoa = await Client("hoa@bluemail.test");

        // Rooms are BlueID resource accounts (contract 1.19 section 13); BlueMail offers no way to make one.
        (await admin.PostAsJsonAsync("/api/v1/admin/rooms", new { name = "x", email = $"x-{tag}@bluemail.test", capacity = 4, location = (string?)null, disabled = false }))
            .StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
        var tenant = (await Data(await admin.GetAsync("/api/v1/me"))).GetProperty("tenantId").GetGuid();
        var roomId = await stack.AddResourceAccountAsync(tenant, "ROOM", room, "Phòng họp " + tag, 8, "Tầng 3");
        (await Data(await tuan.GetAsync("/api/v1/calendar/rooms"))).EnumerateArray().Should().Contain(r => r.GetProperty("email").GetString() == room);

        var start = new DateTimeOffset(2027, 3, 1 + (int)(Guid.NewGuid().ToByteArray()[0] % 20), 2, 0, 0, TimeSpan.Zero);
        var first = await Data(await tuan.PostAsJsonAsync("/api/v1/calendar/events", Meeting("Họp A " + tag, start, 60, room, "hoa@bluemail.test")));
        RoomAnswer(first, room).Should().Be("ACCEPTED");

        // Overlapping: declined. Back to back: accepted.
        var clash = await Data(await hoa.PostAsJsonAsync("/api/v1/calendar/events", Meeting("Họp B " + tag, start.AddMinutes(30), 60, room)));
        RoomAnswer(clash, room).Should().Be("DECLINED");
        var after = await Data(await hoa.PostAsJsonAsync("/api/v1/calendar/events", Meeting("Họp C " + tag, start.AddMinutes(60), 30, room)));
        RoomAnswer(after, room).Should().Be("ACCEPTED");

        // Free/busy shows the room's booked times.
        var fb = (await Data(await hoa.GetAsync($"/api/v1/calendar/freebusy?address={Uri.EscapeDataString(room)}&from={Uri.EscapeDataString(start.AddHours(-1).ToString("O"))}&to={Uri.EscapeDataString(start.AddHours(3).ToString("O"))}")))
            .EnumerateArray().Single();
        fb.GetProperty("known").GetBoolean().Should().BeTrue();
        fb.GetProperty("busy").EnumerateArray().Select(b => (b.GetProperty("start").GetDateTimeOffset(), b.GetProperty("end").GetDateTimeOffset()))
            .Should().Equal((start, start.AddMinutes(90)));

        // Deleting the first meeting frees the room; the declined one can then have it on saving again.
        (await tuan.DeleteAsync($"/api/v1/calendar/events/{first.GetProperty("id").GetGuid()}")).EnsureSuccessStatusCode();
        var retry = await Data(await hoa.PutAsJsonAsync($"/api/v1/calendar/events/{clash.GetProperty("id").GetGuid()}", Meeting("Họp B " + tag, start.AddMinutes(30), 30, room)));
        RoomAnswer(retry, room).Should().Be("ACCEPTED");

        // Ten people book the same free slot at the same moment: exactly one gets the room.
        var slot = start.AddDays(1);
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(async i =>
        {
            using var who = await Client(i % 2 == 0 ? "tuan@bluemail.test" : "hoa@bluemail.test");
            return RoomAnswer(await Data(await who.PostAsJsonAsync("/api/v1/calendar/events", Meeting($"Đua {i} {tag}", slot, 45, room))), room);
        }));
        results.Count(r => r == "ACCEPTED").Should().Be(1);
        results.Count(r => r == "DECLINED").Should().Be(9);

        // The room's resource account is deleted at BlueID: the room is no longer offered.
        stack.BlueId.RemoveUser(tenant.ToString(), roomId.ToString());
        await stack.SyncBlueIdTenantAsync(tenant);
        (await Data(await tuan.GetAsync("/api/v1/calendar/rooms"))).EnumerateArray().Should().NotContain(r => r.GetProperty("email").GetString() == room);
    }

    [Fact]
    public async Task A_series_books_its_occurrences_and_one_cancelled_occurrence_frees_that_time()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var room = $"phong-chuoi-{tag}@bluemail.test";
        using var admin = await Client("lan@bluemail.test");
        using var tuan = await Client("tuan@bluemail.test");
        using var hoa = await Client("hoa@bluemail.test");
        await stack.AddResourceAccountAsync((await Data(await admin.GetAsync("/api/v1/me"))).GetProperty("tenantId").GetGuid(), "ROOM", room, "Phòng " + tag, 6);

        var monday = DateTimeOffset.UtcNow.Date.AddDays(7 + (8 - (int)DateTimeOffset.UtcNow.DayOfWeek) % 7);
        var start = new DateTimeOffset(monday.AddHours(3), TimeSpan.Zero);
        var series = await Data(await tuan.PostAsJsonAsync("/api/v1/calendar/events", new
        {
            summary = "Giao ban " + tag, location = (string?)null, description = (string?)null, start, end = start.AddHours(1), allDay = false, timeZone = "UTC",
            recurrenceRule = "FREQ=WEEKLY;COUNT=4", attendees = new[] { new { name = (string?)null, address = room } }, reminderMinutes = (int?)null,
        }));
        RoomAnswer(series, room).Should().Be("ACCEPTED");

        // The third week is taken: someone else cannot have it.
        RoomAnswer(await Data(await hoa.PostAsJsonAsync("/api/v1/calendar/events", Meeting("Chen " + tag, start.AddDays(14), 30, room))), room).Should().Be("DECLINED");

        // Cancelling that one occurrence frees it.
        var id = series.GetProperty("id").GetGuid();
        (await tuan.DeleteAsync($"/api/v1/calendar/events/{id}?occurrence={Uri.EscapeDataString(start.AddDays(14).ToString("O"))}")).EnsureSuccessStatusCode();
        RoomAnswer(await Data(await hoa.PostAsJsonAsync("/api/v1/calendar/events", Meeting("Chen lại " + tag, start.AddDays(14), 30, room))), room).Should().Be("ACCEPTED");
    }

    [Fact]
    public async Task Accepting_a_proposed_time_moves_the_room_too()
    {
        // BUG-549: the meeting moved, but the room stayed booked at the old time and was free for others at the new one.
        var tag = Guid.NewGuid().ToString("N")[..8];
        var room = $"doi-gio-{tag}@bluemail.test";
        using var tuan = await Client("tuan@bluemail.test");
        using var hoa = await Client("hoa@bluemail.test");
        await stack.AddResourceAccountAsync((await Data(await tuan.GetAsync("/api/v1/me"))).GetProperty("tenantId").GetGuid(), "ROOM", room, "Phòng " + tag, 6);
        async Task<Guid> Latest(HttpClient api, string subject) => (await Data(await api.GetAsync("/api/v1/mail/conversations?view=all&limit=100"))).GetProperty("items").EnumerateArray()
            .First(c => c.GetProperty("subject").GetString()!.Contains(subject, StringComparison.Ordinal)).GetProperty("latestMessageId").GetGuid();

        var start = new DateTimeOffset(DateTimeOffset.UtcNow.Date.AddDays(150 + Random.Shared.Next(0, 100)).AddHours(2), TimeSpan.Zero);
        var title = "Dời giờ " + tag;
        var id = (await Data(await tuan.PostAsJsonAsync("/api/v1/calendar/events", Meeting(title, start, 60, room, "hoa@bluemail.test")))).GetProperty("id").GetGuid();
        await Data(await hoa.PostAsJsonAsync($"/api/v1/mail/messages/{await Latest(hoa, title)}/invite/respond",
            new { response = "TENTATIVE", proposedStart = start.AddHours(5), proposedEnd = start.AddHours(6) }));
        await Data(await tuan.PostAsync($"/api/v1/mail/messages/{await Latest(tuan, title)}/invite/accept-proposal", null));

        var moved = (await Data(await tuan.GetAsync($"/api/v1/calendar/events?from={Uri.EscapeDataString(start.AddDays(-1).ToString("O"))}&to={Uri.EscapeDataString(start.AddDays(1).ToString("O"))}")))
            .EnumerateArray().Single(e => e.GetProperty("id").GetGuid() == id);
        moved.GetProperty("start").GetDateTimeOffset().Should().Be(start.AddHours(5));
        RoomAnswer(moved, room).Should().Be("ACCEPTED");
        RoomAnswer(await Data(await hoa.PostAsJsonAsync("/api/v1/calendar/events", Meeting("Giờ mới " + tag, start.AddHours(5), 30, room))), room).Should().Be("DECLINED");
        RoomAnswer(await Data(await hoa.PostAsJsonAsync("/api/v1/calendar/events", Meeting("Giờ cũ " + tag, start, 30, room))), room).Should().Be("ACCEPTED");
    }

    [Fact]
    public async Task Parallel_bookings_of_one_room_slot_never_fail_and_exactly_one_wins()
    {
        // BUG-102: the room's EXCLUDE constraint checks after inserting into the index, so two bookings of the same slot at the same
        // moment can wait on each other; Postgres then answers 40P01 (deadlock) instead of 23P01, and that request was a 500.
        var tag = Guid.NewGuid().ToString("N")[..8];
        var room = $"dua-{tag}@bluemail.test";
        using var tuan = await Client("tuan@bluemail.test");
        using var hoa = await Client("hoa@bluemail.test");
        var tenant = (await Data(await tuan.GetAsync("/api/v1/me"))).GetProperty("tenantId").GetGuid();
        await stack.AddResourceAccountAsync(tenant, "ROOM", room, "Phòng đua " + tag, 4, null);

        var start = DateTimeOffset.UtcNow.Date.AddDays(200 + Random.Shared.Next(0, 300)).AddHours(2);
        for (var round = 0; round < 15; round++)
        {
            var slot = new DateTimeOffset(start.AddHours(round), TimeSpan.Zero);
            using var gate = new SemaphoreSlim(0);
            var tasks = Enumerable.Range(0, 10).Select(i => Task.Run(async () =>
            {
                await gate.WaitAsync();
                var r = await (i % 2 == 0 ? tuan : hoa).PostAsJsonAsync("/api/v1/calendar/events", Meeting($"Đua {round}.{i} {tag}", slot, 30, room));
                return (r.StatusCode, Body: await r.Content.ReadAsStringAsync());
            })).ToList();
            gate.Release(tasks.Count);
            var results = await Task.WhenAll(tasks);

            results.Where(x => x.StatusCode != HttpStatusCode.OK && x.StatusCode != HttpStatusCode.Created).Select(x => $"{(int)x.StatusCode} {x.Body}")
                .Should().BeEmpty($"round {round}: every booking request is answered");
            results.Select(x => RoomAnswer(JsonDocument.Parse(x.Body).RootElement.GetProperty("data"), room)).Count(a => a == "ACCEPTED")
                .Should().Be(1, $"round {round}: the slot goes to exactly one meeting");
        }
    }
}
