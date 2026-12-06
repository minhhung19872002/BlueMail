using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlueMail.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class MailboxProperties : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Quota, IMAP and the sending lock move from the person to the mailbox, as Exchange keeps them (docs/00 D38).
            migrationBuilder.AddColumn<bool>(
                name: "imap_enabled",
                schema: "mail",
                table: "mailboxes",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<long>(
                name: "quota_bytes",
                schema: "mail",
                table: "mailboxes",
                type: "bigint",
                nullable: false,
                defaultValue: 32212254720L);

            migrationBuilder.AddColumn<string>(
                name: "sending_lock_reason",
                schema: "mail",
                table: "mailboxes",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "sending_locked_at",
                schema: "mail",
                table: "mailboxes",
                type: "timestamp with time zone",
                nullable: true);

            // People made from BlueID never had a quota set (0 = no limit): they get the default 30 GB like every new mailbox.
            migrationBuilder.Sql("""
                UPDATE mail.mailboxes m
                SET quota_bytes = CASE WHEN u.quota_bytes > 0 THEN u.quota_bytes ELSE 32212254720 END,
                    imap_enabled = u.imap_enabled,
                    sending_locked_at = u.sending_locked_at,
                    sending_lock_reason = u.sending_lock_reason
                FROM identity.users u
                WHERE m.owner_kind = 'USER' AND m.owner_id = u.id;
                """);

            migrationBuilder.DropColumn(
                name: "imap_enabled",
                schema: "identity",
                table: "users");

            migrationBuilder.DropColumn(
                name: "quota_bytes",
                schema: "identity",
                table: "users");

            migrationBuilder.DropColumn(
                name: "sending_lock_reason",
                schema: "identity",
                table: "users");

            migrationBuilder.DropColumn(
                name: "sending_locked_at",
                schema: "identity",
                table: "users");

            migrationBuilder.AlterColumn<bool>(
                name: "imap_enabled",
                schema: "mail",
                table: "mailboxes",
                type: "boolean",
                nullable: false,
                oldClrType: typeof(bool),
                oldType: "boolean",
                oldDefaultValue: true);

            migrationBuilder.AlterColumn<long>(
                name: "quota_bytes",
                schema: "mail",
                table: "mailboxes",
                type: "bigint",
                nullable: false,
                oldClrType: typeof(long),
                oldType: "bigint",
                oldDefaultValue: 32212254720L);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "imap_enabled",
                schema: "identity",
                table: "users",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.AddColumn<long>(
                name: "quota_bytes",
                schema: "identity",
                table: "users",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string>(
                name: "sending_lock_reason",
                schema: "identity",
                table: "users",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "sending_locked_at",
                schema: "identity",
                table: "users",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE identity.users u
                SET quota_bytes = m.quota_bytes, imap_enabled = m.imap_enabled,
                    sending_locked_at = m.sending_locked_at, sending_lock_reason = m.sending_lock_reason
                FROM mail.mailboxes m
                WHERE m.owner_kind = 'USER' AND m.owner_id = u.id AND m.deleted_at IS NULL;
                """);

            migrationBuilder.DropColumn(
                name: "imap_enabled",
                schema: "mail",
                table: "mailboxes");

            migrationBuilder.DropColumn(
                name: "quota_bytes",
                schema: "mail",
                table: "mailboxes");

            migrationBuilder.DropColumn(
                name: "sending_lock_reason",
                schema: "mail",
                table: "mailboxes");

            migrationBuilder.DropColumn(
                name: "sending_locked_at",
                schema: "mail",
                table: "mailboxes");
        }
    }
}
