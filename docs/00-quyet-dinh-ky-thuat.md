# 00 — Quyết định kỹ thuật (Technical decisions)

Tài liệu kỹ thuật nội bộ. Mỗi quyết định ghi: **bối cảnh → quyết định → bằng chứng → hệ quả**.
Mục nào cần chủ sản phẩm xác nhận được đánh dấu **[CẦN CHỦ SẢN PHẨM]**.

Ngày lập: 2026-11-23 (Phase 0).

---

## D0. Đổi hướng đặc tả: tự viết máy chủ thư

Bản đặc tả đầu tiên dựa trên Stalwart Mail Server; bản hiện hành (PROMPT, mục 0) yêu cầu **BlueMail tự viết
toàn bộ máy chủ thư** (SMTP vào/ra, MIME, DNS, DKIM/ARC, SPF/DMARC, lọc rác, kho thư, IMAP). Stalwart,
Postfix, Dovecot, ClamAV… chỉ được dùng **làm đối chứng trong kiểm thử**.

Những gì đã tìm hiểu về Stalwart v1.1.1 trước khi đặc tả đổi (bỏ, không dùng): cấu hình qua JMAP `x:*`,
thư mục SQL chỉ một cột bí mật, mạo danh qua `accountId` với quyền `impersonate`. Không còn liên quan.

## Z1. Mạng kiểm thử dev (`deploy/docker-compose.dev.yml`)

**Quyết định.** Mạng Docker cô lập `10.77.0.0/24` (dải 172.2x đã bị dự án khác trên máy dev chiếm).
Kế hoạch IP cố định (đồng bộ với `scripts/dev-gen-zones.py`):

| IP | Dịch vụ | Ghi chú |
|---|---|---|
| 10.77.0.53 | CoreDNS 1.12.4 | vùng `bluemail.test`, `acme.test`, `doitac.test`, PTR `0.77.10.in-addr.arpa` |
| 10.77.0.10 | PostgreSQL 16.16 | extension `unaccent`, `pg_trgm`, `pgcrypto` |
| 10.77.0.11 | Garage v2.5.0 (S3) | bucket `bm-messages`, `bm-attachments-large`, `bm-exports`, `bm-backups` |
| 10.77.0.12 | Valkey 8.1.12 | |
| 10.77.0.20 | Caddy (web/API/mta-sts/autoconfig) | từ Phase 1 |
| 10.77.0.25 | BlueMail.Mx (`mx.bluemail.test`) | Phase 0: bộ hứng thư Python (`sink`, profile `phase0`) thay chỗ |
| 10.77.0.26 | BlueMail.Outbound (`out1.bluemail.test`) | IP gửi đi, có PTR khớp, nằm trong SPF |
| 10.77.0.27 | BlueMail.Submission (`smtp.bluemail.test`) | |
| 10.77.0.28 | BlueMail.Imap (`imap.bluemail.test`) | Phase 11 |
| 10.77.0.30 | Postfix 3.7 + OpenDKIM (`mail.doitac.test`) | chỉ kiểm thử |
| 10.77.0.40 | Hộp công cụ đối chứng | chỉ kiểm thử |
| 10.77.0.41 | ClamAV 1.5.5 | profile `scanner-compare`, chỉ kiểm thử |
| 10.77.0.42 | Dovecot `imaptest` | profile `imap-compliance`, ghim theo digest (image chỉ có thẻ `latest`) |

Vùng DNS có: MX, A, PTR, SPF (`-all`), DKIM (khoá dev 2048-bit trong `deploy/dev/dkim/`), DMARC
(`bluemail.test`: `p=quarantine`; `doitac.test`: `p=reject; adkim=s; aspf=s`), MTA-STS, TLS-RPT, SRV
RFC 6186, cùng các bản ghi phục vụ kiểm thử DNS: chuỗi CNAME 2 bước (`alias1.bluemail.test`), RRset TXT lớn
(`bigtxt.bluemail.test`, buộc cắt UDP → TCP), MX rỗng RFC 7505 (`nullmx.doitac.test`), tên miền không MX
(`nomx.doitac.test`, kiểm A dự phòng).

Postfix `doitac.test` có hai địa chỉ cố định cho kiểm thử: `tempfail@doitac.test` → `451 4.3.0`,
`reject@doitac.test` → `550 5.1.1`.

**Bằng chứng (2026-11-23).** `scripts/dev-phase0-check.sh` chạy xanh:
- Postfix ký DKIM (`s=dt2026`, relaxed/relaxed, oversign `From`), tra MX `bluemail.test` qua CoreDNS, giao tới
  10.77.0.25; `dkimpy` kiểm chữ ký → `True`.
- Thư gửi vào `binh@doitac.test` nằm trong Maildir; OpenDKIM ghi `Authentication-Results`.
- `451 4.3.0` trả đúng ở `RCPT` cho `tempfail@doitac.test`; TLS 1.3 khi `STARTTLS`.

**Hệ quả.** Mọi phép thử interop chạy được không cần Internet.

## Z2. Công cụ đối chứng

Image `bluemail-dev/tools` (Python 3.12.12-slim-bookworm), **không** nằm trong image chạy thật:
`swaks`, `dig`, `dkimpy 1.1.8`, `authheaders 0.16.3`, `authres 1.2.0`, `checkdmarc 6.0.4`, `dnspython 2.9.2`,
`aiosmtpd 1.4.6`, `vobject 0.9.9` (đối chứng vCard), thư viện chuẩn `email`, `mailbox`, `imaplib`.
ClamAV 1.5.5 và `imaptest` chạy như container riêng theo profile. Lệnh dùng: `docs/06-kich-ban-kiem-thu.md`.

## Z3. Kho S3: **Garage v2.5.0**

**Bằng chứng.** GitHub API (2026-11-23): `minio/minio` — `archived: true`, lần đẩy cuối 2026-04-24, giấy phép
AGPL-3.0; image cộng đồng không còn phát hành. Garage (`deuxfleurs-org/garage`) phát hành đều (v2.5.0), image
`dxflrs/garage:v2.5.0`.

**Quyết định.** Dùng Garage, chạy **nguyên bản, không sửa mã, là dịch vụ riêng** nói chuyện qua giao thức S3 —
nghĩa vụ AGPL-3.0 (công bố mã sửa đổi) không phát sinh với BlueMail. BlueMail chỉ dùng API S3 chuẩn
(`PutObject`, `GetObject` có `Range`, `HeadObject`, `DeleteObject`, `ListObjectsV2`, multipart upload), nên đổi
sang SeaweedFS hoặc S3 đám mây chỉ là đổi cấu hình. Khởi tạo: `scripts/s3-init.sh` (idempotent).

Lưu ý Windows/Git Bash: chạy với `MSYS_NO_PATHCONV=1` để đường dẫn `/garage` không bị đổi.

## Z4. DNSBL / URIBL cho sản phẩm thương mại — **[CẦN CHỦ SẢN PHẨM]**

Bộ chấm điểm rác **phải chạy được khi không có DNSBL nào**; mọi nguồn mặc định **tắt**, quản trị viên bật trong
`spam.dnsbl_sources` sau khi đã có thoả thuận. Tóm tắt điều khoản theo hiểu biết hiện có — **phải xác nhận lại
bằng văn bản với từng nhà cung cấp trước khi bán**:

| Nguồn | Loại | Dùng thương mại | Ghi chú |
|---|---|---|---|
| Spamhaus ZEN / DBL (truy vấn công khai) | IP / tên miền | **Không** cho dịch vụ thương mại; truy vấn công khai còn bị chặn khi qua resolver công cộng | Thương mại: Spamhaus **DQS** (trả phí theo hộp thư/lượt truy vấn) |
| Spamhaus DQS | IP / tên miền | Có, trả phí | Khoá truy vấn riêng; ứng viên chính |
| Barracuda BRBL | IP | Miễn phí, cần đăng ký resolver | Kiểm lại điều khoản dùng cho nhà cung cấp dịch vụ |
| SpamCop | IP | Miễn phí, "tự chịu rủi ro" | Hay có dương tính giả; điểm thấp |
| Mailspike | IP | Miễn phí lưu lượng thấp; thương mại cần giấy phép | |
| PSBL (Passive Spam Block List) | IP | Miễn phí | Điểm thấp |
| SURBL | URI | Thương mại cần giấy phép (miễn phí dưới ngưỡng nhỏ) | |
| URIBL | URI | Thương mại cần giấy phép khi vượt ngưỡng | |
| abuse.ch (URLhaus) | URI | Dữ liệu CC0 | Dùng bản tải về, tra trong bộ nhớ, không tra DNS |

Mỗi nguồn có `license_note` trong CSDL; giao diện quản trị hiện ghi chú này cạnh công tắc.

**Đã làm (Phase 6).** Bảng `spam.dnsbl_sources` có sẵn 6 nguồn (Spamhaus ZEN/DBL qua DQS, Barracuda, SpamCop, PSBL,
SURBL), **tất cả tắt**. Tenant bật/tắt qua `PUT /api/v1/admin/spam/lists/{id}` (tạo bản riêng của tenant, không
sửa dòng chung). Mỗi truy vấn tối đa 3 giây; danh sách chậm không bao giờ làm trễ thư. Trả lời 127.255.255.x
(mã lỗi, ví dụ Spamhaus từ chối truy vấn) không tính là bị liệt kê.

## Z5. Ước lượng tải (ngưỡng cho phép thử tải)

Giả định một máy 8 nhân / 16 GB phục vụ **2.000 hộp thư** doanh nghiệp:

| Đại lượng | Giả định | Kết quả |
|---|---|---|
| Thư nhận / người / ngày | 60 (kể cả rác bị chặn trong phiên) | 120.000 thư/ngày ≈ 1,4 thư/s trung bình |
| Đỉnh nhận | ×10 trung bình | ≈ 14 thư/s → **ngưỡng phép thử 50 thư/s duy trì** (PROMPT 8.2) dư ~3,5 lần |
| Thư gửi / người / ngày | 20, trung bình 3 người nhận, 20 % ra ngoài | 40.000 thư/ngày; ~24.000 lượt giao ra ngoài |
| Cỡ thư trung bình | 75 KB (kể cả tệp) | ~9 GB/ngày nội dung nhận trước khử trùng |
| Dung lượng S3 / người dùng | tăng 1,5–3 GB/năm (sau khử trùng trong tenant) | 2.000 người ≈ 3–6 TB/năm |
| Kết nối web đồng thời | 25 % người dùng | 500 (PROMPT 8.2) |
| Kết nối IMAP IDLE | 1 người ≈ 1–2 thiết bị | 2.000–4.000 → ngưỡng phép thử 2.000 |

Các số này là giả định ban đầu; Phase 13 đo thật và cập nhật.

## Z6. Cổng 25 ra ngoài và PTR — **[CẦN CHỦ SẢN PHẨM, báo ngay]**

Không kiểm được từ máy dev (mạng gia đình/văn phòng thường chặn cổng 25 ra ngoài) và **không tự kiểm trên hạ tầng
thật khi chưa được phép**. Hiện trạng chung đã biết:

- AWS EC2, Google Cloud, Azure: chặn cổng 25 ra ngoài mặc định; AWS mở theo yêu cầu kèm PTR, GCP **không mở**,
  Azure chỉ mở cho một số loại hợp đồng.
- Nhà cung cấp VPS/IDC Việt Nam (VNPT, Viettel IDC, FPT, CMC…): thường mở theo yêu cầu, PTR đặt qua phiếu hỗ trợ.

Việc chủ sản phẩm cần làm trước Phase 5 (gửi ra ngoài): chọn hạ tầng, xin mở cổng 25 ra, đặt PTR cho từng IP
gửi khớp tên `HELO` (ví dụ `out1.<tên miền dịch vụ>`). Trong lúc chờ, BlueMail.Outbound hỗ trợ **smarthost**
(PROMPT 2.4) để gửi qua dịch vụ chuyển tiếp có sẵn.

**Đo ngày 2026-11-24 (mạng dev, VNPT):** cổng 25 ra ngoài mở; IP 14.169.234.77 có PTR chung `static.vnpt.vn` (không FCrDNS) → chưa đủ để gửi tới Gmail/Outlook. Cần IP có PTR đặt được và một tên miền thật.

## Z7. Danh sách băm mã độc cho `BlueMail.Scanner` (lớp 7)

