using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueMail.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class BlueIdGroups : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "blue_id_group_id",
                schema: "identity",
                table: "groups",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "groups_delta_token",
                schema: "identity",
                table: "blueid_sync_state",
                type: "character varying(4096)",
                maxLength: 4096,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_groups_blue_id_group_id",
                schema: "identity",
                table: "groups",
                column: "blue_id_group_id",
                unique: true,
                filter: "blue_id_group_id IS NOT NULL AND deleted_at IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_groups_blue_id_group_id",
                schema: "identity",
                table: "groups");

            migrationBuilder.DropColumn(
                name: "blue_id_group_id",
                schema: "identity",
                table: "groups");

            migrationBuilder.DropColumn(
                name: "groups_delta_token",
                schema: "identity",
                table: "blueid_sync_state");
        }
    }
}
