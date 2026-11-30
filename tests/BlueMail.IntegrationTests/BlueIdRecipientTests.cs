using System.Net;
using System.Net.Http.Headers;
using System.Text;
using BlueMail.IntegrationTests.Infrastructure;
using BlueMail.MailStore;
using Microsoft.Extensions.DependencyInjection;

namespace BlueMail.IntegrationTests;

/// <summary>docs/13 B4: the MX finds recipients BlueMail's copy does not know at BlueID, and locked mailboxes receive nothing.</summary>
[Collection(StackCollection.Name)]
public sealed class BlueIdRecipientTests(StackFixture stack)
{
    private async Task Push(string set)
    {
        using var c = stack.BlueIdApi.CreateClient();
        using var body = new StringContent(set, Encoding.ASCII);
        body.Headers.ContentType = new MediaTypeHeaderValue("application/secevent+jwt");
        (await c.PostAsync("/blueid/events", body)).StatusCode.Should().Be(HttpStatusCode.Accepted);
    }

    private async Task<ResolvedRecipient> Resolve(string address)
    {
        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<RecipientResolver>().ResolveAsync(address, 1000, default);
    }

    [Fact]
    public async Task Aliases_and_unprovisioned_people_come_from_blueid_and_locked_mailboxes_refuse()
    {
        var tid = Guid.NewGuid().ToString();
        var domain = $"r{Guid.NewGuid():N}"[..12] + ".bid.test";
        await Push(stack.BlueId.Set("tenant.domain_verified", "tenant", tid, tid, new { domain }));

        var lan = new FakeBlueId.Person(Guid.NewGuid().ToString(), tid, "lan@" + domain, [], ["mail.standard"]);
        using (var api = stack.BlueIdClient(stack.BlueId.UserToken(lan.Sub, lan.Tid, lan.Email)))
        {
            (await api.GetAsync("/api/v1/me")).StatusCode.Should().Be(HttpStatusCode.OK);
        }

        (await Resolve(lan.Email)).Status.Should().Be(RecipientStatus.Ok);

        // An alias added at BlueID goes to the primary mailbox; the answer is kept for a minute.
        stack.BlueId.AddAddress("lan.nguyen@" + domain, lan);
        var before = stack.BlueId.AddressLookups;
        var alias = await Resolve("lan.nguyen@" + domain);
        alias.Status.Should().Be(RecipientStatus.Ok);
        alias.Address.Should().Be("lan.nguyen@" + domain);
        (await Resolve("lan.nguyen@" + domain)).Status.Should().Be(RecipientStatus.Ok);
        (stack.BlueId.AddressLookups - before).Should().Be(1);

        // A person BlueID knows but who has no mailbox here yet: the sender retries.
        var minh = new FakeBlueId.Person(Guid.NewGuid().ToString(), tid, "minh@" + domain, [], ["mail.standard"]);
        stack.BlueId.AddAddress(minh.Email, minh);
        (await Resolve(minh.Email)).Status.Should().Be(RecipientStatus.NotYetProvisioned);
        var gone = new FakeBlueId.Person(Guid.NewGuid().ToString(), tid, "gone@" + domain, [], []);
        stack.BlueId.AddAddress(gone.Email, gone, status: "disabled");
        (await Resolve(gone.Email)).Status.Should().Be(RecipientStatus.MailboxDisabled);
        (await Resolve("nobody@" + domain)).Status.Should().Be(RecipientStatus.Unknown);

        // The mail licence goes: the mailbox keeps its mail and receives nothing new.
        await Push(stack.BlueId.Set("user.license_changed", "user", lan.Sub, tid, new { added = Array.Empty<string>(), removed = new[] { "mail.standard" } }));
        (await Resolve(lan.Email)).Status.Should().Be(RecipientStatus.MailboxDisabled);
    }
}
