using BlueMail.Application.Features.BlueId;

namespace BlueMail.UnitTests.Identity;

/// <summary>BlueID events whose new state comes from the tenant's directory delta (contract 7.2).</summary>
public class BlueIdEventKindsTests
{
    [Fact]
    public void Directory_changes_including_a_restored_group_start_a_directory_sync()
    {
        // BlueID 1.25: a deleted group is kept 30 days and can come back (group.restored); its address must work again.
        BlueIdMailEvents.DirectoryEvents.Should().Contain(["group.created", "group.updated", "group.deleted", "group.restored",
            "group.membership_changed", "user.updated", "user.restored"]);
        BlueIdMailEvents.DirectoryEvents.Should().NotContain(["user.created", "user.deleted", "user.license_changed"], "they have their own handling");
        BlueIdMailEvents.DirectoryEvents.Should().Contain(BlueIdMailEvents.Kind("urn:blueid:event:group.restored:v1"));
    }
}
