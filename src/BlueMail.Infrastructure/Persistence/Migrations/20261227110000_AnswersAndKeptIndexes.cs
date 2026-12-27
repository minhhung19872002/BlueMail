using BlueMail.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueMail.Infrastructure.Persistence.Migrations;

/// <summary>
/// Hand-written (BUG-1035). Every new message asks whether an answer to it came first (MailDelivery.AnswerFirstSql), and every
/// housekeeping round which deleted messages nothing keeps any more (MailMaintenance.ReleasedSql); both read whole mailboxes. The
/// queries repeat these expressions and conditions word for word, or the indexes are not used. Hashes, because an index entry has at most
/// about 2700 bytes and the Message-IDs a stranger's message names may be longer: that message could not be delivered.
/// In exchange goes an index every message was written into and no query reads since ix_messages_subject_search.
/// </summary>
[DbContext(typeof(BlueMailDbContext))]
[Migration("20261227110000_AnswersAndKeptIndexes")]
public partial class AnswersAndKeptIndexes : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""
            CREATE FUNCTION mail.f_answered_hashes(refs text[], reply_to text) RETURNS bigint[] LANGUAGE sql IMMUTABLE PARALLEL SAFE AS $$
              SELECT ARRAY(SELECT pg_catalog.hashtextextended(x, 0) FROM pg_catalog.unnest(pg_catalog.array_append(refs, reply_to)) x WHERE x IS NOT NULL)
            $$;
            CREATE INDEX ix_messages_answers ON mail.messages USING gin (mail.f_answered_hashes("references", in_reply_to))
                WHERE in_reply_to IS NOT NULL OR "references" <> '{}'::text[];
            CREATE INDEX ix_messages_kept ON mail.messages (tenant_id, mailbox_id, received_at)
                WHERE deleted_at IS NOT NULL AND expunged_at IS NULL AND legal_hold_count = 0;
            DROP INDEX mail.ix_messages_subject_trgm;
            """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""
            DROP INDEX mail.ix_messages_answers; DROP INDEX mail.ix_messages_kept; DROP FUNCTION mail.f_answered_hashes(text[], text);
            CREATE INDEX ix_messages_subject_trgm ON mail.messages USING gin (public.f_unaccent(lower(subject)) gin_trgm_ops);
            """);
}
