# 02 — Hướng dẫn quản trị

Hai vai trò: **quản trị nền tảng** (mọi tổ chức, hạ tầng gửi thư) và **quản trị tổ chức** (người dùng, tên miền, chính
sách của tổ chức mình). Bảng điều khiển: avatar → Quản trị (`/admin/<mục>`); mỗi mục chỉ hiện với người có quyền, API
kiểm lại quyền. Mọi thay đổi ghi **nhật ký kiểm toán** (chuỗi băm, không sửa được).

## 1. Tổ chức (quản trị nền tảng)

Quản trị → Tổ chức: tạo tổ chức, gói, hạn mức lưu trữ và số người dùng, giới hạn gửi/ngày (số người nhận mỗi ngày UTC của cả tổ chức, gộp web, phần mềm thư và thư thông báo; 0 = không giới hạn), dải IP gửi, tạm khoá (thư
đến được trả `450` để bên gửi thử lại, hoặc `550`). "Đăng nhập hỗ trợ" vào tài khoản người dùng cần lý do và để lại
dấu vết kiểm toán.

## 2. Tên miền

1. Quản trị → Tên miền → Thêm (ví dụ `congty.vn`).
2. Trình hướng dẫn hiện các bản ghi DNS phải tạo: TXT xác minh, MX, SPF (`include:_spf.<nền tảng>`), DKIM, DMARC,
   MTA-STS, TLS-RPT (`docs/04`, `docs/07`). Nút "Kiểm tra" tra lại; một việc nền kiểm định kỳ và báo khi bản ghi sai.
3. **Xoay khoá DKIM**: tạo khoá mới (selector mới), công bố DNS, rồi kích hoạt; khoá cũ giữ đến khi hết thư ký bằng nó.
4. Tên miền bí danh: thư tới `@bí-danh` vào cùng hộp thư.

## 3. Người dùng, nhóm, hộp thư dùng chung

- Thêm từng người hoặc **nhập CSV** (mẫu tải trong trang). Đặt mật khẩu tạm (buộc đổi lần đầu), hạn mức, đơn vị.
- Khoá tài khoản: mọi phiên web, IMAP, SMTP của người đó bị ngắt ngay.
- **Bí danh** người dùng (có cho phép gửi bằng bí danh không).
- **Nhóm** (danh sách thư): thành viên trong/ngoài tổ chức, ai được gửi tới nhóm, kiểm duyệt (thư chờ người duyệt).
- **Hộp thư dùng chung** (ví dụ `hotro@`): thành viên đọc/gửi theo quyền được cấp.
- **Phòng họp** (cùng trang Nhóm): địa chỉ trên tên miền của tổ chức, số chỗ, vị trí, bật/tắt. Người dùng mời địa chỉ
  phòng để đặt; cơ sở dữ liệu không cho hai lượt đặt trùng giờ. Xoá phòng giải phóng mọi lượt đặt.
- **Tài khoản tạm ngừng gửi** (Luồng thư → Tài khoản tạm ngừng gửi): tài khoản tự bị khoá gửi khi tỉ lệ thư trả lại
  hoặc khiếu nại vượt ngưỡng (`docs/07` mục 6). Kiểm tra (đổi mật khẩu, phiên, chuyển tiếp lạ) rồi "Cho gửi lại".

## 4. Chính sách

Quản trị → Chính sách, theo tổ chức hoặc đơn vị: cỡ thư tối đa, loại tệp cấm, chân thư bắt buộc khi gửi ra ngoài,
người gửi luôn tin cậy / luôn chặn, bật/tắt IMAP, bắt buộc 2FA, chuyển tiếp ra ngoài, ngưỡng thư rác, cho phép đọc
thư ngoại tuyến (`offline_mail`, mặc định bật; tắt thì trình duyệt của người dùng xoá bản lưu ở lần kết nối tiếp
theo, docs/00 D32), dung lượng và chương trình thư (IMAP/SMTP) cho hộp thư **mới** (`new_mailbox_quota_mb`,
`new_mailbox_imap`; hộp thư đã có giữ nguyên), S/MIME (`smime`, mặc định bật; tắt thì không nhập chứng thư số, không
ký/mã hoá được nữa, thư đã ký vẫn hiện) và CA gốc riêng của tổ chức (`smime_trusted_roots`, các chứng thư PEM của tổ chức
cấp chứng thư, được tin cậy thêm khi kiểm tra chữ ký; chỉ nhận chứng thư CA)… Trung tâm quản trị BlueAdmin đổi được một số chính sách này và logo/màu nhấn
của tổ chức (docs/15 P-MAIL-08). Đổi chính sách có tác dụng ngay (không cần khởi động lại). **Quy tắc định tuyến**: thư đến/đi khớp điều kiện → từ chối, cách ly,
chuyển hướng, gửi bản lưu (BCC).

## 5. Thư rác và cách ly

Quản trị → Thư rác và cách ly: ngưỡng điểm (vào Thư rác / từ chối trong phiên), danh sách DNSBL bật/tắt (chú ý giấy
phép, `docs/00`), luật phân loại tab; danh sách thư bị **cách ly** (nghi mã độc, luật định tuyến, nhóm kiểm duyệt):
xem tiêu đề, thả ra hoặc huỷ.

## 6. Luồng thư

- **Tìm vết thư**: theo người gửi, người nhận, Message-ID, thời gian — từng bước nhận/giao/từ chối, phản hồi SMTP.
- **Hàng đợi gửi**: thư đang chờ/hoãn, lý do; thử lại ngay hoặc huỷ.
- **Danh sách chặn gửi**: địa chỉ trả lại cứng hoặc khiếu nại; gỡ khi người nhận đã sửa hộp thư.
- **Sức khoẻ gửi thư**: tỉ lệ giao theo tên miền đích, trả lại, khiếu nại, IP có trong danh sách chặn công khai không.

