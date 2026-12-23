using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueMail.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SendAttemptsAndOwedNotices : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "attempts",
                schema: "mail",
                table: "outgoing",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateIndex(
                name: "ix_outbound_recipients_locked_until",
                schema: "mta",
                table: "outbound_recipients",
                column: "locked_until",
                filter: "locked_until IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_outbound_recipients_locked_until",
                schema: "mta",
                table: "outbound_recipients");

            migrationBuilder.DropColumn(
                name: "attempts",
                schema: "mail",
                table: "outgoing");
        }
    }
}
