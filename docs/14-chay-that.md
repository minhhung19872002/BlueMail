# 14 — Chạy thật: mail.bluestar.com.vn

**Đã triển khai bước 1 (2026-12-16)**, commit `6c7c0df`, trên VM 14.225.83.93 (project `bluemail`, `deploy/vm/bluemail.sh`):
- Bản thử `bm` đã gỡ (sao lưu `~/bluemail-backups/bm-final-20261216`: pg_dumpall, volume S3, `.env` cũ); bản ghi DNS `bm.*` anh xoá ở PA Vietnam.
- `deploy/.env` mới sinh trên VM (mode 600), bản sao `~/bluemail-keys/env.prod-20261216`: **chép ra ngoài VM** (có `BM_MASTER_KEY`).
- Khoá ứng dụng BlueID riêng cho bản thật: `~/bluemail-keys/bluemail.key.pem`, chủ uid 10001 (người dùng `bluemail` trong ảnh), mode 400 — 
  container chạy uid 10001 nên khoá mode 600 của `hung` không đọc được; đổi chủ qua một container tạm (không có sudo). JWKS: `bluemail.jwks.json` cạnh đó.
- Site Caddy `~/proxy/sites/bluemail.caddy` (bản cũ `.bak-bm-20261216`); Let's Encrypt cấp đủ 7 tên của mục 1.
- Còn chờ: PTR (N1), cổng vào 25/465/587/993 (N2, N3), DKIM và `_mta-sts.mail` (Quản trị → Tên miền), các việc ở BlueID mục 6.
- `preflight.py` 2026-12-16 sau triển khai: 15 OK, 5 FAIL (PTR; cổng 25/465/587/993 hết thời gian chờ từ ngoài), 2 WAIT. Trên VM cả ba
  dịch vụ trả lời với chứng chỉ Let's Encrypt đúng tên (`mx.` qua STARTTLS 25, `smtp.` 465, `imap.` 993): còn lại là tường lửa VNPT.
- BlueID (phiên BlueID, 2026-12-16): ứng dụng `bluemail` đã đăng ký; tenant nền tảng có tên miền `mail.bluestar.com.vn` (dịch vụ email,
  **chưa xác minh**: cần TXT `mail` = `blueid-verify=…`, giá trị ở trang Tên miền của BlueID), 10 chỗ `mail.standard`, `admin@bluestar.com.vn` có Mail.Admin + MAIL_ADMIN.
- Cập nhật lên `a6f96ff` (BUG-237) cùng ngày bằng `bluemail.sh up`.
- **Cập nhật lên `36bd28d2` (đến BUG-1027) ngày 2026-12-27**, chủ sản phẩm đồng ý. Sao lưu ngay trước đó: `~/bluemail-backups/nightly/20261226T235846Z`
  (đọc lại được, 14 đối tượng S3). Ba bước nâng cấp đã chạy (`ScrubExpungedMessagesRest`, `LabelChangesAddedIndex`, `OutboundReturnTold`);
  mọi dịch vụ khoẻ, web và `/health` trả 200, vẫn đủ 9 thư. Bản trước: `9c450e2`. `BM_BLUEID_MAIL_SENDERS` để trống (báo thư BlueID bị trả lại: tắt).
- **Cập nhật lên `e865afdd` (đến BUG-1045) ngày 2026-12-28**, chủ sản phẩm đồng ý. Sao lưu ngay trước đó: `~/bluemail-backups/nightly/20261227T221333Z`
  (đọc lại được, 24 đối tượng S3). Ba bước nâng cấp đã chạy (`CollaborationGroups`, `Survey`, `AnswersAndKeptIndexes`); mọi dịch vụ khoẻ,
  web và `/health` trả 200, vẫn đủ 15 thư. Bản trước: `36bd28d2`. Khảo sát (`nps_survey`) để theo mặc định: bật.
- **Cập nhật lên `37a3384b` (BUG-1046, D56) ngày 2026-12-31**, chủ sản phẩm đồng ý, và từ nay cho triển khai ngay mỗi thay đổi đã kiểm đạt, không hỏi lại. Sao lưu ngay trước
  đó: `~/bluemail-backups/nightly/20261231T062451Z` (149 bảng đọc được). Không có bước nâng cấp cơ sở dữ liệu. Bản trước: `e865afdd`.

Kế hoạch chuẩn bị (2026-12-06). Chủ sản phẩm chọn hai bước:

