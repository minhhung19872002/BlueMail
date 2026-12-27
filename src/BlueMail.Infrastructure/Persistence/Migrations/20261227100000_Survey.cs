using BlueMail.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueMail.Infrastructure.Persistence.Migrations;

/// <summary>"Would you recommend BlueMail?" (P-MAIL-28): the answers without names, and when each person was last asked.</summary>
[DbContext(typeof(BlueMailDbContext))]
[Migration("20261227100000_Survey")]
public partial class Survey : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(name: "survey_answers", schema: "admin",
            columns: t => new
            {
                id = t.Column<Guid>(type: "uuid", nullable: false),
                tenant_id = t.Column<Guid>(type: "uuid", nullable: false),
                day = t.Column<DateOnly>(type: "date", nullable: false),
                score = t.Column<int>(type: "integer", nullable: false),
            },
            constraints: t =>
            {
                t.PrimaryKey("pk_survey_answers", x => x.id);
                t.CheckConstraint("ck_survey_answers_score", "score BETWEEN 0 AND 10");
            });
        migrationBuilder.CreateIndex(name: "ix_survey_answers_tenant_id_day", schema: "admin", table: "survey_answers", columns: ["tenant_id", "day"]);
        migrationBuilder.CreateTable(name: "survey_prompts", schema: "mail",
            columns: t => new
            {
                user_id = t.Column<Guid>(type: "uuid", nullable: false),
                tenant_id = t.Column<Guid>(type: "uuid", nullable: false),
                asked_at = t.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                answered = t.Column<bool>(type: "boolean", nullable: false),
            },
            constraints: t => t.PrimaryKey("pk_survey_prompts", x => x.user_id));
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "survey_answers", schema: "admin");
        migrationBuilder.DropTable(name: "survey_prompts", schema: "mail");
    }
}
