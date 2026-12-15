using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueMail.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ConfidentialCodeDailyLimit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "codes_sent",
                schema: "mail",
                table: "confidential_recipients",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "codes_window_start",
                schema: "mail",
                table: "confidential_recipients",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "codes_sent",
                schema: "mail",
                table: "confidential_recipients");

            migrationBuilder.DropColumn(
                name: "codes_window_start",
                schema: "mail",
                table: "confidential_recipients");
        }
    }
}
