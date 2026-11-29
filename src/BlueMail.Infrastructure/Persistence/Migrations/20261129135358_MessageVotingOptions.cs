using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueMail.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class MessageVotingOptions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // mail.messages is hand-made (partitioned): Outlook voting buttons the sender offers (X-BlueMail-Voting).
            migrationBuilder.Sql("ALTER TABLE mail.messages ADD COLUMN voting_options text[]");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE mail.messages DROP COLUMN voting_options");
        }
    }
}
