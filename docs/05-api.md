# 05 — API

Base path `/api/v1`. Bearer access token issued by BlueID (audience `bluemail-api`). Swagger (non-production):
`/swagger/v1/swagger.json`, title "BlueMail API".

## Envelopes

Success: `{ "success": true, "data": …, "message": "", "errors": [] }`

Error (`application/problem+json`, RFC 9457 plus a stable code):

```json
{ "type": "https://bluemail.dev/errors/permission_denied", "title": "Bạn không có quyền thực hiện thao tác này.",
  "status": 403, "detail": null, "code": "permission_denied",
  "errors": [ { "field": "email", "code": "invalid_email", "message": "…" } ], "traceId": "…", "success": false }
```

`title` and field `message` follow the caller's language (user setting → tenant default → `Accept-Language`);
clients should translate by `code`. Enum values are UPPER_SNAKE strings. Query strings containing U+0000 are
refused with `invalid_characters`; NUL characters in JSON string values are removed on input.

Admin lists: `{ items, total, page, pageSize }`, `pageSize` ≤ 200, ordered with a unique key last.

## Access rules

Every action declares one of: `[RequirePermission("mail.…")]`, `[AllowAnonymous]`, or `[SelfGuarded("reason")]`
(the handler only touches the caller's own resources). A scan test fails the build otherwise. Ids of other tenants
answer `404` (indistinguishable from "does not exist").

## Endpoints (Phase 1)

| Method | Path | Guard | Purpose |
|---|---|---|---|
| GET | `/health` | anonymous | Liveness |
| GET | `/health/ready` | anonymous | PostgreSQL, Valkey, S3 |
| GET | `/api/v1/me` | self | Profile, effective locale/time zone, permissions, tenant branding |
| GET | `/api/v1/mail/labels?mailboxId=` | self (via `IMailStore.OpenAsync`) | Labels with total/unread counts computed from rows (mail in Spam/Trash counts only there); used/quota bytes |
| GET | `/api/v1/mail/storage` | self | Outlook "Storage": used/quota bytes, bytes and message count per label, the 20 largest messages |
| POST / PUT / DELETE | `/api/v1/mail/labels[/{id}]?mailboxId=` | self | Create (`{ name, parentId?, colorBg?, colorText? }`), rename/recolour, delete a user label (messages keep their other labels) |
| GET | `/api/v1/mail/conversations?mailboxId=&labelId=&view=all&threads=true&unreadOnly=&cursor=&limit=&sort=date\|from\|subject\|size&asc=` | self | Cursor page of conversations (key: latest message time + id); `total` exact; `view=all` = everything except Spam/Trash; `labelId` too leaves out mail in Spam/Trash (unless that is the label, or the query looks there); other sorts only for lists of ≤ 10,000 matching messages (`sort` in the answer says which order was used). `threads=false`: every row is one message, `messageId` says which (act on it with `messageIds`); `threadId` is its conversation |
| GET | `/api/v1/mail/threads/{id}` | self | Messages of a conversation with attachments (signed `downloadUrl`/`viewUrl`; none for infected files) and signed `rawUrl` |
| GET | `/api/v1/mail/messages/{id}/body?showImages=` | self | `htmlDocument` (HtmlSanitizer + CSP document for an iframe sandbox), `text`, remote-image state, `zipUrl` |
| GET | `/api/v1/mail/messages/{id}/original` | self | Raw headers (first 512 KB) + stored SPF/DKIM/DMARC/ARC results |
| POST | `/api/v1/mail/messages/{id}/office-view` | self | `{ part }` → `{ actionUrl, accessToken, accessTokenTtl }`: open an Office attachment read-only in BlueOffice (docs/16); 404 `office_view_unavailable` when `BM_OFFICE_URL` is unset, the discovery has no view action for the type or is unreachable. Thread attachments carry `officeView` |
| POST | `/api/v1/mail/messages/{id}/save-to-drive` | self | `{ parts: [partPath, …] }` (1–50) → `{ folderUrl, files: [{ part, fileId, name }] }`: saves attachments into the person's BlueDrive folder "Email attachments" (docs/16 D1) with a token BlueID exchanges for the person's (scope `drive.write`). Every file is read first (404 `attachment_not_found`, 403 `attachment_infected`, 400 `drive_file_too_large` > 512 MB) so a refusal sends nothing. 404 `drive_unavailable` when `BM_DRIVE_API_URL`/`BM_DRIVE_RESOURCE` are unset; 403 `drive_not_allowed` when BlueID refuses the exchange; Drive's codes become `drive_quota_exceeded` (409), `drive_file_type_blocked`, `drive_not_licensed` (403), anything else 502 `drive_unavailable`. `GET /api/v1/me` carries `driveSave` |
| POST | `/api/v1/mail/uploads/from-drive` | self | `{ fileId, name }` → an upload (`{ id, fileName, contentType, length, scanStatus }`) with a copy of a BlueDrive file (docs/16 D3 "Attach a copy"; ≤ 150 MB else 400 `drive_file_too_large`); errors as `save-to-drive`. `GET /api/v1/me` carries `driveWebUrl` (Drive's picker, D2) |
| GET | `/api/v1/wopi/jwks` | anonymous | BlueMail's public signing keys (ES256) for the tokens it issues to other Blue products |
| GET | `/api/v1/wopi/files/{fileId}`, `…/contents` | WOPI token + proof | Read-only WOPI host for BlueOffice: CheckFileInfo, GetFile. `access_token` (JWT, `aud=blueoffice`, `fid`) and the `X-WOPI-Proof` of the discovery key are required; mailbox access is checked again; anything else → 401 |
| POST | `/api/v1/mail/messages/{id}/trust-images` | self | "Always display images from this sender" |
| GET | `/api/v1/mail/mailboxes` | self | Mailboxes the user can open: own first, then shared ones granted with read; `canSendAs`, `canSendOnBehalf`. The web passes the chosen id as `mailboxId` to every mail endpoint |
| GET | `/api/v1/mail/messages/{id}/invite?mailboxId=` | self | Meeting invitation in the message (text/calendar alternative or .ics file): summary, start/end (UTC), organizer, attendees (≤ 50 shown + count), `canRespond`, `myResponse`; `null` when there is none |
| GET | `/api/v1/mail/link-preview?url=` | self (public pages only) | Outlook link preview: `{ url, title, description, site }` of a public http/https page on port 80/443 (Open Graph, then `<title>`/description), or `null` when it is blocked (internal address), missing, not HTML or has no title; other schemes/ports: 400 `link_preview_url` |
| POST | `/api/v1/mail/messages/{id}/invite/respond?mailboxId=` | self (Write + SendAs) | `{ response: ACCEPTED\|TENTATIVE\|DECLINED, sendReply?, comment?, proposedStart?, proposedEnd?, occurrenceDate? }`: stored per (mailbox, UID); iTIP REPLY (RFC 5546) to the organizer, copy in Sent. With proposed times: a COUNTER (TENTATIVE/DECLINED only); for a series `occurrenceDate` (yyyy-MM-dd, the meeting's day in the user's time zone, as the web app shows it) is required, the COUNTER carries RECURRENCE-ID and the answer to the series is not changed |
| POST | `/api/v1/mail/actions?mailboxId=` | self | `{ action, threadIds?, messageIds?, labelId?, fromLabelId? }`; actions: markRead, markUnread, star, unstar, important, notImportant, archive, moveToInbox, trash, untrash, spam, notSpam, addLabel, removeLabel, moveTo, deleteForever (Trash/Spam only), mute, unmute; ≤ 500 items per call. For `threadIds`, untrash / notSpam / deleteForever touch only the messages in Trash / Spam, and moveTo those of the list named by `fromLabelId` (without it: out of Inbox, Trash and Spam); spam / reportPhishing leave out sent mail, drafts and deleted messages. Trash, spam and deleteForever cancel the scheduled send of a message; it is a draft again |
| GET | `/api/v1/mail/changes?mailboxId=&sinceModseq=` | self | Incremental sync: changed messages (flags, labels), removed ids, `highestModseq`; `tooOld` when > 2000 changes (reload lists) |
| GET | `/api/v1/me/brand-logo` | self | The organisation's logo (branding `logoUrl`) through `SafeHttpFetcher`; 404 `logo_not_found` |
| GET | `/api/v1/smime` | self | S/MIME (D44): `enabled` (policy `smime`), `identities` (the person's digital IDs: subject, issuer, addresses, validity, thumbprint, `isDefault`), `certificates` (collected from signed mail) |
| POST | `/api/v1/smime/identities` | self | multipart `file` (.pfx/.p12) + `password`; the key is stored encrypted under the tenant key. 400 `smime_file_unreadable`, `smime_no_private_key`, `smime_key_unsupported`, `smime_expired`, `smime_not_for_email`, `smime_address_mismatch`; 409 `smime_already_imported`; 403 `smime_disabled` |
| POST / DELETE | `/api/v1/smime/identities/{id}/default`, `/api/v1/smime/identities/{id}` | self | Use for signing / remove (404 `smime_identity_not_found`) |
| DELETE | `/api/v1/smime/certificates/{id}` | self | Remove a collected certificate (404 `smime_certificate_not_found`) |
| POST | `/api/v1/smime/recipients` | self | `{ addresses }` → `[{ address, canEncrypt }]` (colleague's default ID or a collected certificate) |
| GET | `/api/v1/me/offline` | self | Offline mail (D32): `allowed`, the AES-256 key for this session (base64; null when not allowed) and the session name the browser keeps its copy under |
| GET | `/api/v1/mail/offline/package?days=7\|30\|90&cursor=&threadIds=` | self | Offline mail (D32): up to 25 conversations (summary, thread, bodies without remote images) from the last `days`, or exactly `threadIds`; `nextCursor`, `highestModseq`. 403 `offline_disabled` when the policy `offline_mail` is off |
| GET | `/api/v1/mail/p/{token}` | signed URL (re-checks mailbox access) | Attachment / inline part / `.eml` / ZIP of attachments; `nosniff`, sandbox CSP, `Content-Disposition` |
| GET | `/api/v1/mail/img/{token}` | signed URL | Image proxy: only URLs BlueMail signed; http/https ports 80/443, public addresses only (checked per connection and redirect), image types without SVG, ≤ 10 MB, cached 6 h, no cookies/referrer |
| WS | `/hubs/mail` (SignalR, `access_token` query) | bearer, session re-validated on `Subscribe(mailboxId?)` | Event `mailboxChanged { mailboxId, modseq, kind }`; the client then calls `/mail/changes` |
| GET | `/api/v1/mail/compose/from-options` | self | Addresses the caller may send from (own, aliases, shared mailboxes with send-as) |
| GET | `/api/v1/mail/compose/from-message/{id}?mode=reply\|replyAll\|forward` | self | Prefilled draft state: recipients, Re:/Fwd:, In-Reply-To/References, quoted original, forwarded files |
| GET | `/api/v1/mail/compose/suggest?q=` | self | Recipient suggestions (users, groups, shared mailboxes of the tenant; recent correspondents) |
| POST | `/api/v1/mail/drafts` | self | `{ draftId?, version?, state }` autosave; stores a new RFC 5322 version in Drafts; 409 `draft_changed` on a stale version |
| GET / DELETE | `/api/v1/mail/drafts/{id}`, `GET /api/v1/mail/drafts/by-message/{messageId}` | self | Open / discard a draft |
| POST | `/api/v1/mail/drafts/{id}/send` | self | `{ scheduleAt?, archive?, undoSeconds (5/10/20/30) }`; 409 `already_sending`, 403 `from_not_allowed`, 400 `no_recipients`, `too_many_recipients`, `invalid_recipient`, `attachment_infected`, `upload_incomplete`; S/MIME (draft `smimeSign`/`smimeEncrypt`, else the settings `smimeSignAll`/`smimeEncryptAll`): 400 `smime_disabled`, `smime_no_certificate`, `smime_certificate_address`, `smime_recipient_without_certificate` (the title names the address) |
| | (same) | | 429 `daily_send_limit` (the organisation's daily recipients, BUG-122). Draft `driveLinks` `[{ id, name, webUrl, role: view\|edit }]` (≤ 20, kept only while the link is in the text): recipients get access through BlueDrive's `grant` once the send is accepted (docs/16 D3; undo keeps it); the answer's `driveShares` `[{ fileId, fileName, email, outcome: granted\|link_only\|refused, reason? }]` tells who cannot open the files. The mail goes either way |
| POST | `/api/v1/mail/outgoing/{id}/cancel` | self | Undo / cancel a scheduled send; returns the draft id; 409 `too_late_to_undo` |
| GET | `/api/v1/mail/outgoing` | self | Pending sends (undo window, scheduled, submitting) |
| GET / POST / DELETE | `/api/v1/mail/signatures[/{id}]`, `/api/v1/mail/templates[/{id}]` | self | Signatures (defaults for new/reply) and templates; HTML sanitized on save |
| OPTIONS / POST / HEAD / PATCH / DELETE | `/api/v1/uploads[/{id}]` | self | tus 1.0 resumable upload (`Upload-Length`, `Upload-Metadata`, `Upload-Offset`, `application/offset+octet-stream`, chunk ≤ 8 MiB); scanned on completion |
| GET | `/api/v1/uploads/{id}/content` | self | Uploaded image for the editor preview |
| GET | `/api/v1/files/{token}` | link token (hashed in DB, 30 days, counted) | Download of a file sent as a link (> 25 MB) |
| GET | `/api/v1/mail/conversations?…&q=` | self | `q`: Gmail operator query (PROMPT 6.7); 400 `search_<reason>` (unbalanced_parenthesis, invalid_date, date_range_reversed, …) with the position |
| GET / POST / PUT / DELETE | `/api/v1/mail/filters[/{id}]`, `PUT /api/v1/mail/filters/order` | self | Filters: `{ criteria (query), actions { skipInbox, markRead, star, labelIds, forwardTo (verified only), trash, neverSpam, important ALWAYS/NEVER, category }, isEnabled }` |
| GET | `/api/v1/mail/filters/matches?q=` | self | How many messages a query matches now (preview, max 5000) |
| POST / GET | `/api/v1/mail/filters/{id}/apply`, `/api/v1/mail/filter-jobs/{id}` | self | Apply to existing mail in the background; progress `{ status, total, done }` |
| GET / POST | `/api/v1/mail/filters/export`, `/api/v1/mail/filters/import` (multipart `file`) | self | Gmail mailFilters.xml; import reports entries it could not take |
| GET / POST / DELETE | `/api/v1/mail/blocked[/{id}]` | self | Blocked addresses or domains (`@shop.vn` or `shop.vn`) |
| GET / POST / DELETE | `/api/v1/mail/safe-senders[/{id}]` | self | Safe senders (Outlook Junk options): never moved to Spam unless blocked, DMARC failed or the verdict is final; adding one removes it from the blocked list and vice versa |
| GET / PUT | `/api/v1/mail/vacation` | self | Auto reply `{ enabled, startAt, endAt, subject, html, onlyContacts, onlyOrganization }` |
| GET / POST / DELETE | `/api/v1/mail/forwarding[/{id}]`, `POST …/{id}/verify { code }`, `PUT /api/v1/mail/forwarding/active { id?, keepCopy }` | self | Forwarding addresses: a 6-digit code is mailed to the address (24 h, 5 tries); one active automatic forward |
| POST | `/api/v1/mail/actions` `action: snooze \| unsnooze` (`snoozeUntil`), `mute` | self | Snooze (one active per conversation, DB rule; new mail wakes it); mute also archives |
| GET | `/api/v1/mail/snoozed` | self | Active snoozes with their time |
| POST | `/api/v1/mail/messages/{id}/read-receipt?mailboxId=` | self (Write + SendAs) | `{ send, automatic? }` → `{ outcome: SENT \| DECLINED \| ALREADY }`: MDN (RFC 8098, multipart/report) with a null envelope sender; `$MDNSent` (RFC 3503) is set first so only one receipt goes out; refused for Spam and for messages that ask nothing |
| POST | `/api/v1/mail/messages/{id}/unsubscribe` | self | `{ outcome: DONE \| OPEN_URL, url }`: RFC 8058 one-click POST (only with DKIM pass), else mailto:, else the page |
| POST | `/api/v1/mail/messages/{id}/recall` | self | Outlook "Recall This Message" on a message this mailbox sent through BlueMail: unread copies in the same organisation are expunged (holds still apply); `{ recipients: [{ address, outcome: RECALLED \| PARTLY \| READ \| EXTERNAL \| GONE \| FAILED }] }`; 400 `recall_not_sent_here` otherwise |
| GET / PUT | `/api/v1/me/settings`, `PUT /api/v1/me/profile` | self | Account settings (normalised server-side) and profile (name, locale, time zone, clock, week start) |
| GET / POST / PUT | `/api/v1/contacts[/{id}]`, `POST /api/v1/contacts/delete` | self | Contacts (`?q=&groupId=&other=`): emails/phones with labels, org, title, notes |
| GET / PUT / DELETE | `/api/v1/contacts/{id}/photo` | self | JPEG/PNG ≤ 1 MB (checked by magic bytes), encrypted in S3 |
| GET / POST / PUT / DELETE | `/api/v1/contacts/groups[/{id}]` | self | Contact groups |
| POST / GET | `/api/v1/contacts/import` (multipart vCard/CSV), `/api/v1/contacts/export?format=vcf\|csv` | self | Import merges cards whose address is known |
| POST | `/api/v1/contacts/merge-duplicates` | self | Merges contacts sharing an address |
| GET | `/api/v1/contacts/directory?q=` | self (tenant) | Users, groups, shared mailboxes (hidden people left out) |
| PUT | `/api/v1/admin/directory/{userId}` | `mail.admin.users.edit` | `{ hidden }` |
| GET / POST / DELETE | `/api/v1/admin/category-rules[/{id}]` | `mail.admin.policy.edit` | Inbox category rules (system defaults read-only) |
| GET | `/api/v1/account/sessions` | self | Signed-in devices |
| DELETE | `/api/v1/account/sessions/{id}` | self | Sign a device out (immediate) |
| GET | `/api/v1/admin/users?search=&page=&pageSize=` | `mail.admin.users.view` | Users of the caller's tenant |
| POST | `/api/v1/admin/users` | `mail.admin.users.edit` | `{ email, displayName, password, isTenantAdmin, quotaBytes }` — user must change password at first sign-in |
| PUT | `/api/v1/admin/users/{id}/status` | `mail.admin.users.edit` | `{ status: ACTIVE \| SUSPENDED }` — suspension revokes sessions and held tokens at once |
| GET | `/api/v1/admin/tenants` | `mail.platform.tenants.view` | All tenants (platform administrators) |
| POST | `/api/v1/admin/tenants` | `mail.platform.tenants.edit` | Create tenant + primary domain + first tenant admin |
| PUT | `/api/v1/admin/tenants/{id}/status` | `mail.platform.tenants.edit` | Suspend / reactivate a customer tenant |
| POST | `/api/v1/mail/actions` `action: spam \| notSpam \| reportPhishing` | self | Moves the messages and teaches the user's and the tenant's Bayes model (once per message; changing one's mind moves the lesson). `reportPhishing` also delivers a copy (original attached) to the tenant's phishing report mailbox |
| GET / PUT | `/api/v1/admin/spam/settings` | `mail.admin.spam.edit` | `{ spamThreshold (1–30), rejectThreshold (> spam), greylisting, suspiciousAttachments: SPAM \| QUARANTINE \| REJECT, phishingReportAddress (a mailbox of the tenant) }`; GET also lists block lists with licence notes |
| PUT | `/api/v1/admin/spam/lists/{id}` | `mail.admin.spam.edit` | `{ enabled }` — turn a DNS block list on/off for the tenant (all off by default, docs/00 Z4) |
| GET | `/api/v1/admin/quarantine?status=HELD\|RELEASED\|DELETED&page=&pageSize=` | `mail.admin.quarantine.view` | Held messages with reason, score and rule report |
| POST / DELETE | `/api/v1/admin/quarantine/{id}/release`, `/api/v1/admin/quarantine/{id}` | `mail.admin.quarantine.edit` | Release to the recipients' Inbox (exactly once; 409 `quarantine_already_decided`) or discard; audited |

### Administration console (Phase 9)

| Method | Path | Guard | Purpose |
|---|---|---|---|
| GET / POST | `/api/v1/admin/domains` | `mail.admin.domains.view` / `.edit` | List; add `{ domain, aliasOfDomainId? }` (IDN accepted, stored lower-case; 409 `domain_exists`) |
| GET | `/api/v1/admin/domains/{id}/records?check=` | `mail.admin.domains.view` | Records to publish (verification TXT, MX, SPF, DKIM per key, DMARC, MTA-STS + host, TLS-RPT, autoconfig/autodiscover, SRV) with state `OK \| MISSING \| WRONG \| UNKNOWN` and what DNS holds; `check=true` asks DNS now and verifies the domain the first time its TXT is seen |
| DELETE | `/api/v1/admin/domains/{id}` | `mail.admin.domains.edit` | Only when no address, group or alias domain uses it (409 `domain_in_use`); never the primary domain |
| PUT | `/api/v1/admin/domains/{id}/catch-all` | `mail.admin.domains.edit` | `{ target }` — a mailbox of the tenant, or null to reject unknown addresses |
| POST | `/api/v1/admin/domains/{id}/dkim/rotate` | `mail.admin.domains.edit` | New PENDING key; becomes ACTIVE when its record is in DNS, the old one RETIRING for 7 days (409 while a rotation is pending) |
| GET | `/.well-known/mta-sts.txt` (Host `mta-sts.<domain>`) | anonymous | RFC 8461 policy for verified domains only: `mode: enforce` once MX and MTA-STS records check out, `testing` before; `mx:` the platform MX |
| GET / PUT | `/api/v1/admin/users/{id}` | `mail.admin.users.view` / `.edit` | Details (aliases, quota use, last 20 sign-ins); update name, admin flag, quota, org unit, IMAP access |
| POST | `/api/v1/admin/users/{id}/reset-password` | `mail.admin.users.edit` | Returns a 16-character temporary password; the user must change it; sessions revoked |
| POST / DELETE | `/api/v1/admin/users/{id}/aliases[/{email}]` | `mail.admin.users.edit` | Alias on a verified tenant domain (409 `email_taken`) |
| PUT | `/api/v1/admin/users/{id}/address` | `mail.admin.users.edit` | `{ email }` — new primary address; the old one stays as alias |
| DELETE | `/api/v1/admin/users/{id}?transferTo=` | `mail.admin.users.edit` | Delete; with `transferTo` the mail is copied into that user's mailbox first (returns the number of messages) |
| POST | `/api/v1/admin/users/import/parse` | `mail.admin.users.edit` | multipart CSV (request ≤ 5 MB, en/vi headers, UTF-8 with or without BOM) → rows |
| POST | `/api/v1/admin/users/import` | `mail.admin.users.edit` | `{ rows, commit }` — ≤ 5000 rows; validates every row (`errors: [{ row, field, code }]`); creates nothing while any row is wrong; returns generated passwords once |
| GET | `/api/v1/admin/org-units` | `mail.admin.users.view` | Org units with user counts |
| GET / POST / PUT / DELETE | `/api/v1/admin/groups[/{id}]` | `mail.admin.groups.edit` | `{ email, name, description, whoCanPost: ANYONE \| DOMAIN \| MEMBERS \| MANAGERS, allowExternal, moderated }` |
| POST / DELETE | `/api/v1/admin/groups/{id}/members[/{memberId}]` | `mail.admin.groups.edit` | `{ email, role: MEMBER \| MANAGER \| OWNER }`; outside addresses only when `allowExternal` |
| GET / POST | `/api/v1/admin/shared-mailboxes` | `mail.admin.groups.edit` | Shared mailboxes with members; create `{ email, name }` |
| PUT | `/api/v1/admin/shared-mailboxes/{id}/members` | `mail.admin.groups.edit` | `{ userId, canRead, canSendAs, canSendOnBehalf }` (all false removes) |
| GET / POST / PUT / DELETE | `/api/v1/admin/rooms[/{id}]` | `mail.admin.groups.edit` | Meeting rooms `{ name, email, capacity, location, disabled }`; the address must be free and on a tenant domain; delete releases bookings |
| GET | `/api/v1/admin/policies?orgUnitId=` | `mail.admin.policy.edit` | Every policy key with type, default, tenant value and org-unit value (docs/00 D20) |
| PUT | `/api/v1/admin/policies/{key}` | `mail.admin.policy.edit` | `{ orgUnitId?, value }` — typed (`int`, `bool`, `list`, `text`); `null` removes the override; 404 unknown key |
| GET / POST / PUT / DELETE | `/api/v1/admin/routing-rules[/{id}]` | `mail.admin.policy.edit` | `{ name, direction: INBOUND \| OUTBOUND, condition { senderContains, recipientContains, subjectContains, hasAttachment }, action { type: BCC \| REDIRECT \| REJECT \| QUARANTINE, address }, isEnabled }`; outbound only BCC/REJECT |
| GET | `/api/v1/admin/trace?sender=&recipient=&messageId=&from=&to=&page=` | `mail.admin.trace.view` | Mail log rows |
| GET | `/api/v1/admin/trace/{id}` | `mail.admin.trace.view` | Row + where it was stored (labels, SPF/DKIM/DMARC, spam report) + outbound queue rows |
| GET | `/api/v1/admin/queue?status=PENDING\|QUEUED\|DEFERRED\|BOUNCED\|ALL&domain=&page=` | `mail.admin.trace.view` | Outbound recipients |
| POST | `/api/v1/admin/queue/retry`, `/api/v1/admin/queue/cancel` | `mail.admin.queue.edit` | `{ ids }` — retry now / cancel (status CANCELLED); audited |
| GET / DELETE | `/api/v1/admin/suppressions[/{id}]?search=` | `mail.admin.trace.view` / `mail.admin.queue.edit` | Suppressed recipients; remove to send again |
| GET | `/api/v1/admin/health?days=` | `mail.admin.trace.view` | Delivered/bounced/complaints, per-domain delivery rate, sending IPs (`BM_OUTBOUND_IPS`) on enabled block lists |
| GET | `/api/v1/admin/reports/{kind}?from=&to=` | `mail.admin.reports.view` | `MAIL_BY_DAY`, `SPAM_RATE`, `STORAGE_BY_USER`, `USERS_WITHOUT_2FA`: columns + rows (≤ 50 000, `truncated`) |
| GET | `/api/v1/admin/reports/{kind}/xlsx` | `mail.admin.reports.view` | Same report as XLSX (own writer); first lines state the filter and whether the export is complete |
| GET / PUT | `/api/v1/admin/tenants/{id}` | `mail.platform.tenants.view` / `.edit` | Details with usage (users, storage, mail in/out 30 days, domains); update plan, limits, locale, time zone, `suspendTemporary` (450 instead of 550 while suspended) |
| GET | `/api/v1/admin/tenants/{id}/users?search=` | `mail.platform.tenants.edit` | Users of a customer, for support sign-in |
| POST | `/api/v1/admin/tenants/{id}/support-signin` | `mail.platform.tenants.edit` | `{ userId, reason }` → one-time link (10 min) to `BlueID /account/support`; session lasts 1 h, carries the actor, audited, tenant admins mailed |

## BlueAdmin admin contract (`/blueadmin/v1`, docs/00 D42, docs/15)

BlueAdmin's product admin contract 1.0. Only the admin center's tokens: delegated with scope `mail.admin` (such a token opens nothing
else, 403 `insufficient_scope`), or its application token with role `AdminCenter.Read` (status reads only). Every answer carries
`BlueAdmin-Contract: 1.0`; errors are `{ success, data, message, errors: [{ code, field, message }] }` with texts in `Accept-Language`.

| Method | Path | Permission | Notes |
|---|---|---|---|
| GET | `/blueadmin/v1/health` | `mail.admin.center.status` (also the application token) | `status` (worst) and components `web`, `smtpInbound`, `smtpSubmission`, `delivery`, `imap`: `OPERATIONAL \| DEGRADED \| INTERRUPTED` from heartbeats in Valkey |
| GET | `/blueadmin/v1/summary` | `mail.admin.center.status` (also the application token) | `metrics` (`mailboxes`, `sharedMailboxes`, `rooms`, `storageUsed`) and `actions` (`MAIL_DOMAIN_*_MISSING`, `MAIL_MAILBOX_NEARLY_FULL`, `MAIL_OUTBOUND_QUEUE_STUCK`, `MAIL_EXTERNAL_FORWARDING_ON`) |
| GET | `/blueadmin/v1/domains/{domain}/records?check=` | `mail.admin.center.view` | The domain page's records in the contract's shape; `check=true` asks DNS (a check under 60 s old is reused); 404 `domain_not_found` |
| GET | `/blueadmin/v1/users/{sub}/card` | `mail.admin.center.view` | BlueMail's card of a person, shared mailbox or room (field descriptors, `ETag`); 404 `user_not_found` |
| PATCH | `/blueadmin/v1/users/{sub}/card` | `mail.admin.center.edit` | Like settings: `If-Match`, all or none (`field_unknown`, `field_read_only`, `field_invalid`) |
| GET | `/blueadmin/v1/users/{sub}/provisioning` | `mail.admin.center.view` | `state` (`NOT_LICENSED`, `PENDING`, `PROVISIONED`, `DISABLED`, `DELETED`), `since`, `detail` |
| GET | `/blueadmin/v1/users/{sub}/offboarding` | `mail.admin.center.view` | Leaver steps: `signOutEverywhere`, `removeFromSharedAccess`, `forwardTo` (`address` sub, `keepCopy`), `autoReply` (`message`), `exportMailbox` |
| POST | `/blueadmin/v1/users/{sub}/offboarding` | `mail.admin.center.edit` | `{steps, dryRun, requestId}`; preview (`WOULD_SUCCEED`/`WOULD_FAIL`/`SKIPPED`), or run once per `requestId` (24 h replay); 200, or 202 with `operation`; 400 `step_not_found`, or `validation_failed` with fields `<step>.<parameter>` |
| GET | `/blueadmin/v1/operations/{id}` | `mail.admin.center.view` | A long step's state (`RUNNING`+`progress`, `SUCCEEDED`, `FAILED`, `PARTIAL`), kept 7 days; 404 `operation_not_found` |
| GET | `/blueadmin/v1/settings` | `mail.admin.center.view` | The organisation's settings as field descriptors, `ETag` header + `etag`; `editable` false for support sessions and readers |
| PATCH | `/blueadmin/v1/settings` | `mail.admin.center.edit` | `If-Match` required (412 `if_match_required` / `etag_mismatch`); `{values:{…}}` all or none (`field_unknown`, `field_invalid`); answers the new document |
| GET | `/blueadmin/v1/reports` | `mail.admin.center.status` (also the application token) | The reports: `activeUsers`, `mailActivity`, `mailboxUsage`, `adoption` (D7/D30: per person the days they sent mail, only people with at least one), with periods and columns |
| GET | `/blueadmin/v1/reports/{name}?period=&top=&cursor=&format=csv` | `mail.admin.center.status` (also the application token) | Rows of the period (UTC days to yesterday); `format=csv` downloads every row; 404 `report_not_found`, 400 `period_unsupported` |
| POST | `/blueadmin/v1/notifications/mail` | `mail.admin.center.notify` (the admin center's application token only) | Contract 9.1: `{ from: { address, name? }, to[1..100], subject ≤ 200 (one line), text ≤ 100 000 }` → 202 `{ id }`; sent from a verified domain of the tenant with a published DKIM key (else 422 `sender_domain_not_allowed`, field `from.address`), `Auto-Submitted: auto-generated`, null envelope sender, each recipient alone; 400 `validation_failed` with fields; 429 `rate_limited` (tenant outbound daily limit, else 10 000 recipients a day); audit `notification.mail.send` with actor app |
| GET | `/blueadmin/v1/audit?from=&to=&actor=&action=&target=&q=&top=&cursor=` | `mail.admin.center.audit` (also `Mail.ComplianceReader`) | The tenant's audit rows, newest first; `from`/`to` required, ≤ 90 days (`range_too_large`); `details` flat, no secrets |
| GET | `/api/v1/admin/users/by-sub/{sub}` | `mail.admin.users.view` | The BlueMail id of the person with this BlueID sub (the admin center's links); 404 `user_not_found` |
| GET | `/blueadmin/v1/contacts?search=&cursor=&top=` | `mail.admin.center.view` | P-MAIL-12 organisation mail contacts: `items` (`id`, `displayName`, `email`, `givenName`, `familyName`, `company`, `jobTitle`, `phone`, `hiddenFromDirectory`, `createdAt`, `etag`), `nextCursor`; `search` matches name (accents ignored), address, company; `top` 1–500 (default 100) |
| GET | `/blueadmin/v1/contacts/{id}` | `mail.admin.center.view` | One contact, `ETag`; 404 `contact_not_found` |
| POST | `/blueadmin/v1/contacts` | `mail.admin.center.edit` | `{ displayName, email, givenName?, familyName?, company?, jobTitle?, phone?, hiddenFromDirectory? }` → 201 with the contact. 400 `validation_failed` (`field_unknown`/`field_required`/`field_invalid`), `email_invalid`, `email_internal_domain` (one of the tenant's domains); 409 `contact_email_taken` (a person, alias, group, shared mailbox, room or contact of the tenant). Audit `contact.create` |
| PATCH / DELETE | `/blueadmin/v1/contacts/{id}` | `mail.admin.center.edit` | PATCH: the fields to change (null clears an optional one), `If-Match` required (412 `if_match_required`/`etag_mismatch`), same errors as POST; DELETE removes it. Audit `contact.update` (changed fields only) / `contact.delete`. Contacts not hidden are in `/api/v1/contacts/directory` (kind `CONTACT`) and the recipient suggestions (kind `orgContact`) |
| GET | `/blueadmin/v1/links` | self (only pages the caller's BlueMail permissions open) | `admin_center`, `user_settings` (`urlTemplate` with `{sub}`), `import`, `security`, `reports` |

## BlueID (OIDC)

Issuer `BM_IDENTITY_URL/`. Endpoints `/connect/authorize`, `/connect/token`, `/connect/logout`, `/connect/userinfo`,
discovery `/.well-known/openid-configuration`. Client `bluemail-web`: public, authorization code + PKCE (S256)
required, scopes `openid email profile offline_access bluemail-api`. Access tokens 15 min, refresh tokens 14 days;
each refresh re-checks the session. CORS only for `BM_WEB_URL`. Pages: `/account/login`, `/account/login-2fa`,
`/account/change-password`, `/account/2fa`.

### Compliance and migration (Phase 10)

| Method | Path | Guard | Purpose |
|---|---|---|---|
| POST | `/api/v1/me/imports/test` | self | `{ host, port, tls: IMPLICIT \| STARTTLS, username, password }` → `{ ok, error, folders, messages, gmail }`; nothing stored |
| POST | `/api/v1/me/imports` | self | Start an IMAP import into the caller's mailbox (409 `import_running`; 400 `import_port_not_allowed` / `import_host_not_allowed`) |
| POST | `/api/v1/me/imports/file` | self | `{ uploadId }` of a finished tus upload: `.mbox`/`.mbx`, `.eml` or `.zip` of `.eml` |
| GET | `/api/v1/me/imports` | self | Jobs with counters (`imported`, `skipped`, `failed`), current folder, error code |
| GET | `/api/v1/me/imports/{id}/errors.csv` | owner, requester or `mail.admin.migration.edit` | Problems per message (CSV, formulas neutralised) |
| POST | `/api/v1/me/imports/{id}/cancel` | same | Cancel; the stored password is dropped |
| POST | `/api/v1/admin/imports` | `mail.admin.migration.edit` | `{ userId, source }` import for another user |
| POST | `/api/v1/admin/imports/batch` | `mail.admin.migration.edit` | multipart CSV (email, host, port, tls, username, password); all rows checked first, nothing starts while one is wrong |
| GET | `/api/v1/admin/imports?batchId=` | `mail.admin.migration.edit` | All imports of the tenant |
| GET / POST | `/api/v1/admin/migration/connections` | `mail.admin.migration.edit` | D45 connections: `{ kind: M365 \| GOOGLE, name, directoryId?, clientId?, secret?, secretExpiresAt?, serviceAccountKey? }`; the answer never contains the secret (`hasSecret`, `secretExpiresAt`, `check`, `etag`). 409 `migration_connection_name_taken`; 400 `field_invalid` (GUIDs, key JSON) |
| PUT / DELETE | `/api/v1/admin/migration/connections/{id}` | `mail.admin.migration.edit` | Change (empty secret keeps the stored one); delete (409 `migration_connection_in_use` while batches use it) |
| DELETE | `/api/v1/admin/migration/connections/{id}/secret` | `mail.admin.migration.edit` | Forget the secret |
| POST | `/api/v1/admin/migration/connections/{id}/check` | `mail.admin.migration.edit` | `{ testAddress? }` signs in and tries to read (users, and with a test address mail/calendar/contacts/rules); copies nothing |
| GET / POST | `/api/v1/admin/migration/batches` | `mail.admin.migration.edit` | Batches; create `{ connectionId, name, workloads: [MAIL, CALENDAR, CONTACTS, RULES, SIGNATURES], users: [{ source, target }], start?, mailSince? }` (`mailSince`: only mail received at or after it, not in the future; calendar, contacts and rules are not limited; ≤ 2000 people; `target` = primary address or alias; field errors `migration_target_not_found`, `duplicate_in_batch`) |
| GET | `/api/v1/admin/migration/batches/{id}` | `mail.admin.migration.edit` | Batch + per person: job status, counts, `report` (`workloads`, `unmapped`, `unmappedTotal`) |
| POST | `/api/v1/admin/migration/batches/{id}/run` \| `/cancel` | `mail.admin.migration.edit` | Run again (only what is new/changed; `busy` = people with an import still running) / cancel the running jobs |
| DELETE | `/api/v1/admin/migration/batches/{id}` | `mail.admin.migration.edit` | P-MAIL-14: delete a batch (its people list and report); moved items and the import jobs stay. 409 `migration_batch_running` while a job is queued or running. Audit `migration.batch.delete`. A connection can be deleted once no batch uses it |
| GET | `/api/v1/admin/migration/batches/{id}/jobs/{jobId}/errors.csv` | `mail.admin.migration.edit` | Mail items that failed for one person |
| GET / POST / PATCH / DELETE | `/blueadmin/v1/migration/...` | `mail.admin.center.view` / `.edit` | P-MAIL-13: the same set for BlueAdmin (lists `{ items, nextCursor }`, POST → 201, PATCH connection with `If-Match`, audit `migration.*`) |
| GET / POST | `/api/v1/admin/compliance/holds` | `mail.admin.compliance.view` / `.edit` | Legal holds; create `{ name, scope: USER \| ORG_UNIT \| QUERY, userId?, orgUnitId?, query?, reason? }` (audited) |
| POST | `/api/v1/admin/compliance/holds/{id}/release` | `mail.admin.compliance.edit` | Release (409 `hold_released`) |
| GET / POST / PUT / DELETE | `/api/v1/admin/compliance/retention[/{id}]` | view / edit | `{ name, action: DELETE_AFTER \| KEEP_MIN, days, query?, orgUnitId?, isEnabled }` (KEEP_MIN without query) |
| POST | `/api/v1/admin/compliance/ediscovery/search` | `mail.admin.compliance.view` | `{ query, mailboxIds? }` over all mailboxes incl. Spam, Trash and deleted-but-kept mail: first 100 + count (≤ 10 000); audited |
| POST | `/api/v1/admin/compliance/ediscovery/export` | `mail.admin.compliance.edit` | `{ query, mailboxIds?, format: MBOX \| EML }` → background export with `manifest.csv` (SHA-256 per message); audited |
| POST | `/api/v1/admin/compliance/users/{id}/export` | `mail.admin.compliance.edit` | All data of one user (access request) |
| GET | `/api/v1/admin/compliance/exports` | `mail.admin.compliance.view` | Exports of the tenant made by administrators |
| POST / GET | `/api/v1/me/export`, `/api/v1/me/exports` | self | "Download my data": mbox per label + `contacts.vcf` + `settings.json` |
| POST | `/api/v1/exports/{id}/link` | requester only | Signed download link, 2 h; audited |
| GET | `/api/v1/exports/d/{token}` | signed token | The ZIP (requester still active, export not expired: 7 days) |
| POST | `/api/v1/admin/tenants/{id}/export` | `mail.platform.tenants.edit` | Whole tenant: every user and shared mailbox, `users.csv`, `domains.txt` |

### Mail programs (Phase 11)

| Method | Path | Guard | Purpose |
|---|---|---|---|
| GET / POST | `/api/v1/me/app-passwords` | self | List; create `{ name }` → `{ id, password, imapHost, imapPort, smtpHost, smtpPort }` (password shown once; ≤ 20 per user) |
| DELETE | `/api/v1/me/app-passwords/{id}` | self | Revoke; open IMAP connections using it are closed at once |
| GET | `/.well-known/autoconfig/mail/config-v1.1.xml?emailaddress=`, `/mail/config-v1.1.xml` | anonymous | Thunderbird autoconfig (IMAP 993 SSL, SMTP 465 SSL) |
| POST | `/autodiscover/autodiscover.xml` | anonymous | Outlook autodiscover (POX 2006a) |

Protocols: IMAP `imap.<platform>` 993 (TLS) / 143 (STARTTLS required before LOGIN); SMTP submission `smtp.<platform>` 465 (TLS) /
587 (STARTTLS, AUTH only after TLS). AUTH: PLAIN, LOGIN, XOAUTH2, OAUTHBEARER (BlueID access token).

### Sending at scale and confidential mode (Phase 12)

| Method | Path | Guard | Purpose |
|---|---|---|---|
| GET | `/api/v1/admin/sending-locks` | `mail.admin.users.edit` | Users whose sending is paused (reason, last-24h sent / hard bounces / complaints) |
| DELETE | `/api/v1/admin/sending-locks/{userId}` | `mail.admin.users.edit` | Allow sending again (audited) |
| GET / POST | `/api/v1/admin/platform/ip-pools` | `mail.platform.tenants.view` / `.edit` | Pools with their IPs (PTR state, warm-up day and cap, sent today); create/update `{ id?, name, kind: TRIAL\|SHARED\|DEDICATED, isDefault }` |
| POST | `/api/v1/admin/platform/sending-ips` | `mail.platform.tenants.edit` | Add/update `{ id?, poolId, address, helo, enabled, startWarmup }` |
| GET | `/api/v1/admin/platform/tls-reports?days=` | `mail.platform.tenants.view` | TLS outcomes per destination domain and policy |
| PUT | `/api/v1/admin/tenants/{id}/ip-pool` | `mail.platform.tenants.edit` | `{ poolId }` (null = default pool) |
| GET | `/api/v1/confidential/{token}` | anonymous (token) | Subject, sender, expiry, whether a code is needed, masked recipient |
| POST | `/api/v1/confidential/{token}/code` | anonymous (token) | Mail a 6-digit code to the recipient (one a minute; 409 `confidential_code_wait`) |
| POST | `/api/v1/confidential/{token}/open` | anonymous (token + code) | `{ code }` → sanitized HTML document, text, file links (30 min) |
| GET | `/api/v1/confidential/{token}/files/{part}?e=&s=` | anonymous (signed link) | One attachment |
| GET | `/api/v1/mail/confidential?rfcMessageId=` | self | Sender's status: expiry, revoked, recipients with open counts |
| PUT | `/api/v1/mail/confidential/{id}/revoked` | self | `{ revoked }` withdraw / restore access |

Draft state gains `confidential: { expiresDays: 1|7|30|90|365, requireCode }`. Sending while paused fails with
`sending_locked` (web) or `550 5.7.1` (SMTP submission).

## Calendar

| Method | Path | Guard | Notes |
|---|---|---|---|
| GET | `/api/v1/calendar/events?from=&to=` | self | Occurrences overlapping the window (≤ 400 days); recurring events expanded (RRULE DAILY/WEEKLY/MONTHLY/YEARLY, EXDATE) in their own zone; declined and cancelled ones left out |
| GET / PUT | `/api/v1/calendar/feed` | self | Published calendar: `{ detail: BUSY\|FULL\|null }` makes a new secret link (shown once; the old one stops) or removes it |
| GET | `/api/v1/calendar/feed/{token}.ics` | anonymous (secret link) | ICS (METHOD:PUBLISH) from 30 days back to a year ahead; BUSY = times as "Busy"; never guests |
| GET / PUT | `/api/v1/calendar/shares` | self | `mine` (who sees my calendar) and `withMe`; PUT `{ email, permission: VIEW\|EDIT\|NONE }` (same organisation). Events endpoints take `owner=` for a shared calendar (VIEW reads; EDIT also writes, except meetings with guests) |
| POST | `/api/v1/calendar/events/{id}/forward` | self | Forward a meeting `{ addresses }` (≤ 20): organizer adds guests; a guest invites them and the organizer gets a forward notification |
| GET | `/api/v1/calendar/rooms` | self (own organisation) | Rooms in use (Room Finder); invite a room's address to book it: it answers ACCEPTED or DECLINED when the event is saved |
| GET | `/api/v1/calendar/lunar?from=&to=` | self (computed, no user data) | Vietnamese lunar dates `{ date, day, month, leap }` of each day in [from, to] (yyyy-MM-dd, at most 62 days; otherwise `calendar_window`) |
| GET | `/api/v1/calendar/freebusy?address=&address=&from=&to=` | self (own organisation) | Busy intervals (merged, no titles) of up to 20 addresses over ≤ 31 days; `known: false` for addresses outside the organisation; rooms are busy when booked |
| POST | `/api/v1/calendar/events` | self | `{ summary, location?, description?, start, end, allDay, timeZone?, recurrenceRule?, attendees?: [{ name?, address }], reminderMinutes?, color? }`; guests get an iMIP REQUEST |
| PUT | `/api/v1/calendar/events/{id}` | self | Same body; SEQUENCE + 1, guests get the update, removed guests a CANCEL. For an invitation from someone else only reminder and colour change |
| DELETE | `/api/v1/calendar/events/{id}?occurrence=` | self | Whole event (guests get CANCEL) or one occurrence (EXDATE, guests get the updated series) |

## Tasks

| Method | Path | Guard | Notes |
|---|---|---|---|
| GET | `/api/v1/tasks?view=my\|important\|planned\|completed` | self | Open tasks (important first, then by due date), important, with a due date, completed (latest 500) |
| POST | `/api/v1/tasks` | self | `{ title, notes?, dueDate? (YYYY-MM-DD), important, completed, messageId? }`; with `messageId` (own mailbox) the subject is the default title and the task links to the conversation; ≤ 2,000 open tasks |
| PUT / DELETE | `/api/v1/tasks/{id}` | self | Change (same body, no messageId) or delete |

| POST | `/api/v1/tasks/{id}/assign` `{ email }` | self | Assign an open, unassigned task to a colleague of the same organisation; their copy completes yours |
| GET | `/api/v1/calendar/export.ics?from=&to=&detail=BUSY\|FULL` | self | "E-mail Calendar": my events of at most 62 days as an ICS file (no attendees) |
| GET | `/api/v1/contacts/shares` | self | Who may read my contacts (`mine`), whose I may open (`withMe`) |
| PUT | `/api/v1/contacts/shares` `{ email, shared }` | self | Share my contacts read-only with a colleague of the organisation, or stop |
| GET | `/api/v1/contacts?owner=` | self | A colleague's shared contacts (read only; not shared = 404) |
| PUT | `/api/v1/tasks/{id}` `reminderAt` | self | Task reminder time (UTC); null clears it |
