# 13 — Kế hoạch chuyển BlueMail sang BlueID dùng chung

Trạng thái: **kế hoạch, chưa làm** (2026-11-30). Nguồn: `D:\Source\BlueID` — hợp đồng tích hợp `docs/05` (mục 13 "Chuyển đổi từ
BlueID nhúng trong BlueMail"), hướng dẫn `docs/11`, môi trường dev cho sản phẩm `docs/12`.

Hiện tại BlueMail có BlueID **nhúng** (`src/BlueMail.Identity`, docs/00 D3): tự giữ người dùng, mật khẩu (Argon2id), 2FA, phiên,
mật khẩu ứng dụng, khoá ký tĩnh `BM_OIDC_SIGNING_KEY`. BlueID dùng chung là nhà cung cấp danh tính của cả bộ Blue (OIDC, OAuth 2.0,
SCIM, sự kiện SET, API danh bạ); BlueMail sẽ chỉ còn là **tài nguyên + ứng dụng** đăng ký ở đó.

## Điểm cần chủ sản phẩm quyết

1. **Bỏ hẳn BlueID nhúng hay chạy song song một thời gian** (cấu hình chọn nhà cung cấp, cùng `sub`)? Đề xuất: song song trong lúc
   chuyển, cờ `BM_IDENTITY=embedded|blueid`, bỏ bản nhúng khi mọi bước dưới đạt.
2. **Quản trị người dùng** (tạo, khoá, đặt lại mật khẩu, 2FA, mật khẩu ứng dụng) chuyển sang cổng BlueID; trang quản trị BlueMail
   chỉ còn phần thư (tên miền, hộp thư dùng chung, chính sách, lưu giữ…). Đề xuất: đồng ý.
3. **Mô hình web**: BFF (hợp đồng khuyến nghị cho BlueMail web; trình duyệt chỉ giữ cookie `__Host-` HttpOnly) thay cho SPA giữ
   token như bây giờ. Đề xuất: BFF trong `BlueMail.Api`.
4. **Môi trường dev**: chạy thêm BlueID dev (PostgreSQL, Valkey, Mailpit, Caddy `id.blue.test:54443`), dòng hosts
   `127.0.0.1 id.blue.test sample.blue.test …` (quyền admin), tin CA của Caddy dev. Máy dev đang thiếu RAM: cần tính.
5. **Gói `BlueID.AspNetCore`** lấy từ GitHub Packages: cần `GITHUB_PACKAGES_TOKEN` (classic, chỉ `read:packages`) — hoặc tham chiếu
   dự án cục bộ `D:\Source\BlueID\src\BlueID.AspNetCore` khi dev. Gói phải được liệt kê ở docs/09.

## Đối chiếu (hợp đồng BlueID docs/05 mục 13)

| BlueMail hiện tại | BlueID dùng chung | Việc |
|---|---|---|
| Issuer `localhost:5070` (dev) | `https://id.blue.test:54443/` (dev) | Cấu hình issuer, đọc discovery |
| `aud = bluemail-api`, phạm vi `bluemail-api` | `aud = https://api.mail.<domain>`; `mail.read`, `mail.send`, `mail.settings` + `resource` | Gửi `resource`; kiểm `aud`; ánh xạ phạm vi sang `[RequirePermission]` |
| `bm_tenant`, `bm_sid` | `tid`, `sid` | Đổi claim đọc trong `ICurrentUser` |
| `bm_stamp` + `ISessionValidator` mỗi yêu cầu | Sự kiện SET (`user.*`, phiên) + `GET /internal/v1/sessions/{sid}` | Endpoint nhận SET, bỏ kiểm stamp |
| Khoá ký tĩnh | JWKS xoay vòng | `BlueID.AspNetCore` |
| Mật khẩu ứng dụng ở BlueMail (`MailLoginService`) | `POST /internal/v1/app-passwords/verify` | IMAP/SMTP gọi API nội bộ (có cache ngắn, chống dò vẫn ở BlueMail) |
| Đăng nhập IMAP/SMTP bằng thẻ BlueID nhúng | XOAUTH2/OAUTHBEARER với thẻ `aud` BlueMail | Kiểm thẻ bằng JWKS |
| `sub` = `users.id` | Công cụ nhập giữ nguyên Guid | Không đổi khoá hộp thư |
| Vai trò quản trị BlueMail | `roles`: `Mail.Admin`, `Mail.ComplianceReader`; giấy phép `lic`: `mail.standard/premium` | Ánh xạ quyền; người không có giấy phép thư → không có hộp thư |
| Kênh Valkey `bm:invalidate-user` | SET `user.disabled`, `user.deleted`, `session.revoked`… | Đổi nguồn tín hiệu |
| Hộp thư tạo khi tạo người ở BlueMail | Người tạo ở BlueID | Tạo hộp thư khi có người mới (SET `user.created` / delta danh bạ) |

## Các bước (mỗi bước có test, chạy được độc lập)

- **B0 — Môi trường**: chạy BlueID dev theo `docs/12`; đăng ký ứng dụng `bluemail` (khoá `private_key_jwt` sinh bằng
  `scripts/dev-product-key.py bluemail`, redirect/logout/back-channel/events về `localhost` của BlueMail); tài khoản mẫu
  `admin@bluemail.test`. Kiểm: discovery, đăng nhập mẫu.
- **B1 — Nhập dữ liệu**: tenant, người dùng (giữ Guid, băm Argon2id), tên miền từ BlueMail sang BlueID bằng công cụ nhập của BlueID.
  Kiểm: mọi người đăng nhập được bằng mật khẩu cũ; `sub` trùng `users.id`.
- **B2 — API kiểm thẻ BlueID** (song song với thẻ cũ sau cờ): `aud`, `tid`, `sid`, phạm vi, vai trò, giấy phép; `ICurrentUser` đọc
  claim mới. Kiểm: toàn bộ test tích hợp chạy với thẻ BlueID (StackFixture dựng BlueID hoặc khoá ký giả).
- **B3 — Web BFF**: đăng nhập/đăng xuất qua máy chủ, cookie `__Host-`, API gọi bằng cookie; SignalR hub dùng cùng phiên. Kiểm: e2e
  toàn bộ (đăng nhập qua trang BlueID).
- **B4 — Sự kiện và thu hồi**: endpoint SET (đẩy, dự phòng kéo), back-channel logout; khoá người ở BlueID → phiên BlueMail, IMAP
  IDLE, SMTP bị cắt trong vài giây. Kiểm: tích hợp + e2e.
- **B5 — IMAP/SMTP**: mật khẩu ứng dụng qua API nội bộ, XOAUTH2 với thẻ BlueID. Kiểm: `dev-phase11-check.sh` (imaptest 0/460),
  Thunderbird.
- **B6 — Trang quản trị**: bỏ phần người dùng/2FA/mật khẩu (dẫn sang cổng BlueID), giữ phần thư; tạo hộp thư theo người của BlueID.
- **B7 — Gỡ BlueID nhúng**: xoá `BlueMail.Identity`, bảng `identity.*` không dùng, biến cấu hình cũ; cập nhật docs 00/02/04/05/09,
  compose production (BlueMail trỏ tới BlueID của bản triển khai).

## Rủi ro

- Bước lớn nhất là B3 (web từ SPA giữ thẻ sang BFF) và B2 (mọi endpoint, hub, IMAP/SMTP cùng đổi cách xác thực).
- Bộ test tích hợp hiện tự cấp thẻ qua BlueID nhúng: cần một BlueID trong test (container) hoặc bộ cấp thẻ giả cùng hợp đồng.
- RAM máy dev: BlueMail dev + BlueID dev cùng lúc.
