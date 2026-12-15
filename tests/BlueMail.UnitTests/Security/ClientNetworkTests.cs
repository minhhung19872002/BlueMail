using System.Net;
using BlueMail.Infrastructure.Net;

namespace BlueMail.UnitTests.Security;

public class ClientNetworkTests
{
    [Theory]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:2::")]
    [InlineData("2001:db8:1:2:ffff:ffff:ffff:ffff", "2001:db8:1:2::")]
    [InlineData("::ffff:203.0.113.9", "203.0.113.9")]
    [InlineData("203.0.113.9", "203.0.113.9")]
    public void Clients_are_counted_by_ipv4_address_or_ipv6_slash_64(string address, string unit) =>
        ClientNetwork.Of(IPAddress.Parse(address)).Should().Be(IPAddress.Parse(unit));

    [Fact]
    public void Every_address_of_one_ipv6_subscriber_counts_as_one_client()
    {
        // BUG-178: connection and guess limits counted full IPv6 addresses; a /64 holder took a new one for every try.
        Enumerable.Range(1, 1000).Select(i => ClientNetwork.Of(IPAddress.Parse($"2001:db8:aa:bb::{i:x}"))).Distinct().Should().ContainSingle();
        ClientNetwork.Of(IPAddress.Parse("2001:db8:aa:bc::1")).Should().NotBe(ClientNetwork.Of(IPAddress.Parse("2001:db8:aa:bb::1")));
    }
}
