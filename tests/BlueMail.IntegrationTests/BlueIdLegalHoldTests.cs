using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BlueMail.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace BlueMail.IntegrationTests;

/// <summary>docs/13 B5: while a BlueMail legal hold covers a person, BlueID is told to keep their record (contract 10).</summary>
[Collection(StackCollection.Name)]
public sealed class BlueIdLegalHoldTests(StackFixture stack)
{
    [Fact]
    public async Task A_hold_on_a_person_is_reported_to_blueid_and_released()
    {
        var tid = Guid.NewGuid().ToString();
        var lan = new FakeBlueId.Person("user-" + Guid.NewGuid().ToString("N")[..10], tid, $"hold-{Guid.NewGuid():N}"[..14] + "@acme-bid.test", [], ["mail.standard"]);
        using (var self = stack.BlueIdClient(stack.BlueId.UserToken(lan.Sub, tid, lan.Email)))
        {
            (await self.GetAsync("/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using var admin = stack.BlueIdClient(stack.BlueId.UserToken(Guid.NewGuid().ToString(), tid, "boss@acme-bid.test", roles: ["Mail.Admin"]));
        var userId = BlueMail.Infrastructure.Configuration.BlueIdKeys.Of(lan.Sub);
        var created = await admin.PostAsJsonAsync("/api/v1/admin/compliance/holds", new { name = "Case 7", scope = "USER", userId, reason = "audit" });
        var body = await created.Content.ReadAsStringAsync();
        created.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var holdId = JsonDocument.Parse(body).RootElement.GetProperty("data").GetGuid();

        // The sub goes to BlueID as BlueID wrote it (not a UUID here), with a date about a year ahead.
        stack.BlueId.LegalHolds.Should().ContainKey(lan.Sub);
        stack.BlueId.LegalHolds[lan.Sub].Should().BeCloseTo(DateTimeOffset.UtcNow.AddDays(365), TimeSpan.FromMinutes(5));

        (await admin.PostAsync($"/api/v1/admin/compliance/holds/{holdId}/release", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        stack.BlueId.LegalHolds[lan.Sub].Should().BeNull("the hold is gone, so is BlueID's reason to keep the record");
    }

    [Fact]
    public async Task A_hold_placed_while_blueid_is_away_is_kept_and_reported_on_the_next_run()
    {
        var tid = Guid.NewGuid().ToString();
        var lan = new FakeBlueId.Person("user-" + Guid.NewGuid().ToString("N")[..10], tid, $"away-{Guid.NewGuid():N}"[..14] + "@acme-bid.test", [], ["mail.standard"]);
        using (var self = stack.BlueIdClient(stack.BlueId.UserToken(lan.Sub, tid, lan.Email)))
        {
            (await self.GetAsync("/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using var admin = stack.BlueIdClient(stack.BlueId.UserToken(Guid.NewGuid().ToString(), tid, $"boss-{Guid.NewGuid():N}"[..14] + "@acme-bid.test", roles: ["Mail.Admin"]));
        var userId = BlueMail.Infrastructure.Configuration.BlueIdKeys.Of(lan.Sub);
        stack.BlueId.ClientCredentialsDown = true;
        try
        {
            var created = await admin.PostAsJsonAsync("/api/v1/admin/compliance/holds", new { name = "Case 8", scope = "USER", userId, reason = "audit" });
            created.StatusCode.Should().Be(HttpStatusCode.OK, await created.Content.ReadAsStringAsync());
            stack.BlueId.LegalHolds.Should().NotContainKey(lan.Sub, "BlueID could not be told yet");
        }
        finally
        {
            stack.BlueId.ClientCredentialsDown = false;
        }

        await using (var scope = stack.BlueIdApi.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<BlueMail.Application.Features.BlueId.IExternalLegalHold>().SyncAllAsync(default);
        }

        stack.BlueId.LegalHolds.Should().ContainKey(lan.Sub, "the next run tells BlueID");
    }
}
