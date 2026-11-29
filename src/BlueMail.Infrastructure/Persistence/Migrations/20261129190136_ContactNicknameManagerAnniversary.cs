using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueMail.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ContactNicknameManagerAnniversary : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "anniversary",
                schema: "contact",
                table: "contacts",
                type: "character varying(10)",
                maxLength: 10,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "manager",
                schema: "contact",
                table: "contacts",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "nickname",
                schema: "contact",
                table: "contacts",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "anniversary",
                schema: "contact",
                table: "contacts");

            migrationBuilder.DropColumn(
                name: "manager",
                schema: "contact",
                table: "contacts");

            migrationBuilder.DropColumn(
                name: "nickname",
                schema: "contact",
                table: "contacts");
        }
    }
}
