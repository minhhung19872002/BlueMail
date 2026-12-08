# 16. Đề xuất hợp đồng: tệp đính kèm với BlueDrive và BlueOffice

Trạng thái: **đề xuất** (2026-12-07). BlueOffice: **đã chốt** mục 4 (4.1); phía BlueMail **đã làm** (máy chủ WOPI, nút Xem; phép thử `OfficeViewTests` với Office giả), e2e `office-view.spec.ts` với BlueOffice dev thật **đã qua** (2026-12-08, 1366×768 và 375×812; discovery `BM_OFFICE_URL=http://localhost:5310`). BlueDrive: **đã trả lời** (mục 3.1); D1 Drive đã làm (d9c39bc, `code` 1ae8fad), phía BlueMail **đã làm** (`save-to-drive`, `DriveSaveTests` với Drive giả; cấu hình `BM_DRIVE_API_URL`, `BM_DRIVE_RESOURCE`), chờ luật Token Exchange BlueMail → BlueDrive trên BlueID để thử thật. D3 Drive đã làm (3899a0e, ff2bb17): `POST /items/{id}/grant` `{ recipients ≤ 50, role }` → `{ results: [{ email, outcome: granted|link_only|refused, reason? }] }`, không gửi thư; `GET /files/{id}/content` → 302 (Range); thẻ đổi cần `drive.write` (ghi) / `drive.read` (đọc), thiếu → 403 `insufficient_scope`, nhật ký ghi `actingClient`. D2 Drive đã làm (db90035: `/picker?origin=&multiple=1`, `bluedrive.picker.picked` `{ files: [{ id, name, sizeBytes, mimeType, webUrl }] }`, gốc cho phép `PICKER_ALLOWED_ORIGINS`). Phía BlueMail **đã làm** D2 + D3: nút "Đính kèm từ BlueDrive" (cửa sổ bật lên, chỉ nhận `postMessage` từ gốc Drive và từ đúng cửa sổ đã mở) → "Chia sẻ liên kết" xem/sửa (liên kết vào nội dung, cấp quyền lúc nhận lệnh gửi vì bộ điều phối không có thẻ của người dùng; Hoàn tác không rút quyền, như Outlook) hoặc "Đính kèm bản sao" (`uploads/from-drive`, ≤ 150 MB, quét như tệp tải lên). Cấu hình thêm `BM_DRIVE_WEB_URL`. Phép thử: `DriveSaveTests` (Drive giả); e2e `drive.spec.ts` với Drive dev thật **đã qua** D1 + D2 + D3 (2026-12-08, sau BlueID BUG-128; người có giấy phép Drive, ví dụ elif.sharma). Hộp chọn tệp khi chưa đăng nhập Drive: đăng nhập qua cửa sổ riêng, giữ `window.opener` (Drive e5fd0cc; trang đăng nhập BlueID có COOP), e2e đã qua. BlueMail chưa có phần nào trong số này
(docs/11 không có dòng ✅ nào về OneDrive/Office). Không sửa mã của Drive hay Office; mỗi bên làm phần của mình theo hợp đồng
được chốt.

Mục tiêu: các tính năng tệp đính kèm của Outlook mà người dùng quen:

| Outlook | BlueMail sẽ có | Cần |
|---|---|---|
| Lưu tệp đính kèm vào OneDrive ("Save to OneDrive", "Save all to OneDrive") | Lưu một/mọi tệp đính kèm vào thư mục "Tệp đính kèm thư" trong Drive của người dùng | R-MAIL-D1 (Drive) |
| Đính kèm từ OneDrive dưới dạng liên kết, chọn quyền xem/sửa cho người nhận ("Share link", "Attach as copy") | Chọn tệp trong Drive; gửi dạng liên kết (người nhận được cấp quyền khi gửi) hoặc dạng bản sao | R-MAIL-D2, D3 (Drive) |
| Xem trước tệp Word/Excel/PowerPoint đính kèm ngay trong trình duyệt; "Edit in browser" | Xem tệp Office đính kèm bằng BlueOffice (chỉ đọc); "Sửa" = lưu vào Drive rồi mở bằng BlueOffice qua Drive | R-MAIL-O1 (Office), D1 |

## 1. Xác thực giữa sản phẩm

BlueMail gọi BlueDrive **thay mặt người dùng** bằng Token Exchange của BlueID (hợp đồng BlueID mục 9, `IBlueIdTokenExchange`):
`subject_token` = thẻ của người dùng cho BlueMail, `resource` = identifier BlueDrive, phạm vi do Drive định (đề xuất
`drive.files.readwrite`). Thẻ đổi ≤ 15 phút, không lưu, mỗi thao tác đổi một lần. Cần một **luật đổi thẻ của nền tảng**
`BlueMail → BlueDrive` (quản trị viên nền tảng cấu hình, `PUT /admin/v1/platform/exchange-rules`). Drive thấy `act.client_id` =
ứng dụng của BlueMail và ghi nhật ký "qua BlueMail".

