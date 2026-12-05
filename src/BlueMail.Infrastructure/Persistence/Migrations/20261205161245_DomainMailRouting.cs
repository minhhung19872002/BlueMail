using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueMail.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DomainMailRouting : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "mail_routing",
                schema: "tenant",
                table: "domains",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "AUTHORITATIVE");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "mail_routing",
                schema: "tenant",
                table: "domains");
        }
    }
}
