using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueMail.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InviteResponseDayIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "ix_invite_responses_mailbox_id_responded_at",
                schema: "mail",
                table: "invite_responses",
                columns: new[] { "mailbox_id", "responded_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_invite_responses_mailbox_id_responded_at",
                schema: "mail",
                table: "invite_responses");
        }
    }
}
