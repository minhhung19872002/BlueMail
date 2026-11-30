using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueMail.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ResourceAccountLinks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "blue_id_sub",
                schema: "identity",
                table: "shared_mailboxes",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "blue_id_sub",
                schema: "cal",
                table: "rooms",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_shared_mailboxes_blue_id_sub",
                schema: "identity",
                table: "shared_mailboxes",
                column: "blue_id_sub",
                unique: true,
                filter: "blue_id_sub IS NOT NULL AND deleted_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_rooms_blue_id_sub",
                schema: "cal",
                table: "rooms",
                column: "blue_id_sub",
                unique: true,
                filter: "blue_id_sub IS NOT NULL AND deleted_at IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_shared_mailboxes_blue_id_sub",
                schema: "identity",
                table: "shared_mailboxes");

            migrationBuilder.DropIndex(
                name: "ix_rooms_blue_id_sub",
                schema: "cal",
                table: "rooms");

            migrationBuilder.DropColumn(
                name: "blue_id_sub",
                schema: "identity",
                table: "shared_mailboxes");

            migrationBuilder.DropColumn(
                name: "blue_id_sub",
                schema: "cal",
                table: "rooms");
        }
    }
}
