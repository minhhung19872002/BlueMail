# 13 — Chuyển BlueMail sang BlueID dùng chung

Trạng thái: **kế hoạch, chờ chủ sản phẩm duyệt** (2026-11-30). Quyết định: docs/00 D36.

Nguồn (chỉ tài liệu của BlueID, không đọc mã/CSDL, không sửa kho BlueID): `D:\Source\BlueID` @ `93e488b` —
`docs/05-hop-dong-tich-hop.md` (hợp đồng **1.18**, đặc biệt mục 13), `docs/11-huong-dan-tich-hop.md`,
`docs/12-moi-truong-phat-trien-cho-san-pham.md`, `samples/SampleProduct`.

## 1. Đích đến

BlueMail không còn tự quản danh tính. BlueID giữ: người dùng, tổ chức (tenant), tên miền và việc xác minh quyền sở hữu, địa chỉ và
bí danh, nhóm, đơn vị tổ chức, mật khẩu, MFA, phiên, mật khẩu ứng dụng, giấy phép, vai trò. BlueMail là **tài nguyên**
`https://api.mail.blue.test` (dev) + **ứng dụng** `bluemail` (`private_key_jwt`), và chỉ giữ phần riêng của thư: hộp thư (khoá =
`sub`), hộp thư dùng chung, phòng, MX/SPF/DKIM/DMARC của tên miền, chính sách thư, lưu giữ, mọi dữ liệu thư/lịch/danh bạ cá nhân.

| Thông số dev | Giá trị |
|---|---|
| Issuer | `https://id.blue.test:54443/` (hosts `127.0.0.1 id.blue.test`; tin riêng CA của Caddy dev, không tắt kiểm chứng chỉ) |
| Tài nguyên | `https://api.mail.blue.test` — `mail.read`, `mail.send`, `mail.settings`; `mail.standard`, `mail.premium`; `Mail.Admin`, `Mail.ComplianceReader` |
| Ứng dụng | `bluemail`; khoá sinh bằng `scripts/dev-product-key.py bluemail` (kho BlueID), khoá riêng để **ngoài** kho BlueMail (đường dẫn qua biến `BM_BLUEID_KEY_FILE`) |
| Tenant mẫu | `bluemail.test` (`admin@bluemail.test`), `acme.test` (`admin@acme.test`), mật khẩu `docs/12` mục 5 |

## 2. Hiện trạng phải bỏ / đổi (khảo sát 2026-11-30)

- Dự án `src/BlueMail.Identity` (Razor đăng nhập, OIDC server, 2FA, đổi mật khẩu lần đầu, phiên hỗ trợ).
- Bảng/thực thể: `User` (mật khẩu, 2FA, locale, múi giờ…), `Tenant` (phần danh tính), `TenantDomain` (phần xác minh quyền sở hữu),
  `UserAlias`, `OrgUnit`, `Group`/`GroupMember`, `AppPassword`, `TwoFactor`, `Session`, `LoginEvent`, `SupportTicket`,
  `DataProtectionKey` của BlueID nhúng.
- Quản trị: `Features/Admin/Users` (tạo/khoá người, đặt lại mật khẩu, 2FA), `Admin/Directory` (nhóm), `Admin/Tenants`
  (tenant nền tảng), phần xác minh tên miền của `Admin/Domains`; `Features/Account/Sessions`; `Features/MailAccess/AppPasswords`.
- Xác thực: `Api/Auth/ApiAuthentication.cs` (khoá tĩnh, `bm_tenant/bm_sid/bm_stamp`, `ISessionValidator`), `MailLoginService`
  (IMAP/SMTP), web `oidc-client-ts` (SPA giữ thẻ trong sessionStorage), hub SignalR theo bearer.
- Giữ: `BlueMail.Auth` (SPF/DMARC của thư), mọi phần thư.

## 3. Thiết kế

