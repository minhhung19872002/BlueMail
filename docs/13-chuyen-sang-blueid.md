# 13 — Chuyển BlueMail sang BlueID dùng chung

Trạng thái: **đã duyệt, đang làm** (duyệt 2026-11-30, quyết định docs/00 D36, D37).

Nguồn (chỉ tài liệu của BlueID, không đọc mã/CSDL, không sửa kho BlueID): `D:\Source\BlueID` @ `93e488b` —
`docs/05-hop-dong-tich-hop.md` (hợp đồng **1.18**, đặc biệt mục 13), `docs/11-huong-dan-tich-hop.md`,
`docs/12-moi-truong-phat-trien-cho-san-pham.md`, `samples/SampleProduct`.

## 1. Đích đến

BlueMail không còn tự quản danh tính. BlueID giữ: người dùng, tổ chức (tenant), tên miền và việc xác minh quyền sở hữu, địa chỉ,
bí danh, nhóm (kể cả nhóm phân phối), đơn vị tổ chức, mật khẩu, MFA, phiên, mật khẩu ứng dụng, giấy phép, vai trò — quản trị ở
**cổng BlueID**. BlueMail là **tài nguyên** `https://api.mail.blue.test` (dev) + **ứng dụng** `bluemail` (`private_key_jwt`), và chỉ
giữ phần riêng của thư: hộp thư (khoá = `sub`), hộp thư dùng chung, phòng, MX/SPF/DKIM/DMARC và khoá DKIM của mình, bật/tắt nhận thư
theo tên miền, chính sách thư, lưu giữ, mọi dữ liệu thư/lịch/danh bạ cá nhân. Trang quản trị BlueMail chỉ còn phần thư, có liên kết
sang cổng BlueID.

| Thông số dev | Giá trị |
|---|---|
| Issuer | `https://id.blue.test:54443/` (hosts `127.0.0.1 id.blue.test` — docs/04; tin riêng CA của Caddy dev, không tắt kiểm chứng chỉ) |
| Tài nguyên | `https://api.mail.blue.test` — `mail.read`, `mail.send`, `mail.settings`; `mail.standard`, `mail.premium`; `Mail.Admin`, `Mail.ComplianceReader` |
| Ứng dụng | `bluemail`; khoá sinh bằng `scripts/dev-product-key.py bluemail` (kho BlueID), khoá riêng để **ngoài** kho BlueMail (đường dẫn qua `BM_BLUEID_KEY_FILE`) |
| Tenant mẫu | `bluemail.test` (`admin@bluemail.test`), `acme.test` (`admin@acme.test`), mật khẩu `docs/12` mục 5 của BlueID |
| BlueID dev | chỉ 4 container `postgres valkey mail caddy`; BlueID web/api chạy trên máy; không bật keycloak, openldap, conformance |

## 2. Hiện trạng phải bỏ / đổi (khảo sát 2026-11-30)

- Dự án `src/BlueMail.Identity` (Razor đăng nhập, OIDC server, 2FA, đổi mật khẩu lần đầu, phiên hỗ trợ).
- Thực thể/bảng: `User` (mật khẩu, 2FA, locale, múi giờ…), `Tenant` (phần danh tính), `TenantDomain` (phần xác minh quyền sở hữu),
  `UserAlias`, `OrgUnit`, `Group`/`GroupMember`, `AppPassword`, `TwoFactor`, `Session`, `LoginEvent`, `SupportTicket`,
  `DataProtectionKey` của BlueID nhúng; schema `identity.*`.
- Quản trị: `Features/Admin/Users`, `Admin/Directory` (nhóm), `Admin/Tenants`, phần xác minh tên miền của `Admin/Domains`;
  `Features/Account/Sessions`; `Features/MailAccess/AppPasswords`.
- Xác thực: `Api/Auth/ApiAuthentication.cs` (khoá tĩnh, `bm_tenant/bm_sid/bm_stamp`, `ISessionValidator`), `MailLoginService`
  (IMAP/SMTP), web `oidc-client-ts` (SPA giữ thẻ), hub SignalR theo bearer; biến `BM_OIDC_*`; kênh Valkey `bm:invalidate-user`.
- Giữ: `BlueMail.Auth` (SPF/DMARC của thư), mọi phần thư.

## 3. Thiết kế

### 3.1. Chạy song song chỉ trong lúc chuyển
Cờ `BM_IDENTITY=embedded|blueid` chỉ có trong lúc chuyển và **đã gỡ ở B7 phần 2 (2026-11-30)**. **Không phát hành bản nào còn cờ.** B7 (gỡ
BlueID nhúng, bảng `identity.*`, biến cũ, cờ) là bắt buộc và là điều kiện xong việc.

### 3.2. Danh bạ, địa chỉ, tên miền
- **Người, nhóm, tên hiển thị, locale/múi giờ, quản lý, đơn vị**: đọc qua `IBlueIdDirectoryClient` có delta. Để các màn hình và
  thư hệ thống không gọi mạng mỗi lần, BlueMail giữ một **bản sao chỉ đọc** (schema `directory`), chỉ luồng đồng bộ delta (kích hoạt
  thêm bởi sự kiện `user.*`/`group.*`) ghi; không màn hình nào sửa nó; không phải nguồn sự thật (mất thì đồng bộ lại từ đầu).
- **Người nhận ở MX**: tra `GET /internal/v1/users/by-address` (người hoặc nhóm có thư; bí danh) với **đệm ngắn** (dương ~60 s,
  âm ~15 s, xoá đệm khi có sự kiện `user.updated`/`group.*`/`user.deleted`); nhóm phân phối mở rộng thành viên qua danh bạ.