BlueOffice không cần thẻ của BlueMail: BlueMail là **máy chủ WOPI** chỉ đọc cho tệp đính kèm (mục 4); thẻ WOPI do BlueMail phát.

## 2. BlueDrive — lưu tệp đính kèm (R-MAIL-D1)

- `POST /api/v1/me/special-folders/email-attachments` → `200 { id, webUrl }`: thư mục "Tệp đính kèm thư" (en "Email attachments")
  trong Drive cá nhân, tạo khi chưa có, cùng một thư mục cho mọi lần gọi (như thư mục đặc biệt của OneDrive). Tên theo ngôn ngữ người dùng.
- `PUT /api/v1/folders/{folderId}/content?name=<tên tệp>&conflict=rename` thân là nội dung tệp (`Content-Type` của tệp, ≤ giới hạn
  tải lên của Drive) → `201 { id, name, size, webUrl }`. Trùng tên → Drive tự đổi tên ("báo cáo (1).docx") như OneDrive.
- Lỗi BlueMail cần phân biệt: hết dung lượng (`quota_exceeded`, 507), tệp bị chính sách chặn (`file_type_blocked`, 415), người
  dùng không có giấy phép Drive (403 `drive_not_licensed`). BlueMail hiện các mã này bằng chữ của mình.

## 3. BlueDrive — đính kèm từ Drive (R-MAIL-D2, D3)

- **Hộp chọn tệp** (D2): trang của Drive `GET {drive web}/picker?origin=<gốc web BlueMail>&multi=1&mode=files` mở trong cửa sổ
  bật lên; chọn xong Drive gửi `postMessage({ type: "bluedrive.picker.picked", items: [{ id, name, size, mimeType, webUrl }] },
  origin)` **chỉ** tới `origin` nằm trong danh sách gốc của sản phẩm Blue; huỷ → `{ type: "bluedrive.picker.cancelled" }`. Đăng
  nhập trong hộp chọn là phiên Drive của chính người dùng (BlueID SSO), BlueMail không thấy thẻ Drive.
- **Cấp quyền khi gửi** (D3): `POST /api/v1/items/{id}/grant` `{ recipients: ["a@x.vn", …], role: "view" | "edit",
  message: false }` → `200 { url, recipients: [{ address, outcome: "granted" | "link_only" | "refused", reason? }] }`.
  Người trong tổ chức (hoặc khách đã có) được cấp quyền trực tiếp; người ngoài nhận liên kết dành riêng cho địa chỉ đó nếu chính sách
  chia sẻ ra ngoài cho phép, không thì `refused` với `external_sharing_disabled`. Drive **không** gửi thư mời (thư đã là lời mời).
  BlueMail gọi lúc thư rời khỏi hàng đợi gửi (sau thời gian Hoàn tác), không gọi lúc soạn.
- `GET /api/v1/items/{id}` (thay mặt người dùng): `{ id, name, size, mimeType, webUrl, canShare }` — BlueMail kiểm lại khi gửi
  (người gửi còn quyền chia sẻ không) và trước khi soạn hiện cảnh báo "người nhận bên ngoài sẽ không mở được" khi `canShare` thiếu.
- "Đính kèm bản sao": `GET /api/v1/files/{id}/content` (thay mặt người dùng) → BlueMail đính kèm nội dung như tệp thường.

### 3.1. Trả lời của BlueDrive (2026-12-07, chưa phải cam kết lịch)

- Phạm vi: BlueMail xin `drive.write` (đủ cho D1–D3) thay cho `drive.files.readwrite`. Drive chưa nhận thẻ đổi (chưa đọc `act`,
  chưa kiểm `scp`/`azp`); khi làm sẽ bắt `scp` có `drive.write` và ghi `act` (BlueMail) vào nhật ký.
- D1: Drive thêm `POST /api/v1/me/special-folders/email-attachments` → `{ id, webUrl }` và `PUT /folders/{id}/content?name=&conflict=rename`
  đúng dạng mục 2 (BlueMail chọn dạng này: một luồng thân tệp, không multipart). Đã có: `POST /api/v1/files/upload` (multipart) và tus `/tus`.
- D2: trang `/picker` mở bằng **cửa sổ bật lên** (Drive đặt `frame-ancestors 'self'`), `postMessage` chỉ tới gốc Blue được phép,
  đúng `bluedrive.picker.picked` / `bluedrive.picker.cancelled`.
- D3: quyền hiện có (`POST /items/{id}/permissions`, `levelId`) luôn gửi thư mời cho khách; Drive thêm `POST /items/{id}/grant` đúng
  dạng mục 3 (role view/edit, kết quả từng người, không gửi thư). `canShare` có sẵn ở `GET /api/v1/files/{id}` → `access.canShare`.
  Nội dung: có `GET /files/{id}/download-url` (URL ngắn hạn, Range); Drive thêm `GET /files/{id}/content` → 302 tới URL đó.
