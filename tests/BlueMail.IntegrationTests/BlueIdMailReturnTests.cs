using BlueMail.Application.Features.BlueId;
using BlueMail.Domain.Mail;
using BlueMail.Infrastructure.Persistence;
using BlueMail.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BlueMail.IntegrationTests;

/// <summary>BlueID contract 1.82: its own mail (invitations, password resets) that came back is reported to it, once and for good.</summary>
[Collection(StackCollection.Name)]
public sealed class BlueIdMailReturnTests(StackFixture stack)
{
    private const string BlueIdSender = "noreply@blueid-mail.test";
    private readonly string _tag = Guid.NewGuid().ToString("N")[..10];

    private string MessageId(string name) => $"{name}-{_tag}@blueid-mail.test";

    private async Task<long> QueuedAsync(string name, RecipientDeliveryStatus status, string? response, string from = BlueIdSender, int daysAgo = 0,
        bool notification = false, string? rcpt = null)
    {
        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<BlueMailDbContext>();
        var tenant = await db.Tenants.IgnoreQueryFilters().OrderBy(t => t.CreatedAt).Select(t => t.Id).FirstAsync();
        var now = DateTimeOffset.UtcNow;
        var message = new OutboundMessage
        {
            Id = Guid.NewGuid(), TenantId = tenant, BlobSha256 = new byte[32], Size = 10, EnvelopeFrom = from, RfcMessageId = MessageId(name),
            CreatedAt = now.AddDays(-daysAgo), IsNotification = notification,
        };
        var row = new OutboundRecipient
        {
            TenantId = tenant, OutboundMessageId = message.Id, Rcpt = rcpt ?? $"{name}@doitac.test", Domain = "doitac.test", Status = status, LastResponse = response,
            NextAttemptAt = now.AddDays(30), DsnSentAt = now.AddMinutes(-5),
        };
        db.OutboundMessages.Add(message);
        db.OutboundRecipients.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    private async Task RunAsync()
    {
        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<BlueIdMailReturns>().SendAsync(default);
    }

    private async Task<bool> ToldAsync(long id)
    {
        await using var scope = stack.BlueIdApi.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<BlueMailDbContext>().OutboundRecipients.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.Id == id).Select(r => r.ReturnToldAt != null).FirstAsync();
    }

    private FakeBlueId.MailReturn[] Told(string name) => stack.BlueId.MailReturns.Where(r => r.MessageId == MessageId(name)).ToArray();

    [Fact]
    public async Task Mail_of_blueid_given_up_for_good_is_reported_once_and_nothing_else_is()
    {
        await QueuedAsync("refused", RecipientDeliveryStatus.Bounced, "550 5.4.1 Recipient address rejected: " + new string('x', 900), from: "NoReply@BlueID-mail.test");
        await QueuedAsync("expired", RecipientDeliveryStatus.Expired, "451 4.7.1 try later");
        await QueuedAsync("late", RecipientDeliveryStatus.Bounced, "5.1.1 (late bounce) no such user");
        await QueuedAsync("waiting", RecipientDeliveryStatus.Deferred, "451 4.7.1 try later");
        await QueuedAsync("arrived", RecipientDeliveryStatus.Delivered, "250 2.0.0 ok");
        await QueuedAsync("person", RecipientDeliveryStatus.Bounced, "550 5.1.1 no", from: "minh@blueid-mail.test");
        await QueuedAsync("forgotten", RecipientDeliveryStatus.Bounced, "550 5.1.1 no", daysAgo: 31);
        await QueuedAsync("notice", RecipientDeliveryStatus.Bounced, "550 5.1.1 no", notification: true);

        await RunAsync();
        await RunAsync();

        var refused = Told("refused").Should().ContainSingle().Subject;
        refused.Recipient.Should().Be("refused@doitac.test");
        refused.Status.Should().Be("5.4.1");
        refused.Reason.Should().StartWith("550 5.4.1 Recipient address rejected").And.Match(r => r.Length <= 500);
        refused.OccurredAt.Should().BeCloseTo(DateTimeOffset.UtcNow.AddMinutes(-5), TimeSpan.FromMinutes(1));
        Told("expired").Should().ContainSingle().Which.Status.Should().Be("4.4.7");
        Told("late").Should().ContainSingle().Which.Status.Should().Be("5.1.1");
        foreach (var other in new[] { "waiting", "arrived", "person", "forgotten", "notice" })
        {
            Told(other).Should().BeEmpty(other);
        }
    }

    [Theory]
    [InlineData(404, "mail_not_found", true)] // mail BlueID does not know
    [InlineData(400, "bad_request", true)] // would hold up everything behind it
    [InlineData(404, null, false)] // a BlueID older than 1.82
    [InlineData(403, "insufficient_scope", false)] // not granted yet
    [InlineData(429, "rate_limited", false)]
    [InlineData(503, null, false)]
    public async Task Only_an_answer_that_will_not_change_ends_it(int status, string? code, bool final)
    {
        var id = await QueuedAsync("answer", RecipientDeliveryStatus.Bounced, "550 5.1.1 no");
        stack.BlueId.MailReturnAnswers[MessageId("answer")] = (status, code);
        await RunAsync();
        (await ToldAsync(id)).Should().Be(final);

        stack.BlueId.MailReturnAnswers.TryRemove(MessageId("answer"), out _);
        await RunAsync();
        Told("answer").Should().HaveCount(final ? 0 : 1);
        (await ToldAsync(id)).Should().BeTrue();
    }

    [Fact]
    public async Task While_blueid_is_away_nothing_is_lost()
    {
        var id = await QueuedAsync("away", RecipientDeliveryStatus.Bounced, "550 5.1.1 no");
        stack.BlueId.ClientCredentialsDown = true;
        try
        {
            await RunAsync();
            (await ToldAsync(id)).Should().BeFalse();
        }
        finally
        {
            stack.BlueId.ClientCredentialsDown = false;
        }

        await RunAsync();
        Told("away").Should().ContainSingle();
    }
}
