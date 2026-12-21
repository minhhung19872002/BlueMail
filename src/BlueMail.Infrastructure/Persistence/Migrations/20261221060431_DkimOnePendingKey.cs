using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueMail.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class DkimOnePendingKey : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "ux_dkim_keys_one_pending_per_domain",
                schema: "tenant",
                table: "dkim_keys",
                column: "domain_id",
                unique: true,
                filter: "status = 'PENDING' AND deleted_at IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ux_dkim_keys_one_pending_per_domain",
                schema: "tenant",
                table: "dkim_keys");
        }
    }
}
