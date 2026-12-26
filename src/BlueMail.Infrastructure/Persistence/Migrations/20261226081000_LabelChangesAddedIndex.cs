using BlueMail.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueMail.Infrastructure.Persistence.Migrations;

/// <summary>
/// Hand-written: when a message came into a folder. The purge of Trash and Spam asks it for each message in them; without this index
/// each question read the folder's whole change log.
/// </summary>
[DbContext(typeof(BlueMailDbContext))]
[Migration("20261226081000_LabelChangesAddedIndex")]
public partial class LabelChangesAddedIndex : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("CREATE INDEX ix_label_changes_added ON mail.label_changes (label_id, imap_uid) WHERE change = 'ADDED';");

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP INDEX mail.ix_label_changes_added;");
}