| Nguồn | Giấy phép | Cập nhật | Cách tải |
|---|---|---|---|
| **MalwareBazaar** (abuse.ch) — danh sách SHA-256 | Dữ liệu **CC0**, cho phép thương mại | liên tục; bản "recent" mỗi 5 phút, bản đầy đủ hằng ngày | HTTPS từ `bazaar.abuse.ch/export/` (cần `Auth-Key` miễn phí của abuse.ch) |
| abuse.ch **URLhaus** | CC0 | liên tục | dùng cho URI xấu trong PDF/HTML (lớp 5–6) |

**Quyết định.** Dùng MalwareBazaar (SHA-256) + URLhaus. Worker tải định kỳ, kiểm định dạng, nạp vào bộ nhớ
(`HashSet` 32 byte/mục; vài triệu mục ≈ <200 MB) và lưu bản sao lên S3 `bm-backups/scanner/`. Không có khoá
`Auth-Key` thì lớp 7 tắt và ghi cảnh báo — bộ quét vẫn chạy lớp 1–6 và 8.
Không dùng chữ ký ClamAV (giấy phép GPL của bộ mẫu không phù hợp nhúng vào sản phẩm).

## Z8. Bộ thư mẫu (`tests/BlueMail.Corpus`)

**Quyết định.** Toàn bộ thư mẫu **tự dựng từng byte** bằng `tests/BlueMail.Corpus/generate.py` (không có dữ liệu
cá nhân, không vướng giấy phép), mô phỏng cấu trúc thư của Outlook, Gmail, Thunderbird, Apple Mail, Yahoo và hệ
thống gửi thông báo tự động. Phiên bản đầu: **46 thư** (27 đúng chuẩn, 19 sai chuẩn):

- Bảng mã: UTF-8, ISO-8859-1/7/8/9, windows-1250/1251/1256/1258 (dấu thanh tổ hợp), KOI8-R, ISO-2022-JP,
  Shift_JIS, GB2312, Big5, EUC-KR, TIS-620; emoji; tiêu đề UTF-8 thô RFC 6532; RTL (Ả Rập, Do Thái).
- Cấu trúc: `multipart/related` + `cid:`, `multipart/alternative`, tên tệp RFC 2231 nhiều đoạn, RFC 2047 B/Q,
  `message/rfc822` lồng, DSN `multipart/report`, `text/calendar` iMIP, `format=flowed`, nhóm địa chỉ, lồng 8 tầng.
- Sai chuẩn: thiếu ranh giới đóng, ranh giới khai khác thực tế, LF trần, 8-bit trong tiêu đề không khai báo
  (UTF-8 và windows-1258), base64 có rác, tiêu đề lặp, nhãn bảng mã sai/lạ, dòng > 998 byte, tiêu đề thiếu dấu
  `:`, không có thân, QP sai, tham số mở ngoặc kép không đóng, lồng 120 tầng (vượt giới hạn), byte NUL, từ mã hoá
  trong chuỗi ngoặc kép, ngày không đọc được, từ mã hoá bị cắt giữa ký tự nhiều byte.

`.gitattributes` đánh dấu `tests/BlueMail.Corpus/**` là `-text` để giữ nguyên CRLF/byte. Mỗi lỗi do phép đối
chứng bắt được sẽ thêm thư gây lỗi vào bộ này (PROMPT 14.23). Thư thật xin phép người dùng sẽ bổ sung khi có,
sau khi bỏ thông tin cá nhân.

Ghi nhận ban đầu từ `email` của Python (để làm danh sách ngoại lệ ở Phase 2): Python không ghép được từ mã hoá
RFC 2047 bị cắt giữa ký tự nhiều byte; ném `LookupError` với bảng mã lạ; hiện `�` với tiêu đề windows-1258
thô. BlueMail chủ ý làm tốt hơn ở các điểm này (PROMPT 2.6.1: không bao giờ ném lỗi làm mất thư).

---

## D1. Image .NET: một image dùng chung (sẽ chốt chi tiết ở Phase 1)

Một image `bluemail/server` chứa mọi tiến trình .NET, chọn tiến trình bằng lệnh khởi động
(`bluemail mx|submission|outbound|imap|api|identity|worker`). Lý do: một lần build, một bộ phụ thuộc, triển khai
và quay lui đồng bộ; các tiến trình vẫn chạy ở container riêng (PROMPT 2).

## D2. Băm mật khẩu Argon2id bằng Konscious.Security.Cryptography — **[CẦN CHỦ SẢN PHẨM xác nhận]**

**Bối cảnh.** PROMPT 8.1 yêu cầu Argon2id; nguyên tắc 8 chỉ cho dùng mật mã của `System.Security.Cryptography`,
nhưng BCL .NET 10 **chưa có Argon2**. Hai lựa chọn: (a) PBKDF2-SHA512 của BCL (mặc định ASP.NET Identity),
(b) thư viện Argon2 đã kiểm chứng.

**Quyết định.** Dùng `Konscious.Security.Cryptography.Argon2` 1.3.1 (MIT) — chỉ cho băm mật khẩu và mã khôi phục,
không dùng trong đường xử lý thư. Định dạng chuỗi PHC `$argon2id$v=19$m=19456,t=2,p=1$…` (tham số tối thiểu của
OWASP), đọc lại tham số khi kiểm nên tăng tham số về sau không phá thư cũ (`SuccessRehashNeeded`). Tham số bất thường
từ dòng CSDL bị sửa (m > 1 GiB…) bị từ chối, không đốt CPU. Nếu chủ sản phẩm không chấp nhận thư viện ngoài BCL thì
đổi sang PBKDF2 là thay `IPasswordHasher<User>` — một lớp.

## D3. API kiểm thẻ bằng khoá công khai tĩnh, không gọi discovery

BlueID ký access token (JWT `at+jwt`, RS256, khoá RSA 3072 từ `BM_OIDC_SIGNING_KEY`); API kiểm bằng phần công khai
của cùng khoá (`Microsoft.AspNetCore.Authentication.JwtBearer`), không phụ thuộc mạng tới BlueID lúc kiểm. Access
token sống 15 phút; **mọi yêu cầu** vẫn qua `ISessionValidator` (đệm 30 s, xoá đệm tức thì qua kênh Valkey
`bm:invalidate-user`) nên khoá tài khoản/thu hồi phiên/đổi mật khẩu có tác dụng ngay với thẻ đang cầm. Thẻ mang
`bm_sid` (phiên), `bm_stamp` (security stamp), `bm_tenant`.

## D4. Một tenant "nền tảng"

Quản trị viên nền tảng là người dùng của tenant duy nhất có `kind = PLATFORM` (ràng buộc duy nhất ở CSDL). Lỗi
đăng nhập với địa chỉ không tồn tại được ghi `login_events` dưới tenant này (để mọi dòng vẫn có `tenant_id`).

## D5. Bộ lọc tenant đóng mặc định

Bộ lọc toàn cục EF Core: `tenant_id = tenant hiện tại AND deleted_at IS NULL`. Khi chưa đặt tenant thì **không dòng
nào khớp** (có phép thử). Mã cấp nền tảng phải gọi `IgnoreQueryFilters()` tường minh: tra người dùng lúc đăng nhập
(địa chỉ duy nhất toàn hệ thống), `ISessionValidator`, danh sách tenant của quản trị nền tảng (được canh bằng quyền),
`IMailStore` (luôn ràng `tenant_id` tường minh từ `MailboxAccess`).

## D6. Bảng thư phân vùng

`mail.messages` và `mail.message_labels` phân vùng HASH(tenant_id) 16 phần, tạo bằng migration SQL viết tay
(`MailStorePartitionedTables`, EF loại hai bảng khỏi migration sinh tự động). Khoá chính gồm `tenant_id`; ràng buộc
UID duy nhất là `(tenant_id, label_id, imap_uid)` — tương đương `(label_id, imap_uid)` vì `label_id` là uuid toàn cục.
Cấp UID/modseq bằng `UPDATE … RETURNING` nguyên tử (có phép thử 40 yêu cầu song song).

## D7. Khoá Data Protection lưu trong PostgreSQL

Cookie của BlueID và mã thiết lập 2FA được bảo vệ bằng ASP.NET Core Data Protection, vòng khoá lưu ở
`identity.data_protection_keys` để mọi phiên bản BlueID dùng chung và khởi động lại không mất phiên.

## D8. Thẻ của SPA nằm trong sessionStorage

`oidc-client-ts` lưu thẻ trong `sessionStorage` của gốc web (không cookie đọc được từ nội dung thư); thư HTML luôn
hiển thị trong iframe sandbox không `allow-same-origin` (Phase 4) nên không chạm được kho này. Làm mới bằng refresh
token (`offline_access`), mỗi lần làm mới BlueID hỏi lại `ISessionValidator`.

## D9. Proxy tin cậy

Chỉ đọc `X-Forwarded-For/Proto` từ các dải `BM_TRUSTED_PROXIES` (mặc định 10/8, 172.16/12, 192.168/16 — mạng Docker).
Bằng chứng cần thiết: lần chạy thật đầu tiên mạng Docker là 192.168.16.0/20, mặc định cũ chỉ có 172.16/12 nên BlueID
coi yêu cầu là HTTP và OpenIddict trả `ID2083` (docs/08 BUG-004).

## D10. 7z: không liệt kê được thư mục nén LZMA — **[CẦN CHỦ SẢN PHẨM]**

7-Zip mặc định nén thư mục (kEncodedHeader) bằng LZMA. BCL không có LZMA; nguyên tắc "không thư viện xử lý của bên
thứ ba" (PROMPT 0) không cho thêm thư viện, còn tự viết bộ giải LZMA chỉ để đọc tên tệp là khối lượng lớn. Quyết định
hiện tại: tệp 7z có thư mục nén → `archive_unlistable`, mức theo chính sách (mặc định **nghi ngờ**, quản trị viên có
thể chặn hẳn). 7z với thư mục không nén thì liệt kê tên và áp luật chặn bình thường. Phương án khác cần chủ sản phẩm
quyết: (a) tự viết bộ giải LZMA (ước lượng vài ngày, kèm fuzz), (b) chặn mọi 7z như Gmail không chặn.

## D11. Khác biệt với Python `email` là quyết định có lý do

So sánh với `email` của Python (PROMPT 11) cho thấy 8 điểm BlueMail chủ ý khác (danh sách và lý do trong
`tests/BlueMail.Corpus/python-differences.json`): ở các thư sai chuẩn, BlueMail đọc ra chữ có nghĩa thay vì ký tự
thay thế (đoán bảng mã có kiểm soát, ghép từ mã hoá bị cắt), giới hạn độ sâu lồng, và hiểu `-0000` là UTC theo
RFC 5322. Mục nào trong danh sách không còn khác biệt thì phép thử đỏ để buộc dọn danh sách.

## D12. Khoá của mạng dev nằm trong git (đã xác nhận với chủ sản phẩm)

`deploy/.env.dev` (khoá gốc, khoá OIDC, khoá S3, mật khẩu mẫu) và `deploy/dev/dkim/*.pem` (khoá DKIM của các tên
miền giả `*.test`) được commit có chủ ý để ai clone repo cũng dựng được mạng thử nghiệm ngay. GitGuardian cảnh báo
"Generic Encryption Key / High Entropy Secret" ngày 2026-11-23; đã kiểm: khoá của bản chạy thật (`deploy/.env`,
`deploy/.env.local`) **chưa từng** vào lịch sử git và khác hoàn toàn khoá dev. Chủ sản phẩm quyết định giữ nguyên
(cảnh báo là dương tính giả). Quy tắc: không bao giờ dùng khoá dev cho tên miền thật; `scripts/install.sh` sinh
khoá ngẫu nhiên cho mọi bản cài thật.

## D13. Hàng đợi gửi đi: thuê bao (lease) thay vì giữ khoá giao dịch

Người nhận được "thuê" (`locked_until`) bằng một lệnh UPDATE … `FOR UPDATE SKIP LOCKED` rồi giao dịch kết thúc ngay;
phiên SMTP chạy ngoài giao dịch CSDL. Tiến trình chết → thuê hết hạn → tiến trình khác nhận lại. Kết quả ghi ngay
sau khi máy chủ nhận trả lời. Khoảng hở duy nhất có thể gửi trùng là "máy nhận đã trả 250 nhưng ta chết trước khi
ghi" (mili giây), là bản chất của SMTP (giao ít nhất một lần, RFC 5321 6.1); máy nhận chưa trả lời cuối thì không
tính là đã giao (phép thử `Worker_killed_before_the_final_reply…`).