### 3.1. Bản sao danh bạ chỉ đọc (không phải nguồn sự thật)
Rất nhiều chỗ (MX tra người nhận, From/tên hiển thị, locale/múi giờ của thư hệ thống, lịch, danh bạ tổ chức, trợ lý lập lịch…)
cần người/nhóm/địa chỉ **ngay, không gọi mạng mỗi thư**. BlueMail giữ schema `directory` là **bản sao chỉ đọc** do một luồng duy nhất
ghi: `IBlueIdDirectoryClient.DeltaAsync` (users, groups, có `deltaToken`) + sự kiện SET kích hoạt đồng bộ ngay. Không màn hình nào
của BlueMail sửa bản sao; nguồn sự thật là BlueID. Tên miền: `GET /directory/v1/domains` + `tenant.domain_verified/removed`.

### 3.2. Web: BFF trong BlueMail.Api
Theo `docs/11` mục 4 và `samples/SampleProduct`: cookie phiên của BlueMail (`__Host-`, `HttpOnly`, `SameSite=Lax`) +
`AddOpenIdConnect` (code + PKCE, `resource=https://api.mail.blue.test` ở authorize **và** token, `private_key_jwt`
`typ client-authentication+jwt` ở PAR/token, `claims` có `xms_cc=cp1`, `SaveTokens`); thẻ không bao giờ tới JavaScript; chống
CSRF cho yêu cầu ghi; hub SignalR dùng cookie. API vẫn nhận access token BlueID (`RequireBlueId`, `[RequireScope]`,
`[RequireRole]`, `[RequireLicense]`) cho máy khách không phải trình duyệt. Dev: vite proxy `/signin-oidc`, `/signout-callback-oidc`,
`/signin`, `/signout`, `/api`, `/hubs` tới API (cùng origin `localhost:5173`).

### 3.3. Sự kiện và thu hồi
`app.MapBlueIdEvents("/blueid/events")` + `IBlueIdEventHandler` **idempotent** (chống trùng `jti`, `bid_seq` do gói lo; mọi
thao tác của handler an toàn khi chạy lại). `IBlueIdRevocations` và `IBlueIdEventStore` dùng chung qua Valkey/PostgreSQL (nhiều
tiến trình: api, worker). Back-channel logout `/blueid/backchannel-logout` (như mẫu). Ngắt kết nối IMAP IDLE và phiên SMTP nộp
thư: API phát lên kênh Valkey (thay `bm:invalidate-user`), `imap`/`submission` đóng kết nối của `sub`/`sid`/`appPasswordId`.

| Sự kiện | BlueMail làm |
|---|---|
| `user.license_changed` thêm `mail.standard`/`mail.premium` | tạo hộp thư (khoá `sub`) nếu chưa có; mở khoá nếu đang khoá |
| … gỡ hết SKU thư | khoá hộp thư (không xoá thư; nhận thư → từ chối tạm/vĩnh viễn theo chính sách) |
| `user.disabled`, `user.deleted`, `user.sessions_revoked`, `user.credentials_changed` (password), `tenant.suspended` | thu hồi (gói), đóng phiên web, IMAP, SMTP nộp thư ngay |
| `user.credentials_changed` (`app_password_revoked`) | đóng kết nối dùng mật khẩu ứng dụng đó |
| `user.deleted` `permanent=true`, `tenant.deleted` | xoá dữ liệu theo lưu giữ/giữ pháp lý |
| `user.created/updated`, `group.*` | đồng bộ delta ngay (nhóm có thư = nhóm phân phối) |
| `tenant.domain_verified` / `removed` | thêm/bỏ tên miền nhận thư; BlueMail chỉ còn kiểm MX/SPF/DKIM/DMARC |

### 3.4. IMAP/SMTP
`IBlueIdAppPasswords.VerifyAsync(user, password, clientIp, "imap"|"smtp")` với IP thật; giữ chống dò theo IP ở BlueMail. Thêm
SASL `XOAUTH2`/`OAUTHBEARER` (RFC 7628): thẻ BlueID kiểm như API (`aud` BlueMail, `scp` `mail.read`/`mail.send`).

