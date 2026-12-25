using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueMail.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class MailboxWebAccess : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "web_enabled",
                schema: "mail",
                table: "mailboxes",
                type: "boolean",
                nullable: false,
                defaultValue: true); // everybody keeps the web
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "web_enabled",
                schema: "mail",
                table: "mailboxes");
        }
    }
}
