using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueMail.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class MessageAddressGroups : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // mail.messages is hand-made (partitioned): the group name when the first To / Cc item is a group (IMAP SORT keys).
            migrationBuilder.Sql("ALTER TABLE mail.messages ADD COLUMN to_group text, ADD COLUMN cc_group text");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE mail.messages DROP COLUMN to_group, DROP COLUMN cc_group");
        }
    }
}