- **Tên miền**: quyền sở hữu xác minh ở BlueID. BlueMail bật nhận thư cho tên miền khi có `tenant.domain_verified`, tắt khi
  `tenant.domain_removed` (và đồng bộ lại từ `GET /directory/v1/domains`); BlueMail chỉ giữ và kiểm MX/SPF/DKIM/DMARC, khoá DKIM.
- **Hộp thư dùng chung / phòng**: là tài khoản tài nguyên `SHARED_MAILBOX`/`ROOM` của BlueID (hợp đồng 1.19, R1), nên BlueID giữ
  địa chỉ, không trùng người/nhóm. BlueMail không tự tạo: chỉ đồng bộ danh bạ (`BlueIdDirectoryMirror`) tạo chúng; quản trị ở BlueMail
  chỉ đặt thành viên và quyền.

### 3.3. Web: BFF trong BlueMail.Api
Theo `docs/11` mục 4 và `samples/SampleProduct`: cookie phiên `__Host-` (dev qua `localhost` http: tên không tiền tố, ghi rõ trong
cấu hình), `HttpOnly`, `SameSite=Lax`; `AddOpenIdConnect` code + PKCE, `resource=https://api.mail.blue.test` ở authorize **và**
token, `private_key_jwt` (`typ client-authentication+jwt`) ở PAR/token, `claims` có `xms_cc=cp1`, `SaveTokens`; trình duyệt **không
bao giờ** giữ thẻ; chống CSRF cho mọi yêu cầu ghi; SignalR dùng cùng phiên cookie. API vẫn nhận access token BlueID cho máy khách
không phải trình duyệt. Dev: vite proxy `/signin-oidc`, `/signout-callback-oidc`, `/signin`, `/signout`, `/api`, `/hubs` tới API.

### 3.4. Sự kiện và thu hồi
`MapBlueIdEvents("/blueid/events")` + `IBlueIdEventHandler` **idempotent**; `IBlueIdRevocations`/`IBlueIdEventStore` dùng chung
(Valkey/PostgreSQL) cho api và worker; back-channel logout `/blueid/backchannel-logout`. Ngắt kết nối IMAP IDLE và SMTP nộp thư:
API phát lên kênh Valkey mới, `imap`/`submission` đóng kết nối của `sub`/`sid`/`appPasswordId`.

| Sự kiện | BlueMail làm |
|---|---|
| `user.license_changed` thêm `mail.standard`/`mail.premium` | tạo hộp thư (khoá `sub`) nếu chưa có; mở khoá nếu đang khoá |
| … gỡ hết SKU thư | khoá hộp thư (không xoá thư) |
| `user.disabled`, `user.deleted`, `user.sessions_revoked`, `user.credentials_changed` (password), `tenant.suspended` | thu hồi (gói), đóng phiên web, IMAP, SMTP nộp thư ngay |
| `user.credentials_changed` (`app_password_revoked`) | đóng kết nối dùng mật khẩu ứng dụng đó |
| `user.deleted` `permanent=true`, `tenant.deleted` | xoá dữ liệu theo lưu giữ/giữ pháp lý (`PersonalDataEraser`, docs/00 D40) |
| `user.created/updated`, `group.*` | đồng bộ delta ngay, xoá đệm by-address |
| `tenant.domain_verified` / `removed` | bật/tắt nhận thư cho tên miền |

### 3.5. IMAP/SMTP
`IBlueIdAppPasswords.VerifyAsync(user, password, clientIp, "imap"|"smtp")` với IP thật; giữ chống dò theo IP ở BlueMail. SASL
`XOAUTH2`/`OAUTHBEARER` (RFC 7628): thẻ BlueID kiểm như API (`aud` BlueMail, `scp`).

### 3.6. Quyền quản trị, giữ pháp lý, tình trạng tenant
`roles`: `Mail.Admin`, `Mail.ComplianceReader` thay bảng quyền cũ; (BlueID 1.27, D48) vai trò quản trị BlueID `MAIL_ADMIN` trong
`bid_admin_roles` cũng là quản trị viên thư như `Mail.Admin`. `PUT /internal/v1/users/{sub}/legal-hold` khi hộp thư vào/ra
hold. `MapBlueIdTenantStatus("/blueid/tenants/{tid}/status")` + `IBlueIdTenantStatusProvider`.

### 3.7. Dữ liệu (không có bước nhập)
BlueID chưa có công cụ nhập từ BlueMail, chưa kiểm được Argon2id, BlueMail chưa chạy thật → **không chuyển** người dùng cũ. Dùng
hai tenant mẫu của BlueID. Bộ dữ liệu mẫu của BlueMail: đọc người dùng có giấy phép `mail.standard` qua API danh bạ có delta, tạo
hộp thư theo `sub`, rồi gửi thư mẫu qua SMTP như cũ. CSDL dev của BlueMail dựng lại.

### 3.8. Kiểm thử
- Tích hợp: **bộ phát thẻ giả đúng hợp đồng** (discovery, JWKS, ký thẻ `at+jwt` đúng claim 5.3, đẩy SET ký đúng, các endpoint
  `/internal/v1` và `/directory/v1` cần dùng) — **chỉ trong `tests/`**, không nằm trong mã chạy thật.
- E2E với **BlueID dev thật**: (1) đăng nhập web BlueMail bằng `admin@bluemail.test` qua BlueID; (2) khoá người ở cổng BlueID →
  phiên web, IMAP IDLE, SMTP bị cắt < 5 giây; (3) gỡ giấy phép `mail.standard` → hộp thư bị khoá; (4) mật khẩu ứng dụng tạo ở BlueID
  đăng nhập IMAP được, thu hồi thì không.

