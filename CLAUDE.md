# CLAUDE.md — working notes for BlueMail

Specification: `PROMPT_BlueMail_ClaudeCode.md` (authoritative; work phase by phase, section 13).
Decisions: `docs/00-quyet-dinh-ky-thuat.md`. Bugs (including our own): `docs/08-so-loi.md`.

## Ground rules (from the spec)
- BlueMail writes its own mail server. No MimeKit/MailKit/DnsClient/ClamAV/Stalwart/Postfix in production paths;
  third-party mail software only as **test references**.
- Only .NET BCL crypto (`System.Security.Cryptography`, `SslStream`). No Ed25519 signing.
- Every mailbox write goes through `IMailStore`. Every business table has `tenant_id`.
- No stubs, no TODOs, no hard-coded UI strings (en + vi resource files). Server processes run InvariantCulture.
- "Only one …" rules are DB unique constraints; concurrency tests must be truly parallel.
- Code/comments/commits in English. Commit per phase: `phase-N: …`, push to `origin main`
  (https://github.com/minhhung19872002/BlueMail).

## Dev environment
- Docker network `10.77.0.0/24`, IP plan in docs/00 Z1 and `scripts/dev-gen-zones.py`.
- Windows/Git Bash: prefix docker exec commands that contain absolute container paths with `MSYS_NO_PATHCONV=1`.
- Host ports (localhost only): PostgreSQL 55432, S3 53900, Valkey 56379, DNS 55353.
- Dev credentials: `deploy/.env.dev` (not secret). Dev DKIM keys: `deploy/dev/dkim/` (test domains only).
- Heredocs with many quotes can trip the shell safety check; write files with the Write tool instead.

## Layout (Phase 1)
- `src/BlueMail.Domain` entities · `Infrastructure` (EF context, migrations, security, audit, localisation JSON)
  · `MailStore` (IMailStore, the only writer of mail.*) · `Application` (MediatR features, provisioning, seeder,
  web plumbing) · `Api` (sign-in is the shared BlueID's, docs/13; the API migrates the database at start).
- DI: every process `AddBlueMailApplicationCore()`; only the API `AddBlueMailApiFeatures()` (needs ICurrentUser).
- Migrations: generated ones + hand-written `MailStorePartitionedTables` (partitioned tables, triggers). Never edit a
  committed migration. `dotnet ef migrations add <Name> -p src/BlueMail.Infrastructure -s src/BlueMail.Infrastructure -o Persistence/Migrations`.
- Stop host-run dev processes before `dotnet build/test` (they lock bin/). Integration tests need Docker. Stopping the
  `dev-run.sh` shell leaves the `BlueMail.Api`/`BlueMail.Imap` processes running: kill them by image name
  (PowerShell `Get-CimInstance Win32_Process -Filter "Name='BlueMail.Api.exe'"`; matching on CommandLine also kills your own shell).
- Server strings: `src/BlueMail.Infrastructure/Localization/Resources/{en,vi}.json`; web: `web/src/i18n/locales`.
- New endpoint: add `[RequirePermission]` or `[SelfGuarded("why")]`; new package: list it in docs/09.
- Python heredocs: never put `\r\n` / `\n` escapes for C# strings inside them (they become real newlines); use the Edit tool.

## Own libraries (Phase 2)
- `BlueMail.Mime`, `BlueMail.Dns`, `BlueMail.Dkim`, `BlueMail.Scanner`: standalone (BCL only), each with a README of
  RFC coverage. Reference checks live in `tests/BlueMail.InteropTests` and run tools in the `tools` container
  (`tests/interop/*.py`); outputs go to `tests/interop/out/` (git-ignored).
- New corpus message: add it to `tests/BlueMail.Corpus/generate.py`, regenerate, run `MimeCorpusTests`; record any
  intended difference with a reason in `python-differences.json`.
- Interop tests run `docker compose` (ClamAV comparison): export `BM_BLUEID_KEY_FILE`/`BM_BLUEID_CA_FILE` first, as for every compose command (BUG-134).
- Fuzz finds a crash: keep the saved input (`tests/interop/out/fuzz`), write a red unit test, fix, log in docs/08.
- Never write EICAR or other AV-test files to the host disk (Windows Defender deletes them); stream them into containers.

## Mail flow (Phase 3)
- `BlueMail.Protocols.Smtp`: `SmtpServerSession` (state machine, no I/O, `ISmtpHandler` hooks) + `SmtpTransport`
  (stream framing, DATA/BDAT to temp files, STARTTLS). Reused by submission (Phase 4).
- `BlueMail.Mx` runs in the dev compose (`mx`, 10.77.0.25, image `bluemail/server:dev`, `command: [mx]`); rebuild it
  after code changes: `docker compose … up -d --build mx`. It needs a migrated DB (start the API once).
- `PgMailStore.DeliverAsync`: S3 first (chunked AES-GCM per tenant, `ChunkedAead`), then one PG transaction, then
  the Valkey event `bm:mbx:<mailbox>`. Only `MessageFacts.Extract` decides what is indexed.
- A loop over recipients/mailboxes/tenants isolates each item (BUG-494..510): catch per item, go on, then count or tell; nothing after a
  committed delivery may fail it. Test with `stack.RefuseWritesAsync(mailbox)`; the MX has integration tests in `MxDeliveryTests`.
- Integration tests start Garage too (StackFixture); the Garage image has no shell: wait on log lines, not port probes.
- Acceptance: `sh scripts/dev-phase3-check.sh` (uses `tests/interop/mx_checks.py`). Needs BlueID dev up: with BlueID away the MX answers
  unknown addresses 450 (try later, BUG-115), so the 550 and pipelining checks fail.

## Web reading (Phase 4)
- Store reads/actions in `PgMailStore` (MailReading.cs, MailActions.cs): one modseq per action, new UIDs for added
  labels, label_changes rows for every (label, UID) - keep this when adding actions (IMAP depends on it).
  label_changes is pruned hourly (`PruneLabelChangesAsync`, BUG-324): FLAGS and unused ADDED rows after 1 h, REMOVED after 30 days or
  past 20 000 per folder with a PRUNED mark; a new reader of the table must cope with that (IMAP falls back to "every missing UID").
  User labels are bounded (`MaxLabels`, `MaxLabelDepth`, BUG-175): a new path that creates labels handles `LabelLimitException`.
- Content the browser loads without the bearer token goes through `SignedUrls` (`/api/v1/mail/p|img/{token}`).
- Hub calls have no ICurrentUser: validate the session from `Context.User` (BUG-022).
- Sample mail: `scripts/dev-seed-mail.py`; doitac.test senders must go via its Postfix (DMARC p=reject).
- Check UI at 375 px with screenshots, not only measurements (BUG-023, BUG-024).

## Sending (Phase 5)
- Send path: draft (mail.drafts + a real message in DRAFTS) -> mail.outgoing (UNDO_WINDOW/SCHEDULED, unique per draft)
  -> `OutgoingDispatcher` (in BlueMail.Outbound) -> Sent copy + internal delivery + mta.outbound_* -> `DeliveryWorker`.
  Every dispatcher step is idempotent by the fixed Message-ID; keep it that way.
- Raw SQL via `SqlQuery<T>`: column aliases must be snake_case (naming convention applies, BUG-030).
- Outbound runs in the dev compose (`outbound`, 10.77.0.26); rebuild with mx. Dev DKIM keys are imported by
  the API's sample seeding (BM_DEV_DKIM_DIR, tests only until docs/13 B6). In the doitac container OpenDKIM signs and dkimpy-milter verifies (BUG-027).
- Start `dev-run.sh api` and `imap` one after the other: two `dotnet run` builds at once lock shared obj/ files.
- Docker's embedded DNS answers PTR of container IPs with container names; ask CoreDNS (@10.77.0.53) in checks.
- Dev keys in git are intentional (docs/00 D12).

## Antispam (Phase 6)
- `BlueMail.Antispam` (BCL only): Tokenizer, Bayes (Robinson-Fisher), `SpamRules.Score`. New rule code -> add en/vi text in
  `web/src/i18n/locales` `spam.rule.<CODE>` (a unit test checks). DB side in `Application/Features/Antispam`; MX side `MxSpamFilter`.
- After changing rules run `SpamQualityTests` (2-fold CV on `tests/BlueMail.SpamCorpus/corpus.jsonl`); false positives must stay 0.
- Acceptance: `sh scripts/dev-phase6-check.sh` (rebuild mx first). Keep the phishing sample below the reject threshold (15).

## Search and rules (Phase 7)
- Query language: `BlueMail.MailStore/Search` (parser → `SearchSql` for search, `SearchMatcher` for filters). A new operator needs
  both evaluators and a case in `RulesTests.Search_in_sql_and_the_filter_matcher_agree…`; new parser error codes go into
  `SearchParser.ErrorCodes` + `error.search_<code>` translations.
- Mailbox rules run in `MailboxRules` from both MX and the dispatcher's internal delivery; forwards/vacation go out via `SystemMail`.
- Acceptance: `sh scripts/dev-phase7-check.sh` (rebuild mx + outbound first).
- A vite dev server may already be running on 5173 (BM_WEB_URL); reuse it instead of starting a second one on another port.
  If a page goes blank after a script rewrote files ("does not provide an export", lazy element resolves to undefined),
  vite cached a half-written file: `touch` the files and reload.

## Organising (Phase 8)
- Tabs/importance: `InboxOrganizer` (rules only, docs/00 D17), called from `MailboxRules.PlanAsync`; filters run after and win.
- Snooze: `SnoozeService` + `MailMaintenanceWorker` (API process; also empties Trash/Spam after 30 days via `PgMailStore.PurgeTrashAndSpamAsync`).
- User settings: `mail.user_settings` JSON normalised by `MailSettings.Normalize`; web reads them via `useSettings()` (settingsApi.ts).
- Keyboard shortcuts: `shortcuts.ts` (keys) + `ShortcutHost`/`useShortcuts` (components register the commands they own).

## Administration (Phase 9)
- Admin API in `Application/Features/Admin/{Domains,Users,Directory,Policies,Operations,Tenants}`; web console `/admin/:section`
  (`modules/admin/AdminConsole.tsx`, one tab per permission; `adminApi.ts`).
- Policies: add a key to `PolicyKeys` and read it where it acts (`PolicyService`); `Every_policy_key_has_a_reader` enforces it.
- Domain records come from `DomainRecordPlanner` (customer domains include `_spf.<platform>`); keep `scripts/dev-gen-zones.py`
  matching it, then `docker restart bluemail-dev-dns-1`. Integration tests use `stack.Dns` (`FakeDomainDns`) for DNS answers.
- Platform administrators: BlueID `bid_admin_roles` PLATFORM_ADMIN + MAIL_ADMIN (docs/13 R8, D49; internal role `Mail.PlatformAdmin`); in tests the sample platform admin gets both in its token.

## Compliance and migration (Phase 10)
- `BlueMail.Protocols.Imap`: shared reader/parser + import client (Phase 11 adds the server on the same parser). Interop:
  `tests/interop/imap_source.py` fills nguon@doitac.test on the dev Dovecot (127.0.0.1:55993, pinned cert deploy/dev/postfix/tls).
  Integration tests that import need the dev compose running (doitac + tools).
- Permanent delete = `PgMailStore.ExpungeSql` only: it hides always and expunges only when not held and past KEEP_MIN (docs/00 D22).
  Never add another `expunged_at = now()` path; a change of hold scope calls `RecomputeHoldCountsAsync`.
- Import/export jobs use the lease pattern like FilterJobWorker; workers are singletons (tests call `RunOnceAsync`/`HousekeepingAsync`).
- Python's mailbox appends to existing files: delete outputs before writing in interop tests.
- Cloud migration (D45): `Features/Migration/Cloud` (CloudHttp = token + GET-only same-origin client, CloudSources = Graph/Google
  readers, CloudMapping = pure mapping, CloudRun = the `ImportRun` part for M365/GOOGLE jobs). Non-mail items are idempotent through
  `migration.migrated_items` (source key + version); never create a second path that skips it. Tests use the fake servers in
  `CloudMigrationTests` (`CloudHttp.Handler`); no real Entra/Google app exists, never point it at the company tenant.

## Mail programs (Phase 11)
- `BlueMail.Submission` (compose `submission`, 10.77.0.27, host ports 55587/55465) and `BlueMail.Imap` (`imap`, 10.77.0.28,
  55143/55994) use the dev certificate `deploy/dev/tls` (SANs smtp/imap/mx.bluemail.test). Rebuild them with mx.
- Sign-in for both: `MailLoginService` (BlueID app passwords and BlueID tokens only, brute-force counters in Valkey; docs/13 3.5).
- IMAP session code: `src/BlueMail.Imap/ImapSession*.cs`; store queries `MailStore/ImapStore.cs`; writes only through
  `ApplyAsync`/`DeliverAsync`. After IMAP changes run `sh scripts/dev-phase11-check.sh` (imaptest must stay 0/460).
- SMTP AUTH lives in `SmtpServerSession` (pending SASL line state); MX passes no Authenticate and offers no AUTH.
- Limits per client (connections, guesses, API rate) key by `ClientNetwork.Of(ip)` (IPv6 /64, BUG-178); logs keep the real address.
- Group posting rules (`GroupPosting`) are asked by every way in: MX (with an authenticated identity), the dispatcher and submission (BUG-190).

## Sending at scale (Phase 12)
- DNSSEC: `BlueMail.Dns/Dnssec.cs` (validator), `Dane.cs`; outbound uses them unless `BM_DANE=off`. Dev zone doitac.test is
  signed by CoreDNS (`deploy/coredns/keys`, anchor in compose `BM_DNSSEC_ANCHORS`); keep `tests/interop/dnssec_check.py` agreeing.
- VERP/feedback: `Application/Features/Sending/Feedback.cs` (Verp, ReportParser, FeedbackProcessor, SenderReputation); MX accepts
  VERP addresses and `BM_FEEDBACK_ADDRESS` (default fbl@<platform>). IP pools/warm-up: `Outbound/SendingIps.cs`, `WarmupSchedule`.
- Confidential mode: `ConfidentialService` + `web/src/modules/mail/ConfidentialPage.tsx` (public route `/c/:token`).
- Acceptance: `sh scripts/dev-phase12-check.sh` (rebuild mx/outbound/submission first). Build the whole slnx before `docker compose build`.

## Finishing (Phase 13)
- Production stack: `deploy/docker-compose.yml` (worker = api image with `BM_ROLE=worker`; mail certs from the Caddy volume).
  Local trial: separate project name and ports (see docs/06 P13-09); stop it when done (Docker Desktop hangs with too many stacks).
- Perf: `tests/perf/fill.sql` / `cleanup.sql` (synthetic rows, dev only), `api_latency.py`, `smtp_load.py`, `imap_idle_load.py`.
  The conversation list has two paths (D30); keep `ConversationPagingTests` green when touching it.
- Backups: `scripts/backup.sh` / `restore.sh` (pg_dump + rclone); drill numbers in docs/03.
- E2E: BlueID dev up, dev stack up (api, vite on BM_WEB_URL), then `cd tests/e2e && npx playwright test` (installed Chrome; signs in
  through BlueID as its sample people admin@/emma.smith@/minh.jensen@, pins read by `blueid-pins.cjs`; 1366×768 + 375×812,
  checks no horizontal scrolling). Wait for the request you trigger (`waitForResponse`), not for a toast that may be an old one.
  Settings checkboxes/switches follow the saved settings: `click()` + wait for the PATCH, never `check()`. antd selects need
  `click({ force: true })`; wait for a drawer to be in the viewport before clicking in it; multi-select menus stay open after a
  choice (open them only when closed); scope list locators to the active `tabpanel`. Specs must undo what they change on the
  shared dev users (and clean leftovers of failed runs), so they can run again.
- Long fuzz: `BM_FUZZ_SECONDS=240 BM_FUZZ_ITERATIONS=100000000 dotnet test tests/BlueMail.FuzzTests`; replay saved inputs, then a red test.
  One target: `--filter "DisplayName~dns"` (no quotes in the value: the filter parser rejects them); "mime" also matches
  mime-headers and smime, so use `"DisplayName~mime&DisplayName!~headers&DisplayName!~smime"`; check with `--list-tests`.
  `BM_FUZZ_SEED=<n>` gives other mutations than the default seed (it found BUG-159).

## Outlook parity (after Phase 13)
- Feature list and gaps: `docs/11-so-sanh-outlook.md` (one row per Outlook option); left open on purpose:
  weather (an outside service gets the user's location).
- S/MIME (D44): `BlueMail.Smime` is the only project that references System.Security.Cryptography.Pkcs (the one exception to BCL-only
  crypto). Its class is `SmimeCms` (a class named `Smime` would be hidden by the namespace). Interop: `SmimeInteropTests` (OpenSSL).
  The S/MIME layer parts count as inline in `MessageFacts` (no paper clip). Signing/encrypting happens in the dispatcher (outbound
  container: rebuild it). E2E `smime.spec.ts` needs `BM_OPENSSL` (Git Bash: /mingw64/bin/openssl) and port 5173 (ask the BlueChat session).
  Certificates from outside: list extensions only via `SmimeCms.ExtensionsOf` (null = unreadable = use it for nothing, BUG-158).
- After delivery of meeting mail (`AwayDecliner.CheckAsync`, called from `MailboxRules` and `SystemMail`): `InviteTracker`
  records it in `mail.invite_messages` and trashes outdated invitations/answers when the user asked. Failures there are logged,
  never thrown: delivery must not depend on them. Bookings in mail (`ReservationImporter`) need DMARC pass and the user's option.
- Fetching outside pages: only `SafeHttpFetcher` (`FetchAsync` images, `FetchPageAsync` HTML heads); it checks every connection
  and redirect against internal addresses. Never add another HttpClient that follows user-given URLs; a client whose host comes
  from a stranger's DNS (MTA-STS, TLS-RPT rua) uses `SafeHttpFetcher.PublicOnlyHandler()` (BUG-152).
- Regexes over strangers' text (HTML, headers, display names): `RegexOptions.NonBacktracking` when the pattern scans to a
  delimiter (`<x[^>]*…`, `.*?</x>`); check a new one with 1 MB of hostile input (`Security/RegexTimeTests`, BUG-151).
- Proposals for one meeting of a series: COUNTER with RECURRENCE-ID; accepting splits the occurrence (UID `Invites.SplitUid`).
- Lunar dates: `LunarCalendar.ToLunar`/`ToSolar` (UTC+7); check new expectations against a new-moon table, not memory.
- Integration tests share one client IP: `StackFixture` sets `BM_API_RATE_PER_MINUTE` high (BUG-101). The IMAP import tests
  need the dev `doitac` and `tools` containers running (they get killed when the machine runs out of memory).
  When Windows reserves 55993 (`netsh int ipv4 show excludedportrange protocol=tcp`), forward another loopback port to
  10.77.0.30:993 and set `BM_TEST_DOITAC_IMAP_PORT` to it.
- New user setting: add it to `MailSettings` (+ `Normalize` for enums/lists, a unit test), `settingsApi.ts`, the settings page,
  en/vi strings; e2e specs restore the setting in `finally`.

- Offline mail (D32): `web/src/offline` (store.ts = encrypted IndexedDB copy, queue, local search; instance.ts hooks;
  OfflineBar syncs). Every web HTTP call goes through `api/client.ts`, which answers from the copy when offline: a new
  GET a page needs offline must be answered by `OfflineMail.read` (and a new write by `write`), with a case in
  store.test.ts. Server: `Features/Mail/Offline.cs` (key per session, package endpoint), policy `offline_mail`.
  Vite dev loads changed modules with `?t=`: `import("/src/...")` from a test gets a second instance, not the app's.

## BlueAdmin admin contract (docs/15, D42)
- `/blueadmin/v1` (`AdminCenterController`, handlers in `Application/Features/AdminCenter`): only the admin center's tokens (scope
  `mail.admin`, or app role `AdminCenter.Read` for health/summary/reports); `AdminCenterScopeGate` keeps `mail.admin` tokens out of
  everything else. Texts are server strings `mail.center.*` in the caller's Accept-Language (`AdminCenterContract.Culture`).
- Track each BlueAdmin request (P-MAIL-xx) in docs/15; a PATCH must have a reader of the value and an audit row (contract 3.4).
- App tiles (P-MAIL-18): `Features/Me/LauncherTiles.cs` (token exchange for BlueAdmin's `launcher.read`, cache per tenant, empty list on any
  failure). Dev: `BM_BLUEADMIN_URL=https://localhost:55443`, `BM_BLUEADMIN_RESOURCE=https://api.admin.blue.test`, `BM_BLUEADMIN_CA_FILE` = BlueAdmin's
  Caddy root (`docker cp blueadmin-caddy-1:/data/caddy/pki/authorities/local/root.crt`, outside the repo); real e2e `BM_E2E_BLUEADMIN=1 … specs/org-apps.spec.ts`.
  The API keeps tiles up to an hour: restart it after BlueAdmin's tiles change.
- Service status comes from `ServiceHeartbeat` (each mail process); a new server process registers `AddServiceHeartbeat`.

## BlueID (docs/13)
- Sign-in is BlueID's only (no `BM_IDENTITY`). Dev: BlueID dev on the host (`id.blue.test:54443`, BlueID docs/12); set
  `BM_BLUEID_KEY_FILE` (bluemail.key.pem, outside the repo) and `BM_BLUEID_CA_FILE` (Caddy root) for `dev-run.sh api|imap` and compose.
  Database `bluemail_blueid` (migrated by the API at start). Sample data (`BM_SEED_SAMPLE_DATA`) is for the integration tests only until B6.
- Restore needs `GITHUB_PACKAGES_TOKEN` (user env var; a shell opened before it was set must read it from the user environment).
- Integration tests: every sign-in is a token of `FakeBlueId` (`OidcLogin.LoginAsync`, `StackFixture.SignInNewPersonAsync`,
  `PushBlueIdEventAsync`); account commands answer 409 `managed_by_blueid`.
- E2E with the real BlueID dev: `BM_E2E_BLUEID=1 npx playwright test specs/blueid.spec.ts --project desktop` (API + `dev-run.sh imap`).
  Contract gaps go to docs/13 section 6 (R1-R9), never guessed.
- Dev checks on BlueID: BlueID dev `cd ../BlueID && sh scripts/dev-run.sh web` then `api`; `BM_BLUEID_KEY_FILE=D:/Source/BlueID/deploy/dev/products/bluemail.key.pem`,
  `BM_BLUEID_CA_FILE=D:/Source/_dev/blueid-dev-root.crt`; source `D:/Source/_dev/bluemail-dev-app-passwords.env` for phase 11/12.
- Permanent deletion (D40): `PersonalDataEraser` (BlueID `user.deleted` permanent / `tenant.deleted`); a new table with a user's own
  rows goes into its `PersonalTables`. Mail only via the store's expunge (holds keep what they hold).
- Domain mail routing (D39): `INTERNAL_RELAY` domains send addresses without a mailbox here out by MX; only `RecipientResolver` decides.
  The dev checks mark `doitac.test` (BlueID gives it to Acme) as relay.
