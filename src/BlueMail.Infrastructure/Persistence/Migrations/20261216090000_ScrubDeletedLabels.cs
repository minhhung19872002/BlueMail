using BlueMail.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueMail.Infrastructure.Persistence.Migrations;

/// <summary>
/// Hand-written (BUG-230): a deleted user label stays as a row (its id may still be named by old label_changes), but not its
/// name and colours: a label's name is the user's own words ("Lawsuit against X"). The trigger acts on every way a label gets
/// <c>deleted_at</c>; nothing reads a deleted label's name.
/// </summary>
[DbContext(typeof(BlueMailDbContext))]
[Migration("20261216090000_ScrubDeletedLabels")]
public partial class ScrubDeletedLabels : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE OR REPLACE FUNCTION mail.f_labels_scrub_deleted() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
              NEW.name := '';
              NEW.color_bg := NULL;
              NEW.color_text := NULL;
              RETURN NEW;
            END $$;

            CREATE TRIGGER trg_labels_scrub_deleted BEFORE UPDATE OF deleted_at ON mail.labels
              FOR EACH ROW WHEN (OLD.deleted_at IS NULL AND NEW.deleted_at IS NOT NULL AND NEW.system_key IS NULL)
              EXECUTE FUNCTION mail.f_labels_scrub_deleted();

            UPDATE mail.labels SET name = '', color_bg = NULL, color_text = NULL
              WHERE deleted_at IS NOT NULL AND system_key IS NULL AND (name <> '' OR color_bg IS NOT NULL OR color_text IS NOT NULL);
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TRIGGER IF EXISTS trg_labels_scrub_deleted ON mail.labels;
            DROP FUNCTION IF EXISTS mail.f_labels_scrub_deleted();
            """);
    }
}