## D14. Envelope-from là địa chỉ người gửi; VERP từ Phase 12

Thư trả lại đến chậm (bounce không đồng bộ, ARF) được xử lý ở Phase 12 (PROMPT mục 13). Tới lúc đó envelope-from là
chính địa chỉ người gửi để thư trả lại của máy khác về đúng hộp thư người gửi, thay vì một địa chỉ VERP mà `mx` chưa
biết xử lý (sẽ bị từ chối 550 và mất).

## D15. Một cây biểu thức cho tìm kiếm và bộ lọc; gấp chữ bằng PostgreSQL

`SearchParser` (BlueMail.MailStore/Search) dựng cây; `SearchSql` dịch sang SQL tham số hoá cho tìm kiếm, `SearchMatcher`
chạy cây trong bộ nhớ cho bộ lọc lúc giao thư (thư chưa nằm trong CSDL). Để hai lối không lệch nhau, việc bỏ dấu và
chữ thường ở bộ lọc **cũng do PostgreSQL làm** (`PgTextFolder`: một truy vấn `f_unaccent(lower(x))` cho cả lô chuỗi),
đúng hàm mà SQL tìm kiếm dùng. Phép thử `Search_in_sql_and_the_filter_matcher_agree_on_every_operator` chạy 33 câu
trên thư tiếng Việt, Nhật, Trung, Ba Lan, Đức và đòi hai lối cho cùng kết quả.

## D16. Chuyển tiếp: SRS với khoá suy ra từ khoá chủ; trả lời tự động 4 ngày/lần

- SRS0 (hash 4 ký tự base32 từ HMAC-SHA256, ngày mod 1024, hạn 21 ngày); khoá = HKDF(khoá chủ, "bluemail-srs-v1"),
  không thêm biến môi trường. Địa chỉ SRS chỉ nhận thư trả về (người gửi rỗng) — không thành relay mở.
- Thư chuyển tiếp mang bộ ARC của tên miền người dùng (ghi kết quả SPF/DKIM/DMARC đã kiểm) và tiêu đề
  `X-BlueMail-Loop` (mã băm hộp thư); thư đã đi qua hộp thư này hoặc có > 25 `Received` thì không chuyển tiếp nữa.
- Thư chuyển tiếp bị trả lại: DSN của BlueMail.Outbound về **người gửi gốc** (giải SRS), như MTA khác sẽ làm.
- Trả lời tự động: mỗi người gửi một lần trong 4 ngày (như Gmail), bộ đếm xoá khi người dùng lưu lại thiết lập.
  "Chỉ trả lời danh bạ" dùng danh bạ (kể cả "Liên hệ khác" tự lưu khi gửi) từ Phase 8.


## D17. Phân loại và "quan trọng" chỉ bằng quy tắc nhìn thấy được

Không dùng mô hình học máy cho tab và mức quan trọng (PROMPT 6.5/6.6 đòi "giải thích được"). Thứ tự: người trong danh bạ →
Chính; quy tắc tên miền / List-Id của tenant rồi của hệ thống (`mail.category_rules`, quản trị viên sửa được); `List-Id` không
kèm hủy đăng ký → Diễn đàn; `List-Unsubscribe` hoặc `Precedence: bulk` → Quảng cáo; `Auto-Submitted` hoặc người gửi
noreply/notifications → Cập nhật; còn lại → Chính. Quan trọng: người mình gửi thư ≥ 3 lần, hoặc đồng nghiệp cùng tổ chức gửi
thẳng (To) cho mình; thư hàng loạt không bao giờ tự thành quan trọng. Bộ lọc của người dùng luôn được áp sau và thắng.

## D18. Cài đặt người dùng ở máy chủ, một tài liệu JSON

`mail.user_settings.settings` (jsonb) theo PROMPT mục 4; máy chủ chuẩn hoá mọi giá trị (giá trị lạ về mặc định) nên một máy khách
cũ không thể lưu thứ máy chủ không đọc được. Giao diện (chủ đề, mật độ, khung đọc, hoàn tác) đọc từ đây và theo người dùng trên
mọi thiết bị; store cục bộ chỉ là bản sao.

## D19. Báo cáo: XLSX tự viết, PDF qua hộp thoại in của trình duyệt

PROMPT 7.5 đòi xuất Excel và PDF. XLSX là gói ZIP + vài tệp XML (SpreadsheetML), tự viết được bằng `System.IO.Compression`
(`Xlsx.cs`, có kiểm đơn vị); không cần thư viện. PDF: một bộ dựng PDF đúng chuẩn có phông tiếng Việt nhúng là việc lớn và
không đem lại gì hơn hộp thoại in của trình duyệt — trang báo cáo có kiểu in riêng (`@media print`: ẩn thanh điều hướng,
bộ lọc, phân trang) nên "In / PDF" → "Lưu dưới dạng PDF" cho đúng bảng và biểu đồ đang xem. Mọi tệp xuất ghi rõ khoảng thời
gian và "đầy đủ / bị cắt ở N dòng" (PROMPT 14).

## D20. Chính sách: khoá có kiểu, kế thừa đơn vị → tổ chức → mặc định

`admin.policies (tenant_id, org_unit_id NULL, key, value jsonb)`, duy nhất theo (tenant, đơn vị, khoá). Danh sách khoá, kiểu và
mặc định nằm ở một chỗ (`PolicyKeys`); API từ chối khoá lạ (404) và giá trị sai kiểu (400). Mỗi khoá phải có nơi đọc — phép thử
quy ước `Every_policy_key_has_a_reader` đỏ khi có khoá không ai dùng, để không có "cài đặt chỉ để trưng". Bảng
`tenant.mail_policy` của Phase 7 được chuyển dữ liệu vào đây rồi bỏ.

## D21. Đăng nhập hộ để hỗ trợ: phiếu một lần, phiên có người thực hiện

Quản trị nền tảng nhập lý do → phiếu ngẫu nhiên 256 bit (lưu băm SHA-256, dùng một lần, 10 phút) → BlueID tạo phiên 1 giờ cho
người dùng với `actor_user_id` của quản trị viên. Nhật ký kiểm toán ghi cả lúc tạo phiếu và lúc dùng; quản trị viên của tổ chức
nhận thư báo; giao diện người dùng hiện dải cảnh báo suốt phiên. Không có cách đăng nhập hộ im lặng.

## D22. Giữ pháp lý và lưu giữ: đếm lại từ nguồn, quyết định trong chính câu xoá

`mail.messages.legal_hold_count` là cột chép sẵn, luôn tính lại bằng `compliance.f_recompute_hold_counts` (không cộng dồn,
PROMPT 14.4) khi đặt/gỡ lệnh giữ và khi người dùng đổi phòng ban; thư mới nhận số của hộp thư ngay trong câu INSERT. Lệnh giữ
theo người/phòng ban phủ cả thư đến sau; lệnh giữ theo truy vấn phủ những thư khớp lúc đặt (`compliance.hold_messages`, tối đa
500 000). "Xoá vĩnh viễn" (người dùng, dọn Thùng rác 30 ngày, quy tắc DELETE_AFTER) dùng một câu UPDATE duy nhất: luôn đặt
`deleted_at` (biến khỏi giao diện), chỉ đặt `expunged_at` khi `legal_hold_count = 0` và đã qua KEEP_MIN — cùng một câu, nên không
có khe giữa kiểm tra và xoá. Thư bị ẩn mà sau này hết bị giữ được `ExpungeReleasedAsync` xoá hẳn mỗi giờ. KEEP_MIN không có điều
kiện tìm (phải kiểm được trong câu xoá); DELETE_AFTER có.

## D23. Nhập thư: máy khách IMAP tự viết, chống trùng hai lớp, không mở SSRF

Nguồn IMAP: chỉ địa chỉ công khai và cổng 143/993 (cấu hình được cho mạng thử nghiệm), mật khẩu mã hoá bằng khoá tenant và xoá
khi việc nhập kết thúc. Gmail: chỉ đọc `[Gmail]/All Mail` (nhãn qua `X-GM-LABELS`) cùng Thư rác/Thùng rác. Chống trùng: vị trí
nguồn (tài khoản + thư mục + UIDVALIDITY + UID, hoặc băm tệp + vị trí) là khoá duy nhất; cùng nội dung (SHA-256) gặp ở thư mục
khác chỉ thêm nhãn. Một việc nhập mỗi hộp thư (ràng buộc duy nhất). Thư nhập không chạy bộ lọc/trả lời tự động/chuyển tiếp
nhưng vẫn qua bộ quét tệp. mbox theo mboxrd khi ghi; đọc chấp nhận cả mboxo (dòng ">From " gốc trong tệp mboxo mất một '>' —
giới hạn vốn có của định dạng). Nghiệm thu với Gmail/Outlook.com thật cần hộp thư thử nghiệm của chủ sản phẩm (docs/06 P10-12).

## D24. IMAP: nhãn là thư mục, cờ dùng chung, \Recent trong tiến trình, tìm kiếm chính xác có giới hạn

Như Gmail IMAP: mỗi nhãn là một thư mục, một thư ở nhiều thư mục; `\Seen`, `\Flagged`, `\Answered`, `$Forwarded`, từ khoá
thuộc về thư (mọi thư mục thấy giống nhau), còn `\Deleted` thuộc về cặp (thư, thư mục) (`mail.message_labels.imap_deleted`).
EXPUNGE ở Thùng rác/Thư rác là xoá vĩnh viễn (qua câu xoá duy nhất, D22), ở thư mục khác là gỡ nhãn. COPY = thêm nhãn, MOVE =
thêm nhãn + gỡ nhãn nguồn; Starred/Important là cờ. "Tất cả thư" là thư mục `All Mail` (`\All`) từ D51.
`\Recent` (RFC 3501) do tiến trình IMAP nhớ (thư mục → UID cao nhất đã có phiên thấy); khởi động lại thì không thư nào
"recent" — RFC 9051 đã bỏ cờ này, phần mềm thư hiện nay không dựa vào nó. SEARCH: thư mục tới 5 000 thư thì đọc thư thật
(chuỗi con trong tiêu đề đã giải mã và các phần văn bản, SENT* theo múi giờ ghi trong Date); lớn hơn dùng cột chỉ mục và chỉ
mục từ (nhanh, theo từ). Kiểm chứng: `imaptest` của Dovecot 0/460 lệnh cơ bản sai.

## D25. Đăng nhập phần mềm thư: mật khẩu, mật khẩu ứng dụng, thẻ BlueID

IMAP và SMTP nộp thư chỉ nhận mật khẩu sau TLS. Mật khẩu tài khoản dùng được khi chưa bật 2FA; khi đã bật thì bắt buộc mật khẩu
ứng dụng (16 chữ, lưu SHA-256 — đủ vì ngẫu nhiên 75 bit, không phải mật khẩu người đặt). XOAUTH2/OAUTHBEARER nhận access token của
BlueID (kiểm chữ ký, issuer, audience, rồi `ISessionValidator` như web). Dò mật khẩu: 10 lần sai/tài khoản, 30 lần/IP trong 15 phút
thì khoá tạm, không kiểm tiếp (không làm "máy hỏi mật khẩu"). Thu hồi mật khẩu ứng dụng, khoá tài khoản, đổi mật khẩu → kênh
Valkey `bm:invalidate-user` → kết nối IMAP đang mở của người đó bị đóng ngay.

## D26. DNSSEC tự kiểm, DANE trước MTA-STS, gốc không có DNSSEC thì "không xác định"

`BlueMail.Dns.DnssecValidator` hỏi máy phân giải với DO+CD (lấy chữ ký, không để máy phân giải lọc) và tự dựng chuỗi tin
cậy từ khoá gốc KSK-2017/KSK-2024 (DS SHA-256 nhúng trong mã) qua DS → DNSKEY; chữ ký thuật toán 8, 13, 14 bằng
`System.Security.Cryptography`; NSEC/NSEC3 chứng minh không tồn tại (kể cả opt-out). Vùng chỉ ký bằng thuật toán khác
= không an toàn (RFC 4035 §5.2). Một bản ghi NSEC có NS mà kèm A/TXT… (kiểu "black lies" của CoreDNS, Cloudflare)
**không** phải điểm uỷ quyền (BUG-061). Nếu máy phân giải không trả DNSKEY của gốc thì kết quả là `Indeterminate`
("không có DNSSEC"), không phải `Bogus`: trên mạng không có DNSSEC, gửi thư vẫn chạy như trước khi có DANE, log ghi rõ.
Sai chữ ký thật → `Bogus` → không gửi tới MX đó (RFC 7672 §2.2.1). DANE dùng DANE-TA/DANE-EE, bỏ qua PKIX-*; có DANE thì
không xét MTA-STS (RFC 8461 §2). Vùng ký riêng (dev `doitac.test`) tin qua `BM_DNSSEC_ANCHORS`. Kiểm chứng: cùng kết quả
với bộ kiểm dựng trên dnspython (`tests/interop/dnssec_check.py`) trên 16 tên thật và vùng dev do CoreDNS ký.

