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
}
