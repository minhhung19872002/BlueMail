using BlueMail.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueMail.Infrastructure.Persistence.Migrations;

/// <summary>
/// The shared mailbox of BlueID's collaboration groups (contract 1.84, P-MAIL-27). Those made before this version were taken as distribution
/// groups and the delta does not name them again: every tenant's next round reads all groups once.
/// </summary>
[DbContext(typeof(BlueMailDbContext))]
[Migration("20261227090000_CollaborationGroups")]
public partial class CollaborationGroups : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(name: "copy_to_members", schema: "identity", table: "groups", type: "boolean", nullable: false, defaultValue: false);
        migrationBuilder.AddColumn<Guid>(name: "group_id", schema: "identity", table: "shared_mailboxes", type: "uuid", nullable: true);
        migrationBuilder.CreateIndex(name: "ix_shared_mailboxes_group_id", schema: "identity", table: "shared_mailboxes", column: "group_id", unique: true,
            filter: "group_id IS NOT NULL AND deleted_at IS NULL");
        migrationBuilder.AddForeignKey(name: "fk_shared_mailboxes_groups_group_id", schema: "identity", table: "shared_mailboxes", column: "group_id",
            principalSchema: "identity", principalTable: "groups", principalColumn: "id", onDelete: ReferentialAction.Restrict);
        migrationBuilder.Sql("UPDATE identity.blueid_sync_state SET groups_delta_token = NULL;");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(name: "fk_shared_mailboxes_groups_group_id", schema: "identity", table: "shared_mailboxes");
        migrationBuilder.DropIndex(name: "ix_shared_mailboxes_group_id", schema: "identity", table: "shared_mailboxes");
        migrationBuilder.DropColumn(name: "group_id", schema: "identity", table: "shared_mailboxes");
        migrationBuilder.DropColumn(name: "copy_to_members", schema: "identity", table: "groups");
    }
}