## D27. VERP, thư trả lại muộn, ARF và tự khoá gửi

`MAIL FROM` thư của người dùng = `bounces+<id hàng đợi>.<12 hex HMAC>.<8 hex thẻ tên miền người nhận>@<tên miền người gửi>`
(thẻ thêm từ BUG-185: báo cáo tới địa chỉ đó chỉ được tính cho người nhận thuộc tên miền ấy; địa chỉ cũ không thẻ chỉ được
tính khi thư gửi tới đúng một tên miền) (khoá dẫn xuất từ khoá chủ,
khác khoá SRS): SPF vẫn căn chỉnh DMARC vì cùng tên miền, MX chỉ nhận VERP có mã kiểm đúng (không thành chỗ chuyển tiếp
mở). Thư hệ thống (DSN, chuyển tiếp SRS) giữ địa chỉ cũ. Báo cáo trả lại muộn / ARF được xử lý trong MX (không lưu như
thư thường); mỗi (thư, người nhận, loại) ghi một lần (ràng buộc duy nhất). Ngưỡng tự khoá (24 giờ, ≥ 20 người nhận:
trả lại cứng > 10 %, hoặc ≥ 3 khiếu nại và > 0,3 %) là mức các nhà cung cấp lớn coi là lạm dụng; khoá ở cột
`identity.users.sending_locked_at`, chỉ quản trị viên tổ chức mở, có nhật ký kiểm toán.

## D28. Dải IP, làm ấm, PTR

Dải IP là hạ tầng nền tảng (không có `tenant_id`, như `mta.destination_limits`); tổ chức trỏ tới dải qua
`tenants.ip_pool_id`. Trần làm ấm theo ngày UTC, đếm số người nhận đã giao (`mta.sending_ip_days`, upsert cộng dồn).
Thư bị giữ vì trần không tính là một lần thử (không bao giờ dẫn tới DSN). IP chỉ được dùng khi PTR = HELO và HELO trỏ lại
IP (kiểm mỗi giờ). Không có dải áp dụng cho tổ chức → địa chỉ của máy (BUG-062).

## D29. Chế độ bảo mật

Chỉ người nhận ngoài hệ thống nhận liên kết; người trong hệ thống nhận thư (đã ở trong cùng kho, cùng chính sách giữ
thư). Mã liên kết = HMAC(khoá, id thư + địa chỉ) nên gửi lại sau sự cố tạo đúng liên kết cũ và không xếp hàng thêm
(chống trùng bằng Message-ID của thư báo); chỉ lưu SHA-256 của mã. Nội dung là bản đã soạn (blob mã hoá của tenant),
hiển thị qua cùng bộ lọc HTML như khi đọc thư, ảnh ngoài luôn chặn. Mã 6 số: 10 phút, 5 lần sai, 1 mã/phút. Không
có DRM: trang nói rõ không ngăn được chụp màn hình.

## D30. Danh sách hội thoại ở quy mô lớn: đọc có trần, gom trong bộ nhớ hoặc duyệt theo thời gian

Trước Phase 13 mỗi lần mở danh sách đếm và gom **mọi** thư của nhãn theo hội thoại (O(N), hai lần): 100k thư ≈ 390 ms,
600k thư 1,8 s; tìm kiếm trên 1M thư p95 ≈ 3 s. Nay (`PgMailStore.ListConversationsAsync`): một truy vấn đọc tối đa
`CountCap + 1` = 10.001 thư khớp theo bất kỳ thứ tự nào chỉ mục cho (GIN, trigram, nhãn). ≤ 10.000: gom trong bộ nhớ,
tổng chính xác. Lớn hơn: tổng là "hơn 10.000" (`TotalExact = false`, web hiện "1–50 trên rất nhiều") và trang được dựng
bằng cách duyệt thư mới nhất trước theo chỉ mục `(tenant, mailbox, received_at, id)`, dừng khi đủ hội thoại. Con trỏ là
thư mới nhất của hội thoại cuối trang (thời gian, id theo thứ tự uuid của PostgreSQL) — cả hai đường dùng chung nghĩa,
phép thử `ConversationPagingTests` buộc chúng cho cùng kết quả. Chỉ mục bao phủ hẹp `ix_messages_list_cover` và trigram
đúng biểu thức tìm `subject:`/`from:` (migration `MessageListCoverIndex`).
Sắp xếp theo người gửi / tiêu đề / kích thước (Outlook "Sort by") chỉ dùng đường gom trong bộ nhớ: cùng một lần đọc lấy thêm
`from_name/from_addr`, `normalized_subject`, `size`, sắp các hội thoại rồi chia trang bằng con trỏ vị trí `o:<n>`. Danh sách vượt
`CountCap` vẫn theo ngày; `ConversationPage.Sort` cho web biết thứ tự đã dùng để báo người dùng.

## D31. Tiến trình `worker`, kích thước pool kết nối

`api` và `worker` cùng một tệp chạy, chọn bằng `BM_ROLE` (`api` chỉ phục vụ HTTP, `worker` chạy việc nền; không đặt =
cả hai, cho dev). Mỗi tiến trình đặt `BM_DB_MAX_POOL` (identity/worker/submission/outbound 20, api/mx/imap 40 — tổng
~200) và PostgreSQL `max_connections=300`: khi 2.000 phiên IMAP IDLE cùng được đánh thức, tiến trình IMAP chờ trong
pool của mình thay vì làm cạn kết nối của MX (BUG-069).

## D32. Thư ngoại tuyến: bản lưu mã hoá theo phiên, người dùng bật trên từng thiết bị

Ban đầu (Phase 13) PWA không lưu thư trên máy. Từ 2026-12 có thư ngoại tuyến như Outlook trên web / Gmail ngoại tuyến:

- **Bật theo thiết bị**: Cài đặt › Chung › Ngoại tuyến (lưu ở `localStorage` của trình duyệt đó), chọn 7, 30 hoặc 90
  ngày. Mặc định tắt. Chính sách tổ chức `offline_mail` (mặc định cho phép) tắt được cho cả tenant; khi tắt, máy chủ
  trả 403 `offline_disabled` và trình duyệt xoá bản lưu.
- **Khoá gắn với phiên**: `GET /api/v1/me/offline` trả khoá AES-256 =
  `HMACSHA256(KeyService.DeriveKey("offline-mail"), tenant:user:session)`; phiên = SHA-256 rút gọn của mã phiên BlueID.
  Trình duyệt nhập khoá thành `CryptoKey` không xuất được (`extractable: false`) và giữ trong IndexedDB; mọi thứ
  (hội thoại, nội dung, tệp đính kèm, hàng đợi, chỉ mục tìm kiếm) được niêm phong AES-GCM trước khi ghi. Không có
  khoá thì dữ liệu trên đĩa không đọc được; khoá chỉ dùng được trong trình duyệt đó.
- **Xoá**: khi đăng xuất, khi máy chủ trả 401 (phiên bị thu hồi ở BlueID, đăng xuất ở nơi khác), khi phiên đổi, khi
  chính sách tắt, khi người dùng tắt. Lúc khởi động mà máy chủ nói không còn phiên thì cũng xoá trước khi chuyển sang
  đăng nhập. Riêng thư và thao tác người dùng tạo lúc mất mạng mà chưa gửi thì không có ở đâu khác: khi phiên hết hạn hoặc
  bị thu hồi, chúng được để riêng (vẫn niêm phong bằng khoá phiên cũ) và gửi khi đúng người đó đăng nhập lại trên máy này;
  người khác đăng nhập, hoặc chủ động đăng xuất, thì xoá (BUG-660).
- **Nội dung**: `GET /api/v1/mail/offline/package` (25 hội thoại/trang: tóm tắt, hội thoại, nội dung không ảnh ngoài)
  theo `newer_than:{days}d`; đồng bộ tiếp theo dùng `/api/v1/mail/changes?sinceModseq` rồi lấy lại đúng các hội thoại
  đổi (`threadIds`). Đồng bộ lúc mở, mỗi 5 phút và khi có mạng lại. Thêm `/me`, cài đặt, nhãn. Tệp đính kèm chỉ giữ
  những tệp đã mở. Giới hạn: min(500 MB, nửa hạn mức trình duyệt); vượt thì bỏ tệp đính kèm trước, rồi hội thoại cũ nhất.
- **Khi mất mạng**: `api/client.ts` trả lời từ bản lưu (danh sách, hội thoại, nội dung, tìm kiếm trên chỉ mục với
  `is:`, `has:attachment`, `from:`, `subject:`, `category:`, `in:` và chữ thường). Thao tác (đọc, gắn sao, xoá, lưu
  trữ, nhãn, ghim, …) áp dụng ngay trên bản lưu và vào hàng đợi; thư soạn mới thành nháp `offline-<uuid>`, "Gửi" thì
  chờ. Có mạng lại: gửi hàng đợi theo thứ tự; máy chủ từ chối thì máy chủ thắng, thay đổi bị bỏ và người dùng được báo;
  thư không gửi được nằm lại trong Thư nháp. React Query chạy `networkMode: "offlineFirst"` để yêu cầu vẫn tới được
  bản lưu.
- **Service worker** vẫn không cache dữ liệu người dùng: chỉ khung, `/assets/*` và `config.json` (cấu hình công khai).
  Trình soạn thảo và xem PDF được tải sẵn khi đã có bản lưu, để dùng được khi mất mạng.

Lý do: lưu thư trên máy dùng chung là rủi ro, nên chỉ lưu khi người dùng bật trên thiết bị đó, luôn mã hoá bằng khoá
máy chủ cấp cho đúng phiên, và xoá khi phiên kết thúc. Gói đầu vẫn nhỏ (trang ít dùng tải khi cần).

## D33. Số đếm nhãn nhớ theo modseq

Mọi thay đổi có thể làm đổi số đếm (giao thư, đổi cờ/nhãn, xoá, tạo/xoá nhãn) đều cấp `highest_modseq` mới của hộp thư
trong cùng giao dịch. `MailboxCountCache` (mỗi tiến trình) nhớ số đếm theo nhãn và dung lượng theo (hộp thư, modseq):
cùng modseq thì đúng bằng kết quả đếm lại, nên vẫn giữ "số đếm lấy từ chính các hàng" (PROMPT 14.7); các yêu cầu đồng
thời cùng modseq dùng chung một lần tính. Mỗi lượt xem chỉ còn một truy vấn đọc `highest_modseq`.


## D34. Dọn blob S3 không còn tham chiếu

Blob đánh địa chỉ theo nội dung (một object cho mỗi tenant + SHA-256), nhiều nơi cùng dùng: thư, hàng đợi gửi đi,
cách ly, thư bảo mật, ảnh danh bạ. Trước đây không bao giờ xoá, nên thư bị xoá hẳn vẫn chiếm dung lượng S3.

- Mọi nơi ghi gọi `BlobRefs.EnsureAsync`: cập nhật `mail.blobs.last_used_at` (UPDATE trước, nên chờ nếu bộ dọn đang
  giữ khoá dòng), kiểm tra object còn trên S3, thiếu thì PUT lại, rồi mới ghi tham chiếu của mình.
- `BlobRefs.CollectAsync` (chạy mỗi giờ trong `MailMaintenanceWorker`, tối đa 1.000 blob/lượt): chọn blob không có
  tham chiếu nào (thư chưa expunge, `mta.outbound_messages` còn người nhận chờ gửi hoặc tạo chưa quá 7 ngày, `admin.quarantine`
  còn chờ quyết định hoặc quyết định chưa quá 7 ngày (BUG-215), `mail.confidential_messages` chưa xoá và chưa hết hạn, ảnh `contact.contacts`) và không dùng trong 2 ngày, `FOR UPDATE SKIP LOCKED`, **xoá object S3 khi còn giữ khoá dòng**,
  đánh dấu `collected_at` rồi mới commit. Dòng `mail.blobs` được giữ vì thư đã expunge vẫn trỏ tới (khoá ngoại).
