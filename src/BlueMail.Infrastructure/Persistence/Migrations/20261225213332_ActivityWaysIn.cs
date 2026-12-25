using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueMail.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ActivityWaysIn : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "imap",
                schema: "mail",
                table: "user_activity_days",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "smtp",
                schema: "mail",
                table: "user_activity_days",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "web",
                schema: "mail",
                table: "user_activity_days",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "imap",
                schema: "mail",
                table: "user_activity_days");

            migrationBuilder.DropColumn(
                name: "smtp",
                schema: "mail",
                table: "user_activity_days");

            migrationBuilder.DropColumn(
                name: "web",
                schema: "mail",
                table: "user_activity_days");
        }
    }
}
