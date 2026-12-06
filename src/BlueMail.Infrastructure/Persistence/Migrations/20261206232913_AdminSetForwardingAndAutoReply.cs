using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueMail.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AdminSetForwardingAndAutoReply : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "admin_set_at",
                schema: "mail",
                table: "vacation",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "admin_set_at",
                schema: "mail",
                table: "forwarding",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "admin_set_at",
                schema: "mail",
                table: "vacation");

            migrationBuilder.DropColumn(
                name: "admin_set_at",
                schema: "mail",
                table: "forwarding");
        }
    }
}