## 4. Các bước (mỗi bước: mã + phép thử + commit)

| Bước | Nội dung | Phép thử chính |
|---|---|---|
| **B0** Môi trường ✅ 2026-11-30 (product check 7/7 PASS) | BlueID dev (4 container + web/api trên máy), CA Caddy, khoá `bluemail`, `product-clients.json` của BlueID (redirect/logout/back-channel/events về BlueMail trên máy), gói `BlueID.AspNetCore` (mục 5), `nuget.config` | `dev-product-check.py bluemail https://api.mail.blue.test "mail.read mail.send mail.settings"` → PASS |
| **B1** Nền ✅ 2026-11-30: API kiểm thẻ BlueID, bản sao từ thẻ, vai trò, BlueID giả; **đồng bộ danh bạ** (hợp đồng 1.19, R5 xong): `BlueIdDirectorySync` — tenant phục vụ (`/internal/v1/tenants`), thẻ client credentials `tenant=<tid>`, tên miền, `users/delta` với `deltaToken` lưu ở `identity.blueid_sync_state` (410 → đồng bộ lại từ đầu): người, giấy phép (tạo/khoá/mở hộp thư), trạng thái (khoá → đổi stamp), bí danh; job Hangfire 5 phút một lần, `tenant.subscription_changed` `live=true` xếp đồng bộ ngay; 2 phép thử. Nhóm và tài khoản tài nguyên: B6 | `AddBlueId` (api, worker, imap, submission), cấu hình `BM_BLUEID_*`, cờ `BM_IDENTITY`; `ICurrentUser` từ `sub/tid/sid/roles/lic`; bản sao `directory` + đồng bộ delta; bộ phát thẻ giả trong tests | tích hợp chạy được với cả hai cờ |
| **B2** Sự kiện ✅ 2026-12-06 (bắt đầu 2026-11-30): `/blueid/events`, giấy phép → hộp thư/khoá (cổng `MailboxLockGate`), thu hồi (API + kênh IMAP/SMTP), tên miền, tạm ngừng tenant, tình trạng tenant; 6 phép thử. 2026-12-06: `user.updated`/`enabled`/`restored` và `group.*` chạy một vòng delta của tenant; xoá dữ liệu khi `permanent`/`tenant.deleted` (D40, `BlueIdErasureTests`); back-channel logout ở B3; đơn vị tổ chức từ BlueID (`GET /directory/v1/orgUnits` cả cây mỗi vòng, `orgUnitId` của người, sự kiện `org_unit.*`; người đổi đơn vị → tính lại giữ pháp lý D22; trên BlueID dev thật: bluemail.test và acme.test mỗi tenant 6 đơn vị, 40 và 45 người mẫu có đơn vị, đến qua `org_unit.created`/`user.updated`, kiểm 2026-12-06) | `/blueid/events`, back-channel logout, handler idempotent (hộp thư theo giấy phép, thu hồi, nhóm, tên miền), kênh Valkey tới imap/submission, tình trạng tenant | tích hợp: từng loại sự kiện, gửi lại không đổi kết quả |
| **B3** Web BFF ✅ 2026-12-06 (bắt đầu 2026-11-30): máy chủ (`BlueIdBff`: `/signin`, `/signin-oidc`, `/signout`, cookie `__Host-bm_session`, `BffTokenRelay` + refresh một lần/phiên, CSRF `X-BlueMail-Csrf`, back-channel logout) và web (`config.json` `"auth": "bff"`, hub cùng cookie, re-challenge với `claims`); 4 phép thử tích hợp + 2 vitest. e2e với BlueID dev thật qua (`blueid.spec.ts` (1), 2026-11-30, không cần dòng hosts: Chrome `--host-resolver-rules`); `oidc-client-ts` đã gỡ (B7) | đăng nhập/xuất qua BlueID, cookie, CSRF, SignalR; bỏ `oidc-client-ts`; re-challenge `insufficient_claims` | e2e (1); toàn bộ e2e với người dùng mẫu BlueID |
| **B4** IMAP/SMTP ✅ 2026-12-06 (bắt đầu 2026-11-30): `MailLoginService` ở chế độ blueid: mật khẩu ứng dụng qua `IBlueIdAppPasswords` (IP thật của máy khách, hỏng mạng → từ chối), XOAUTH2/OAUTHBEARER với thẻ BlueID (aud BlueMail, `mail.read` cho IMAP, `mail.send` cho SMTP); thu hồi: khoá/xoá/đổi mật khẩu/thu hồi mọi phiên → đổi security stamp, một mật khẩu ứng dụng hoặc vài `sid` → dấu trong Valkey (`BlueIdMailRevocations`), rồi kênh `bm:invalidate-user` báo kết nối đang mở; 3 phép thử. Người dùng phải có trong bản sao (đã đăng nhập web hoặc có `user.created`) cho tới R5. MX (cùng ngày): hộp thư bị khoá → 550 5.2.1; địa chỉ bản sao chưa biết → `by-address` (đệm 60 s, cả "không có"): bí danh → hộp thư chính, người chưa có hộp thư → 450 4.2.1 (bên gửi thử lại), người bị khoá → 550, BlueID không trả lời → 450; 1 phép thử tích hợp + 1 unit. Nhóm có thư (`groupId`) chờ R5. Ảnh `server` build với feed cục bộ (build context `blueid-feed`) hoặc token (build secret); `dev-phase3-check` và `dev-phase11-check` (imaptest 0/460) vẫn qua ở chế độ embedded. E2E (1) với BlueID dev thật qua 2026-11-30 (`tests/e2e/specs/blueid.spec.ts`, `BM_E2E_BLUEID=1`; `form_post` vì R6). **E2E bắt buộc (1)–(4) qua với BlueID dev thật 2026-11-30** (`BM_E2E_BLUEID=1 npx playwright test specs/blueid.spec.ts --project desktop`, chạy lặp được): khoá người → web bị từ chối sau ~2,1 s, kết nối IMAP đóng sau ~0,07 s; thu hồi mật khẩu ứng dụng → IMAP đóng sau ~0,2 s, đăng nhập lại bị từ chối; gỡ `mail.standard` → `mailbox_locked`, gán lại → mở. | mật khẩu ứng dụng qua BlueID, XOAUTH2/OAUTHBEARER, ngắt kết nối khi thu hồi; MX tra by-address có đệm | e2e (2), (4); `dev-phase11-check.sh` |
| **B5** Quản trị, tên miền ✅ 2026-12-06 (bắt đầu 2026-11-30): giữ pháp lý → BlueID (`BlueIdLegalHolds`: người bị giữ theo hold người/đơn vị/truy vấn; `until` = +365 ngày, gia hạn khi còn < 335 ngày, bỏ giữ → `null`; lần lỗi được `MailMaintenanceWorker` thử lại mỗi 6 giờ; bảng `compliance.blueid_hold_reports`, cột `identity.users.blue_id_sub` giữ `sub` gốc); 1 phép thử. Hợp đồng không có "vô thời hạn" nên BlueMail gia hạn chứ không tự đặt ngày xa. Quản lý tài khoản: lệnh đánh dấu `IIdentityCommand` (tạo/khoá/xoá/nhập người, đặt lại mật khẩu, bí danh, đổi địa chỉ, phiên, mật khẩu ứng dụng) → 409 `managed_by_blueid` qua `IdentityCommandGuard`; web (bff) ẩn các nút đó, hiện `BlueIdPortalNotice` với `config.json` `blueIdPortal`; phần thư (dung lượng, IMAP, chuyển tiếp) giữ nguyên; 1 phép thử. e2e (3) qua (`blueid.spec.ts`, 2026-11-30) | trang quản trị chỉ còn phần thư + liên kết cổng BlueID; quyền theo vai trò; giữ pháp lý; tên miền theo sự kiện | e2e (3); tích hợp quyền |
| **B6** Dữ liệu mẫu ✅ 2026-12-06 (bắt đầu 2026-11-30): hộp thư dùng chung và phòng = tài khoản tài nguyên BlueID (`SHARED_MAILBOX`/`ROOM`, hợp đồng 1.19 mục 8.6, 13): đồng bộ + sự kiện tạo/cập nhật/khoá, nối bản ghi cũ theo địa chỉ (`BlueIdSub`); gỡ lệnh tạo hộp thư dùng chung và tạo/sửa/xoá phòng ở BlueMail (web chỉ xem phòng, quyền thành viên hộp thư vẫn ở BlueMail). nhóm thư: nhóm BlueID có địa chỉ thư (`DISTRIBUTION`/`MAIL_SECURITY`, `groups/delta`) → nhóm BlueMail (`BlueIdGroupId`, nối nhóm cũ theo địa chỉ), tên/mô tả/địa chỉ và thành viên là người theo BlueID; ai được gửi, kiểm duyệt, thành viên bên ngoài vẫn ở BlueMail; nhóm lồng (2026-12-06): người của nhóm con là thành viên `via_nested_group` theo `GET /groups/{id}/transitiveMembers`, tính lại sau mỗi vòng có thay đổi thành viên; trang quản trị trả 409 `group_managed_by_blueid` khi đổi tên/mô tả, thêm/bớt người trong tổ chức hay xoá nhóm BlueID (`fromBlueId` trong danh sách nhóm). Đã chạy với BlueID dev: bluemail.test 41 người, acme.test 10 057 người (11 hộp thư theo giấy phép). Dev (2026-11-30, tạm dừng theo yêu cầu): `dev-seed-mail.py` gửi cho `admin@bluemail.test` (10 thư, đã kiểm); BlueID dev có nhóm `kinhdoanh@` (Alex, Emma, Minh Jensen, Wei Kim), `kythuat@` (Elif Sharma, Yara Lê), bí danh `sales@` của Alex; `dev-phase0/3/6-check` **qua** trên người BlueID. 2026-12-05: mật khẩu ứng dụng BlueID của `admin@` và `aarav.kim@` tạo qua cổng (lưu ở `D:/Source/_dev/bluemail-dev-app-passwords.env`, ngoài kho); `doitac.test` được đánh dấu `INTERNAL_RELAY` (D39, cách BlueMail tự xử lý R9) trong các script; **`dev-phase3/6/7/11/12-check` qua hết** (imaptest 0/460; BUG-105, BUG-106). e2e cũ trên người BlueID (2026-12-06): vai trò `Mail.Admin`, `Mail.ComplianceReader` gán cho Alex (`admin@bluemail.test`) ở BlueID dev; `signIn` chọn giao diện tiếng Việt một lần (BUG-107); spec quản trị viết lại (người dùng do BlueID quản lý, định tuyến tên miền D39); sửa spec theo dữ liệu mới (`@emma`, hộp thoại antd, vòng dọn lịch). Desktop: **60/60 qua** (sau khi chạy lại các test rơi vào lúc BlueID dev tắt để build). Phone: **24/24 qua** (40 bỏ qua có chủ đích). Phiên BlueID dừng BlueID dev khi build rồi bật lại: test rơi vào lúc đó chạy lại là qua | seeder hộp thư theo người có giấy phép (delta), thư mẫu qua SMTP, e2e/interop dùng người dùng BlueID | `dev-phase3/6/7/11-check.sh` |
| **B7** Gỡ bản nhúng (bắt buộc) ✅ 2026-12-06 (bắt đầu 2026-11-30) (anh chọn "làm từng phần"): **xong** — cờ `BM_IDENTITY` đã gỡ; API/IMAP/SMTP/MX/web chỉ đăng nhập qua BlueID (bỏ JwtBearer nhúng, `OidcKeys` ở các tiến trình đó, mật khẩu ứng dụng của BlueMail, `oidc-client-ts`); vai trò `Mail.PlatformAdmin` (R8); test tích hợp dùng BlueID giả cho mọi đăng nhập; compose dev dùng BlueID và CSDL `bluemail_blueid`. Phần 3 (cùng ngày): đã xoá project `BlueMail.Identity`, `OidcKeys`, `BM_OIDC_*`, `BM_IDENTITY_URL`; API migrate CSDL và tạo tenant nền tảng khi khởi động (`DatabaseStartup`), dữ liệu mẫu chỉ khi `BM_SEED_SAMPLE_DATA=true` (cho test tới B6); đã xoá các lệnh quản lý tài khoản (tạo/khoá/xoá/nhập người, đặt lại mật khẩu, bí danh, địa chỉ, phiên, mật khẩu ứng dụng), đăng nhập hỗ trợ (BlueID có phiên hỗ trợ) và chính sách đăng nhập (`require_2fa`, `password_min_length`, `lockout_attempts`: chính sách của BlueID); compose production không còn `identity`, có `BM_BLUEID_*` và secret khoá; `install.sh` nhận thông tin BlueID. Dọn schema (cùng ngày, anh đồng ý): `User` thôi kế thừa `IdentityUser` (chỉ còn `Id`, `SecurityStamp` cho thu hồi và các trường thư); migration `DropEmbeddedIdentity` xoá `sessions`, `app_passwords`, `two_factor`, `support_tickets`, các bảng role/claim/login/token của ASP.NET Identity và các cột mật khẩu/2FA/khoá đăng nhập; gỡ ASP.NET Identity core, Argon2 (`Konscious`), `SessionValidator` chỉ còn kênh báo vô hiệu; gỡ tạo tenant ở BlueMail (tenant đến từ BlueID) và báo cáo "chưa bật 2FA". Bảng vẫn ở schema `identity` (đổi tên schema không thêm gì, lại phải sửa nhiều SQL); bảng người dùng chưa tách thành `directory` + tài khoản thư (D38: để khi có đồng bộ danh bạ, R5/B6). dữ liệu mẫu + e2e cũ + `dev-phase*-check` xong cùng B6 (2026-12-06) | xoá `BlueMail.Identity`, bảng `identity.*` (migration mới), biến `BM_OIDC_*`, cờ `BM_IDENTITY`, kênh cũ; compose production trỏ BlueID; PROMPT, CLAUDE.md, docs 00/02/04/05/06/09 | toàn bộ đơn vị, tích hợp, web, e2e, acceptance |

