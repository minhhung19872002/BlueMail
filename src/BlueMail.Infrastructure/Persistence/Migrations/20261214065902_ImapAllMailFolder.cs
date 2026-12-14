using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueMail.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ImapAllMailFolder : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The hidden ALL label (docs/00 D51) for every mailbox, then every message outside Trash and Spam in it, UIDs by arrival.
            migrationBuilder.Sql("""
                INSERT INTO mail.labels (id, tenant_id, mailbox_id, system_key, name, show_in_list, show_in_message_list, uid_validity, uid_next, imap_subscribed)
                SELECT gen_random_uuid(), i.tenant_id, i.mailbox_id, 'ALL', 'ALL', 'HIDE', i.show_in_message_list, extract(epoch FROM now())::bigint, 1, true
                FROM mail.labels i
                WHERE i.system_key = 'INBOX' AND i.deleted_at IS NULL
                  AND NOT EXISTS (SELECT 1 FROM mail.labels a WHERE a.mailbox_id = i.mailbox_id AND a.system_key = 'ALL' AND a.deleted_at IS NULL);

                INSERT INTO mail.message_labels (tenant_id, message_id, label_id, imap_uid, modseq)
                SELECT m.tenant_id, m.id, a.id, row_number() OVER (PARTITION BY a.id ORDER BY m.received_at, m.id), m.modseq
                FROM mail.messages m
                JOIN mail.labels a ON a.mailbox_id = m.mailbox_id AND a.system_key = 'ALL' AND a.deleted_at IS NULL
                WHERE m.deleted_at IS NULL AND m.expunged_at IS NULL
                  AND NOT EXISTS (SELECT 1 FROM mail.message_labels x JOIN mail.labels xl ON xl.id = x.label_id
                                  WHERE x.tenant_id = m.tenant_id AND x.message_id = m.id AND xl.system_key IN ('TRASH', 'SPAM', 'ALL'));

                UPDATE mail.labels a SET uid_next = coalesce((SELECT max(ml.imap_uid) FROM mail.message_labels ml WHERE ml.tenant_id = a.tenant_id AND ml.label_id = a.id), 0) + 1
                WHERE a.system_key = 'ALL' AND a.deleted_at IS NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE FROM mail.labels WHERE system_key = 'ALL';");
        }
    }
}
