using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueMail.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class MessageSensitivityExpires : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // mail.messages is hand-made (partitioned): Outlook "Sensitivity" and "Expires after" of a message.
            migrationBuilder.Sql("ALTER TABLE mail.messages ADD COLUMN sensitivity text, ADD COLUMN expires_at timestamptz");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE mail.messages DROP COLUMN sensitivity, DROP COLUMN expires_at");
        }
    }
}