1. **Bây giờ**: BlueMail chạy thật trên tên miền con `mail.bluestar.com.vn`. BlueID (`id.bluestar.com.vn`) gửi thư hệ thống qua
   BlueMail (người gửi `noreply@mail.bluestar.com.vn`); vài tài khoản nội bộ dùng hộp thư `@mail.bluestar.com.vn` hằng ngày.
   **Không đụng** `bluestar.com.vn`: đó là thư thật của công ty trên Microsoft 365 (MX `bluestar-com-vn.mail.protection.outlook.com`,
   SPF `include:spf.protection.outlook.com`, autodiscover → Outlook).
2. **Sau vài tuần chạy ổn** (chủ sản phẩm quyết): chuyển thư công ty từ Microsoft 365 bằng công cụ nhập IMAP rồi đổi MX (mục 9).

Hiện trạng đã kiểm (DNS công khai qua 1.1.1.1 và VM, 2026-12-06): `mail.bluestar.com.vn` chưa có bản ghi nào; `bluestar.com.vn`
chưa có DMARC; PTR của 14.225.83.93 vẫn là `static.vnpt.vn`; bản thử cũ `bm.bluestar.com.vn` (2026-11-24, còn đăng nhập nhúng
trước BlueID) vẫn chạy trên VM với project compose `bluemail`.

## 1. Tên máy

| Tên | Vai trò | Biến |
|---|---|---|
| `mail.bluestar.com.vn` | web (và tên miền thư của người dùng) | `BM_WEB_HOST` |
| `mx.mail.bluestar.com.vn` | MX, HELO khi gửi, PTR, Message-ID | `BM_MAIL_HOSTNAME` |
| `smtp.mail.bluestar.com.vn` | SMTP nộp thư 465/587 | (`smtp.` + tên miền nền tảng) |
| `imap.mail.bluestar.com.vn` | IMAP 993 | (`imap.` + tên miền nền tảng) |
| `mta-sts.`, `autoconfig.`, `autodiscover.mail.bluestar.com.vn` | chính sách MTA-STS, cấu hình tự động cho phần mềm thư (do API trả) | — |
| `platform.mail.bluestar.com.vn` | chỉ là tên miền của tenant nền tảng trong BlueMail, **không cần DNS** | `BM_PLATFORM_TENANT_DOMAIN` |

Tên miền nền tảng thư (nơi có `_spf`, `mta-sts`, hộp nhận báo cáo `dmarc-reports@`/`tls-reports@`) suy ra từ `BM_MAIL_HOSTNAME`:
`mx.mail.bluestar.com.vn` → `mail.bluestar.com.vn`; `BM_PLATFORM_DOMAIN=mail.bluestar.com.vn` (compose và Caddy lấy chứng chỉ
`smtp.`/`imap.`/`mta-sts.` theo nó). Tenant nền tảng thì cần tên miền **khác** (`BM_PLATFORM_TENANT_DOMAIN`, thêm 2026-12-06): tên miền
là duy nhất trong BlueMail, còn `mail.bluestar.com.vn` thuộc tenant BlueStar do BlueID xác minh. Thiếu biến này thì tenant nền tảng
chiếm `mail.bluestar.com.vn` và đồng bộ BlueID của BlueStar hỏng vì trùng tên miền. (Trước bản sửa, `install.sh` còn suy ra
`bluestar.com.vn` từ tên máy web — tên miền thư Microsoft 365 của công ty.)

## 2. Máy chủ

Số đo có được (docs/06 Phase 13, trên laptop dev; docs/06 P12-12 trên VM): 2.000 phiên IMAP IDLE, 60 thư/s nhận duy trì, 500 người
dùng web đồng thời trên hộp thư 10.000 thư (p95 301 ms). Bản thử trên VM 2026-11-24: 11 dịch vụ, **~820 MB RAM** khi rảnh.

| | Bước 1 (thử thật, < 20 hộp thư + thư hệ thống BlueID) | Bước 2 (thư công ty) |
|---|---|---|
| CPU | 2 vCPU đủ (giới hạn trong overlay VM: tổng ~12 "cpus" chia sẻ) | 4 vCPU tối thiểu, 8 khuyến nghị cho ~2.000 hộp thư (docs/04) |
| RAM | thực dùng ~1 GB; giới hạn overlay ~3,1 GB | 8 GB tối thiểu, 16 GB khuyến nghị (Postgres 4 GB, api/worker/imap mỗi cái 2 GB) |
| Ổ đĩa | 10 GB đủ trong vài tháng | SSD: tổng dung lượng hộp thư Microsoft 365 hiện có × 1,5 (mã hoá, chỉ mục, tăng trưởng) + 20 GB hệ thống; bản sao lưu ở máy khác |
| IP | dùng IP của VM 14.225.83.93 | IP riêng (tách uy tín gửi thư khỏi các ứng dụng khác) |