## 5. Gói `BlueID.AspNetCore`

Dùng `BlueID.AspNetCore` **1.18.x từ GitHub Packages** theo `docs/11` mục 6: `nuget.config` có nguồn `blueid`
(`https://nuget.pkg.github.com/minhhung19872002/index.json`), `packageSourceMapping` chỉ `BlueID.*`, mật khẩu
`%GITHUB_PACKAGES_TOKEN%` (không ghi token vào kho); liệt kê ở docs/09. **Không** tham chiếu dự án theo đường dẫn `D:\…`.
Gói `BlueID.AspNetCore` 1.18.1 từ GitHub Packages (2026-11-30), cấu hình theo BlueID docs/11 mục 6; B0–B5 lúc đầu dùng feed
cục bộ ngoài kho, đã gỡ (docs/00 D37). Nâng lên 1.21.0, rồi 1.38.0 (2026-12-14), 1.80.0 (2026-12-25: kéo sự kiện quá giờ không còn dừng tiến trình, sự kiện hỏng chỉ giữ lại sự kiện của cùng đối tượng; trong 1.x không có thay đổi phá vỡ, hợp đồng BlueID mục 1).

## 6. Yêu cầu gửi phiên BlueID (hợp đồng 1.18 chưa có; BlueMail không tự đoán)

