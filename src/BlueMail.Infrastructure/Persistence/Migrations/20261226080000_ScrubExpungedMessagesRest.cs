using BlueMail.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueMail.Infrastructure.Persistence.Migrations;

/// <summary>
/// Hand-written: a message deleted for good also loses the columns added beside those ScrubExpungedMessages clears: the address that
/// asked for a read receipt, the names of address groups, the voting buttons and the person's own IMAP keywords.
/// </summary>
[DbContext(typeof(BlueMailDbContext))]
[Migration("20261226080000_ScrubExpungedMessagesRest")]
public partial class ScrubExpungedMessagesRest : Migration
{
    private static string Function(string rest) => $$"""
        CREATE OR REPLACE FUNCTION mail.f_messages_scrub_expunged() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN
            IF NEW.expunged_at IS NOT NULL AND OLD.expunged_at IS NULL THEN
                NEW.subject := NULL; NEW.normalized_subject := NULL; NEW.from_addr := NULL; NEW.from_name := NULL;
                NEW.to_addrs := '[]'; NEW.cc_addrs := '[]'; NEW.bcc_addrs := '[]'; NEW.reply_to := '[]'; NEW.delivered_to := '{}';
                NEW.in_reply_to := NULL; NEW."references" := '{}'; NEW.snippet := NULL; NEW.mime_structure := '{}';
                NEW.spam_report := NULL; NEW.auth_results := NULL; NEW.list_id := NULL; NEW.list_unsubscribe := NULL;
                NEW.search_vector := NULL;
                {{rest}}
            END IF;
            RETURN NEW;
        END $$;
        """;

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(Function("NEW.mdn_to := NULL; NEW.to_group := NULL; NEW.cc_group := NULL; NEW.voting_options := NULL; NEW.keywords := '{}';"));

        // What was deleted before.
        migrationBuilder.Sql("""
            UPDATE mail.messages SET mdn_to = NULL, to_group = NULL, cc_group = NULL, voting_options = NULL, keywords = '{}'
            WHERE expunged_at IS NOT NULL
              AND (mdn_to IS NOT NULL OR to_group IS NOT NULL OR cc_group IS NOT NULL OR voting_options IS NOT NULL OR keywords <> '{}');
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(Function(""));
}