**Bước 1 chạy chung được VM 14.225.83.93**, với điều kiện thay hẳn stack thử `bm` cũ (cùng project `bluemail`, đang chiếm ~1,1 GB):
VM có 4 vCPU, 11 GiB RAM (đang dùng 9,1 GiB, **còn ~2,6 GiB**), 46 GB đĩa trống, ~70 container (BlueDrive, BlueID, BlueDental,
ShopHub…). Sau khi thay, RAM rảnh vẫn ~2,5 GiB. Rủi ro: VM đã chật; một ứng dụng khác ăn RAM có thể làm OOM BlueMail — giới hạn
bộ nhớ trong overlay ngăn BlueMail ăn của người khác, không ngăn chiều ngược lại.

**Bước 2 cần máy riêng** (4–8 vCPU, 8–16 GB, SSD cỡ trên, IP riêng có PTR). Cần anh cho biết tổng dung lượng hộp thư Microsoft 365
(trung tâm quản trị M365 → Báo cáo → Sử dụng hộp thư) và số người để chốt ổ đĩa.

## 3. Việc anh làm với nhà cung cấp máy chủ / IP (VNPT)

| # | Việc | Hiện trạng |
|---|---|---|
| N1 | **PTR** của 14.225.83.93 → `mx.mail.bluestar.com.vn` | đang `static.vnpt.vn`. Gmail/Outlook từ chối hoặc đưa vào thư rác nếu PTR không khớp xuôi-ngược. **Bắt buộc trước khi gửi.** Một IP chỉ có một PTR; các web khác trên cùng IP không bị ảnh hưởng |
| N2 | Mở **cổng 25 chiều vào** (TCP) tới 14.225.83.93 | đang bị tường lửa nhà cung cấp chặn (kiểm 2026-11-24). Thiếu thì không nhận được thư từ ngoài, kể cả thư trả về và báo cáo DMARC |
| N3 | Mở **465, 587, 993** chiều vào | cả ba đang bị chặn (`scripts/preflight.py` 2026-12-06: hết thời gian chờ, tức tường lửa bỏ gói, không phải máy từ chối). Cần cho phần mềm thư (Outlook, điện thoại) và cho BlueID gửi thư. Web không cần |
| N4 | Giữ **cổng 25 chiều ra** mở | đang mở (EHLO tới Gmail, Outlook.com, Yandex: 250) |
| N5 | Xác nhận IP **tĩnh** | là VPS, IP dùng cho `id.bluestar.com.vn` từ lâu; nhờ VNPT xác nhận bằng văn bản |
| N6 | (Bước 2) một VPS riêng có IP riêng, PTR như N1 cho tên MX mới | — |

## 4. Bản ghi DNS anh thêm (PA Vietnam, vùng `bluestar.com.vn`)

Tên ghi tương đối với `bluestar.com.vn`. TTL 3600 (tạm 300 trong tuần đầu cho dễ sửa).

| Tên | Loại | Giá trị |
|---|---|---|
| `mail` | A | `14.225.83.93` |
| `mx.mail` | A | `14.225.83.93` |
| `smtp.mail` | A | `14.225.83.93` |
| `imap.mail` | A | `14.225.83.93` |
| `mta-sts.mail` | A | `14.225.83.93` |
| `autoconfig.mail` | A | `14.225.83.93` |
| `autodiscover.mail` | A | `14.225.83.93` |
| `mail` | MX | `10 mx.mail.bluestar.com.vn.` |
| `mail` | TXT | `v=spf1 include:_spf.mail.bluestar.com.vn -all` |
| `_spf.mail` | TXT | `v=spf1 ip4:14.225.83.93 -all` |
| `<selector>._domainkey.mail` | TXT | khoá DKIM: BlueMail sinh sau khi triển khai; lấy ở Quản trị → Tên miền. PA Vietnam cắt TXT ~230 ký tự: **nhập thành hai chuỗi** (đã gặp ở bản thử) |
| `_dmarc.mail` | TXT | `v=DMARC1; p=none; rua=mailto:dmarc-reports@mail.bluestar.com.vn` (sau 2–4 tuần sạch: `p=quarantine`, rồi `p=reject`) |
| `_mta-sts.mail` | TXT | `v=STSv1; id=<số>`: lấy đúng giá trị ở Quản trị → Tên miền |
| `_smtp._tls.mail` | TXT | `v=TLSRPTv1; rua=mailto:tls-reports@mail.bluestar.com.vn` |
| `_submissions._tcp.mail` | SRV | `0 1 465 smtp.mail.bluestar.com.vn.` |
| `_imaps._tcp.mail` | SRV | `0 1 993 imap.mail.bluestar.com.vn.` |