**Trạng thái sau hợp đồng 1.19 (2026-11-30, BlueID mục 13.1):** R1 → tài khoản tài nguyên `SHARED_MAILBOX`/`ROOM` (mục 8.6, cách chuyển ở
mục 13); R2 ◐ → `POST|DELETE /directory/v1/users/{id}/licenses` (thẻ uỷ quyền `directory.readwrite` của quản trị viên); R3 ✅ cho
ứng dụng của bộ Blue (máy khách công khai), ứng dụng thư của hãng khác vẫn dùng mật khẩu ứng dụng; R4 ✅ `tenantStatusBaseUrl`;
R5 ✅ (mục 3.4, đã dùng ở B1); R6 ✅ BlueID BUG-122 (BlueMail vẫn dùng `form_post`, cả hai cách đều được); R7 ✅
`BID_SEED_SAMPLE_LICENSES`; R8 ✅ 2026-12-13 (BlueID D77, BlueMail D49): `PLATFORM_ADMIN` + `MAIL_ADMIN` trong `bid_admin_roles`. (2026-12-06) BlueID 1.22/1.23 không thêm vai trò đó, nhưng thẻ của người điều hành nền tảng nay có `PLATFORM_ADMIN` trong `bid_admin_roles` (chỉ gán được cho người của tenant nền tảng) — dùng nó thay `Mail.PlatformAdmin` là việc chủ sản phẩm quyết; BlueMail chưa đổi (D42 chỉ dùng `GLOBAL_ADMIN` cho hợp đồng của BlueAdmin). Gói `BlueID.AspNetCore` 1.19.0 (không đổi API).