- An toàn khi chạy đồng thời: người ghi đã đánh dấu trước thì được bảo vệ bởi thời gian chờ 2 ngày; người ghi đến
  sau phải chờ khoá, rồi thấy object đã mất và PUT lại. Nếu bộ dọn xoá object nhưng commit thất bại, lần ghi sau cũng
  thấy object thiếu và PUT lại (`BlobCollectionTests`).
- Object ghi trước bản này mà không có dòng `mail.blobs` (thư hệ thống gửi ra ngoài, ảnh danh bạ) không bao giờ bị
  dọn: thà sót còn hơn xoá nhầm.

## D35. Hangfire cho việc định kỳ; hàng đợi cần độ trễ thấp giữ worker thuê bao

Spec (mục 1, 8.3, 9) chọn Hangfire cho việc nền nghiệp vụ, lưu trong PostgreSQL (schema `hangfire`), Dashboard chỉ cho quản
trị nền tảng. Các phase đầu đã viết các hàng đợi bằng worker thuê bao (`FOR UPDATE SKIP LOCKED` + lease, như D13), có tiến độ,
chống chạy trùng và tự nhận lại việc chết, và đã được kiểm kỹ.

- Hangfire (`Jobs/PeriodicJobs`) chạy việc **định kỳ**: dọn Thùng rác/Thư rác 30 ngày (mỗi giờ), dọn blob S3 (D34, mỗi giờ),
  kiểm DNS tên miền (mỗi 30 phút, mỗi tên miền 6 giờ một lần). `DisableConcurrentExecution` (khoá phân tán) nên nhiều
  tiến trình worker không chạy trùng; việc an toàn khi chạy lại. Server Hangfire chỉ chạy ở vai trò `worker`/`all`;
  vai trò `api` chỉ mở storage cho Dashboard.
- Giữ worker thuê bao cho hàng đợi cần **độ trễ vài giây** và có trạng thái riêng mà giao diện đọc: thao tác hàng loạt,
  áp bộ lọc cho thư cũ, nhập/xuất và eDiscovery, trả thư tạm ẩn; và hàng đợi gửi thư (spec đã loại khỏi Hangfire).
  Lịch tối thiểu của Hangfire là 1 phút và trạng thái của nó không thay được bảng tiến độ người dùng xem.
- Dashboard `/hangfire`: trình duyệt không gửi bearer token, nên quản trị nền tảng gọi `POST /api/v1/admin/platform/jobs-dashboard`
  để nhận cookie `bm_jobs` (ký bằng Data Protection chung khoá với BlueID, HttpOnly, SameSite=Strict, Path=/hangfire, 1 giờ,
  gắn phiên). Mỗi request Dashboard kiểm cookie và kiểm lại phiên qua `ISessionValidator` (đăng xuất, bị khoá, mất quyền,
  phiên hỗ trợ → không vào được). Bộ lọc "chỉ request nội bộ" mặc định của Hangfire bị tắt vì sau proxy nó cho mọi người vào.
  CSP riêng cho `/hangfire`: script chỉ từ chính nó, không inline.
- Newtonsoft.Json (phụ thuộc của Hangfire) được ghim bản vá 13.0.4.

## D36. BlueID là dịch vụ riêng; BlueMail bỏ BlueID nhúng (2026-11-30)

Chủ sản phẩm quyết (2026-11-30): BlueMail bỏ `BlueMail.Identity` và mọi phần tự quản danh tính (đăng nhập, 2FA, phiên, người
dùng/nhóm/bí danh/đơn vị, mật khẩu ứng dụng, xác minh quyền sở hữu tên miền) và dùng **BlueID** — dịch vụ đăng nhập và danh bạ
dùng chung của bộ Blue (kho `minhhung19872002/BlueID`, hợp đồng tích hợp **1.18**). BlueMail chỉ đọc tài liệu của BlueID
(`docs/05`, `docs/11`, `docs/12`, `samples/SampleProduct`), không đọc mã/CSDL, không sửa kho BlueID. D1–D3 (mật khẩu, BlueID nhúng,
khoá ký tĩnh) và phần BlueID của D35 sẽ hết hiệu lực khi bước B7 của `docs/13` xong. Kế hoạch và các bước: `docs/13`.

- Không chuyển người dùng cũ (chưa chạy thật); hộp thư khoá theo `sub` của BlueID.
- Danh bạ ở BlueMail là **bản sao chỉ đọc** (schema `directory`) do đồng bộ delta + sự kiện ghi, không phải nguồn sự thật.
- Web theo mẫu BFF; API nhận access token BlueID (`aud = https://api.mail.<domain>`).

**Gói `BlueID.AspNetCore`**: **1.18.1** từ GitHub Packages (2026-11-30; thẻ `v1.18.0` hỏng trước khi đẩy gói, BlueID BUG-120,
nên không có 1.18.0). Nguồn theo BlueID docs/11 mục 6: `nuget.config` của kho (có `<clear />`), token `read:packages` trong biến
`GITHUB_PACKAGES_TOKEN` (máy dev: biến môi trường của người dùng; CI và ảnh Docker: secret `BLUEID_PACKAGES_TOKEN` → build secret
`github_packages_token`). Không tệp nào trong kho chứa token. Web không dùng `@blueid/client` (mẫu BFF: trình duyệt không cầm thẻ).

**Hợp đồng còn thiếu** (chờ phiên BlueID trả lời, BlueMail không tự đoán):
1. API gán giấy phép/vai trò cho tự động hoá (seeder dev, e2e "gỡ giấy phép → khoá hộp thư"): hợp đồng chỉ có đọc
   `GET /directory/v1/users/{id}/licenses`.
2. Địa chỉ của đối tượng do sản phẩm sở hữu (hộp thư dùng chung, phòng họp): cách giữ chỗ để BlueID không cấp trùng.
3. Máy khách công khai/ứng dụng gốc của BlueMail cho XOAUTH2/OAUTHBEARER từ Thunderbird/Outlook/iOS Mail.
4. Địa chỉ thật của `GET {identifier}/blueid/tenants/{tid}/status` ở dev (identifier `https://api.mail.blue.test` không trỏ tới máy).
5. Phòng họp/hộp thư dùng chung có nên là đối tượng danh bạ của BlueID không.
6. (2026-11-30, chặn) Ứng dụng của nền tảng không đọc được danh bạ/delta của tenant khác: thẻ client credentials của `bluemail` thuộc
   tenant "BlueID Platform" (đã thử trên BlueID dev). Yêu cầu R5 ở docs/13 mục 6.

## D37. Cách chuyển sang BlueID (chủ sản phẩm duyệt 2026-11-30)

Trả lời các điểm của `docs/13` (2026-11-30):

1. Chạy song song bằng cờ `BM_IDENTITY=embedded|blueid` **chỉ trong lúc chuyển**; không phát hành bản nào còn cờ. B7 (gỡ BlueID nhúng,
   bảng `identity.*`, biến cũ) bắt buộc và là điều kiện xong việc.
2. Người dùng, 2FA, mật khẩu, mật khẩu ứng dụng quản trị ở cổng BlueID; trang quản trị BlueMail chỉ còn phần thư, có liên kết sang
   cổng BlueID.
3. BFF trong `BlueMail.Api`: cookie `__Host-` HttpOnly SameSite=Lax, trình duyệt không bao giờ giữ thẻ, SignalR cùng phiên, chống
   CSRF cho mọi yêu cầu ghi.
4. Dev: chỉ 4 container BlueID (`postgres valkey mail caddy`), BlueID web/api trên máy; dòng hosts do chủ sản phẩm thêm (ghi ở
   docs/04). Thiếu RAM thì báo số đo cụ thể.
5. Gói `BlueID.AspNetCore` 1.18.x từ GitHub Packages (`docs/11` mục 6 của BlueID; `nuget.config`, `GITHUB_PACKAGES_TOKEN`, không ghi
   token vào kho; liệt kê ở docs/09); không tham chiếu dự án theo đường dẫn.

Sửa kế hoạch: không có bước nhập dữ liệu (tenant mẫu của BlueID; hộp thư mẫu theo `sub` người có giấy phép `mail.standard`, đọc qua
danh bạ có delta, thư mẫu qua SMTP như cũ); tên miền xác minh ở BlueID, BlueMail chỉ giữ MX/SPF/DKIM/DMARC và bật/tắt nhận thư theo
`tenant.domain_verified/removed`; địa chỉ, bí danh, nhóm phân phối là của BlueID, MX tra qua `by-address` có đệm ngắn; địa chỉ hộp
thư dùng chung cần BlueID giữ chỗ (yêu cầu R1 ở docs/13 mục 6); bộ phát thẻ giả đúng hợp đồng chỉ nằm trong `tests/`; e2e với BlueID
dev thật (đăng nhập; khoá người → web, IMAP IDLE, SMTP cắt < 5 giây; gỡ giấy phép → khoá hộp thư; mật khẩu ứng dụng).

**Đã đổi lại (2026-11-30) khi gói lên GitHub Packages**: bỏ feed cục bộ (`blueid-local` ở NuGet config của người dùng, build
context `blueid-feed` của ảnh `server`, thư mục rỗng), `Directory.Packages.props` dùng `1.18.1`, `images.yml` truyền secret
`BLUEID_PACKAGES_TOKEN`.

## D38. Khoá người dùng/tenant suy ra từ `sub`/`tid`; bản sao danh bạ trong lúc chuyển (2026-11-30)

- Hợp đồng BlueID mục 1: `sub`, `tid` là **chuỗi mờ** (hiện là UUID), không được dựa vào định dạng. BlueMail dùng khoá `Guid` ở mọi
  bảng thư, nên khoá nội bộ **suy ra cố định** từ chuỗi: chuỗi là UUID thì dùng đúng UUID đó (hộp thư khoá theo `sub` đúng nghĩa),
  ngược lại UUID v5 (không gian tên riêng của BlueMail) của chuỗi. Bảng sao giữ cả chuỗi gốc (`sub`/`tid`) để so sánh nguyên chuỗi
  và để gọi lại BlueID. Một hàm duy nhất (`BlueIdKeys`) làm việc này.
- Trong lúc chạy song song (B1–B6), bản sao chỉ đọc của danh bạ được ghi vào **chính các bảng `users`/`tenants` hiện có** (không mật
  khẩu, không 2FA) bởi một luồng đồng bộ duy nhất (delta + sự kiện); mọi chỗ đọc `db.Users` giữ nguyên. B7 (2026-11-30) đã bỏ cột
  và bảng danh tính nhúng (migration `DropEmbeddedIdentity`, `User` thôi kế thừa ASP.NET `IdentityUser`). Việc tách thành schema
  `directory` (bản sao hồ sơ) + bảng tài khoản thư (dung lượng, IMAP, khoá gửi thư) **hoãn** tới khi có đồng bộ danh bạ (R5/B6):
  lúc đó bản sao mới có nguồn ghi riêng; tách sớm chỉ đổi tên bảng mà không đổi cách ghi.
- Gói `BlueID.AspNetCore` chỉ dùng qua API công khai mà `docs/11` mô tả (đã xem chữ ký công khai của gói, không xem mã của nó).
- **Đã quyết (chủ sản phẩm 2026-12-06: "làm như Outlook")**: như Exchange Online, người (bản sao danh bạ từ BlueID, `identity.users`)
  tách khỏi thuộc tính hộp thư. Dung lượng, bật IMAP/SMTP (Set-CASMailbox), khoá gửi thư do lạm dụng chuyển sang `mail.mailboxes`
  (migration `MailboxProperties`, chép dữ liệu); hộp thư mới mặc định 30 GB (`Mailbox.DefaultQuotaBytes`). Sửa luôn lỗi người từ BlueID
  không có dung lượng (0 = không giới hạn). Ngôn ngữ/múi giờ/định dạng vẫn ở người (theo BlueID, người dùng ghi đè: BUG-107). Không đổi
  tên schema `identity` (chỉ đổi tên, phải sửa nhiều SQL).


## D39. Tên miền dùng chung với hệ thống thư khác: Authoritative / Internal relay (2026-12-05)

