# BlueMail

BlueMail Business Email — Gmail-class business email for custom domains, sold as multi-tenant cloud
service and as on-premises install. BlueMail implements its **own mail server** (SMTP in/out, MIME, DNS,
DKIM/ARC, SPF/DMARC, spam filtering, mail store, IMAP) on .NET 10. See `PROMPT_BlueMail_ClaudeCode.md`
for the full specification.

## Status

| Phase | Scope | State |
|---|---|---|
| 0 | Test harness (CoreDNS, Postfix/OpenDKIM `doitac.test`, reference tools), decisions Z1–Z8, mail corpus | done |
| 1 | Foundation: solution, BlueID (OIDC, 2FA, sessions), tenants + isolation, hash-chained audit log, health, Serilog, mail store schema (modseq/UID, partitioned), React shell | done |
| 2 | Own libraries: BlueMail.Mime, BlueMail.Dns, BlueMail.Dkim (DKIM + ARC), BlueMail.Scanner (layers 1–6); verified against Python email, dnspython, dkimpy, OpenDKIM, Postfix and ClamAV; fuzzed | done |
| 3 | IMailStore + encrypted S3 store, threading, multilingual search; BlueMail.Mx (SMTP in, SPF/DKIM/DMARC/ARC, scanning, delivery) | done |
| 5 | Sending: compose (TipTap), drafts with autosave, resumable attachments (tus), signatures, templates, reply/forward, undo, schedule; BlueMail.Outbound (own SMTP client, DKIM, PostgreSQL queue with leases, MX/null MX, STARTTLS, MTA-STS, retries, DSN, suppression); internal delivery | done |
| 4 | Web reading: labels, conversation list (cursor paging), reading pane, sanitized HTML in a sandboxed iframe, image proxy, attachments (pdf.js, ZIP), single/bulk actions, SignalR live updates, incremental sync | done |
| 8 | Inbox tabs and importance by explainable rules, snooze, mute, unsubscribe (RFC 8058), contacts with groups, vCard/CSV import/export, merge, organisation directory; account settings on the server; Gmail-style keyboard shortcuts; Trash/Spam emptied after 30 days | done |
| 7 | Gmail-style search operators (own parser, parameterised SQL) and advanced search; server-side filters sharing the search tree (in-memory matcher with PostgreSQL folding), background apply, Gmail XML import/export; blocked senders; RFC 3834 vacation reply; verified forwarding with SRS, ARC sealing and loop protection | done |
| 6 | Spam filtering: own rules + Bayes (global/tenant/user, multilingual tokens) + reputation + optional DNSBL (off by default), per-tenant thresholds, in-session reject, quarantine, greylisting, learning from report buttons, phishing reports, "Why is this in Spam?"; Scanner layers 7 (MalwareBazaar hashes) and 8 (byte-pattern rules). Measured: 99.6 % spam caught, 0 % false positives | done |
| 9 | Administration console: domain wizard (records with live DNS check, verification, aliases, catch-all, DKIM rotation, MTA-STS policy), users (details, CSV import, aliases, address change, delete with transfer), groups with posting rules and external members, shared mailboxes, typed policies per org unit, routing rules, message trace, queue, suppressions, sending health, reports (XLSX, print to PDF), platform tenant management with audited support sign-in | done |
| 10 | Compliance: legal holds (user, department, query) and retention decided inside the delete statement, eDiscovery search and export with a SHA-256 manifest, user and tenant exports behind expiring signed links; own IMAP parser and client (checked against Dovecot and Python imaplib), IMAP / mbox / .eml import without duplicates, "download my data" | done (live Gmail/Outlook.com import awaits test accounts) |
| 11 | BlueMail.Submission (SMTP 465/587, AUTH PLAIN/LOGIN/XOAUTH2/OAUTHBEARER) and BlueMail.Imap (IMAP4rev1 + IDLE, UIDPLUS, MOVE, SPECIAL-USE, LIST-EXTENDED, CONDSTORE/QRESYNC, LITERAL+, NAMESPACE, ID, ENABLE, COMPRESS=DEFLATE; labels as folders); app passwords, immediate revocation, Thunderbird autoconfig and Outlook autodiscover. Dovecot imaptest: 0/460 base commands failed | done (Thunderbird and Outlook checked; iPhone Mail pending) |
| 12 | Sending at scale: IP pools with warm-up and PTR checks, VERP return paths, late bounces and ARF complaints through MX, abuse self-lock, TLS-RPT reports; DNSSEC validation in BlueMail.Dns (agrees with dnspython on real zones) and DANE for outgoing SMTP; confidential mode (links with expiry, mailed code, revocation). docs/07 | done (real Gmail/Outlook delivery skipped by the owner until the provider sets PTR) |
| 13 | Performance (inbox p95 99 ms and search p95 502 ms at 1M messages, 60 msg/s SMTP intake at p95 93 ms, 2,000 IMAP IDLE sessions), accessibility (Lighthouse 100), PWA, full production compose with worker split and sample mail over SMTP, backup/restore drill, long fuzzing, handover docs 01–04 | done (500 concurrent web users: 344 req/s, p95 301 ms, 0 errors) |
| OL | Outlook on the web parity (owner's request, docs/11): mail list (sort, filter, quick steps, sweep, clean up, follow-up flags, favorites, shared mailboxes, attach as item), calendar (invites, recurrence, scheduling assistant, sharing, publishing, groups, schedule view, e-mail calendar, reminders), To Do (smart lists, categories, assignment, reminders), contacts (sharing, mail merge, meeting / follow-up), importance and read receipts (MDN). Playwright e2e 24/24 at 1366×768 and 375×812 | done |

### Open items (need the owner)

| Item | What is missing |
|---|---|
| P10-12 | Live import from Gmail and Outlook.com: app passwords of test accounts |
| P11-11 | iPhone Mail run: a physical iPhone (Thunderbird and Outlook already pass) |
| P12-12 | Skipped by the owner: delivery to Gmail/Outlook.com from 14.225.83.93 waits for the provider's PTR record |

Last full run (2026-11-30): unit 934/934, integration 107/107, web 110/110, e2e 48/48 (+12 skipped on phones: ribbon, hover, right click and desktop-only flows).

## Quick start (development)

```sh
docker compose -f deploy/docker-compose.dev.yml --env-file deploy/.env.dev up -d --build dns postgres s3 valkey doitac tools
MSYS_NO_PATHCONV=1 sh scripts/s3-init.sh
MSYS_NO_PATHCONV=1 sh scripts/dev-phase0-check.sh
sh scripts/dev-run.sh identity     # once: migrates the database and seeds the sample tenants (Ctrl+C after start)
docker compose -f deploy/docker-compose.dev.yml --env-file deploy/.env.dev up -d --build mx   # mx.bluemail.test, 10.77.0.25
sh scripts/dev-phase3-check.sh     # receive mail through Postfix, swaks/smtplib checks, database verification
MSYS_NO_PATHCONV=1 docker exec bluemail-dev-tools-1 python /work/scripts/dev-seed-mail.py   # sample mail for lan@
```

Run the processes on the host against the dev containers:

```sh
sh scripts/dev-run.sh identity     # BlueID on http://localhost:5070
sh scripts/dev-run.sh api          # API on http://localhost:5080
cd web && npm install && npm run dev   # web on http://localhost:5173 (sample user lan@bluemail.test)
dotnet test BlueMail.slnx          # unit + integration (Docker required)
```

Production-like stack: `scripts/install.sh <web-host> <id-host> <mail-host> <internal|acme-email> <admin-email>`;
upgrades with `scripts/deploy.sh` (keeps the running and previous image sets).

Documentation lives in `docs/` (Vietnamese for internal technical notes; user/admin guides in English and
Vietnamese).
