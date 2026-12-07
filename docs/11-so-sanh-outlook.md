# 11. So sánh với Outlook

Đối chiếu ngày 2026-11-24, bổ sung 2026-11-29 với Outlook mới (olk.exe). Outlook dùng để so là Outlook 16 (Microsoft 365, Windows), hồ sơ thử nghiệm `BlueMail-test`
(minh@bluemail.test, IMAP/SMTP tới BlueMail dev). Danh sách lệnh lấy từ ribbon từng mô-đun bằng agent-desktop.
Giao diện web BlueMail làm theo Outlook trên web.

Ký hiệu: ✅ có · ⚠️ có một phần · ❌ chưa có · — không áp dụng.

Tự nghiệm thu (bắt đầu 2026-12-07): mỗi dòng ✅ cần một phép thử ghi ở cột Ghi chú ("Kiểm: …"): e2e Playwright ở 1366×768 và 375×812, không cuộn ngang; dòng chỉ có phía máy chủ thì integration test. Lỗi tìm ra ghi ở docs/08 (đỏ rồi xanh). Đợt 1: 10 dòng chưa có phép thử nào (`outlook-audit1.spec.ts`), tìm ra BUG-120, BUG-121.

## Thư

| Outlook | BlueMail | Ghi chú |
|---|---|---|
| Giao diện: ribbon Tệp / Trang chủ / Xem / Trợ giúp (đầy đủ hoặc gọn), màu Fluent, cột thư mục có biểu tượng, danh sách và ngăn đọc là hai khung | ✅ | Trên máy tính; điện thoại giữ thanh lệnh gọn của danh sách như Outlook mobile. Ribbon tác động lên các hội thoại đã tick, nếu không thì hội thoại đang mở; mờ khi không có gì để tác động |
| Reading Pane options: Mark as read (khi xem / sau N giây / khi chuyển thư / không tự động) | ✅ | Cài đặt → Giao diện → Đánh dấu đã đọc (theo tài khoản, mọi thiết bị) |
| Conversation settings: Newest messages on top / bottom | ✅ | Cài đặt → Chung → Thứ tự thư trong hội thoại (mặc định cũ nhất trên cùng); thư cũ gấp lại vẫn là một nút |
| Ngăn đọc bên phải / dưới / tắt | ✅ | Mặc định bên phải như Outlook trên web; mật độ hiển thị · Kiểm: e2e `outlook-audit1.spec.ts` › "reading pane on the right, below the list, or off" (1366×768, 375×812) |
| Text size (cỡ chữ danh sách thư và ngăn đọc) | ✅ | Cài đặt › Giao diện › "Cỡ chữ": Nhỏ / Vừa / Lớn / Rất lớn (0,9 / 1 / 1,15 / 1,3), phóng cả chữ và khoảng cách của danh sách thư và ngăn đọc như Outlook; lưu theo tài khoản, áp dụng trên mọi thiết bị |
| Show sender images (ảnh người gửi trong danh sách) | ✅ | Cài đặt › Chung › "Hiện ảnh người gửi trong danh sách thư" (mặc định bật): tắt thì danh sách dạng thẻ bỏ cột ảnh, chừa chỗ cho tiêu đề; điện thoại vốn không hiện ảnh |
| Message format: phông chữ mặc định | ✅ | Cài đặt › Chung › "Phông chữ mặc định của thư": kiểu (không chân / có chân / đơn cách) và cỡ (nhỏ / lớn / rất lớn); trình soạn thảo viết bằng phông đó, máy chủ bọc thân thư HTML trong một khối mang phông đó khi gửi nên người nhận thấy như người viết; chữ đã định dạng riêng giữ phông của nó; để Mặc định thì không thêm gì. Outlook cho chọn mọi phông của máy; BlueMail giới hạn ở ba bộ phông của trình soạn thảo |
| Link preview (xem trước liên kết khi soạn) | ✅ | Cài đặt › Chung › "Xem trước liên kết trong thư" (mặc định bật): dán đúng một địa chỉ http/https thì sau đoạn văn có một thẻ (bảng một ô) gồm tiêu đề có link, mô tả và tên trang, đọc từ Open Graph / `<title>` / description; xoá như xoá bảng. Máy chủ đọc trang qua `SafeHttpFetcher` (chỉ cổng 80/443, kiểm tra địa chỉ ở mỗi kết nối và mỗi lần chuyển hướng, không vào mạng nội bộ, 256 KB đầu, chỉ text/html); chỉ lấy chữ, không lấy ảnh của trang (người gửi không lộ gì cho trang đó ngoài một lần tải từ máy chủ) |
| Message preview (văn bản xem trước, tệp đính kèm trong danh sách) | ✅ | Hai tuỳ chọn trong Cài đặt; chip tệp "+N" như Outlook · Kiểm: e2e `outlook-audit1.spec.ts` › "attachments above the text … list preview of text and files can be hidden" (1366×768, 375×812) |
| My Day (lịch hôm nay và việc cần làm cạnh thư) | ✅ | Nút ở thanh trên: ngăn bên phải có tab Lịch (chuyển ngày) và Việc cần làm (thêm, xong, quan trọng) |
| Tệp đính kèm trên đầu thư, "2 attachments (140 KB)", Save all | ✅ | Tải tất cả dạng .zip · Kiểm: e2e `outlook-audit1.spec.ts` › "attachments above the text … Download all as .zip …" (1366×768, 375×812) |
| Xem tệp Word/Excel/PowerPoint đính kèm trong trình duyệt | ⚠️ | Nút "Xem" mở tệp bằng BlueOffice, chỉ đọc (BlueMail là máy chủ WOPI, docs/16). Phía BlueMail có phép thử `OfficeViewTests` với BlueOffice giả; chờ trang mở tệp của BlueOffice để thử thật. Đính kèm từ BlueDrive: xem dòng dưới |
| Lưu tệp đính kèm vào OneDrive ("Save to OneDrive", "Save all to OneDrive") | ✅ | "Lưu vào BlueDrive" trên từng tệp và "Lưu tất cả vào BlueDrive": vào thư mục "Tệp đính kèm thư" của người dùng, thẻ BlueID đổi cho Drive (docs/16 D1). Kiểm: `DriveSaveTests` với Drive giả (tệp đã giải mã, trùng tên do Drive đổi, lỗi theo `code`, thiếu luật đổi thẻ → không gửi gì, Drive không chạy → 502 `drive_unavailable`); e2e `drive.spec.ts` với Drive dev thật (1366×768 và 375×812, 2026-12-08) |
| Đính kèm từ OneDrive dạng liên kết hoặc bản sao ("Share link", "Attach as copy", quyền xem/sửa) | ✅ | "Đính kèm từ BlueDrive" mở hộp chọn tệp của Drive; chọn "Chia sẻ liên kết" (xem hoặc sửa: người nhận được cấp quyền khi gửi, người gửi được báo ai không mở được) hoặc "Đính kèm bản sao" (docs/16 D2, D3). Kiểm: `DriveSaveTests` với Drive giả; e2e `drive.spec.ts` với Drive dev thật (liên kết xem + bản sao, người nhận được cấp quyền; 1366×768 và 375×812). Còn chờ Drive: hộp chọn tệp phải đăng nhập Drive mà không rời cửa sổ bật lên (trang đăng nhập BlueID có COOP), nên e2e đăng nhập Drive trước |
| Danh sách 3 dòng, ảnh đại diện, nhóm theo ngày | ✅ | Hôm nay / Hôm qua / Tuần này / Tuần trước / tháng… theo múi giờ người dùng |
| Focused / Other | ✅ | Thẻ Chính / Quảng cáo / Mạng xã hội / Cập nhật / Diễn đàn |
| Yêu thích ở đầu cột thư mục | ✅ | Ghim mọi thư mục/nhãn |
| Thanh ứng dụng Thư / Lịch / Danh bạ / Việc | ✅ | Trên điện thoại nằm trong menu · Kiểm: e2e `outlook-audit1.spec.ts` › "the app bar switches between Mail, Calendar, To Do and Contacts" (1366×768, 375×812) |
| New Email, Reply, Reply All, Forward | ✅ | |
| Forward as attachment | ✅ | `.eml` (message/rfc822) |
| Attach Item (đính kèm một thư có sẵn khi soạn) | ✅ | Nút "Đính kèm thư" trong cửa sổ soạn: tìm trong hộp thư của mình, chọn hội thoại để đính kèm thư mới nhất dưới dạng .eml; máy chủ chỉ đọc thư từ hộp thư của người gửi |
| Delete, Archive, Move, Unread/Read | ✅ | Kèm "Xoá thư này", "Đánh dấu chưa đọc từ đây" |
| Junk (chặn người gửi, báo thư rác/lừa đảo) | ✅ | Kèm bảng "vì sao vào Thư rác" |
| Junk Email Options › Safe Senders, "Never Block Sender / Sender's Domain" | ✅ | "Không phải thư rác" trong thư hỏi tiếp "Luôn tin thư từ …?" (thêm vào người gửi an toàn) như Outlook "Not Junk".  Cài đặt › Bộ lọc › Người gửi an toàn (địa chỉ hoặc tên miền, tối đa 1000); menu "…" của thư có "Không bao giờ chặn" địa chỉ/tên miền; nút Báo cáo › "Tùy chọn thư rác…". "Also trust email from my Contacts" (mặc định bật) và "Automatically add people I email…" (tin người mình đã gửi thư, mặc định tắt), chỉ khi DMARC pass; người gửi an toàn bị bỏ qua khi DMARC fail (chống giả mạo, như Exchange Online). Chặn và tin cậy loại trừ nhau. "International": danh sách tên miền cấp cao nhất bị chặn (ví dụ .ru) ở tab Địa chỉ bị chặn, thư vào Thư rác trừ người gửi an toàn. "Safe Recipients" (Người nhận an toàn: thư gửi tới nhóm thư/địa chỉ trong danh sách không vào Thư rác, trừ khi DMARC fail). "Blocked Encodings List": chặn theo nhóm bảng mã (Kirin, Trung giản/phồn thể, Nhật, Hàn, Ả Rập…) dựa trên charset các phần văn bản; UTF-8 không bao giờ bị chặn |
| Sweep | ✅ | Theo hội thoại; tuỳ chọn chặn, chỉ thư cũ hơn 10 ngày |
| Ignore conversation | ✅ | "Tắt tiếng" |
| Categorize | ✅ | Nhãn màu, lồng nhau |
| Rules, Create rule từ thư | ✅ | Bộ lọc với ngôn ngữ tìm kiếm; menu chuột phải / "…" của thư → Quy tắc › Tạo quy tắc cho thư từ người gửi / theo tiêu đề (mở bộ lọc đã điền điều kiện), Quản lý quy tắc; "Dừng, không chạy các bộ lọc sau" như "Stop processing more rules" |
| Filter Email (Unread, Has attachments, Flagged…) | ✅ | Menu "Lọc": Tất cả / Chưa đọc / Gắn sao / Gửi cho tôi / Quan trọng / Có tệp |
| Follow Up (cờ có hạn: Hôm nay, Ngày mai, Tuần này, Tuần sau, Không hạn, Tuỳ chỉnh có giờ nhắc) | ✅ | Menu "Gắn cờ" trên ribbon (máy tính), nút Theo dõi trên điện thoại: gắn cờ (sao, đồng bộ IMAP `\Flagged`) và tạo việc có hạn liên kết thư; hạn tuần này/tuần sau là thứ Sáu như Outlook |
| Snooze, Schedule send, Undo send | ✅ | |
| Pin (ghim lên đầu thư mục) | ✅ | Nút ghim trên thư và khi rê chuột trên danh sách; nhóm "Đã ghim" ở đầu trang đầu; từ khoá IMAP `$Pinned`, tìm bằng `is:pinned` |
| "Empty my Deleted Items folder when signing out" | ✅ | Cài đặt "Làm trống Thùng rác khi đăng xuất": khi đăng xuất trên web, job nền xoá vĩnh viễn Thùng rác (giữ pháp lý vẫn được tôn trọng) · Kiểm: e2e `outlook-audit1.spec.ts` › "Empty Deleted Items when signing out asks the server to delete Trash forever …" (1366×768, 375×812) |
| Empty Folder (Deleted Items, Junk) | ✅ | Nút "Làm trống thư mục" trên danh sách Thùng rác / Thư rác, hỏi xác nhận, xoá vĩnh viễn mọi thư (job nền, cả các trang sau); máy chủ chỉ cho xoá vĩnh viễn thư trong Thùng rác hoặc Thư rác, lưu giữ pháp lý vẫn được tôn trọng |
| Mark all as read | ✅ | Nút trên thanh danh sách khi chưa chọn thư: mọi thư chưa đọc của thư mục (cả các trang sau), chạy nền |
| Jump to (tới một ngày trong danh sách) | ✅ | Ô "Đi tới ngày" cạnh bộ lọc khi xếp theo ngày; danh sách từ cuối ngày đó trở về trước, giữ trong URL |
| @mention khi soạn | ✅ | Gõ `@tên` trong nội dung: gợi ý danh bạ/người gần đây, chèn `@Tên` (liên kết mailto) và thêm người đó vào Tới |
| Encrypt / không chuyển tiếp | ✅ | Chế độ bảo mật |
| Importance High / Low | ✅ | Nút "Tùy chọn thư" khi soạn: `Importance` + `X-Priority` như Outlook; đọc cả `Priority`; "!" đỏ / mũi tên xuống trong danh sách, ghi chú khi mở |
| Flag for Recipients | ✅ | Tuỳ chọn thư › "Gắn cờ cho người nhận" (Hôm nay … Không đặt hạn): `X-Message-Flag` + `Reply-By`; người nhận thấy thư đã gắn cờ và một việc "Theo dõi" có hạn liên kết với thư. Chỉ nhận cờ từ trong tổ chức hoặc thư qua DMARC, không phải Thư rác |
| Trust Center › Email Security: S/MIME (digital ID, Sign, Encrypt, "Add digital signature / Encrypt contents to outgoing messages") | ✅ | Cài đặt › "Bảo mật thư": nhập chứng thư số `.pfx/.p12` (khoá riêng lưu mã hoá bằng khoá của tổ chức), chọn chứng thư mặc định, gỡ; hai tuỳ chọn "Ký số mọi thư" / "Mã hoá mọi thư". Khi soạn có nút Ký số và Mã hoá (lựa chọn của thư thắng cài đặt); người nhận chưa có chứng thư được cảnh báo ngay và thư bị từ chối khi bấm Gửi. Ký `multipart/signed` SHA-256; mã hoá AES-256-GCM (RFC 5083/5084) khi mọi người nhận đọc được (đồng nghiệp; người ngoài theo SMIMECapabilities trong thư đã ký của họ), còn lại AES-256-CBC; bản Đã gửi cũng mã hoá cho chính người gửi. Đọc: dải báo như Outlook (chữ ký hợp lệ / thư bị sửa / tổ chức cấp không tin cậy / hết hạn / bị thu hồi / sai địa chỉ / chưa kiểm tra được thu hồi), kiểm tra chuỗi chứng thư và thu hồi (OCSP rồi CRL, qua `SafeHttpFetcher`), giải mã bằng mọi chứng thư số của người đọc; chứng thư người gửi được giữ lại để mã hoá thư trả lời. Quản trị: chính sách bật/tắt S/MIME và CA gốc riêng của tổ chức (PEM). Kiểm tra liên thông với OpenSSL cả hai chiều. **Khác Outlook:** không dùng chứng thư trên thẻ USB/thẻ thông minh (PKCS#11, ví dụ token chữ ký số của các CA Việt Nam): khoá riêng của thẻ không rời thẻ nên máy chủ không ký thay được; hướng sau này là ký ở phía người dùng (tiện ích trình duyệt hoặc ứng dụng máy tính gọi PKCS#11/CNG, máy chủ chỉ nhận chữ ký `SignerInfo` để ghép thư) |
| Trust Center: "Read all standard mail in plain text" | ✅ | Cài đặt "Đọc mọi thư ở dạng văn bản thuần": máy chủ không gửi HTML tới trình duyệt (đổi sang chữ); thư có dòng "đã chuyển sang văn bản thuần" và nút "Hiện dạng HTML" cho riêng thư đó |
| Format Text › Plain Text, "Compose messages in this format" | ✅ | Tuỳ chọn thư "Văn bản thuần" (chỉ gửi text/plain; ảnh trong thư thành tệp đính kèm) và Cài đặt "Soạn thư dạng: HTML / Văn bản thuần" cho thư mới |
| Save Sent Item To | ✅ | Tuỳ chọn thư › "Lưu bản đã gửi vào": bản trong Đã gửi được gắn thêm một nhãn (thư mục) của hộp thư |
| Message Options: Sensitivity, Expires after | ✅ | Tuỳ chọn thư khi soạn: Bình thường / Cá nhân / Riêng tư / Mật và "Hết hạn sau…"; người nhận thấy dòng "Vui lòng xử lý thư này như thư Mật" và "Thư này đã hết hạn lúc …" |
| Request a Read Receipt, trả lời yêu cầu | ✅ | `Disposition-Notification-To`; khi nhận: hỏi / luôn gửi / không gửi (cài đặt), MDN RFC 8098, `$MDNSent` dùng chung với IMAP; không gửi cho thư trong Thư rác |
| Meeting invitation card (Yes / Maybe / No) | ✅ | iMIP, tự vào lịch |
| Message details (mailed-by, signed-by, TLS) | ✅ | |
| Search with scope, gợi ý khi gõ | ✅ | |
| Hộp thư dùng chung (mở, gửi với tư cách, gửi thay mặt) | ✅ | Chọn hộp thư ở đầu cột thư mục; From/Sender đúng RFC 5322 |
| Sort by From / Size / Subject | ✅ | Menu "Sắp xếp" trên danh sách; danh sách > 10.000 thư khớp vẫn theo ngày và báo rõ (D30) |
| Quick Steps | ✅ | Tạo/sửa trong "Quản lý Quick Steps…" (tối đa 20 bước, mỗi bước 5 thao tác có thể hoàn tác); chạy từ thanh công cụ thư |
| Clean Up (xoá thư lặp trong hội thoại) | ✅ | Menu "…" của hội thoại → Dọn dẹp hội thoại: thư được thư sau trích nguyên văn vào Thùng rác (hoàn tác được); giữ thư có tệp, nháp, thư rất ngắn |
| Reply with Meeting | ✅ | Menu "…" của hội thoại: mở sự kiện mới với tiêu đề hội thoại và mọi người trong hội thoại làm khách mời · Kiểm: e2e `outlook-audit1.spec.ts` › "Reply with Meeting opens a new event …" (1366×768, 375×812) |
| Menu "…" của thư: Print (một thư), Open in new window, View message source, Save as EML | ✅ | "In thư này" chỉ in thư đó trong hội thoại; mở hội thoại trong cửa sổ riêng; xem nguồn; tải .eml |
| Menu chuột phải trên thư trong danh sách | ✅ | Trả lời / Trả lời tất cả / Chuyển tiếp, Xoá, Lưu trữ, Di chuyển ›, Sao chép tới › (gắn nhãn), Đã đọc/Chưa đọc, Ghim, Phân loại ›, Gắn cờ, Tạm ẩn ›, Đặt thao tác nhanh, Báo cáo, Tìm liên quan › (thư từ người gửi, thư trong hội thoại), Xem › Mở trong cửa sổ mới; tác động lên các thư đã tick nếu thư được bấm nằm trong đó |
| Customize actions (nút khi rê chuột trên danh sách) | ✅ | Cài đặt → Thao tác nhanh: chọn tối đa 4 trong Lưu trữ, Xoá, Ghim, Đã đọc/Chưa đọc, Gắn cờ, Tạm ẩn, Báo cáo thư rác; mục "Tuỳ chỉnh thao tác" trong menu "…" của thư |
| File: Account info, Save as, Print, Open and export, Settings, About, Exit | ✅ | Tab Tệp của ribbon: Tài khoản, Bảo mật, In, Nhập và xuất, Trả lời tự động, Bộ lọc, Chữ ký, Chuyển tiếp, Tuỳ chọn, Giới thiệu, Đăng xuất |
| Chuyển từ Exchange Online / Microsoft 365 (và Google Workspace) sang | ✅ | Quản trị › Chuyển dữ liệu › "Từ Microsoft 365 / Google": kết nối chỉ đọc cấp tổ chức (app Entra hoặc service account), đợt chuyển nhiều người, chạy nền, chạy lại chỉ lấy phần mới. Mang thư (thư mục/nhãn, đã đọc, cờ, ngày, tệp đính kèm, MIME gốc), lịch (lặp lại, ngoại lệ, người dự), danh bạ (và nhóm), quy tắc hộp thư (gì không ánh xạ được thì báo), chữ ký Gmail. **Khác Exchange:** chữ ký Outlook không có API đọc; quy tắc chuyển tiếp không tự bật (người dùng xác nhận địa chỉ); chưa chạy với tenant thật (D45) |
| Search Folders (thư mục tìm kiếm: chưa đọc, gắn cờ, từ người cụ thể, thư lớn, thư cũ, có tệp, có từ…, tuỳ chỉnh) | ✅ | "+" ở mục Thư mục tìm kiếm trong cột thư mục (các mẫu theo nhóm như hộp thoại New Search Folder) hoặc "Lưu tìm kiếm" trên trang kết quả; số thư chưa đọc, ghim vào Yêu thích; lưu trong cài đặt người dùng (tối đa 20), truy vấn hỏng bị từ chối |
| Cửa sổ vừa khít màn hình (cột thư mục, danh sách, ngăn đọc cuộn riêng) | ✅ | Trên máy tính trang không cuộn, như Outlook |
| Recall This Message (thu hồi thư) | ✅ | Menu "…" của thư mình đã gửi: xoá các bản người trong tổ chức chưa mở, báo cáo từng người nhận (Đã thu hồi / Đã mở / Ngoài tổ chức / Không còn bản nào); thư đã ra Internet không thu hồi được (như Outlook); legal hold vẫn giữ bản lưu |
| Format Text khi soạn (kiểu Normal/Heading, phông, cỡ, đậm/nghiêng/gạch, màu chữ, tô sáng, căn trái/giữa/phải/đều, danh sách, thụt lề, liên kết, ảnh, bảng với chèn/xoá hàng cột, emoji, hoàn tác/làm lại) | ✅ | Có cả chỉ số trên/dưới (Ctrl+Shift+= / Ctrl+=, như Outlook); đường kẻ ngang (Insert › Horizontal Line); Format Painter ("Sao chép định dạng": bấm nút ở chỗ có định dạng muốn chép, rồi bôi đen đoạn cần áp bằng chuột; Esc để huỷ; giữ nguyên liên kết) |
| Use Voting Buttons (Approve;Reject, Yes;No, Yes;No;Maybe, tuỳ chỉnh) và Tracking | ✅ | "Tùy chọn thư" → Dùng nút bỏ phiếu; header `X-BlueMail-Voting` (Outlook dùng TNEF nên hai bên không đọc nút của nhau; phiếu là thư trả lời "Lựa chọn: tiêu đề" như Outlook nên vẫn đếm được); người gửi thấy bảng kết quả trên đầu hội thoại |
| Direct Replies To (Reply-To) | ✅ | "Tùy chọn thư" → Gửi trả lời tới…: trường Reply-To như To/Cc (gợi ý, kéo chip), kiểm tra địa chỉ khi gửi; Trả lời / Trả lời tất cả đi theo Reply-To |
| Request a Delivery Receipt | ✅ | "Tùy chọn thư" → Yêu cầu xác nhận đã chuyển: người nhận trong BlueMail được báo ngay (DSN thành công RFC 3464); máy chủ Internet hỗ trợ DSN được hỏi NOTIFY=SUCCESS (RFC 3461) và báo cáo của họ về Hộp thư đến |
| Insert > Signature (chọn chữ ký khi soạn) | ✅ | Nút Chữ ký ở chân khung soạn: chèn bất kỳ chữ ký nào tại con trỏ, "Quản lý chữ ký…"; chữ ký mặc định vẫn tự thêm cho thư mới / trả lời |
| Resend This Message | ✅ | Menu "…" của thư mình đã gửi → Gửi lại thư này: bản nháp mới cùng Tới/Cc/Bcc/Trả lời tới, tiêu đề, nội dung và tệp đính kèm (ảnh nhúng trong nội dung không mang theo) |
| Save as MSG | — | Định dạng riêng của Microsoft (CFB); BlueMail lưu .eml chuẩn RFC 5322 |
| Translate | — | Cần gửi nội dung thư tới dịch vụ dịch bên ngoài; không làm để thư không rời máy chủ |
| Read Aloud, Zoom | — | Dùng tính năng của trình duyệt |
| Send to OneNote | — | |
| My Templates (mẫu thư) | ✅ | Lưu/chèn mẫu khi soạn thư (tên, tiêu đề, nội dung) · Kiểm: e2e `outlook-audit1.spec.ts` › "My Templates: save a message as a template and insert it into a new one" (1366×768, 375×812) |
| Automatic Replies: thư riêng cho người ngoài tổ chức, Block my calendar | ✅ | Trả lời tự động có thể dùng một thư khác cho người gửi ngoài tổ chức; "Chặn lịch của tôi trong thời gian này" tạo một mục Vắng mặt (Show As: Out of Office) trên lịch theo đúng khoảng ngày, tắt trả lời tự động thì gỡ. "Từ chối lời mời họp mới trong thời gian này": lời mời mới (chưa trả lời) bắt đầu trong khoảng vắng mặt được trả lời Từ chối ngay, cả lời mời từ ngoài (qua MX) lẫn trong tổ chức |
| AutoArchive | ✅ | Cài đặt › "Tự lưu trữ thư đã đọc trong Hộp thư đến" sau 7/30/90/180/365 ngày: thư đã đọc, không gắn sao, không ghim, cũ hơn mốc đó rời Hộp thư đến (vẫn trong Tất cả thư); job chạy mỗi giờ qua đường thay đổi bình thường (IMAP thấy ngay) |
| Message arrival: Play a sound | ✅ | Cài đặt "Phát âm báo khi có thư mới" (tiếng chuông ngắn bằng Web Audio, khi web đang mở) |
| Work Offline / Outlook trên web "Offline settings" (lưu thư để dùng khi mất mạng) | ✅ | Cài đặt › Chung › Ngoại tuyến, bật riêng từng thiết bị, giữ thư 7/30/90 ngày gần nhất (D32). Bản lưu trong IndexedDB mã hoá AES-GCM bằng khoá máy chủ cấp cho đúng phiên, xoá khi đăng xuất / phiên bị thu hồi / tổ chức tắt (chính sách `offline_mail`). Khi mất mạng: đọc, tìm, soạn, xoá, gắn nhãn, ghim, đánh dấu; thay đổi chờ trong hàng đợi và gửi khi có mạng lại (máy chủ thắng khi xung đột, người dùng được báo). Chỉ giữ tệp đính kèm đã mở; tối đa 500 MB (hoặc nửa hạn mức trình duyệt) |
| Settings › Storage (dung lượng theo thư mục, thư lớn nhất) | ✅ | Cài đặt › Dung lượng: % đã dùng, dung lượng và số thư của từng thư mục, 20 thư lớn nhất (bấm để mở), nút tìm thư lớn hơn 5 MB; "Xoá thư cũ…" từng thư mục (cũ hơn 3 tháng … 2 năm, chuyển vào Thùng rác bằng job nền) |

## Lịch

| Outlook | BlueMail | Ghi chú |
|---|---|---|
| Ngày / Tuần làm việc / Tuần / Tháng | ✅ | Điện thoại mặc định Ngày |
| Today, Back/Forward, Go to Date | ✅ | |
| New Appointment / New Meeting (mời khách) | ✅ | Thư mời iMIP REQUEST; khách trả lời cập nhật trạng thái |
| Lặp lại (hằng ngày, ngày làm việc, tuần, tháng, năm), hộp thoại Recurrence | ✅ | RRULE, EXDATE; xoá hoặc sửa riêng một lần ("Chỉ lần này": lần đó rời chuỗi và thành sự kiện riêng, khách nhận cập nhật chuỗi và lời mời mới) hoặc cả chuỗi; "Tùy chỉnh…" dùng chung hộp thoại với Việc: mỗi N ngày/tuần/tháng/năm, các thứ trong tuần, "thứ Hai thứ hai của tháng", kết thúc vào ngày / sau N lần. Quy tắc từ lời mời mà hộp thoại không hiển thị được (BYMONTHDAY…) được giữ nguyên |
| Nhắc (reminder) | ✅ | Trong trang và thông báo máy tính khi BlueMail đang mở |
| "Send updates only to added or deleted attendees" | ✅ | Khi chỉ danh sách khách thay đổi, hộp thoại hỏi gửi cập nhật cho người được thêm/bị xoá hay cho tất cả |
| Print calendar | ✅ | Nút "In lịch" trên thanh lịch: in khung ngày/tuần/tháng đang xem với tiêu đề, giữ màu sự kiện, bỏ thanh công cụ · Kiểm: e2e `outlook-audit1.spec.ts` › "Print calendar prints the shown view (BUG-121)" (1366×768, 375×812) |
| Duplicate event | ✅ | Nút "Nhân bản" trong chi tiết sự kiện: mở sự kiện mới với cùng tiêu đề, giờ, địa điểm, khách, lặp lại, nhắc, màu |
| Huỷ cuộc họp (thông báo khách) | ✅ | iMIP CANCEL |
| Next 7 Days, Schedule view | ✅ | Chế độ "Lịch biểu": 7 ngày tới dạng danh sách theo ngày |
| Scheduling Assistant (rảnh/bận khi mời họp) | ✅ | Người trong tổ chức: rảnh / bận giờ này; ngoài tổ chức: không xem được lịch; chỉ thời gian, không lộ tiêu đề |
| Share Calendar, Open Calendar, Permissions | ✅ | Chia sẻ cho đồng nghiệp với quyền Được xem / Được sửa; hiện lịch của người khác chồng lên lịch mình; cuộc họp có khách chỉ người tổ chức sửa |
| Publish Online | ✅ | Đường dẫn ICS bí mật (chỉ giờ bận, hoặc đầy đủ trừ khách mời), tạo lại để thu hồi; iPhone/Google/Outlook đăng ký được |
| Calendar Groups | ✅ | Lưu các lịch được chia sẻ đang hiện thành nhóm có tên (cài đặt người dùng, tối đa 20 nhóm × 30 lịch), mở lại một lần |
| E-mail Calendar | ✅ | Chọn khoảng ngày (tối đa 30 ngày) và mức chi tiết: thư mới có bảng lịch và tệp calendar.ics |
| Show As (Free / Working Elsewhere / Tentative / Busy / Out of Office), Private | ✅ | Trong hộp thoại sự kiện; Rảnh và Làm việc nơi khác không tính bận (Scheduling Assistant, ICS công khai); Riêng tư: người xem lịch chia sẻ / ICS đầy đủ chỉ thấy giờ ("Cuộc hẹn riêng tư"); iCalendar TRANSP, CLASS:PRIVATE và X-MICROSOFT-CDO-BUSYSTATUS (đọc cả lời mời từ Outlook); trả lời "Có thể" hiện là Tạm thời |
| Forward (chuyển tiếp cuộc họp), Meeting Forward Notification | ✅ | Nút "Chuyển tiếp" trong chi tiết sự kiện: người tổ chức thêm khách; khách chuyển tiếp thì người nhận được lời mời (người tổ chức giữ nguyên), người tổ chức nhận "Thông báo chuyển tiếp cuộc họp" và (cùng tổ chức) có thêm người đó trong danh sách để nhận câu trả lời |
| Trả lời lời mời: Send the response now / Edit the response before sending / Don't send a response | ✅ | Mũi tên cạnh Có / Có thể / Không: gửi ngay, thêm lời nhắn (vào thư trả lời và `COMMENT` của iTIP REPLY), hoặc chỉ lưu không gửi |
| Propose New Time, Accept Proposal | ✅ | Thẻ lời mời → Đề xuất giờ mới (Có thể / Từ chối kèm giờ mới, iTIP COUNTER RFC 5546 3.2.7); người tổ chức thấy đề xuất và bấm Chấp nhận đề xuất → cuộc họp chuyển giờ, khách nhận bản cập nhật. Với chuỗi họp, như Outlook, đề xuất cho một buổi: chọn "Buổi họp ngày", COUNTER mang RECURRENCE-ID; chấp nhận thì buổi đó rời chuỗi (EXDATE) thành cuộc họp riêng ở giờ mới, khách nhận chuỗi đã cập nhật và lời mời buổi mới; câu trả lời cho cả chuỗi giữ nguyên |
| Calendar options: Work time (giờ, ngày làm việc), Time zones (múi giờ thứ hai) | ✅ | Cài đặt → Chung → Lịch: mặc định 08:00–17:00, Thứ 2–6 như Outlook; ngoài giờ tô nền, cuộn tới giờ bắt đầu, "Tuần làm việc" theo ngày đã chọn; múi giờ thứ hai là một cột giờ nữa (lệch nửa giờ hiện phút) |
| Calendar options: Show week numbers, Default reminders | ✅ | Cài đặt › Lịch: "Hiện số tuần" (ISO 8601, cạnh tiêu đề lịch: "Tuần 49", tháng: "Tuần 44–49") và "Nhắc mặc định cho sự kiện mới" (không nhắc, 0 phút … 1 ngày) |
| Teams / Skype meeting | — | Không có dịch vụ họp trực tuyến |
| Phòng họp (Room Finder, phòng tự nhận/từ chối lời mời) | ✅ | Quản trị › Nhóm › Phòng họp (địa chỉ trên tên miền của tổ chức, số chỗ, vị trí, bật/tắt); "Thêm phòng" khi tạo cuộc họp; phòng trống trả lời Chấp nhận ngay, phòng đã có người đặt trả lời Từ chối; chuỗi lặp lại đặt các lần trong 1 năm tới; huỷ một lần hoặc cả cuộc họp trả lại phòng; rảnh/bận của phòng trong Scheduling Assistant. Không bao giờ đặt trùng: ràng buộc loại trừ của PostgreSQL |
| Add Holidays (ngày lễ trên lịch) | ✅ | Cài đặt › Lịch › "Ngày lễ trên lịch": Việt Nam (Tết Dương lịch, Giao thừa và mùng 1–3 Tết, Giỗ Tổ Hùng Vương theo âm lịch tính cho múi giờ UTC+7, 30/4, 1/5, 2/9) hoặc Hoa Kỳ; mục chỉ đọc, chỉ trên lịch của chính mình |
| Global calendar (lịch thứ hai: âm lịch dưới ngày dương) | ✅ | Cài đặt › Lịch › "Hiện ngày âm lịch": ngày âm Việt Nam (UTC+7, thuật toán Hồ Ngọc Đức, cùng mã với ngày lễ) ở góc ô Tháng, cạnh tiêu đề ngày ở Ngày/Tuần và Lịch biểu; mùng 1 ghi kèm tháng ("1/1", "1/6 nhuận"). Outlook cho chọn nhiều loại lịch (Trung Quốc, Hijri…); BlueMail chỉ có âm lịch Việt Nam |
| Conditional formatting (lịch) | ✅ | Cài đặt › Lịch › "Định dạng có điều kiện": tối đa 20 quy tắc theo thứ tự, mỗi quy tắc bật/tắt, xét Tiêu đề / Người tổ chức (tên hoặc địa chỉ) / Địa điểm có chứa một chuỗi (không phân biệt hoa thường, cả chữ Việt dạng tổ hợp), tô bằng một trong 7 màu sự kiện; quy tắc khớp đầu tiên thắng, chỉ đổi màu hiển thị (màu riêng của sự kiện giữ nguyên); áp dụng cả lịch người khác chia sẻ. Outlook còn xét người dự, nội dung, kiểu hiển thị |
| Events from email (đặt chỗ trong thư vào lịch) | ✅ | Cài đặt › Lịch (mặc định tắt): thư có dữ liệu đặt chỗ schema.org JSON-LD (chuyến bay, tàu, xe khách, khách sạn, nhà hàng, sự kiện, thuê xe) thành sự kiện riêng tư trên lịch người nhận, tiêu đề theo ngôn ngữ người dùng ("Chuyến bay VN213 HAN → SGN"), kèm mã đặt chỗ. Chỉ thư DMARC pass, không phải thư rác/bị chặn; chỉ đọc dữ liệu (không chạy script), giới hạn kích thước/số lượng; xác nhận gửi lại không tạo trùng; đặt chỗ đã huỷ bị bỏ qua. Outlook còn nhận dạng đặt chỗ không có JSON-LD (bằng dịch vụ của Microsoft) |
| Delete invitations and responses that have been updated | ✅ | Cài đặt › Lịch (mặc định tắt): khi có lời mời/huỷ mới hơn của cùng cuộc họp (UID, SEQUENCE), các lời mời cũ vào Thùng rác; khi một khách trả lời lại, các thư trả lời cũ của chính khách đó vào Thùng rác. Bảng `mail.invite_messages` ghi thư nào mang cuộc họp nào lúc giao thư (cả thư ngoài qua MX lẫn trong tổ chức); thư về một buổi của chuỗi (RECURRENCE-ID) không thay thư của cả chuỗi |
| Show declined events | ✅ | Cài đặt › Lịch › "Hiện cuộc họp đã từ chối (gạch ngang)" (mặc định tắt): cuộc họp mình đã từ chối vẫn nằm trên lịch của mình, mờ và gạch ngang, không nhắc; người khác (rảnh/bận, lịch chia sẻ) không thấy |
| Time scale (độ chia lưới Ngày/Tuần) | ✅ | Cài đặt › Lịch › "Độ chia thời gian": 5, 6, 10, 15, 30 (mặc định) hoặc 60 phút như Outlook; mỗi dòng cao như nhau nên giờ cao/thấp theo độ chia, có vạch mờ cho từng dòng; bấm vào lưới tạo sự kiện làm tròn theo độ chia |

## Danh bạ

| Outlook | BlueMail | Ghi chú |
|---|---|---|
| New Contact, Contact Group, Delete | ✅ | Kiểm: e2e `contact-details.spec.ts`, `outlook-extras.spec.ts` › "a contact can be shared…" (liên hệ mới, xoá); nhóm: integration `OrganizeTests.Contact_groups_are_created_renamed_filled_listed_and_deleted_only_by_their_owner` (giao diện nhóm chưa có e2e: đợt sau) |
| Address Book (danh bạ tổ chức) | ✅ | |
| Forward Contact (vCard), nhập/xuất | ✅ | vCard 2.1–4.0, CSV Google/Outlook |
| People Favorites (liên hệ yêu thích) | ✅ | Nút sao trên từng liên hệ, tab "Yêu thích" trong Danh bạ |
| Add to Outlook contacts (từ thư) | ✅ | Menu "…" của thư: "Thêm … vào danh bạ" (báo nếu đã có) · Kiểm: e2e `outlook-audit1.spec.ts` › "Add the sender to contacts from the message, and the contact's Emails search" (1366×768, 375×812) |
| Gộp liên hệ trùng | ✅ | |
| Share Contacts, Open Shared Contacts | ✅ | Chia sẻ chỉ xem cho đồng nghiệp cùng tổ chức; ô "Danh bạ của" để mở danh bạ được chia sẻ |
| Mail Merge | ✅ | Từ một nhóm danh bạ: mỗi người một thư riêng ({{name}}, {{fullName}}, {{email}}), gửi qua đường gửi thường, tối đa 100 |
| Chi tiết liên hệ: Department, Web page, Birthday, Addresses | ✅ | Phòng ban, Trang web (chỉ http/https), Ngày sinh (có hoặc không rõ năm), tối đa 10 địa chỉ; vCard ORG;unit, URL, BDAY, ADR và cột CSV kiểu Outlook/Google |
| Chi tiết liên hệ: Nickname, Manager's name, Anniversary | ✅ | Biệt danh, Tên người quản lý, Ngày kỷ niệm; vCard NICKNAME, X-MS-MANAGER (thuộc tính của Outlook), ANNIVERSARY (đọc cả X-ANNIVERSARY); cột CSV "Nickname", "Manager's Name", "Anniversary" như Outlook; gộp liên hệ giữ lại |
| Lịch sinh nhật và ngày kỷ niệm | ✅ | Sinh nhật của liên hệ hiện cả ngày trên lịch của mình mỗi năm (29/2 sang 28/2 năm thường), chỉ xem, "Mở liên hệ"; người xem lịch chia sẻ không thấy Ngày kỷ niệm của liên hệ cũng hiện hằng năm (mục chỉ đọc, "Mở liên hệ"). |
| Contact card › Emails (thư qua lại với liên hệ) | ✅ | Nút tìm trên từng liên hệ: mọi thư từ hoặc tới bất kỳ địa chỉ nào của người đó · Kiểm: e2e `outlook-audit1.spec.ts` › "Add the sender to contacts from the message, and the contact's Emails search" (1366×768, 375×812) |
| Meeting / Follow Up từ liên hệ | ✅ | Nút Họp (sự kiện mới mời liên hệ) và Theo dõi (việc cần làm hạn ngày mai) |

## Việc cần làm

| Outlook | BlueMail | Ghi chú |
|---|---|---|
| New Task, Delete, Mark Complete, Remove from List | ✅ | |
| To-Do List gồm thư gắn cờ | ✅ | Danh sách "Thư gắn cờ"; xong = bỏ sao; việc "Theo dõi" tạo từ thư khi xong cũng bỏ sao thư, mở lại thì gắn sao lại |
| Hạn, Quan trọng, ghi chú | ✅ | Danh sách Quan trọng / Có hạn / Đã xong |
| Việc tạo từ thư, mở lại thư | ✅ | |
| Categorize task | ✅ | Nhóm màu (cùng bảng màu với Lịch) |
| Giao việc (Assign task) | ✅ | Trong cùng tổ chức: người nhận có bản riêng trong Việc cần làm; việc của người giao tự xong khi người nhận làm xong (không gửi VTODO ra ngoài) |
| Lặp lại (Recurrence) | ✅ | Như Outlook mới / To Do: Hằng ngày, Ngày làm việc, Hằng tuần, Hằng tháng, Hằng năm theo ngày hạn; "Tùy chỉnh…" như hộp thoại Task Recurrence: mỗi N (1–99) ngày/tuần/tháng/năm, chọn các thứ trong tuần, phạm vi "Không có ngày kết thúc" / "Kết thúc vào" / "Kết thúc sau N lần" (lưu dạng tập con RRULE, ví dụ `WEEKLY;INTERVAL=2;BYDAY=MO,FR;UNTIL=2026-12-18`, `DAILY;COUNT=5`; mỗi việc kế tiếp mang số lần còn lại); "Tính từ ngày hoàn thành" như "Regenerate new task N … after each task is completed" (`FROM=COMPLETION`, theo múi giờ người dùng). Xong việc thì việc kế tiếp hiện ra (giữ quan trọng, nhóm màu, ghi chú, bước, giờ nhắc dời theo); không tạo sau ngày kết thúc. Hằng tháng "theo thứ trong tháng" như "The second Monday of every N months" (`MONTHLY;BYDAY=2MO`, `-1FR` = thứ Sáu cuối tháng) |
| Các bước (To Do "Add step") | ✅ | Danh sách bước trong việc: thêm, đánh dấu xong, đổi tên, xoá (tối đa 50), lưu ngay; danh sách việc hiện "1/2"; việc lặp lại mang các bước sang lần sau và bỏ dấu xong |
| Start date, Status, % Complete (Task của Outlook cổ điển) | ✅ | Ngày bắt đầu (không sau hạn, dời theo khi lặp), Trạng thái: Chưa bắt đầu / Đang làm / Đang chờ người khác / Hoãn lại / Đã xong, % hoàn thành (100% là xong; mở lại thì về 0%) |
| Nhắc cho việc | ✅ | "Nhắc tôi lúc": thông báo trong trang và trên desktop (nếu cho phép) khi web đang mở |

## Việc nên làm tiếp (theo mức dùng thường gặp)