- BlueID chỉ cho biết tên miền đã xác minh là của tenant (`/directory/v1/domains`: `verified`, `isDefault`, `federated`), không cho
  biết thư của nó ở đâu (docs/13 R9). Một tổ chức thật có thể xác minh tên miền ở BlueID khi một phần hộp thư vẫn ở hệ thống khác
  (đang chuyển dần, công ty con dùng chung tên miền).
- Như "accepted domain" của Exchange Online, mỗi tên miền của tenant có `mail_routing`: **`AUTHORITATIVE`** (mặc định; địa chỉ không ai
  ở BlueMail có bị từ chối ở RCPT như trước) hoặc **`INTERNAL_RELAY`** (địa chỉ không ai ở BlueMail có — kể cả người BlueID biết mà không
  có hộp thư ở đây, hay đã bị khoá — được coi như địa chỉ bên ngoài: submission/dispatcher/thư hệ thống gửi ra theo MX của tên miền).
  Hộp thư, bí danh (cả bí danh BlueID của hộp thư ở đây), nhóm, hộp thư dùng chung ở BlueMail vẫn nhận như thường.
- Quản trị viên tenant chọn (`PUT /api/v1/admin/domains/{id}/mail-routing`, trang Tên miền), BlueMail không tự đoán. MX không chuyển tiếp
  thư vào cho tên miền relay (vẫn "Relaying denied"): thư từ ngoài tới phải đi thẳng tới MX của hệ thống kia. Catch-all và relay loại trừ
  nhau (409 `catch_all_on_relay_domain`): catch-all sẽ giữ lại thư của hệ thống kia. Tên miền bí danh có cách định tuyến riêng của nó.
- Chỉ `RecipientResolver` quyết định (trả `NotOurDomain`), nên mọi đường gửi dùng chung một luật. Các chỗ coi người gửi là "trong tổ chức"
  (nhóm, phân loại, cảnh báo bên ngoài) vẫn xem tên miền relay là của tenant.
- R9 xong (BlueID hợp đồng 1.21, 2026-12-06): mỗi tên miền có `supportedServices`. Tên miền đến (đồng bộ hoặc `tenant.domain_verified`)
  không có `"email"` thì là `INTERNAL_RELAY`, có hoặc không nói gì thì `AUTHORITATIVE`. Sau đó chỉ `tenant.domain_updated` (thay đổi ở
  BlueID) đặt lại theo giá trị mới; vòng đồng bộ không ghi đè lựa chọn của quản trị viên tenant. Giá trị lạ bị bỏ qua.

## D40. Xoá vĩnh viễn dữ liệu của một người / một tenant (2026-12-06; chủ sản phẩm duyệt cùng ngày: "làm như Outlook")

BlueID gửi `user.deleted` với `permanent=true` (sau 30 ngày xoá mềm) và `tenant.deleted` (hợp đồng 7.5, 7.5a); PROMPT yêu cầu
"xoá vĩnh viễn theo yêu cầu (trừ khi đang giữ pháp lý)". `PersonalDataEraser` (job Hangfire, idempotent):
- Thư: mọi thư của hộp thư người đó đi qua `ExpungeSql` (D22) — biến khỏi mọi giao diện; thư đang bị giữ hoặc chưa qua KEEP_MIN
  còn lưu và được `ExpungeReleasedAsync` xoá khi hết giữ; đối tượng S3 do bộ gom blob xoá (D34). Hộp thư khoá với lý do `erased`
  (đồng bộ giấy phép không mở lại).
  Thư đã expunge chỉ còn khoá, UID, modseq, cỡ và ngày (trigger `ScrubExpungedMessages`, BUG-226): tiêu đề, địa chỉ, đoạn trích,
  chỉ mục toàn văn, dòng đính kèm và tiêu đề luồng đã rỗng bị xoá ngay khi đặt `expunged_at`, ở mọi đường xoá.
- Dữ liệu riêng khác của người đó (danh bạ, lịch, việc, cài đặt, bộ lọc, chữ ký, mẫu, tự trả lời, chuyển tiếp, thư nháp, hàng gửi,
  bí danh, huấn luyện lọc rác…): xoá hẳn (`PersonalTables`; bảng mới có dữ liệu riêng của người dùng phải thêm vào đó).
- Tư cách thành viên nhóm (`identity.group_members`): xoá, như Exchange gỡ người bị xoá khỏi mọi nhóm phân phối.
- Giữ lại: dòng `identity.users` (khoá của nhật ký và lệnh giữ) nhưng xoá tên, ngôn ngữ, múi giờ; nhật ký kiểm toán, nhật ký đăng
  nhập, bản ghi lệnh giữ (bằng chứng của việc đã xảy ra, có thời hạn lưu riêng). Tệp tải lên tự hết hạn: job `mail-collect-uploads` (mỗi giờ) xoá đối tượng S3 của tệp quá hạn, trừ tệp thư nháp còn dùng hay lệnh nhập chưa xong còn đọc.
- Tenant: trạng thái tạm ngừng + `deleted_at` (không `tenant.resumed` nào mở lại), tên miền xoá (MX từ chối), rồi xoá từng người và
  mọi hộp thư còn lại (cả hộp thư dùng chung).

## D41. Người bị tắt ở BlueID vẫn nhận thư, nhưng không có gì tự gửi đi nhân danh họ (chủ sản phẩm chọn 2026-12-06)

- Bối cảnh: nhân viên nghỉ việc thường bị tắt ở BlueID trước khi gỡ giấy phép thư. Trước đây người đã có trong bản sao vẫn nhận thư và
  luật chuyển tiếp ra ngoài, trả lời vắng mặt vẫn chạy; địa chỉ phải hỏi BlueID (`by-address`) lại bị từ chối 550: không nhất quán.
- Chọn (như Exchange): hộp thư vẫn nhận (tắt tạm thời không làm mất thư); chuyển tiếp tự động (cả hành động chuyển tiếp của bộ lọc),
  trả lời vắng mặt và tự từ chối lời mời họp không chạy (`MailboxRules.IsTurnedOffAsync`, `AwayDecliner`). Thư không bị bỏ vào Thùng rác
  vì "không giữ bản sao" của chuyển tiếp. Thư hẹn giờ của họ không gửi (BUG-111).
- `by-address`: bí danh của người bị tắt có hộp thư ở đây → nhận; người bị tắt chưa có hộp thư ở đây → 550 (không có chỗ để nhận).
- Phương án khác đã cân nhắc: từ chối mọi thư (như Google Workspace với người bị tạm ngưng) — mất thư gửi tới trong lúc tắt tạm thời.
- Ngoại lệ: chuyển tiếp và trả lời tự động **do quản trị viên đặt** vẫn chạy (D43).

## D42. Hợp đồng quản trị của BlueAdmin: `/blueadmin/v1` chỉ cho thẻ của trung tâm quản trị (2026-12-06)

- Bối cảnh: BlueAdmin (trung tâm quản trị chung của bộ Blue) gửi BlueMail yêu cầu P-MAIL-01…11 theo hợp đồng quản trị sản phẩm 1.0
  (BlueAdmin `docs/05-hop-dong-quan-tri.md`, `docs/yeu-cau/P-mail.md`); BlueID 1.22/1.23 cấp cho nó thẻ BlueMail với phạm vi `mail.admin`
  (thay mặt quản trị viên) và thẻ ứng dụng `AdminCenter.Read` theo tenant. Tiến độ từng yêu cầu: docs/15.
- **Tách hẳn hai loại thẻ**: thẻ có `mail.admin` chỉ mở `/blueadmin/…` — không đọc được thư, cài đặt hay trang quản trị riêng của
  BlueMail, kể cả hộp thư của chính quản trị viên (`AdminCenterScopeGate`, 403 `insufficient_scope`). Ngược lại `/blueadmin` không nhận
  thẻ của BlueMail (web, phần mềm thư). Trước bản này API không kiểm `scp`: thẻ của BlueAdmin dùng được cả API thường.
- **Quyền** (hợp đồng 2.3, sản phẩm tự quyết): `Mail.Admin`, `Mail.PlatformAdmin` hoặc `GLOBAL_ADMIN` trong `bid_admin_roles` → mọi quyền
  `mail.admin.center.*`; `Mail.ComplianceReader` → chỉ nhật ký (`audit`); thẻ ứng dụng → chỉ `GET health|summary|reports`. Quyền
  quản trị toàn cục của BlueID **chỉ** tính trong hợp đồng này; trang quản trị riêng của BlueMail vẫn theo vai trò của BlueMail (mở rộng
  sang đó là quyết định riêng của chủ sản phẩm). Phiên hỗ trợ (`act.bid_support`) chỉ đọc (`support_session_read_only`) — từ BUG-358 ở mọi API (web, thư, cài đặt), không chỉ `/blueadmin`; IMAP/SMTP không nhận thẻ của phiên hỗ trợ. Cho phép nhiều hơn (vd. sửa cài đặt giúp người dùng) là quyết định của chủ sản phẩm.
- Mọi trả lời dưới `/blueadmin` mang `BlueAdmin-Contract: 1.0`; lỗi theo khuôn của hợp đồng (`message` theo `Accept-Language`,
  `errors[].code`, `unauthenticated` → `unauthorized`, `permission_denied` → `forbidden`); endpoint chưa có → 404 không mã.
- Tình trạng dịch vụ (`/health`): mỗi tiến trình MX, submission, outbound, IMAP ghi nhịp sống vào Valkey mỗi 20 giây (`ServiceHeartbeat`,
  tập có thứ tự `bm:hb:<thành phần>`); quá 60 giây không ai ghi → `INTERRUPTED`. Web = chính API cộng kiểm `ready` (PostgreSQL, Valkey, S3).
  Không lộ tên máy. BlueMail không có CalDAV/CardDAV nên không có thành phần đó.
- Báo cáo sử dụng (`/reports`): "người hoạt động" = người dùng thư của mình trong ngày (UTC) qua web/API, IMAP hoặc gửi SMTP; bảng
  `mail.user_activity_days` một dòng mỗi người mỗi ngày (`ActivityRecorder`, Valkey `bm:act:<ngày>:<người>` chặn ghi lặp, lỗi Valkey → bỏ
  qua chứ không ghi DB mỗi yêu cầu). Không ghi gì về việc họ làm. Lời gọi của trung tâm quản trị (thẻ `mail.admin`) không tính là dùng thư.
  Bảng nằm trong `PersonalDataEraser.PersonalTables`. Thư gửi/nhận đếm theo người nhận từ nhật ký thư (`mta.mail_log`).

## D43. Chuyển tiếp và trả lời tự động do quản trị viên đặt vẫn chạy khi người bị tắt (chủ sản phẩm chọn 2026-12-07)

- Bối cảnh: bước nghỉ việc `forwardTo`/`autoReply` của BlueAdmin (hợp đồng quản trị 6, docs/15 Q2) vô nghĩa nếu D41 chặn chúng ngay khi
  BlueID tắt người đó.
- Chọn: `mail.forwarding.admin_set_at` / `mail.vacation.admin_set_at` đánh dấu cái quản trị viên đặt (thẻ người dùng P-MAIL-04, bước
  nghỉ việc P-MAIL-05). Người bị tắt: chuyển tiếp có dấu và trả lời tự động có dấu vẫn chạy; bộ lọc chuyển tiếp riêng của họ, chuyển tiếp
  họ tự đặt, trả lời vắng mặt họ tự đặt và tự từ chối lời mời họp vẫn không chạy (D41). Người tự sửa cài đặt (khi còn hoạt động) → bỏ dấu.
  Chính sách chuyển tiếp ra ngoài vẫn áp dụng.
- `forwardTo` chỉ tới một người khác của tổ chức, đang hoạt động và có hộp thư không khoá (tham số `address` là `sub` BlueID);
  `autoReply` trả lời mọi người gửi, không hạn ngày (vẫn một lần mỗi người gửi mỗi khoảng, RFC 3834). Giá trị đề xuất của `address` là
  quản lý của người đó ở BlueID (`managerId`, đồng bộ vào `identity.users.manager_sub`).
- Giới hạn: gỡ giấy phép thư thì hộp thư bị khoá và thư đến bị từ chối, nên BlueAdmin phải chạy bước của BlueMail trước khi gỡ giấy phép.

## D44. S/MIME dùng `System.Security.Cryptography.Pkcs` (chủ sản phẩm chọn 2026-12-07)

- Bối cảnh: S/MIME (RFC 8551) cần CMS (RFC 5652): ký, kiểm chữ ký, mã hoá và giải mã theo người nhận. BCL không có CMS; tự viết
  CMS là nhiều mã mật mã tự làm hơn mức cần. Đến nay S/MIME là mục "để ngỏ có chủ ý" của docs/11.