- **R1. Giữ chỗ địa chỉ cho đối tượng của sản phẩm** (hộp thư dùng chung, phòng họp). Cần: (a) `PUT /internal/v1/addresses/{address}`
  `{ "tid", "kind": "shared_mailbox|room", "objectId", "displayName" }` (phạm vi mới, vd. `internal.addresses.write`, chỉ tài nguyên
  đã đăng ký; tên miền phải đã xác minh ở tenant) → `204` hoặc `409 address_taken`; `DELETE` để trả lại; (b) tính duy nhất chung với
  người/nhóm (tạo người/nhóm/bí danh trùng → `address_taken`); (c) `by-address` trả `{ "resource", "objectId", "kind", "tid" }` cho
  địa chỉ đã giữ chỗ; (d) danh bạ (`/directory/v1`) có thể liệt kê chúng để các sản phẩm khác (và sổ địa chỉ) thấy.
- **R2. Gán giấy phép/vai trò bằng API** cho tự động hoá (seeder dev, e2e (3)): vd. `POST|DELETE /directory/v1/users/{id}/licenses`
  với `directory.readwrite.all`, hoặc dữ liệu mẫu của BlueID dev gán sẵn `mail.standard` cho người dùng mẫu.
- **R3. Máy khách công khai/ứng dụng gốc của BlueMail** cho XOAUTH2/OAUTHBEARER từ Thunderbird/Outlook/iOS Mail (client_id, redirect
  loopback, phạm vi `mail.read mail.send`, `resource` BlueMail).
- **R4. Địa chỉ thật của tình trạng tenant ở dev**: `{identifier}/blueid/tenants/{tid}/status` với identifier
  `https://api.mail.blue.test` không trỏ tới máy dev; cần trường khai địa chỉ (như `eventEndpoint`).

- **R5. Ứng dụng sản phẩm đọc danh bạ của từng tenant** (chặn B1 phần danh bạ và B6). Đã thử trên BlueID dev 2026-11-30: thẻ client
  credentials của `bluemail` (`directory.read.all directory.delta`) mang `tid` của tenant **BlueID Platform**; `/directory/v1/tenant`
  trả "BlueID Platform", `/directory/v1/users` chỉ thấy `admin@blue.test`. Hợp đồng 5.4 ("thẻ ứng dụng theo tenant của ứng dụng") và
  3.3 (`directory.read.all` "đọc toàn tenant đã đồng ý cho ứng dụng") không có cách cho một sản phẩm của nền tảng (nhận sự kiện của
  **mọi** tenant, 7.1) đọc danh bạ/delta của `bluemail.test`, `acme.test`. Cần một trong hai: (a) tham số chọn tenant ở client
  credentials cho ứng dụng first-party của nền tảng (vd. `tenant=<tid>` ở `/connect/token`, thẻ mang `tid` đó, chỉ cho tenant đang
  hoạt động), hoặc (b) danh bạ/delta toàn nền tảng cho tài nguyên của nền tảng (vd. `/directory/v1/users/delta` trả mọi tenant, mỗi
  đối tượng có `tenantId`), kèm cách liệt kê tenant (`/directory/v1/tenants` hoặc `/internal/v1/tenants`). Trong lúc chờ: bản sao chỉ
  dựng từ thẻ của người đăng nhập và payload sự kiện (`user.created` có `upn`, `mail`, `displayName`), không có delta theo tenant.
- **R6. CSP của trang đăng nhập chặn `response_mode=query`** (lỗi phía BlueID, đã thấy trên BlueID dev 2026-11-30 với Chrome): trang
  `/login` có `Content-Security-Policy: form-action 'self'`; Chrome áp `form-action` cả lên các bước chuyển hướng sau POST đăng nhập
  (`/login?handler=Password` → `/connect/authorize` → `redirect_uri` của sản phẩm), nên bước về sản phẩm bị chặn và người dùng đứng
  yên ở trang mật khẩu. Hợp đồng mục 4 cho phép `query`. BlueMail dùng `form_post` (chạy được). Đề nghị BlueID thêm các
  `redirect_uri` đã đăng ký (hoặc bỏ `form-action` ở bước có chuyển hướng ra ngoài) và ghi rõ trong docs/11.
- **R7. Gói thuê bao có SKU thư cho tenant mẫu** — **bước tay tạm thời** (2026-11-30, anh đồng ý; anh đã nhờ BlueID đưa gói và giấy phép
  vào dữ liệu mẫu, khi có thì bỏ bước này): trên BlueID dev, `admin@blue.test` (mật khẩu đặt lại qua "Forgot your password?" + Mailpit,
  lưu ở tệp cục bộ ngoài kho, không ghi vào kho) → Tổ chức → tenant → "Thêm gói" `mail.standard` (bluemail.test 50 ghế, acme.test
  10100 ghế); `admin@bluemail.test` → Users → Licences gán `mail.standard` cho Alex Admin, Emma Smith, Minh Jensen, Wei Kim, Yara Lê.
