using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueMail.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ContactDetails : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "addresses",
                schema: "contact",
                table: "contacts",
                type: "jsonb",
                nullable: false,
                defaultValueSql: "'[]'::jsonb");

            migrationBuilder.AddColumn<string>(
                name: "birthday",
                schema: "contact",
                table: "contacts",
                type: "character varying(10)",
                maxLength: 10,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "department",
                schema: "contact",
                table: "contacts",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "website",
                schema: "contact",
                table: "contacts",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "addresses",
                schema: "contact",
                table: "contacts");

            migrationBuilder.DropColumn(
                name: "birthday",
                schema: "contact",
                table: "contacts");

            migrationBuilder.DropColumn(
                name: "department",
                schema: "contact",
                table: "contacts");

            migrationBuilder.DropColumn(
                name: "website",
                schema: "contact",
                table: "contacts");
        }
    }
}
