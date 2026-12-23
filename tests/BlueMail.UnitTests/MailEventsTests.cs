using BlueMail.Infrastructure.Security;
using BlueMail.MailStore;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;

namespace BlueMail.UnitTests;

public class MailEventsTests
{
    [Fact]
    public async Task Without_valkey_a_committed_change_does_not_fail()
    {
        // BUG-505: the message was in the mailbox, the announcement threw, the MX answered "try later" and the sender sent it again.
        await using var valkey = await ConnectionMultiplexer.ConnectAsync(new ConfigurationOptions
        {
            EndPoints = { { "127.0.0.1", 1 } }, AbortOnConnectFail = false, ConnectTimeout = 200, AsyncTimeout = 200, ConnectRetry = 0,
        });
        var publish = () => new ValkeyMailEvents(valkey, NullLogger<ValkeyMailEvents>.Instance).PublishAsync(Guid.NewGuid(), Guid.NewGuid(), 1, "message.added");
        await publish.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Without_valkey_a_change_of_access_that_is_stored_does_not_fail()
    {
        // BUG-519: a role was taken away, the message to open connections threw, and the audit row after it was never written.
        await using var valkey = await ConnectionMultiplexer.ConnectAsync(new ConfigurationOptions
        {
            EndPoints = { { "127.0.0.1", 1 } }, AbortOnConnectFail = false, ConnectTimeout = 200, AsyncTimeout = 200, ConnectRetry = 0,
        });
        var validator = new SessionValidator(NullLogger<SessionValidator>.Instance, valkey);
        var events = new ValkeyMailEvents(valkey, NullLogger<ValkeyMailEvents>.Instance);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        for (var i = 0; i < 100; i++)
        {
            await validator.InvalidateUserAsync(Guid.NewGuid());
            await events.PublishAsync(Guid.NewGuid(), Guid.NewGuid(), 1, "message.added");
        }

        // Each waited for its time to run out: a suspended organisation of a hundred people took minutes.
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(10));
    }
}
