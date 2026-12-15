using BlueMail.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueMail.Infrastructure.Persistence.Migrations;

/// <summary>
/// Hand-written (BUG-226): a message deleted for good keeps only what IMAP and sync need (ids, UIDs, modseq, size, dates).
/// The S3 object was collected, but the row kept the subject, addresses, snippet, MIME structure (file names) and the
/// full-text vector of the body; its attachment rows kept file names, and an emptied thread kept its subject.
/// The triggers act on every way a message gets <c>expunged_at</c> (ExpungeSql, ExpungeReleasedAsync), so no path can forget it.
/// </summary>
[DbContext(typeof(BlueMailDbContext))]
[Migration("20261215120000_ScrubExpungedMessages")]
public partial class ScrubExpungedMessages : Migration
{
    private const string ScrubColumns = """
        subject = NULL, normalized_subject = NULL, from_addr = NULL, from_name = NULL,
        to_addrs = '[]', cc_addrs = '[]', bcc_addrs = '[]', reply_to = '[]', delivered_to = '{}',
        in_reply_to = NULL, "references" = '{}', snippet = NULL, mime_structure = '{}', spam_report = NULL,
        auth_results = NULL, list_id = NULL, list_unsubscribe = NULL, search_vector = NULL
        """;

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE OR REPLACE FUNCTION mail.f_messages_scrub_expunged() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NEW.expunged_at IS NOT NULL AND OLD.expunged_at IS NULL THEN
                    NEW.subject := NULL; NEW.normalized_subject := NULL; NEW.from_addr := NULL; NEW.from_name := NULL;
                    NEW.to_addrs := '[]'; NEW.cc_addrs := '[]'; NEW.bcc_addrs := '[]'; NEW.reply_to := '[]'; NEW.delivered_to := '{}';
                    NEW.in_reply_to := NULL; NEW."references" := '{}'; NEW.snippet := NULL; NEW.mime_structure := '{}';
                    NEW.spam_report := NULL; NEW.auth_results := NULL; NEW.list_id := NULL; NEW.list_unsubscribe := NULL;
                    NEW.search_vector := NULL;
                END IF;
                RETURN NEW;
            END $$;
            """);
        migrationBuilder.Sql("""
            CREATE OR REPLACE FUNCTION mail.f_messages_after_expunge() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NEW.expunged_at IS NOT NULL AND OLD.expunged_at IS NULL THEN
                    DELETE FROM mail.attachments WHERE tenant_id = NEW.tenant_id AND message_id = NEW.id;
                    UPDATE mail.threads t SET normalized_subject = NULL
                    WHERE t.id = NEW.thread_id AND t.normalized_subject IS NOT NULL
                      AND NOT EXISTS (SELECT 1 FROM mail.messages m
                                      WHERE m.tenant_id = NEW.tenant_id AND m.thread_id = NEW.thread_id AND m.expunged_at IS NULL);
                END IF;
                RETURN NULL;
            END $$;
            """);
        migrationBuilder.Sql("""
            CREATE TRIGGER trg_messages_scrub_expunged BEFORE UPDATE OF expunged_at ON mail.messages
                FOR EACH ROW EXECUTE FUNCTION mail.f_messages_scrub_expunged();
            CREATE TRIGGER trg_messages_after_expunge AFTER UPDATE OF expunged_at ON mail.messages
                FOR EACH ROW EXECUTE FUNCTION mail.f_messages_after_expunge();
            """);

        // What was deleted before the triggers existed.
        migrationBuilder.Sql("UPDATE mail.messages SET " + ScrubColumns + " WHERE expunged_at IS NOT NULL;");
        migrationBuilder.Sql("""
            DELETE FROM mail.attachments a
            WHERE EXISTS (SELECT 1 FROM mail.messages m WHERE m.tenant_id = a.tenant_id AND m.id = a.message_id AND m.expunged_at IS NOT NULL);
            UPDATE mail.threads t SET normalized_subject = NULL
            WHERE t.normalized_subject IS NOT NULL
              AND NOT EXISTS (SELECT 1 FROM mail.messages m WHERE m.tenant_id = t.tenant_id AND m.thread_id = t.id AND m.expunged_at IS NULL);
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TRIGGER IF EXISTS trg_messages_after_expunge ON mail.messages;
            DROP TRIGGER IF EXISTS trg_messages_scrub_expunged ON mail.messages;
            DROP FUNCTION IF EXISTS mail.f_messages_after_expunge();
            DROP FUNCTION IF EXISTS mail.f_messages_scrub_expunged();
            """);
    }
}