- **R8. Vai trò quản trị nền tảng của BlueMail** (✅ 2026-12-13: BlueID không thêm vai trò ứng dụng; BlueMail dùng `PLATFORM_ADMIN` cùng `MAIL_ADMIN` trong `bid_admin_roles`, D49) (quyết định 2026-11-30): tài nguyên `https://api.mail.blue.test` khai thêm vai trò
  `Mail.PlatformAdmin` (cạnh `Mail.Admin`, `Mail.ComplianceReader`), cho quyền `mail.platform.tenants.*` cùng quyền quản trị tenant
  như quản trị nền tảng nhúng. Cần BlueID: thêm vai trò này vào tài nguyên BlueMail (dev và mẫu) và bảo đảm chỉ gán được cho thành
  viên tenant nền tảng (BlueMail không tự dựa vào tên/mã tenant nền tảng).
  **Bước tay ở BlueID dev** (dữ liệu mẫu chỉ có `PLATFORM_ADMIN` cho `admin@blue.test`, `e2e-operator@blue.test`; seeder không gán lại
  tài khoản đã có): người điều hành (có `RolesWrite`) gán `MAIL_ADMIN` toàn tenant cho người cần quản trị nền tảng thư, qua cổng BlueID
  (Vai trò quản trị) hoặc `POST /admin/v1/admin-role-assignments` (schema `AssignAdminRole`, BlueID docs/openapi/admin-v1.json), rồi
  đăng nhập lại để thẻ mang cả hai mã trong `bid_admin_roles`.
- **R9. Tên miền nào có thư ở BlueMail** (phát hiện 2026-11-30; ✅ 2026-12-06: BlueID hợp đồng 1.21 `supportedServices` + sự kiện
  `tenant.domain_updated`, BlueMail dùng làm định tuyến D39 khi tên miền đến / khi BlueID đổi): `/directory/v1/domains` chỉ có `verified`, `isDefault`,
  `federated`; BlueMail đang nhận thư cho mọi tên miền đã xác minh của tenant. BlueID dev gán `doitac.test` (đã xác minh, không
  liên kết) cho Công ty Acme, trong khi ở môi trường dev của BlueMail `doitac.test` là đối tác bên ngoài có Postfix riêng: BlueMail coi
  `an@doitac.test` là người không tồn tại ở tên miền của mình, nên thư chuyển tiếp, trả lời vắng mặt và DSN tới đó không đi ra
  (`dev-phase7-check` hỏng 4 mục). Một tổ chức thật cũng có thể xác minh tên miền ở BlueID mà thư lại ở nơi khác. Cần BlueID: một trường
  cho mỗi tên miền nói dịch vụ nào dùng nó (kiểu `supportedServices: ["email"]` của Graph), hoặc quy ước rõ ràng; và bỏ `doitac.test`
  khỏi tenant Acme trong dữ liệu mẫu (nếu nó chỉ để thử đăng nhập liên kết LDAP). BlueMail không tự chọn tên miền nào là "của thư".
  **Phía BlueMail (2026-12-05, D39)**: mỗi tên miền có `mail_routing` do quản trị viên tenant chọn (`AUTHORITATIVE` mặc định, `INTERNAL_RELAY`
  = địa chỉ không có hộp thư ở BlueMail được gửi ra theo MX), như accepted domain của Exchange; dev đặt `doitac.test` là relay. Yêu cầu
  với BlueID vẫn giữ: trường dịch vụ của tên miền sẽ là giá trị mặc định khi tên miền đến.
- **R10. Đổi tài khoản người nghỉ việc thành hộp thư dùng chung** (2026-12-07, chủ sản phẩm chọn "chờ BlueID"; bước `convertToShared` của
  hợp đồng quản trị BlueAdmin, docs/15 Q1). Hộp thư dùng chung của BlueMail là tài khoản tài nguyên `SHARED_MAILBOX` của BlueID (R1, hợp
  đồng BlueID 8.6). Cần BlueID: một API (cho trung tâm quản trị) đổi tài khoản người thành `SHARED_MAILBOX` **giữ nguyên `sub` và địa
  chỉ**, và một sự kiện (vd. `user.converted` với `kind` mới) để sản phẩm theo. Khi có, BlueMail: giữ hộp thư (không coi là người bị xoá,
  D40), đổi chủ sang hộp thư dùng chung, cho người trong `grantAccessTo` toàn quyền; khai bước `convertToShared` (+ `grantAccessTo`).
  Chưa có thì BlueMail không khai bước này (không tự tạo hộp thư dùng chung ngoài BlueID).
  **✅ 2026-12-07: BlueID 1.24** (D57, `POST /admin/v1/users/{id}/convert-to-shared-mailbox`, sự kiện `user.converted`). BlueAdmin gọi nó
  như một bước của BlueID, sau các bước của BlueMail, nên BlueMail **không** khai `convertToShared`. BlueMail theo `user.converted` / bản
  sao danh bạ (`RESOURCE` cùng `sub`): hộp thư của người đó thành hộp thư dùng chung (cùng mã, giữ thư, nhãn, UID, bí danh), mở khoá
  "mất giấy phép", người đó hết đăng nhập và bỏ quyền ở các hộp thư dùng chung khác; chủ ở BlueID (`managerId`) được toàn quyền. Ai khác
  được quyền: thẻ hộp thư dùng chung (P-MAIL-04, `fullAccess`…). Chuyển tiếp/trả lời tự động đã đặt cho người đó thôi chạy (hộp thư dùng
  chung không có).

