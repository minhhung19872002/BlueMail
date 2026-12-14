using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace BlueMail.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DmarcAggregateReports : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "dmarc_results",
                schema: "mta",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    day = table.Column<DateOnly>(type: "date", nullable: false),
                    policy_domain = table.Column<string>(type: "character varying(253)", maxLength: 253, nullable: false),
                    policy = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    header_from = table.Column<string>(type: "character varying(253)", maxLength: 253, nullable: false),
                    source_ip = table.Column<string>(type: "character varying(45)", maxLength: 45, nullable: false),
                    envelope_from = table.Column<string>(type: "character varying(253)", maxLength: 253, nullable: false),
                    disposition = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    dkim_aligned = table.Column<bool>(type: "boolean", nullable: false),
                    spf_aligned = table.Column<bool>(type: "boolean", nullable: false),
                    dkim_results = table.Column<string>(type: "character varying(1200)", maxLength: 1200, nullable: false),
                    spf_domain = table.Column<string>(type: "character varying(253)", maxLength: 253, nullable: false),
                    spf_result = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    count = table.Column<int>(type: "integer", nullable: false),
                    reported_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_dmarc_results", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_dmarc_results_day_policy_domain_header_from_source_ip_envel",
                schema: "mta",
                table: "dmarc_results",
                columns: new[] { "day", "policy_domain", "header_from", "source_ip", "envelope_from", "disposition", "dkim_aligned", "spf_aligned", "dkim_results", "spf_domain", "spf_result" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "dmarc_results",
                schema: "mta");
        }
    }
}