### 3.5. Quyền quản trị
`roles` trong thẻ: `Mail.Admin` (quản trị thư của tenant), `Mail.ComplianceReader` (eDiscovery, giữ pháp lý chỉ đọc). Bảng quyền
cũ của BlueMail ánh xạ sang hai vai trò này. Giữ pháp lý: `PUT /internal/v1/users/{sub}/legal-hold` khi hộp thư vào/ra hold.
Tình trạng tenant: `MapBlueIdTenantStatus("/blueid/tenants/{tid}/status")` + `IBlueIdTenantStatusProvider` (hộp thư đang dùng,
dung lượng).

### 3.6. Dữ liệu
BlueMail chưa chạy thật: **không chuyển** người dùng cũ. CSDL dev được dựng lại; hộp thư mẫu cho người của `bluemail.test` và
`acme.test` có giấy phép thư, khoá = `sub`; thư mẫu (`scripts/dev-seed-mail.py`) và e2e chuyển sang người dùng mẫu của BlueID.
Dữ liệu dev hiện có (thư thử, lịch) bỏ đi — không có dữ liệu thật cần giữ.

### 3.7. Kiểm thử
- Đơn vị/tích hợp: **BlueID giả theo hợp đồng** trong `StackFixture` (discovery, JWKS xoay vòng, cấp thẻ `at+jwt` đúng claim mục
  5.3, đẩy SET ký đúng, `/internal/v1` app-passwords/sessions/legal-hold, `/directory/v1` có delta). Có phép thử hợp đồng so
  bản giả với BlueID thật (chạy được khi BlueID dev bật).
- Đầu-cuối với **BlueID dev thật** (bắt buộc, `tests/e2e` + `tests/interop`):
  1. đăng nhập web BlueMail bằng `admin@bluemail.test` qua BlueID;
  2. khoá một người ở cổng quản trị BlueID → phiên web và kết nối IMAP của người đó bị ngắt trong < 5 giây;
  3. gỡ giấy phép `mail.standard` → hộp thư bị khoá;
  4. mật khẩu ứng dụng tạo ở BlueID đăng nhập được IMAP, thu hồi thì không.

## 4. Các bước (mỗi bước: mã + phép thử + commit; bản nhúng còn chạy tới B6)

| Bước | Nội dung | Phép thử chính |
|---|---|---|
| **B0** Môi trường | BlueID dev theo `docs/12` (4 container + web/api trên máy), hosts, CA Caddy; khoá `bluemail`, `product-clients.json` (redirect `http://localhost:5173/signin-oidc`, logout, back-channel, events về API trên máy); gói `BlueID.AspNetCore` từ feed cục bộ (mục 5) | `dev-product-check.py bluemail https://api.mail.blue.test "mail.read mail.send mail.settings"` → PASS |
| **B1** Nền | `AddBlueId` trong api/worker/imap/submission; cấu hình `BM_BLUEID_*`; BlueID giả cho test; `ICurrentUser` đọc `sub/tid/sid/roles/lic`; bản sao `directory` + đồng bộ delta | test tích hợp chạy với thẻ BlueID (giả) |
| **B2** Sự kiện | `/blueid/events`, back-channel logout, handler idempotent (hộp thư theo giấy phép, thu hồi, nhóm, tên miền), kênh Valkey tới imap/submission, tình trạng tenant | tích hợp: mỗi loại sự kiện, gửi lại 2 lần không đổi kết quả |
| **B3** Web BFF | đăng nhập/xuất qua BlueID, cookie, CSRF, hub; bỏ `oidc-client-ts`; re-challenge `insufficient_claims` | e2e #1; toàn bộ e2e chạy lại với người dùng mẫu BlueID |
| **B4** IMAP/SMTP | mật khẩu ứng dụng qua BlueID, XOAUTH2/OAUTHBEARER, ngắt kết nối khi thu hồi | e2e #2, #4; `dev-phase11-check.sh` (imaptest 0/460) |
| **B5** Quản trị | bỏ người dùng/nhóm/tenant/xác minh tên miền khỏi trang quản trị BlueMail (dẫn sang cổng BlueID), giữ phần thư; quyền theo `Mail.Admin`/`Mail.ComplianceReader`; giữ pháp lý báo BlueID | e2e #3; tích hợp quyền |
| **B6** Dữ liệu mẫu | seeder hộp thư cho người có giấy phép ở `bluemail.test`, `acme.test`; thư mẫu, e2e, interop dùng người dùng BlueID | `dev-phase3/6/7/11-check.sh` |
| **B7** Gỡ bản nhúng | xoá `BlueMail.Identity`, thực thể/bảng danh tính (migration mới, không sửa migration cũ), biến `BM_OIDC_*`, kênh cũ; compose production trỏ tới BlueID; cập nhật PROMPT, CLAUDE.md, docs 00/02/04/05/06/09 | toàn bộ: đơn vị, tích hợp, web, e2e, acceptance |