- **R11. Người bị xoá trong lúc delta token hết hạn** (phát hiện 2026-12-14). Khi `users/delta` trả 410 (token quá 30 ngày), BlueMail đọc
  lại cả danh sách (hợp đồng 8.5). Người bị xoá ở BlueID trong khoảng đó không có mục `@removed` nào, nên bản sao của BlueMail giữ họ (và
  địa chỉ của họ); một người được tạo lại cùng địa chỉ thì va chạm `ix_users_primary_email` mãi, sự kiện của họ trả 500 (dev: 
  `agnieszka.tupou@acme.test`, `sub` cũ `01a210db-…` ở BlueMail, `sub` mới `01a27393-…` ở BlueID). Nhóm đã có cách gỡ thành viên
  không còn được liệt kê sau vòng đầy đủ; người thì chưa, vì chưa rõ: vòng đầy đủ có liệt kê người đã xoá mềm (còn khôi phục được)
  không, và một người vắng mặt trong vòng đầy đủ là xoá mềm hay xoá hẳn. Cần BlueID nói rõ; khi có, BlueMail coi người vắng mặt như
  `@removed` tương ứng. Chưa có thì không tự đoán (một người bị khoá nhầm khó gỡ hơn một lỗi đồng bộ được ghi log).
  **Trả lời của BlueID (2026-12-14, hợp đồng 8.5 ghi rõ thêm):** vòng đầu (không deltaToken, cả sau 410) chỉ liệt kê đối tượng còn sống;
  người đã xoá mềm không có mặt (không `@removed`). Một `sub` vắng mặt trong vòng đầu đầy đủ (đọc hết các trang đến trang có deltaToken)
  = không còn sống ở tenant đó: coi như đã xoá, trả địa chỉ, giữ dữ liệu theo quy tắc lưu giữ; nếu khôi phục thì quay lại cùng `sub` (delta
  có lại, sự kiện `user.restored`). Không coi là xoá vĩnh viễn trước `user.deleted` có `permanent=true`. Trường hợp `agnieszka` ở dev
  hoá ra không phải người bị xoá mà là khách B2B mang địa chỉ nhà (docs/00 D52).
  **✅ Phía BlueMail (2026-12-14):** sau một vòng đầu đầy đủ, người của bản sao mà danh bạ từng liệt kê (`blue_id_listed`) nhưng vòng
  này không liệt kê thì bị coi là đã xoá: `deleted_at` (trả địa chỉ), tạm khoá, đăng xuất, đánh dấu `blue_id_absent_since`; hộp thư và
  thư giữ nguyên. BlueID liệt kê lại cùng `sub` thì bản sao, hộp thư và thư quay lại. Người chỉ có từ lần đăng nhập (chưa vòng nào liệt kê)
  không bị đụng. Phép thử: integration `BlueIdDirectorySyncTests.People_a_full_round_no_longer_lists…` (đỏ khi bỏ bước này).
  Migration `BlueIdFullDirectoryRound` cho mọi tenant chạy lại một vòng đầu (bật `blue_id_listed`, gác bản sao khách cũ). Thử trên BlueID dev
  (2026-12-14): Acme 10 056 người, 5 bản sao khách được gác lại, không thành viên nào bị đụng; vòng đầu ~100 trang mất 17 phút vì change tracker giữ mọi người của vòng (mỗi trang chậm dần 2 → 17 s); sau khi tách
  họ ra sau mỗi trang: 60 giây, 0,5 s mỗi trang.

- **R12. Địa chỉ phụ của nhóm** (hợp đồng 1.44, 2026-12-23). `by-address` đã trả địa chỉ chính nên thư vào nhóm được ngay, nhưng câu hỏi
  đó đứng sau hộp thư nhận tất cả (catch-all) của tên miền. Vì vậy lượt đồng bộ nhóm lưu các địa chỉ loại `ALIAS` trong `addresses` vào
  `identity.groups.blue_id_aliases` và `RecipientResolver` coi chúng như địa chỉ chính. Địa chỉ phụ chỉ sửa ở BlueID.


- **Báo BlueID khi thư của BlueID bị trả lại** (hợp đồng 1.82, 2026-12-26). BlueID nộp thư qua cổng submission nên thấy "đã gửi" dù nơi nhận
  từ chối sau đó. Việc định kỳ `blueid-mail-returns` (5 phút, worker) gọi `POST /internal/v1/mail/returns` cho mỗi người nhận đã bỏ hẳn (bị từ
  chối, hết hạn thử, thư báo lỗi tới muộn) của thư có người gửi thuộc `BM_BLUEID_MAIL_SENDERS`; để trống = tắt. Không gửi tiêu đề hay nội dung.
  `mta.outbound_recipients.return_told_at` ghi đã báo; 404 `mail_not_found` và 400 coi là xong, còn lại (404 không mã, 401/403, 429, 5xx, mất
  mạng) chờ lượt sau, tối đa 30 ngày. Bản thật cần: BlueID 1.82, phạm vi `internal.mail.returns` cho ứng dụng BlueMail, rồi đặt biến trên.
  Mã: `BlueIdMailReturns`; phép thử: `BlueIdMailReturnTests`.
  Thử với BlueID dev thật (2026-12-27, hợp đồng 1.86): lời mời khách tới địa chỉ không có, nơi nhận trả 550 5.1.1, BlueID nhận báo cáo (204).

## 7. Rủi ro
- Web dev với BlueID: `web/public/config.json` thêm `"auth": "bff"` (không commit), vite chuyển `/signin*`, `/signout*` tới API.
- B3 đổi cách đăng nhập của toàn web; B1 đổi xác thực của mọi endpoint/hub/IMAP/SMTP: sau cờ tới B7.
- RAM máy dev: BlueMail dev + BlueID dev — nếu thiếu, báo số đo cụ thể.

## 8. Giới hạn trước R5 (đã gỡ)
- `user.license_changed` (2026-12-06): khoá ngay khi gỡ giấy phép thư, rồi xếp một lần đồng bộ danh bạ của tenant; đồng bộ mở lại
  nếu người đó còn giấy phép thư khác, và tạo người + hộp thư nếu bản sao chưa có người đó (không cần đăng nhập lần đầu).
- `user.updated`, nhóm, đơn vị tổ chức: xếp đồng bộ danh bạ (delta mang trạng thái mới).

