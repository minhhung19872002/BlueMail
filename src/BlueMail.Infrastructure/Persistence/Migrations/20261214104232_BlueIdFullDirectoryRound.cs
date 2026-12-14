using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueMail.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class BlueIdFullDirectoryRound : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // One complete first round of the users directory for every tenant: it marks who BlueID lists (blue_id_listed, docs/13 R11)
            // and sets aside guest copies made before D52. A normal first round, the same as after a 410.
            migrationBuilder.Sql("UPDATE identity.blueid_sync_state SET users_delta_token = NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}