## 5. Gói `BlueID.AspNetCore`

GitHub Packages chưa có gói (2026-11-30: không có thẻ phát hành ở kho BlueID, không có gói NuGet) → **chủ sản phẩm đẩy thẻ
`v1.18.0`** ở BlueID. Trong lúc chờ: `dotnet pack src/BlueID.AspNetCore -o D:\Source\_feeds\blueid` từ bản clone (feed cục bộ
**ngoài** kho BlueMail); `nuget.config` của BlueMail có nguồn `blueid` (GitHub Packages, token `%GITHUB_PACKAGES_TOKEN%`) và
nguồn cục bộ chỉ trên máy dev qua biến môi trường, `packageSourceMapping` chỉ cho `BlueID.*`. Việc phải đổi lại khi gói lên
GitHub Packages ghi ở docs/00 D36.

## 6. Hợp đồng còn thiếu (không tự đoán; đã ghi docs/00 D36, chờ chuyển cho phiên BlueID)

1. **Gán giấy phép/vai trò bằng API** cho tự động hoá (seeder dev, e2e #3): hợp đồng chỉ có `GET /users/{id}/licenses`; gán chỉ
   qua cổng (tay). Cần: API (vd. `directory.readwrite.all` trên `/users/{id}/licenses`) hoặc cách seed BlueID dev có sẵn giấy phép
   `mail.standard` cho người dùng mẫu.
2. **Địa chỉ của đối tượng do sản phẩm sở hữu** (hộp thư dùng chung, phòng họp): BlueID giữ tính duy nhất của địa chỉ toàn hệ
   thống, nhưng hợp đồng không có cách cho sản phẩm giữ chỗ/đăng ký địa chỉ không phải người/nhóm → nguy cơ trùng.
3. **Ứng dụng thư (Thunderbird, Outlook, iOS Mail) dùng XOAUTH2**: cần một máy khách công khai/ứng dụng gốc của BlueMail
   (client_id, redirect loopback) được phép xin thẻ `aud` BlueMail; hợp đồng chỉ nói ứng dụng first-party `private_key_jwt`.
4. **Tình trạng tenant ở dev**: BlueID gọi `{identifier}/blueid/tenants/{tid}/status` = `https://api.mail.blue.test/…`, địa chỉ
   này không trỏ tới BlueMail trên máy dev; cần cách khai địa chỉ thật (như `eventEndpoint`).
5. **Phòng họp, hộp thư dùng chung trong danh bạ**: có nên là đối tượng của BlueID (vd. "resource mailbox") để mọi sản phẩm thấy?

## 7. Rủi ro
- B3 đổi cách đăng nhập của toàn web; B1 đổi xác thực của mọi endpoint/hub/IMAP/SMTP: làm sau cờ, giữ bản nhúng tới B6.
- RAM máy dev: BlueMail dev + BlueID dev (thêm PostgreSQL, Valkey, Mailpit, Caddy, 2 tiến trình .NET).
- Hosts và CA: cần quyền admin trên máy (chủ sản phẩm làm một lần).
