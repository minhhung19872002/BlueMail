using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueMail.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DataExportsOneActive : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "ux_data_exports_one_active",
                schema: "compliance",
                table: "data_exports",
                columns: new[] { "tenant_id", "requested_by", "kind", "subject_user_id" },
                unique: true,
                filter: "status IN ('QUEUED', 'RUNNING')")
                .Annotation("Npgsql:NullsDistinct", false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ux_data_exports_one_active",
                schema: "compliance",
                table: "data_exports");
        }
    }
}