- Chọn: thêm gói `System.Security.Cryptography.Pkcs` (MIT, thuộc dotnet/runtime, cùng nhóm phát hành với BCL). Đây là ngoại lệ duy nhất
  của nguyên tắc "mật mã chỉ từ BCL"; chỉ thư viện `BlueMail.Smime` được tham chiếu nó. Phần MIME quanh CMS (multipart/signed,
  application/pkcs7-mime, tách phần theo byte) là mã của BlueMail.
- Phạm vi như Outlook: ký (multipart/signed, SHA-256), mã hoá (enveloped-data; AES-GCM, tức authEnveloped-data RFC 5083/5084, khi mọi
  người nhận đã báo hỗ trợ qua SMIMECapabilities, không thì AES-256-CBC), đọc thư đã ký/mã hoá, kiểm chữ ký (chuỗi tới gốc tin cậy tại
  thời điểm ký, mục đích emailProtection, thu hồi OCSP/CRL qua `SafeHttpFetcher`, địa chỉ người ký khớp người gửi), người dùng nhập
  .pfx/.p12 (khoá riêng mã hoá khi lưu bằng khoá của tenant), thu chứng thư người gửi từ thư đã ký để mã hoá thư trả lời, cài đặt
  "luôn ký"/"luôn mã hoá", chính sách quản trị bật/tắt S/MIME và CA của tổ chức.