## 7. Báo cáo

Thư nhận/gửi theo ngày, thư rác bị chặn, dung lượng theo người, đăng nhập; xuất Excel.

## 8. Tuân thủ

- **Lưu giữ**: giữ thư tối thiểu N ngày (người dùng xoá vẫn còn tới hạn) và/hoặc xoá thư cũ hơn N ngày.
- **Giữ pháp lý**: theo người, theo tìm kiếm, theo thời gian; thư bị giữ không bao giờ bị xoá hẳn, kể cả khi Thùng rác
  tự dọn.
- **eDiscovery**: tìm trên nhiều hộp thư, xuất kết quả (mbox + bảng kê), liên kết tải có hạn, ghi kiểm toán.
- **Chuyển dữ liệu**: nhập hàng loạt từ máy chủ IMAP cũ cho nhiều người.
- **Chuyển dữ liệu từ Microsoft 365 / Google Workspace** (D45): tab "Từ Microsoft 365 / Google".
  1. Microsoft 365: trong Microsoft Entra admin center › App registrations › New registration (một tenant). Cần một tài khoản
     **Global Administrator** (hoặc Exchange Administrator + Application Administrator) đăng nhập được, kể cả MFA: tài khoản thường
     tạo được app nhưng không cấp quyền và không khoá phạm vi được.
     - **Chỉ một số hộp thư** (nên làm, nhất là khi thử): API permissions › Microsoft Graph › *Application permissions* chỉ thêm
       `User.Read.All`, "Grant admin consent". Quyền đọc thư, lịch, danh bạ, quy tắc cấp bằng Exchange Online RBAC for Applications,
       giới hạn vào danh sách hộp thư: chạy `scripts/m365-migration-scope.ps1 -AppId <Application ID> -SpObjectId <Object ID của
       Enterprise application> -Mailboxes a@…,b@… -Admin <tài khoản quản trị>` (cần module `ExchangeOnlineManagement`). Script tạo
       management scope, gán 4 vai trò `Application Mail.Read / Calendars.Read / Contacts.Read / MailboxSettings.Read` và kiểm bằng
       `Test-ServicePrincipalAuthorization`; chỉ dùng app khi dòng cuối là `RESULT scope_ok=True` (đọc được hộp thư đã chọn, không
       đọc được hộp thư khác). **Không** thêm `Mail.Read`… trong Entra: quyền ở Entra áp cho cả tenant, vượt qua phạm vi Exchange.
       Exchange có thể mất tới 2 giờ mới áp vai trò mới cho Graph: "Kiểm tra" báo chưa đọc được thư thì đợi rồi thử lại.
     - **Cả tổ chức**: thêm trực tiếp `Mail.Read`, `Calendars.Read`, `Contacts.Read`, `MailboxSettings.Read`, `User.Read.All`
       (application, chỉ đọc), rồi "Grant admin consent".
     Certificates & secrets › New client secret (hạn ngắn nhất đủ cho đợt chuyển). Nhập Directory (tenant) ID, Application (client) ID,
     secret, ngày hết hạn. Xong việc: xoá secret và app registration, chạy lại script với `-Remove`.
  2. Google Workspace: Google Cloud › tạo service account, tạo khoá JSON, bật Gmail API, Calendar API, People API. Google Admin
     console › Security › API controls › Domain-wide delegation › thêm Client ID của service account với các scope
     `https://www.googleapis.com/auth/gmail.readonly`, `.../calendar.readonly`, `.../contacts.readonly`. Tải khoá JSON lên.
  3. "Kiểm tra" với một địa chỉ thử: thấy từng quyền đọc được. Bí mật được mã hoá, không hiện lại; "Quên bí mật" khi xong việc.
  4. "Đợt chuyển mới": chọn kết nối, phần cần chuyển, "Thư nhận từ ngày" (tuỳ chọn: chỉ chuyển thư gần đây; lịch, danh bạ, quy tắc
     không bị giới hạn), danh sách `địa chỉ nguồn,địa chỉ BlueMail` (hoặc CSV). Hộp thư BlueMail
     phải có trước. Bấm vào đợt để xem báo cáo từng người và những gì không chuyển được; "Chạy lại" chỉ lấy phần mới (nên chạy lần
     cuối ngay sau khi đổi MX).

## 9. Hạ tầng gửi thư (quản trị nền tảng)

Quản trị → Hạ tầng gửi thư: dải IP (dùng thử / dùng chung / riêng), thêm IP kèm tên HELO (phải trùng PTR), làm ấm IP
mới (giới hạn mỗi ngày tăng dần ~6 tuần), số thư đã gửi hôm nay; kết quả TLS (MTA-STS/DANE) theo tên miền nhận.
Chi tiết vận hành: `docs/07`.

## 10. Việc nền

Chạy trong tiến trình `worker`: trả thư tạm ẩn, nộp thư hẹn giờ, dọn Thùng rác/Thư rác 30 ngày (trừ giữ pháp lý),
kiểm DNS tên miền, áp lưu giữ, nhập/xuất, áp bộ lọc cho thư cũ, cập nhật danh sách mã độc, tự lưu trữ thư cũ (mỗi giờ,
cho người bật Tự lưu trữ). Báo cáo TLS-RPT hằng ngày
chạy trong `outbound`. Mọi việc dùng "thuê" có hạn trong CSDL: chạy nhiều bản song song an toàn.
