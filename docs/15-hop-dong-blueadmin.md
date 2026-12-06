# 15 — Hợp đồng quản trị của BlueAdmin (`/blueadmin/v1`)

BlueAdmin là trung tâm quản trị chung của bộ Blue (như admin.microsoft.com). Nó gọi mỗi sản phẩm theo **hợp đồng quản trị sản phẩm**
(BlueAdmin `docs/05-hop-dong-quan-tri.md`, bản 1.0) và gửi BlueMail các yêu cầu trong BlueAdmin `docs/yeu-cau/P-mail.md`. Quyết định
về thẻ và quyền: docs/00 D42.

- Địa chỉ dev (`baseUrl` cho BlueAdmin): `http://localhost:5080` (`scripts/dev-run.sh api`). Bản thật: địa chỉ API công khai.
- `resource` ở BlueID: `https://api.mail.blue.test` (dev). Phiên bản hợp đồng đã cài: **1.0** (tiêu đề `BlueAdmin-Contract`).
- Phép thử phía BlueMail: `tests/BlueMail.IntegrationTests/AdminCenterTests.cs`. Phép thử hợp đồng phía BlueAdmin:
  `BA_CONTRACT_MAIL_BASEURL=http://localhost:5080` + thẻ của quản trị viên dev (`tests/BlueAdmin.ContractTests`).

## Tiến độ

| Mã | Nội dung | Trạng thái | Ghi chú |
|---|---|---|---|
| P-MAIL-01 | Thẻ `mail.admin` / `AdminCenter.Read`, quyền, tiêu đề phiên bản, khuôn lỗi | Đã cài (1.0, 2026-12-06) | `Mail.Admin`, `Mail.PlatformAdmin` hoặc `GLOBAL_ADMIN`; thẻ `mail.admin` không mở API thường (D42) |
| P-MAIL-02 | `GET /summary` | Đã cài (1.0, 2026-12-06) | Chỉ số: hộp thư, hộp thư dùng chung, phòng, dung lượng (giới hạn của tenant nếu có). Việc cần làm: `MAIL_DOMAIN_{MX,SPF,DKIM,DMARC}_MISSING` theo lần kiểm DNS gần nhất (tên miền mang thư; bí danh chỉ MX), `MAIL_MAILBOX_NEARLY_FULL` (> 90 %), `MAIL_OUTBOUND_QUEUE_STUCK` (chờ > 1 giờ), `MAIL_EXTERNAL_FORWARDING_ON` |
| P-MAIL-03 | `GET /health` | Đã cài (1.0, 2026-12-06) | `web`, `smtpInbound`, `smtpSubmission`, `delivery`, `imap`; không có CalDAV/CardDAV |
| P-MAIL-04 | `GET\|PATCH /users/{sub}/card`, `/provisioning` | Đã cài (1.0, 2026-12-06) | Người: `quotaBytes`, `mailPrograms` (IMAP + SMTP), `forwardingAddress`/`forwardingKeepCopy` (quản trị viên đặt thì không cần mã xác nhận, như Exchange; ra ngoài tổ chức theo chính sách), `autoReplyEnabled`/`autoReplyMessage` sửa được; `storageUsed`, `aliases` (ở BlueID), `legalHolds` chỉ đọc. Hộp thư dùng chung: `quotaBytes`, `fullAccess`/`sendAs`/`sendOnBehalf` (`users`; đổi xong phiên của người bị đổi quyền bị huỷ). Phòng: chỉ đọc; BlueMail không có quyền đặt phòng riêng (ai trong tổ chức cũng đặt được). `sub` chưa có trong bản sao danh bạ: thẻ → 404 `user_not_found`, `provisioning` → `PENDING` (sự kiện BlueID có thể chưa tới). Một dòng nhật ký `card.update` mỗi lần ghi |
| P-MAIL-05 | `GET\|POST /users/{sub}/offboarding` | Chờ | |
| P-MAIL-06 | `GET /domains/{domain}/records` | Đã cài (1.0, 2026-12-06) | Cùng kế hoạch với trang Tên miền của BlueMail (`DomainRecordPlanner`); `check=true` dùng lại lần kiểm < 60 giây. Tên miền BlueID nói không mang thư (D39 `INTERNAL_RELAY`): chỉ SPF/DKIM/DMARC, không bắt buộc. `id`: `mx`, `spf`, `dkim.<selector>`, `dmarc`, `mtaSts`, `mtaStsHost`, `tlsRpt`, `autoconfig`, `autodiscover`, `srvSubmission`, `srvImaps` |
| P-MAIL-07 | `GET /reports`, `/reports/{name}` | Đã cài (1.0, 2026-12-06) | `activeUsers` (DAILY), `mailActivity` (DAILY, gửi/nhận theo người nhận), `mailboxUsage` (PER_USER, hiện tại, lớn nhất trước, có con trỏ). Kỳ `D7/D30/D90/D180`, ngày UTC, đến hết hôm qua; ngày không có số liệu → 0. `format=csv`: UTF-8 có BOM, dòng đầu là nhãn cột theo `Accept-Language`, người = địa chỉ thư, chặn công thức bảng tính. Hoạt động bắt đầu đếm từ bản này (D42) |
| P-MAIL-08 | `GET\|PATCH /settings` | Đã cài (1.0, 2026-12-06) | `security`: `externalForwarding`, `externalSenderBanner`, `offlineMail` (tag `security`); `limits`: `maxMessageSizeMb`; `newMailboxes`: `defaultQuotaBytes` (tròn MB), `mailProgramsForNewUsers` (IMAP + SMTP; BlueMail không có công tắc SMTP riêng); `branding`: `logoUrl` (https), `accentColor` (tag `branding`). Chỗ đọc: chính sách (`PolicyService`), `NewMailboxes` khi tạo hộp thư, đầu trang web (`BrandMark`, logo qua `/api/v1/me/brand-logo` bằng `SafeHttpFetcher`). Một dòng nhật ký `settings.update` cho mỗi lần ghi |
| P-MAIL-09 | `GET /audit` | Đã cài (1.0, 2026-12-06) | Nhật ký kiểm toán của BlueMail (chuỗi băm, `audit.audit_logs`) của tenant; `actionLabel` theo `mail.center.audit.<action>` (mã chưa có nhãn → chính mã); `details` = trường đơn của giá trị mới, bỏ khoá có `password/secret/token/key/hash/code/body/content`, ≤ 200 ký tự. Quyền: quản trị thư, quản trị toàn cục, `Mail.ComplianceReader` |
| P-MAIL-10 | `GET /links` | Đã cài (1.0, 2026-12-06) | `admin_center`, `user_settings` (`/admin/users?user={sub}`), `import`, `security`, `reports` — chỉ những trang người gọi mở được trong trang quản trị của BlueMail |
| P-MAIL-11 | `GET /operations/{id}` | Chờ | |
