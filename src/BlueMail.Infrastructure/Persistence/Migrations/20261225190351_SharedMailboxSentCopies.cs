using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueMail.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SharedMailboxSentCopies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "save_sent_as",
                schema: "identity",
                table: "shared_mailboxes",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "save_sent_on_behalf",
                schema: "identity",
                table: "shared_mailboxes",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "save_sent_as",
                schema: "identity",
                table: "shared_mailboxes");

            migrationBuilder.DropColumn(
                name: "save_sent_on_behalf",
                schema: "identity",
                table: "shared_mailboxes");
        }
    }
}