Không thêm AAAA (VM không có IPv6 công khai): thêm AAAA mà không gửi/nhận được qua IPv6 thì thư bị trễ hoặc trả về.
Không tạo `_dmarc.bluestar.com.vn` trong việc này (tên miền gốc là của Microsoft 365; nếu sau này tạo, dùng `sp=` cẩn thận để
không ảnh hưởng tên miền con). Bản ghi xác minh tên miền: không cần ở BlueMail; tên miền được xác minh **ở BlueID** (mục 6).
Quản trị → Tên miền của BlueMail kiểm từng bản ghi và in đúng giá trị cần nhập; bảng trên đã đối chiếu với `DomainRecordPlanner`.

## 5. Triển khai (khi đủ N1–N3 và DNS mục 4)

Kiểm từ một máy ngoài VM (máy của anh cũng được, chỉ cần Python 3):
`python scripts/preflight.py mail.bluestar.com.vn 14.225.83.93`. Script in từng mục OK/FAIL (bản ghi A, MX, SPF, DMARC, PTR,
cổng 25/465/587/993 kèm chứng chỉ TLS); `[WAIT]` là mục có sau khi triển khai (DKIM: thêm `--dkim-selector <selector>`). Lần chạy
2026-12-06: 1 OK, 16 FAIL (chưa có DNS, PTR, cổng). Lần chạy 2026-12-07: **15 OK**, 5 FAIL, 2 WAIT — DNS mục 4 đã đủ (A ×7, không AAAA, MX, SPF ×2, DMARC, TLS-RPT, SRV ×2; không có CAA nên Let's Encrypt cấp được); còn chờ: PTR (N1) và cổng 25/465/587/993 (N2, N3) từ VNPT; `_mta-sts.mail` và DKIM thêm sau khi triển khai (giá trị lấy ở Quản trị → Tên miền).

Đã chuẩn bị trong kho (2026-12-06):
- `deploy/vm/docker-compose.vm.yml`: bỏ dịch vụ `identity` cũ (đã gỡ ở docs/13 B7; overlay còn nhắc tới nó thì compose chạy thêm
  một container thừa). Kiểm: overlay ra đúng 10 dịch vụ `web postgres s3 valkey api imap mx outbound submission worker`.
- `deploy/vm/bluemail.caddy`: viết lại cho `mail.bluestar.com.vn` (bỏ `id.bm`, thêm đường đăng nhập BlueID `/signin*`, `/blueid/*`,
  các host `mta-sts.`/`autoconfig.`/`autodiscover.` và chứng chỉ `mx.`/`smtp.`/`imap.`). `caddy validate`: hợp lệ.
- `deploy/caddy/Caddyfile` (bản không dùng Caddy chung): thêm khối `mta-sts.`/`autoconfig.`/`autodiscover.` của tên miền nền tảng
  — trước đây chính sách MTA-STS không tải được nên MTA-STS mãi ở chế độ `testing`.

Các bước (phiên này làm, sau khi anh đồng ý; phối hợp phiên Drive vì phiên đó quản VM và Caddy chung):
1. **Dọn bản thử `bm`**: sao lưu (`scripts/backup.sh`), dừng stack, **xoá volume** của nó (chỉ có dữ liệu thử `test@bm`; schema từ
   thời đăng nhập nhúng). Cần anh đồng ý xoá. Gỡ site `bm`/`id.bm` khỏi `~/proxy/sites/`. Bản ghi DNS `bm`, `id.bm`, `mail.bm`… anh
   xoá sau.
2. `deploy/.env` mới trên VM (không vào git): `BM_WEB_HOST=mail.bluestar.com.vn`, `BM_MAIL_HOSTNAME=mx.mail.bluestar.com.vn`,
   `BM_PLATFORM_DOMAIN=mail.bluestar.com.vn`, `BM_PLATFORM_TENANT_DOMAIN=platform.mail.bluestar.com.vn`, `BM_BLUEID_ISSUER=https://id.bluestar.com.vn/`,
   `BM_BLUEID_PORTAL=https://id.bluestar.com.vn/portal`, `BM_BLUEID_RESOURCE=https://api.mail.bluestar.com.vn` (định danh, không cần DNS),
   `BM_BLUEID_KEY_FILE` (khoá riêng ứng dụng, mục 6), `BM_DNS_SERVERS=1.1.1.1,8.8.8.8` (resolver VM giữ kết quả âm lâu, P12-12),
   `BM_IMAGE_REPO=ghcr.io/minhhung19872002`, `BM_VERSION=<sha>`, mật khẩu/khoá ngẫu nhiên (`install.sh` sinh). **Chép `.env` ra ngoài
   VM ngay** (thiếu `BM_MASTER_KEY` thì bản sao lưu vô dụng).
3. Ảnh build trên GitHub Actions (`images.yml`), không build trên VM. `deploy/vm/bluemail.sh` gói mọi lệnh compose của VM
   (project `bluemail`, base + overlay VM, kéo ảnh bằng cấu hình docker trống như docs/04):
   `deploy/vm/bluemail.sh init` (lần đầu: postgres/valkey/s3 + khởi tạo Garage), rồi `deploy/vm/bluemail.sh up <commit>` (kéo ảnh
   của commit đó, chạy, đợi `healthcheck` của api, không lành thì quay về `BM_VERSION` trước). Thay cho `~/BlueMail/bm.sh` cũ.
4. Chép `deploy/vm/bluemail.caddy` vào `~/proxy/sites/`, `docker network connect bluemail_edge proxy-caddy` (chỉ mạng edge: api, web; không bao giờ `bluemail_default`, BUG-249), `caddy validate`,
   `caddy reload` (không tạo lại container Caddy chung). Caddy chung xin chứng chỉ Let's Encrypt cho mọi host ở mục 1.
   mx/submission/imap đọc chứng chỉ từ volume `bluedental_caddy_data` của nó (kiểm 2026-12-06: có thật, chỉ có thư mục
   `acme-v02.api.letsencrypt.org-directory`, khớp mặc định). Nếu Caddy phải dùng ZeroSSL cho `smtp.`/`imap.`/`mx.` thì đặt
   `BM_CERT_ISSUER=acme.zerossl.com-v2-dv90` trong `.env` (`ls /data/caddy/certificates/` trong `proxy-caddy` để xem).
5. API migrate CSDL khi khởi động, tạo tenant nền tảng. Đồng bộ danh bạ BlueID kéo tenant BlueStar, tên miền `mail.bluestar.com.vn`,
   người có giấy phép thư → hộp thư.
6. Quản trị → Tên miền: DKIM sinh khoá → anh thêm TXT DKIM; đợi mọi bản ghi xanh.

## 6. BlueID (phối hợp phiên Drive, người quản BlueID trên VM)

Ở BlueID `id.bluestar.com.vn` (docs/13 mục 3, BlueID docs/11):
- Đăng ký ứng dụng `bluemail`: redirect `https://mail.bluestar.com.vn/signin-oidc`, đăng xuất
  `https://mail.bluestar.com.vn/signout-callback-oidc`, back-channel logout `https://mail.bluestar.com.vn/blueid/backchannel-logout`,
  sự kiện `https://mail.bluestar.com.vn/blueid/events`, resource `https://api.mail.bluestar.com.vn`, scope `mail.read mail.send mail.settings`,
  khoá công khai (JWKS) của cặp khoá **sinh mới cho bản chạy thật** (khoá dev không dùng). Khoá riêng nằm trên VM ngoài kho,
  quyền 600.
- Tenant BlueStar: thêm và xác minh tên miền `mail.bluestar.com.vn` với `supportedServices` có `email` (BlueMail nhận làm
  Authoritative, D39). Không thêm `bluestar.com.vn` vào dịch vụ thư ở bước 1 (nếu BlueID đã có `bluestar.com.vn` cho tenant đó,
  để `supportedServices` **không** có `email`, BlueMail coi là Internal relay và không nhận thư cho nó).
- Đã làm 2026-12-26: `bluestar.com.vn` bỏ `email` ở BlueID, BlueMail ghi INTERNAL_RELAY. Tên miền này chưa có bản ghi DMARC: nên thêm TXT
  `_dmarc.bluestar.com.vn` = `v=DMARC1; p=none` (chỉ theo dõi, không đổi cách nhận thư; do chủ sản phẩm làm) để thư từ Microsoft 365 sang
  BlueMail không mang nhãn "bên ngoài" và lời mời họp được xử lý ngay.
- Giấy phép `mail.standard` cho vài người thử; vai trò `Mail.Admin` cho người quản trị; quản trị nền tảng thư cho anh: vai trò `MAIL_ADMIN` cho người điều hành tenant nền tảng (họ đã có `PLATFORM_ADMIN`, D49).
- Địa chỉ của người thử ở BlueID phải là `@mail.bluestar.com.vn` (địa chỉ chính hoặc bí danh).
- Bí danh `postmaster@mail.bluestar.com.vn` và `abuse@mail.bluestar.com.vn` cho hộp thư của người quản trị: RFC 5321 bắt buộc có
  `postmaster@`, Google Postmaster/Microsoft SNDS gửi thư xác nhận tới đó; BlueMail không tự tạo (thiếu thì MX trả 550).
  Không cần tạo: `dmarc-reports@`, `tls-reports@` (MX đọc thành báo cáo, Quản trị → Khả năng gửi thư) và `fbl@` (khiếu nại JMRP).

**BlueID gửi thư hệ thống qua BlueMail** (SMTP nộp thư chỉ nhận mật khẩu ứng dụng hoặc thẻ BlueID, docs/13 3.5):
- Tạo ở BlueID người `noreply@mail.bluestar.com.vn` (tài khoản dịch vụ), cấp `mail.standard`, tạo **mật khẩu ứng dụng** ở cổng BlueID.
- Cấu hình gửi thư của BlueID: máy `smtp.mail.bluestar.com.vn`, cổng 587 (STARTTLS) hoặc 465 (TLS), người dùng
  `noreply@mail.bluestar.com.vn`, mật khẩu = mật khẩu ứng dụng, người gửi `noreply@mail.bluestar.com.vn`. Lưu trong bí mật của BlueID,
  không vào git.
- BlueID và BlueMail cùng VM: container BlueID gọi `smtp.mail.bluestar.com.vn` qua IP công khai chỉ thông cổng 443; 465 và 587 không
  thông (phiên BlueID thử trên VM 2026-12-25; ghi chú cũ suy từ cổng 443 là sai). Container gửi thư cần
  `extra_hosts: ["smtp.mail.bluestar.com.vn:host-gateway"]`: 587 chào đúng và có STARTTLS, chứng chỉ vẫn đúng tên, không phụ thuộc
  tường lửa của VNPT (N3). Kiểm bằng một thư đặt lại mật khẩu.
- Vòng phụ thuộc: SMTP của BlueMail kiểm mật khẩu ứng dụng **qua BlueID**. BlueID hỏng thì BlueID cũng không gửi được thư — chấp
  nhận được (thư hệ thống của BlueID vô nghĩa khi BlueID hỏng). BlueMail hỏng thì BlueID không gửi được mã/đặt lại mật khẩu: giữ cấu
  hình SMTP cũ của BlueID để quay lại (mục 8).
- Hộp thư `noreply@` nhận thư trả về (DSN) của thư hệ thống: xem định kỳ hoặc đặt bộ lọc.
- Cập nhật / khởi động lại BlueID (vài chục giây) không làm mất thư hay phiên (BUG-115..117): MX trả 450 cho địa chỉ chưa có trong bản sao (bên gửi tự gửi lại), IMAP/SMTP trả "thử lại sau" và không tính là đoán mật khẩu, web báo "đăng nhập tạm thời chưa sẵn sàng" và giữ phiên, lệnh giữ thư vẫn lưu và báo BlueID ở lần chạy sau. Người đã có hộp thư vẫn nhận thư bình thường. Không cần dừng BlueMail khi cập nhật BlueID.
- Bàn giao cho phiên BlueDrive (anh chọn 2026-12-06: chờ bản thật, không dùng stack `bm`): khi `mail.bluestar.com.vn` chạy, nhắn phiên đó đường dẫn file mode 600 chứa mật khẩu ứng dụng của `noreply@mail.bluestar.com.vn` và xác nhận `smtp.mail.bluestar.com.vn:587` STARTTLS tới được từ VM; phiên đó tự đặt `BID_SMTP_*` trong `~/BlueID/deploy/.env` và chỉ khởi động lại BlueID.

## 7. Sau triển khai: kiểm, sao lưu, giám sát, làm ấm IP

**Kiểm** (ghi kết quả vào docs/06 P12-12):
1. `docker compose ps`: mọi dịch vụ `healthy`; `https://mail.bluestar.com.vn` đăng nhập qua BlueID được.
2. `openssl s_client -connect mx.mail.bluestar.com.vn:25 -starttls smtp` và `smtp.…:465`, `imap.…:993` từ máy ngoài: chứng chỉ đúng tên.
3. `https://mta-sts.mail.bluestar.com.vn/.well-known/mta-sts.txt` trả chính sách; Quản trị → Tên miền: mọi bản ghi xanh.
4. Gửi từ hộp thử tới **Gmail và Outlook.com thật** (hộp của anh): vào Hộp thư đến, không vào Spam; "Hiện bản gốc"/"Xem nguồn":
   `spf=pass`, `dkim=pass` (d=mail.bluestar.com.vn), `dmarc=pass`. Trả lời từ Gmail/Outlook.com về: thư tới hộp thử.
5. BlueID gửi một thư đặt lại mật khẩu qua BlueMail tới Gmail: tới nơi, ba dấu pass.
6. Điện thoại/Outlook thêm tài khoản bằng `autoconfig`/`autodiscover` với mật khẩu ứng dụng.
7. Thư tới địa chỉ không tồn tại: trả lỗi 550 ngay ở cổng 25; thư tới `@bluestar.com.vn` từ BlueMail vẫn đi Microsoft 365 (MX của nó).

**Sao lưu** (docs/03): cron mỗi đêm `scripts/backup.sh deploy/.env /srv/bluemail-backups`, rồi đẩy thư mục mới ra **ngoài VM**
(BlueDrive của công ty hoặc S3 khác; anh chọn nơi). `.env` chép tay ra nơi an toàn một lần và sau mỗi lần đổi. Diễn tập phục hồi
một lần trên máy khác trong tuần đầu.
Trạng thái 2026-12-31: crontab của `hung` chạy `deploy/vm/bluemail.sh backup` lúc 02:40 giờ VN mỗi đêm (chủ dự án đồng ý), vào `~/bluemail-backups/nightly`, giữ 7 bản, nhật ký ở `~/bluemail-backups/nightly.log`. Đã chạy thử đúng lệnh đó: 5 giây, dump đọc lại được. Chưa có bản ngoài VM.

Kiểm 2026-12-16 (bản 6a1263f): header bảo mật đủ (HSTS, CSP, nosniff, frame DENY). `mta-sts.mail.bluestar.com.vn` trả 404 cho tới khi tên miền `mail.bluestar.com.vn` được BlueID xác minh (TXT) và đồng bộ sang — đúng thiết kế. Đồng bộ BlueID đã đưa sang hai tenant mẫu (`acme.test` 40 người, `bluemail.test` 45 người, 22 hộp thư) từ BlueID bản thật. BlueID đã tắt dữ liệu mẫu, treo hai tenant (BlueMail nhận `tenant.suspended`: SUSPENDED) và hẹn xoá sau 7 ngày; `tenant.deleted` tới khoảng 2026-12-23 10:00 UTC thì BlueMail tự xoá bản sao.

**Khi khách đầu tiên chuyển MX sang BlueMail** (BUG-242): host phụ `mta-sts.`/`autoconfig.`/`autodiscover.<tên miền khách>` cần chứng chỉ theo yêu cầu. Caddy dùng chung chỉ nhập `sites/*.caddy`, nên phải thêm vào **đầu** `~/proxy/Caddyfile` (sao lưu trước; các app khác không bị ảnh hưởng vì chỉ site có `on_demand` dùng nó): `{ on_demand_tls { ask http://bluemail-api-1:8080/tls/ask } }`, và vào `sites/bluemail.caddy` một site `https://` có `tls { on_demand }` như `deploy/caddy/Caddyfile` (đổi `api:8080` thành `bluemail-api-1:8080`). `caddy validate` rồi `caddy reload`. Hiện `bluestar.com.vn` vẫn nhận thư ở Microsoft 365 nên chưa cần.

**Giám sát**: Docker healthcheck có sẵn (`/health/ready` mỗi dịch vụ); thêm một dịch vụ kiểm từ ngoài (anh chọn: UptimeRobot hoặc
tương tự) gọi `https://mail.bluestar.com.vn/health` và TCP 25/993 mỗi 5 phút, báo về email/Zalo ngoài BlueMail. Trong BlueMail:
Quản trị → Khả năng gửi thư (tỉ lệ trả về, khiếu nại, tự khoá gửi), hàng đợi gửi; báo cáo DMARC/TLS-RPT đến `dmarc-reports@`/`tls-reports@`.

**Làm ấm IP** (docs/07): lượng gửi bước 1 rất nhỏ (thư hệ thống + vài người) nên tự ấm. Anh đăng ký **Google Postmaster Tools**
(xác minh `mail.bluestar.com.vn` bằng TXT) và **Microsoft SNDS + JMRP** cho 14.225.83.93 (đăng ký bằng `postmaster@mail.bluestar.com.vn`
hoặc `abuse@`; cần hai hộp thư/bí danh đó). Theo dõi 2–4 tuần trước khi tăng DMARC lên `quarantine`. Bước 2: IP mới thì làm ấm
theo lịch `WarmupSchedule` (Quản trị → Hạ tầng gửi thư), chuyển dần người dùng chứ không chuyển cả công ty một ngày.

## 8. Quay lại nếu hỏng

- **Bản mới lỗi**: `deploy/vm/bluemail.sh up <commit>` tự quay về bản trước khi api không lành; quay tay: `up <commit cũ>`.
- **BlueID không gửi được thư**: đổi cấu hình SMTP của BlueID về nhà cung cấp cũ (ghi lại trước khi đổi ở mục 6).
- **Gửi ra bị từ chối hàng loạt** (thiếu PTR, IP vào danh sách đen): dừng `outbound` (thư nằm hàng đợi, không mất), sửa, chạy lại;
  hoặc đặt `BM_SMARTHOST` qua máy chuyển tiếp có uy tín.
- **Bỏ hẳn bước 1**: xoá MX `mail` (thư tới `@mail.bluestar.com.vn` sẽ trả về cho người gửi), xuất hộp thư người thử (Cài đặt →
  Xuất thư, mbox) cho họ. `bluestar.com.vn` và Microsoft 365 không bị ảnh hưởng ở bất kỳ bước nào của bước 1.
- **Mất máy**: máy mới + `.env` + bản sao lưu ngoài VM → `restore.sh` (docs/03); thư tới trong lúc dừng được bên gửi thử lại (4xx).

## 9. Bước 2 — điều kiện trước khi chuyển thư công ty (để anh quyết sau)

- Máy riêng mục 2, IP riêng có PTR, đã ấm.
- **Nhập từ Microsoft 365** (đã làm 2026-12-06): Exchange Online đã tắt đăng nhập IMAP bằng mật khẩu, nên công cụ nhập đăng nhập
  bằng **ứng dụng Entra ID** (OAuth 2.0 client credentials → XOAUTH2), không cần mật khẩu của ai. Quản trị → Di chuyển thư → "Đăng
  nhập bằng ứng dụng Microsoft 365": mã tenant, mã ứng dụng, bí mật; dùng cho cả nhập từng hộp và CSV hàng loạt (cột password để trống).
  Việc của anh ở Microsoft 365 (một lần): đăng ký ứng dụng ở Entra ID, thêm quyền ứng dụng `IMAP.AccessAsApp` (Office 365 Exchange
  Online), đồng ý của quản trị, tạo client secret; trong Exchange Online PowerShell `New-ServicePrincipal -AppId <app> -ObjectId <id
  của enterprise app>` rồi `Add-MailboxPermission -Identity <hộp thư> -User <id service principal> -AccessRights FullAccess` cho từng
  hộp (hoặc vòng lặp cho cả công ty). Bí mật chỉ nằm mã hoá trong công việc nhập và bị xoá khi xong; xoá secret ở Entra ID sau bước 2.
  Mỗi lần kết nối lấy thẻ mới; hộp thư lớn nhập quá thời hạn thẻ (~1 giờ) mà Microsoft ngắt kết nối thì công cụ tự kết nối lại
  (tối đa 20 lần, chỉ khi lần trước đã nhập được thư) và nhập tiếp, không trùng, không đếm lại. Thư nguồn không trả được ghi vào
  danh sách lỗi (`source_unreadable`, BUG-113); chạy lại công việc sau sẽ lấy nốt.
- Đổi MX `bluestar.com.vn` sang BlueMail, SPF gộp (`include:_spf.<nền tảng>` thay cho Microsoft khi xong), autodiscover trỏ BlueMail,
  DKIM mới cho `bluestar.com.vn`; trong thời gian chuyển dùng `INTERNAL_RELAY` (D39) để người chưa chuyển vẫn nhận ở Microsoft 365.

## 10. Danh sách việc của anh (tóm tắt)

1. VNPT: PTR 14.225.83.93 → `mx.mail.bluestar.com.vn` (N1); mở cổng vào 25, 465, 587, 993 (N2, N3); xác nhận IP tĩnh (N5).
   Xong việc nào thì chạy `python scripts/preflight.py mail.bluestar.com.vn 14.225.83.93` để thấy mục đó chuyển OK.
2. PA Vietnam: thêm các bản ghi mục 4 (trừ DKIM và `_mta-sts`: thêm sau khi triển khai, giá trị lấy ở trang quản trị).
2b. BlueID (cùng phiên Drive): mục 6 — ứng dụng `bluemail`, tên miền `mail.bluestar.com.vn` có `email`, giấy phép người thử,
   người `noreply@` + mật khẩu ứng dụng, bí danh `postmaster@`/`abuse@`.
3. Đồng ý: xoá stack thử `bm` và dữ liệu của nó; dùng VM 14.225.83.93 cho bước 1.
4. Chọn nơi để bản sao lưu ngoài VM, và dịch vụ giám sát từ ngoài.
5. Sau triển khai: đăng ký Google Postmaster Tools, Microsoft SNDS/JMRP; kiểm thư tới Gmail/Outlook.com của anh.
6. Cho biết tổng dung lượng hộp thư Microsoft 365 và số người (để chốt máy bước 2).