- Không làm: token USB (PKCS#11, chữ ký số Việt Nam) phía máy chủ, vì khoá không rời token. Hướng sau này: ký phía trình duyệt hoặc
  ứng dụng máy tính (docs/11).
- Kiểm: `SmimeTests` (đơn vị), `SmimeInteropTests` (OpenSSL `smime`/`cms` hai chiều: ký, mã hoá, ký rồi mã hoá), mẫu MIME corpus, e2e.

## D45. Chuyển dữ liệu từ Microsoft 365 / Google Workspace qua API của nguồn, chỉ đọc (2026-12-07)

- Bối cảnh: khách chuyển sang BlueMail thường đến từ Microsoft 365 hoặc Google Workspace. IMAP (Phase 10) chỉ mang thư, cần mật
  khẩu từng người và mất lịch, danh bạ, quy tắc. Cần chuyển cả tổ chức một lần, chạy lại được.
- Chọn: kết nối cấp tổ chức, chỉ đọc. Microsoft 365: Microsoft Graph v1.0, app registration có quyền ứng dụng `Mail.Read`,
  `Calendars.Read`, `Contacts.Read`, `MailboxSettings.Read`, `User.Read.All`, client credentials. Google: service account với
  uỷ quyền toàn miền (`gmail.readonly`, `calendar.readonly`, `contacts.readonly`), JWT bearer RFC 7523 ký RS256 bằng BCL. REST qua
  `HttpClient`, không SDK, không gói mới (docs/09). Chỉ GET; link phân trang phải cùng gốc với API (khác → dừng, `migration_bad_link`).
- Bí mật (client secret / khoá JSON) mã hoá bằng khoá của tenant (mục đích `migration-secret`, chủ = mã kết nối), không bao giờ
  trả ra API, không ghi log, không vào nhật ký kiểm toán; "Quên bí mật" xoá nó, đợt chuyển không chạy nữa.
- Chạy: đợt chuyển (`migration.batches`) = danh sách người nguồn → hộp thư BlueMail + phần cần chuyển. Mỗi người một job nhập
  (`import_jobs`, nguồn `M365`/`GOOGLE`) theo mẫu lease của Phase 10, nên chỉ một job đang chạy mỗi người (ràng buộc DB), hủy và
  tiếp tục như nhập IMAP. Thư đi qua `MailImporter` → `IMailStore` (giữ pháp lý vẫn áp dụng), không chạy bộ lọc/trả lời tự động.
- Chạy lại không trùng: thư theo khoá nguồn (`m365:`/`google:` + id bất biến) và Message-ID (cùng thư ở nhiều thư mục, hoặc đã nhập bằng IMAP
  trước đó, được gộp nhãn, không thêm bản); lịch, danh bạ, quy tắc, chữ ký theo `migration.migrated_items` (khoá nguồn + phiên bản: changeKey/etag,
  không có thì băm nội dung). Mục người dùng đã xoá trong BlueMail không được tạo lại.
- Ánh xạ: thư mục Outlook → nhãn (lồng nhau thành `Cha/Con`, Lưu trữ → bỏ khỏi Hộp thư đến, Hộp thư đi bỏ qua); nhãn Gmail giữ nguyên.
  Lặp lại của Outlook → RRULE, ngoại lệ thành lần họp tách (`Invites.SplitUid`) và EXDATE. Quy tắc → bộ lọc BlueMail (truy vấn
  tìm kiếm + hành động); gì không có tương đương (chuyển tiếp cần xác nhận, điều kiện lạ, xoá vĩnh viễn → Thùng rác) vào phần
  "Không chuyển được" của báo cáo. Chỉ lịch chính được chuyển (BlueMail mỗi người một lịch); lịch khác của họ có tên trong phần đó. Chữ ký: Gmail sendAs (đã làm sạch HTML); Graph không có API chữ ký → báo `signatures_not_available`.
- Báo cáo: mỗi người một `report` (số mới/cập nhật/không đổi/lỗi theo phần, tối đa 500 mục không chuyển được) và CSV lỗi thư.
- Kiểm: chưa có app Entra/Google thật; mọi kiểm tra chạy với máy chủ Graph/Google giả trong `CloudMigrationTests` (docs/06 P10-13..18).
  Không ghi gì lên tenant thật của công ty; dữ liệu mẫu là giả.

## D46. Thẻ BlueMail phát cho sản phẩm khác: ES256, khoá suy ra từ khoá chủ (2026-12-07)

Bối cảnh: BlueOffice xem tệp đính kèm qua WOPI và kiểm thẻ truy cập bằng JWKS của máy chủ WOPI (docs/16 mục 4.1); BlueMail trước đó
không phát JWT nào (chỉ URL ký HMAC).

Quyết định: `ProductTokens` ký ES256 (BCL `ECDsa`) bằng một khoá P-256 suy ra từ `BM_MASTER_KEY` qua HKDF (mục đích
`product-token-es256`). Mọi tiến trình API ký cùng một khoá, không thêm bí mật phải lưu hay sao lưu; JWKS ở `/api/v1/wopi/jwks`,
`kid` = băm khoá công khai. Đổi `BM_MASTER_KEY` thì khoá đổi (thẻ cũ sống tối đa 1 giờ). Mã tệp WOPI là (tenant, người, hộp thư, thư,
phần) ký HMAC; thẻ chỉ cho đúng một tệp; mỗi lần gọi kiểm thẻ, khoá chứng minh của Office (đọc lại discovery một lần khi Office đổi
khoá) và quyền vào hộp thư.

Phương án bỏ: lưu khoá riêng trong CSDL (thêm bảng, mã hoá, xoay vòng — thừa khi khoá chủ đã là gốc của mọi khoá khác); thẻ mờ
(Office cần biết tenant từ thẻ, `TenantFromToken`).

## D47. Góp ý về sản phẩm từ người dùng tới quản trị viên của tổ chức (P-MAIL-17, chủ sản phẩm chọn 2026-12-08)

Bối cảnh: BlueAdmin hỏi góp ý cho trang Tình trạng › Góp ý về sản phẩm (hợp đồng 11.1). Chủ sản phẩm chọn làm như BlueChat P-CHAT-14:
có mục "Gửi góp ý", bật mặc định, quản trị viên tắt được bằng chính sách.

Quyết định: web có Trợ giúp › "Gửi góp ý" (như Outlook Help › Feedback): loại (khen, báo lỗi, đề xuất), điểm 1–5 tuỳ chọn, phần
(đọc thư, soạn thư, lịch, danh bạ, việc cần làm, tìm kiếm, tệp đính kèm, cài đặt, khác), nội dung ≤ 4000 ký tự, ô "quản trị viên được
liên hệ với tôi" (mặc định tắt). `POST /api/v1/me/feedback` ghi `admin.product_feedback`; không đồng ý liên hệ thì hàng không có
`user_id` (ràng buộc CHECK) và không có dấu tạo/sửa, nên không dẫn về người gửi. Giới hạn 10 góp ý mỗi người mỗi giờ đếm trong Valkey
(`429 rate_limited`). Chính sách `user_feedback` (mặc định bật; BlueAdmin `userFeedback`): tắt thì `/me` trả `feedback: false`, web ẩn
mục, máy chủ trả `403 feedback_disabled`. BlueAdmin đọc qua `GET /blueadmin/v1/feedback` (quyền xem tình trạng), mới nhất trước,
`from`/`to` ≤ 90 ngày, trang bằng `f_<id>`; `user` chỉ có khi người gửi đồng ý. Xoá hẳn người dùng (D40) xoá các góp ý có tên họ; góp ý
ẩn danh ở lại. Không có ảnh chụp màn hình, tệp hay nhật ký máy.

Phương án bỏ: luôn giữ người gửi rồi chỉ ẩn khi trả cho BlueAdmin (dữ liệu vẫn dẫn về người không đồng ý); gửi góp ý qua thư tới
quản trị viên (không lọc, không thống kê được, lộ người gửi).

## D48. Vai trò quản trị BlueID `MAIL_ADMIN` là quản trị viên thư (BlueID 1.27, 2026-12-13)

Bối cảnh: từ hợp đồng 1.27, quản trị viên toàn cục gán cho người các vai trò quản trị sản phẩm `MAIL_ADMIN`, `CHAT_ADMIN`,
`DRIVE_ADMIN`, `OFFICE_ADMIN` (toàn tenant, có trong `bid_admin_roles` của mọi thẻ); BlueID không cho chúng quyền gì, sản phẩm quyết
định chúng mở gì (hợp đồng mục 3.1). Như Exchange Administrator của Microsoft 365, và như BlueChat với `CHAT_ADMIN`.

Quyết định: `MAIL_ADMIN` trong `bid_admin_roles` = vai trò ứng dụng `Mail.Admin`: quản trị thư của tenant ở BlueMail (`/api/v1/admin`,
trang Quản trị) và ở hợp đồng BlueAdmin (`/blueadmin/v1`). Không cho quản trị nền tảng (`Mail.PlatformAdmin` vẫn riêng). Vai trò
quản trị của sản phẩm khác và các vai trò BlueID khác (`USER_ADMIN`…) không cho gì ở BlueMail; `GLOBAL_ADMIN` vẫn chỉ tính ở hợp đồng
BlueAdmin (D42). Phép thử: unit `BlueIdCallerTests`, integration `AdminCenterTests`.

Phương án bỏ: bỏ qua `MAIL_ADMIN` (quản trị viên gán vai trò ở BlueID mà BlueMail không theo, phải gán thêm `Mail.Admin` ở từng ứng
dụng).

## D49. Quản trị nền tảng thư = `PLATFORM_ADMIN` và `MAIL_ADMIN` của BlueID (R8, 2026-12-13)

Bối cảnh: R8 (docs/13) xin BlueID thêm vai trò ứng dụng `Mail.PlatformAdmin`. BlueID trả lời (BlueID docs/05 mục 13.12, docs/00 D77):
không thêm vai trò ứng dụng; người điều hành nền tảng mang `PLATFORM_ADMIN` trong `bid_admin_roles` (hợp đồng 1.22, ở mọi thẻ), vai
trò này không gán được qua API hay cổng, chỉ người của tenant nền tảng có, nên BlueMail không cần biết mã tenant nền tảng.

Quyết định: quyền quản trị nền tảng của BlueMail (tenant, IP gửi, làm nóng, bảng job) cần **cả** `PLATFORM_ADMIN` **và** `MAIL_ADMIN`
(D48) trong cùng một thẻ. `Mail.PlatformAdmin` chỉ còn là tên nội bộ, suy ra từ `bid_admin_roles`; giá trị đó trong claim `roles` bị
bỏ qua. Lý do: quyền tối thiểu — người điều hành BlueID không tự động điều hành thư; người điều hành tenant nền tảng gán thêm cho mình
`MAIL_ADMIN` khi cần, giống trước đây phải được gán `Mail.PlatformAdmin`. Phép thử: unit `BlueIdCallerTests`; integration dùng thẻ
có hai vai trò này cho quản trị nền tảng mẫu (`OidcLogin`).

Phương án bỏ: chỉ `PLATFORM_ADMIN` (mọi người điều hành BlueID thành quản trị nền tảng thư, rộng hơn cần); tự đọc mã tenant nền tảng
(BlueMail phải biết cấu hình của BlueID).

## D50. URLAUTH của IMAP: khoá theo thư mục, HMAC-SHA256, chỉ `user+` và `authuser` cùng tổ chức (2026-12-14)

Bối cảnh: RFC 4467 (URLAUTH) cho chủ thư ký một URL IMAP để người khác (hoặc máy chủ gửi, BURL) đọc đúng phần thư đó mà không
cần mật khẩu của chủ. RFC để máy chủ tự chọn cơ chế `INTERNAL` và tự quyết định cấp những định danh truy cập nào.

Quyết định: mỗi thư mục có một khoá ngẫu nhiên 32 byte (`mail.urlauth_keys`, tạo lúc GENURLAUTH đầu tiên); token = HMAC-SHA256 của
phần URL đến hết định danh truy cập, so sánh thời gian hằng. RESETKEY xoá khoá, mọi URL cũ hết giá trị. Chỉ chủ ký URL của chính
mình; chỉ cấp `user+<địa chỉ>` (đúng người đó) và `authuser` (người đã đăng nhập **cùng tenant**); không cấp `anonymous` và `submit+`
(Submission của BlueMail chưa có BURL). URLFETCH mọi lỗi đều trả NIL như nhau (không lộ thư nào tồn tại). URLAUTH=BINARY (RFC 5524, từ 2026-12-14): BODYPARTSTRUCTURE, BODY, BINARY.
Phép thử: unit `ImapUrlTests`; integration `MailProtocolTests.Urlauth…` (người khác cùng tổ chức, token giả, RESETKEY).

Phương án bỏ: `anonymous` (URL lọt ra ngoài thì ai cũng đọc được thư); một khoá cho cả hộp thư (RESETKEY một thư mục sẽ huỷ cả
URL của thư mục khác); HMAC-SHA1 như ví dụ của RFC (đã có SHA-256 trong BCL).

## D51. Thư mục IMAP "All Mail" (`\All`) = nhãn hệ thống ẩn `ALL` do kho thư giữ đúng (2026-12-14)

Bối cảnh: D24 để "Tất cả thư" ngoài IMAP (cần UID riêng). Chương trình thư (Thunderbird, Apple Mail, Outlook) tìm `\All` để xem
thư đã lưu trữ — thư không còn nhãn nào thì IMAP không thấy được.

Quyết định: nhãn hệ thống ẩn `ALL` (không hiện trên web, không vào bản xuất, không tính vào dung lượng theo thư mục). Kho thư giữ nó
đúng trong chính giao dịch thay đổi: `DeliverAsync` gắn khi thư không vào Thùng rác/Thư rác; `ApplyAsync` (`SyncAllMailAsync`) gỡ
khi thư vào Thùng rác/Thư rác, gắn lại (UID mới, như mọi nhãn) khi ra — cùng modseq, có dòng `label_changes`. Trong IMAP:
EXPUNGE ở All Mail = chuyển vào Thùng rác (thư chỉ rời All Mail ở đó); COPY/APPEND vào All Mail = thư lưu trữ. Migration
`ImapAllMailFolder` tạo nhãn cho hộp thư cũ và đánh UID theo thứ tự nhận. Phép thử: `MailProtocolTests.All_mail_holds…`.

Phương án bỏ: nhãn ảo tính lúc đọc (không có UID bền, QRESYNC không làm được); chỉ đưa ra thư mục "Archive" (thư không có nhãn nào)
— thư vừa ở Hộp thư đến vừa có nhãn sẽ không nằm trong đó, khác hẳn cách các chương trình hiểu `\All`.

## D52. Khách B2B của BlueID không có bản sao người dùng hay hộp thư ở tổ chức mời (2026-12-14)

Bối cảnh: khách là người dùng riêng của tổ chức mời (`sub` riêng, `accountType = GUEST` trong danh bạ, `acct = guest` trong thẻ), nhưng
`mail` của khách luôn là **địa chỉ nhà** (hợp đồng BlueID 4.1). BlueMail chép khách như thành viên: địa chỉ nhà trùng với thành viên ở
tổ chức gốc (`ix_users_primary_email`), đồng bộ và sự kiện của khách lỗi mãi (dev: `agnieszka.tupou@acme.test`, khách mẫu BlueID BUG-138).

Quyết định: BlueMail chỉ phục vụ thành viên. Khách bị bỏ qua ở đồng bộ danh bạ (`accountType = GUEST`) và sự kiện `user.created`
(`accountType = guest`); thẻ có `acct = guest` không đăng nhập được (`guest_account`). Thư của khách ở hộp thư tại tổ chức gốc; tổ chức
mời gửi thư cho họ qua địa chỉ đó như mọi người ngoài. Bản sao khách đã chép trước D52 được gác lại khi danh bạ liệt kê họ là khách (như người
vắng mặt của docs/13 R11: trả địa chỉ, giữ dữ liệu). Phép thử: integration `BlueIdDirectorySyncTests.A_guest_with_the_home_address…`
(đỏ khi bỏ), unit `BlueIdCallerTests.A_guest_token…`.

Phương án bỏ: hộp thư cho khách ở tổ chức mời bằng UPN `…#ext#@…` (không ai gửi thư tới địa chỉ đó; Exchange Online cũng không cấp hộp thư
cho khách); bỏ chỉ mục duy nhất của địa chỉ trên mọi tenant (một địa chỉ thư chỉ có một hộp thư — MX định tuyến theo địa chỉ).

## D53. Thời hạn giữ nhật ký đăng nhập và nhật ký thư (2026-12-15)

Bối cảnh: `identity.login_events` ghi mọi lần đăng nhập IMAP/SMTP (thành công lẫn thất bại, kèm IP và user agent), `admin.mail_log` một dòng
cho mỗi người nhận của mỗi thư. Không có gì xoá chúng: bảng lớn mãi và giữ địa chỉ của người ta vô thời hạn, kể cả sau khi họ bị xoá vĩnh viễn (BUG-214).

Quyết định: job Hangfire `logs-retention` (03:25 UTC mỗi ngày, `PeriodicJobs.PruneLogsAsync`) xoá theo lô 5000 dòng: nhật ký đăng nhập quá
90 ngày (`LoginEventDays`, như nhật ký đăng nhập của Entra ID bản trả phí), nhật ký thư quá 182 ngày (`MailLogDays`, dài hơn kỳ báo cáo dài
nhất D180 của docs/15), bộ ba greylist chưa bao giờ qua sau 2 ngày (`GreylistDays`; bộ ba đã qua được giữ để người gửi thật không bị hoãn lại), hàng đợi gửi ra ngoài `mta.outbound_*` và
`mta.feedback_events` theo hạn của nhật ký thư (182 ngày; thư còn người nhận QUEUED/DEFERRED được giữ, BUG-217). Nháp đã gửi hoặc đã bỏ (`mail.drafts` có `deleted_at`, giữ toàn bộ nội dung soạn) quá 7 ngày (`FinishedDraftDays`) trừ khi còn lượt gửi đang chờ, và `mail.vacation_replies` quá `VacationInterval` (BUG-223). Chỉ mục mới `ix_login_events_occurred_at`; nhật ký thư xoá theo từng tenant dọc chỉ mục `(tenant_id, occurred_at)`.
Cảnh báo và lỗi của các tiến trình (`logs.app_logs`, bảng của Serilog, có địa chỉ và IP) quá 30 ngày (`AppLogDays`; tệp log bên cạnh giữ 14 ngày; BUG-259). Thư cách ly (kể cả bài chờ duyệt của nhóm) không ai quyết sau 30 ngày thành "đã xoá" (`QuarantineDays`, như Exchange Online; nội dung đi sau 7 ngày theo `BlobRefs`), dòng đã quyết xoá theo hạn nhật ký thư (182 ngày; BUG-260). Nhật ký kiểm toán (`audit.audit_logs`) không đổi: chỉ ghi thêm, trigger chặn xoá. Phép thử: integration
`AdminConsoleTests.Sign_in_and_mail_logs_are_kept_for_a_limited_time` (đỏ khi bỏ).

Phương án bỏ: phân vùng theo tháng rồi bỏ phân vùng cũ (nhanh hơn nhưng cần sửa bảng đang có dữ liệu, chưa cần ở quy mô hiện tại);
xoá nhật ký đăng nhập cùng người bị xoá vĩnh viễn (nhật ký bảo mật được giữ có hạn là đủ; 90 ngày sau chúng tự hết).

## D54. Soạn thư trong khung đọc như Outlook (2026-12-27)

Đề bài mục 6.4 đặt cửa sổ soạn nổi ở góc dưới. Người dùng sau đó yêu cầu "làm giống Outlook", nên khi có khung đọc đủ rộng (từ 440 × 320 px)
thư mới và thư trả lời mở ngay trong khung đọc, nút Gửi và thanh định dạng ở trên. Các phần khác của 6.4 vẫn giữ: mở nhiều thư, thu nhỏ, toàn màn
hình; nút "Mở ra cửa sổ riêng" đưa về cửa sổ nổi. Trang không có khung đọc và điện thoại dùng cách cũ.

## D55. Hộp thư chung của nhóm cộng tác (2026-12-27)

BlueID 1.84 có loại nhóm `COLLABORATION` (như nhóm Microsoft 365). Ở BlueMail nó vẫn là một nhóm thư (`identity.groups`, quy tắc ai được gửi, địa chỉ
phụ, thành viên bên ngoài như mọi nhóm) và có thêm một hộp thư chung gắn vào (`shared_mailboxes.group_id`). Các lựa chọn:

- Thư gửi tới nhóm vào hộp thư chung. Vào thêm hộp thư riêng của thành viên chỉ khi bật `copy_to_members` (mặc định tắt, như Microsoft 365).
  Thành viên bên ngoài và người có hộp thư ở hệ thống khác không mở được hộp thư chung nên luôn nhận bản của mình.
- Ai mở và gửi từ hộp thư chung là do thành viên của nhóm ở BlueID, không chỉnh tay được. Thư gửi với địa chỉ nhóm từ hộp thư riêng cũng được giữ
  trong mục Đã gửi của nhóm, để người khác biết đã trả lời.
- BlueID xoá nhóm (còn khôi phục được): khoá hộp thư, giữ thư, địa chỉ được trả lại. Khôi phục: mở lại đúng hộp thư đó. Xoá hẳn: xoá thư
  theo cách của D40, lệnh giữ pháp lý vẫn giữ phần của nó.
- Nhóm loại này đã chép trước bản này bị coi là danh sách phân phối; bước nâng cấp cho mỗi tổ chức đọc lại toàn bộ nhóm một lần.

## D56. Bốn câu hỏi còn mở: làm như Microsoft (2026-12-31)

Chủ dự án trả lời "làm như MS" cho các câu hỏi trong bản bàn giao. Đối chiếu tài liệu Microsoft ngày 2026-12-31:

- **Đuôi tệp bị chặn:** thêm `.library-ms`, `.search-ms`, `.appref-ms` (đều có trong danh sách mặc định của Outlook, `Set-OwaMailboxPolicy -BlockedFileTypes`).
  Không chặn `.rdp`: danh sách đó không có. Tổ chức muốn chặn thì thêm ở chính sách `blocked_extensions`. Danh sách của Outlook còn dài hơn của
  BlueMail (`.py`, `.cer`, `.mdb`, `.theme`…), nhưng Outlook chỉ không cho mở tệp, còn BlueMail từ chối cả thư, nên không chép nguyên danh sách.
- **Khảo sát "có giới thiệu BlueMail không":** giữ bật. Chính sách khảo sát trong sản phẩm của Microsoft 365 cũng bật mặc định và quản trị viên tắt được.
- **Lời mời họp không tới được khách:** người tổ chức nhận thư báo, như thư thường (đã có từ BUG-967).
- **Sao lưu:** tự động, giữ trong hệ thống, như Microsoft 365 Backup. BlueMail chạy mỗi đêm và giữ 7 bản (Microsoft: 10 phút một lần, giữ một năm).
  Bản sao nằm cùng máy chủ nên không chống được việc hỏng máy; nơi giữ bản thứ hai vẫn chờ chủ dự án.
