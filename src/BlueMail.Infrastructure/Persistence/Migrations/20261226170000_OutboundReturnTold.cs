using BlueMail.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueMail.Infrastructure.Persistence.Migrations;

/// <summary>When BlueID was told that its mail to this recipient came back (BlueID contract 1.82). A nullable column: no rewrite of the table.</summary>
[DbContext(typeof(BlueMailDbContext))]
[Migration("20261226170000_OutboundReturnTold")]
public partial class OutboundReturnTold : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<DateTimeOffset>(name: "return_told_at", schema: "mta", table: "outbound_recipients", type: "timestamp with time zone", nullable: true);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(name: "return_told_at", schema: "mta", table: "outbound_recipients");
}
