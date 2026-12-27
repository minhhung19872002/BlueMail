-- Run by restore.sh on the restored database, before BlueMail starts (BUG-1033).
-- What arrived after the backup is gone, and its folder UIDs and change numbers are given again to other mail. A mail program or an
-- offline copy that had seen them would show the wrong message or miss changes, so both must learn that the numbers start anew.

-- RFC 3501 2.3.1.1: UIDs given again need a greater UIDVALIDITY than any used before (values are seconds of the clock).
UPDATE mail.labels SET uid_validity = greatest(uid_validity, extract(epoch FROM now())::bigint) + 1;

-- A new series of change numbers: PgMailStore.ModseqSeries (1000000000) apart. A copy that asks from an older series is made again.
UPDATE mail.mailboxes SET highest_modseq = (highest_modseq / 1000000000 + 1) * 1000000000;
