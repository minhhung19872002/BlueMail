using BlueMail.Application.Features.BlueId;

namespace BlueMail.UnitTests.Identity;

public sealed class BlueIdAddressParseTests
{
    [Fact]
    public void Reads_people_and_groups_inside_the_envelope()
    {
        var person = BlueIdAddressDirectory.Parse("""{"success":true,"data":{"sub":"s1","tid":"t1","status":"active","primary":"lan@acme.vn","isAlias":true},"message":null,"errors":[]}""");
        person.Should().BeEquivalentTo(new { Sub = "s1", GroupId = (string?)null, Tid = "t1", Status = "active", Primary = "lan@acme.vn", IsAlias = true });

        var group = BlueIdAddressDirectory.Parse("""{"success":true,"data":{"groupId":"g1","tid":"t1","primary":"ke-toan@acme.vn","isAlias":false}}""");
        group!.GroupId.Should().Be("g1");
        group.Sub.Should().BeNull();

        BlueIdAddressDirectory.Parse("""{"success":true,"data":{"sub":"s1"}}""").Should().BeNull("no tenant or primary address");
    }
}