- Giới hạn: `upload.max_size_mb` theo tenant (mặc định 5 GB); tải một lần ≤ 512 MB (tus ≤ 50 GB). Lỗi: Drive thêm `code` vào
  ProblemDetails (`quota_exceeded`, `file_too_large`, `file_type_blocked`, `drive_not_licensed`); hiện hết dung lượng và quá lớn đều
  là 413, loại bị chặn 415 — BlueMail đọc `code`, không đoán theo mã HTTP. Tệp đính kèm của BlueMail luôn dưới 512 MB nên chỉ dùng
  `PUT …/content`, không cần tus.

## 4. BlueOffice — xem tệp Office đính kèm (R-MAIL-O1)

BlueMail làm máy chủ WOPI **chỉ đọc** cho phần đính kèm của thư, BlueOffice là WOPI client:
- BlueMail: `GET /wopi/files/{fileId}` (CheckFileInfo: `BaseFileName`, `Size`, `OwnerId`, `UserId`, `UserFriendlyName`,
  `Version` = mã thư + phần, `ReadOnly: true`, `UserCanWrite: false`, `DisableExport`/`DisablePrint` theo nhãn bảo mật của thư),
  `GET /wopi/files/{fileId}/contents`. `fileId` là mã mờ (đã ký) của (thư, phần); `access_token` do BlueMail ký, 10 phút, gắn người
  dùng và đúng một `fileId`; `access_token_ttl` theo WOPI. Không có PutFile/Lock (chỉ đọc).
- BlueOffice cần: (a) `GET {office}/hosting/discovery` (WOPI discovery) có action `view` cho docx/xlsx/pptx (và odt/ods/odp nếu có)
  với `urlsrc`; (b) danh sách máy chủ WOPI được phép (gốc API của BlueMail) cấu hình theo môi trường; (c) chế độ xem nhúng được trong
  iframe của BlueMail (`frame-ancestors` có gốc web BlueMail), không cần đăng nhập Office (thẻ WOPI là đủ); (d) tuỳ chọn khoá
  chứng minh WOPI (proof keys) — BlueMail kiểm nếu Office có.
- "Sửa trong trình duyệt": BlueMail lưu tệp vào Drive (D1) rồi mở `webUrl` của Drive (Drive ↔ Office theo WOPI/BOHP của họ).

### 4.1. Đã chốt với BlueOffice (2026-12-07; hợp đồng của Office: `docs/wopi-bluedrive.md` mục 2–6, nhánh `feat/blueid`, a85f1f9e)

- Discovery có sẵn: `GET {office}/hosting/discovery`, action `view` cho docx/xlsx/pptx (và biến thể), doc/xls/ppt, odt/ods/odp.
  `urlsrc` = `{office}/edit?action=view&<ui=UI_LLCC&>`; BlueMail thêm `&WOPISrc=<url-encoded>` và **POST form** (`access_token`,
  `access_token_ttl`) vào iframe. `action=view` luôn chỉ đọc.
- Cấu hình phía Office theo môi trường: `Hosts__N__Name=bluemail`, `Protocol=Wopi`, `BaseUrl=https://<api BlueMail>/wopi/files`,
  `AllowedOrigins__0=<gốc web BlueMail>` (thành `frame-ancestors`), `TenantFromToken=true`, `JwksUrl`, `Issuer`.
- **`access_token` là JWT** (như Drive): ký bằng khoá của BlueMail, kiểm qua JWKS của BlueMail; claim `iss`, `aud=blueoffice`, `sub`,
  `name`, `exp`, `tid`, `fid` (= `fileId`). Thời hạn 1 giờ (Office không đóng phiên xem khi CheckFileInfo định kỳ trả 401 vì hết hạn).
- Office luôn gửi khoá chứng minh `X-WOPI-Proof`, `X-WOPI-ProofOld`, `X-WOPI-TimeStamp`: BlueMail kiểm bằng khoá trong discovery.
- `DisablePrint`/`DisableExport` của CheckFileInfo: Office đã đọc (tải xuống = false); nút in/lưu bản sao ở chế độ xem: Office đang kiểm.

## 5. Phần BlueMail tự làm (sau khi chốt)

- Nút "Lưu vào BlueDrive" ở từng tệp và "Lưu tất cả"; nút "Từ BlueDrive" trong cửa sổ soạn; thẻ tệp dạng liên kết với chọn quyền
  (Xem / Sửa) như Outlook; cảnh báo người nhận ngoài.
- Ngăn xem tệp Office trong ngăn đọc (iframe BlueOffice), máy chủ WOPI chỉ đọc, chính sách tổ chức tắt được.
- Phép thử: tích hợp với Drive/Office giả (như `CloudMigrationTests`), e2e với Drive/Office dev khi có.

## 6. Câu hỏi cho các phiên

- Drive: phạm vi thẻ nên đặt tên gì; đã có endpoint tương đương D1–D3 chưa (tránh làm hai lần); giới hạn kích thước tải lên.
- Office: discovery đã có chưa; Office muốn BlueMail làm WOPI host như trên hay muốn nhận tệp theo cách khác (BOHP).
