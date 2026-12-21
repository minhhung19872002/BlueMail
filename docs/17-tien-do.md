# Tiến độ

## 2026-12-16

**Tạm dừng (anh yêu cầu, 2026-12-16 ~10:45 UTC):** BUG-239..243 đã commit, đã lên VM (bản `43d2c89`, health 200); cây làm việc sạch. Việc tiếp theo: (1) sao lưu hằng đêm — chờ anh cho sửa crontab của `hung` (dòng cron trong docs/14 mục 7); (2) P10-18 — chờ "thử lại phạm vi" (chạy `D:\Source\_dev\tmp-bluemail\run-scope2.ps1` trong cửa sổ hiện); (3) TXT `blueid-verify` cho `mail.bluestar.com.vn` ở PA Vietnam, rồi nhắn phiên BlueID xác minh; (4) VNPT: PTR + mở 25/465/587/993; (5) on-demand TLS trên Caddy dùng chung khi khách đầu tiên chuyển MX (docs/14); (6) rà gói phụ thuộc: .NET 22/22 project không có gói có lỗ hổng; web `react-router-dom` 6.30.6 dính GHSA-wrjc-x8rr-h8h6 (chuyển hướng mở qua `<Link>`/`useNavigate` với `\`), GHSA-x8j4-g9rr-8j87 (ReDoS `matchPath`) và hai lỗi chỉ ở SSR (không dùng) — sửa = nâng lên v7 (thay đổi lớn): kiểm chỗ nào điều hướng tới đường dẫn do người ngoài đưa (returnTo, liên kết trong thư), nâng cấp, chạy lại e2e 1366/375. Đã rà (chỉ đọc): mọi `navigate`/`<Link>` dùng đường dẫn do app dựng (khoá menu nội bộ, `createRulePath` mã hoá tiêu chí, `searchFolderPath`), không có returnTo/redirect từ URL hay thư — mức phơi nhiễm thấp; đã nâng lên 7.18.7 (2026-12-19; bỏ prop `future`, `npm audit` 0 lỗ hổng, tsc + 156 test web + build qua).

**Đã xong (trên `main`):**
- `cd85bab` BUG-219..224, `3e65542` BUG-225.
- BUG-226 (thư đã expunge không còn nội dung trong PostgreSQL; migration `20261215120000_ScrubExpungedMessages`), BUG-227 (đặt phòng
  của người bị xoá hẳn), BUG-228 (giới hạn và thời hạn giữ báo cáo DMARC/TLS-RPT nhận về), BUG-229 (mô hình Bayes của người/tổ chức
  bị xoá hẳn). Mỗi lỗi kiểm đỏ (bỏ phần sửa → test đỏ đúng chỗ). Test tích hợp: nhóm 1 (53), 2 (40), 4 (47), 5 (48), 6 (50, cả S/MIME)
  xanh; nhóm 3: 45/47, hai test nhập IMAP/M365 lỗi do môi trường (xem dưới).

- BUG-230: nhãn đã xoá không còn tên/màu (migration `20261216090000_ScrubDeletedLabels`), xoá hẳn người xoá mọi nhãn của họ;
  kiểm đỏ, nhóm 2/4/5 và 1354 unit test xanh.
- BUG-231: thư bảo mật và tệp lớn hết hạn quá 30 ngày bị xoá dòng; nhóm 1 xanh.
- BUG-232: chi tiết lỗi nhập từ nguồn được cắt cho vừa cột; nhóm 3 xanh trừ hai test vướng cổng.
- BUG-233: `disposition` của báo cáo DMARC nhận về được cắt cho vừa cột; 1355 unit test xanh.
- BUG-234: quyền chỉ gửi trên hộp thư dùng chung không còn thấy người gửi gần đây và danh sách tạm ẩn; rà 137 endpoint `[SelfGuarded]` không thấy lỗi nặng hơn. Nhóm 5, 6 xanh.
- Sau BUG-250..258: fuzz `smtp` 60 giây (seed 20261221), `imap` và `dkim` 90 giây (seed 20261222) sạch; interop DKIM với dkimpy 10/10.
- Fuzz 17 đích × 240 giây với seed 20261221 sạch (2026-12-21, sau BUG-360..366, gồm MX đổi thứ tự feedback).
- Fuzz 17 đích × 30 giây với seed 20261220 sạch (2026-12-20); e2e đủ bộ (trừ org-apps, migration-real) xanh ở 1366/375 px sau react-router 7.
- BUG-412: Thư chờ gửi của thành viên bị hạ quyền thất bại hẳn thay vì thử lại mãi. Còn mở (cần quyết): kiểm toán thao tác thư theo người làm trên hộp thư chung; bộ lọc mồ côi sau khi chuyển người thành hộp thư chung; hộp thư chung bị khóa vẫn đọc được.
- BUG-411: Upload quá hạn mà bản nháp giữ vẫn tính vào giới hạn.
- BUG-410: PATCH tus thua cuộc đua không còn ghi đè phần đã quét. Còn: upload quá hạn bản nháp giữ lại không bị giới hạn.
- BUG-409: Ngân sách đọc theo giờ cho mỗi link thư mật.
- BUG-408: Link ký và token WOPI không còn mang security stamp thô.
- BUG-407: Chủ đề thư mật chỉ hiện sau khi nhập mã. Ghi lại: payload signed URL đọc được (chứa security stamp), mở lại link thư mật không có ngân sách theo token.
- BUG-406: Dọn tệp tạm dạng rõ còn lại sau crash lúc khởi động. Ghi lại để quyết (thiết kế): khóa bản ngoại tuyến nằm cạnh dữ liệu trong IndexedDB và không đổi khi phiên bị thu hồi (D32); tên object S3 lộ SHA-256 của thư (xác nhận được tenant giữ một thư đã biết); siêu dữ liệu thư (chủ đề, người nhận, đoạn trích, chỉ mục tìm kiếm) ở dạng rõ trong DB nên bản pg_dump không có master key vẫn lộ nhiều; chưa có phiên bản khóa/xoay khóa.
- BUG-405: Nhật ký kiểm toán cho vé Hangfire, miền bị BlueID lấy lại, xuất bản lịch. Còn mở: ghi kiểm toán sau commit ở nhiều handler; không ghi lần bị từ chối; chuỗi băm không khóa (người ghi được DB viết lại được).
- BUG-404: Thao tác trên bảng Hangfire chỉ nhận từ chính trang của nó. Ghi lại: GET records?check=true có ghi (chỉ chạy lại kiểm DNS, vô hại); giá trị CSRF cố định "1" an toàn chừng nào chưa có CORS kèm credentials.
- BUG-403: Chỉ ký DKIM cho miền đã xác minh. Còn ghi lại (chỉ ảnh hưởng tenant tự nhận miền): quyết định "bên trong" theo miền chưa xác minh ở GroupPosting, trả lời vắng mặt, danh sách miền của web; báo cáo DMARC về miền chưa xác minh.
- BUG-402: Miền BlueID xác minh lấy lại lời nhận chưa chứng minh của tenant khác; đồng bộ không còn hỏng vì miền bị chiếm.
- BUG-401: Chuyển tiếp bị chính sách chặn không còn để thư trong Thùng rác; miền chưa xác minh không tính là nội bộ.
- BUG-400: Tệp tải lên chỉ được giữ bởi bản nháp của chính chủ; ước lượng cỡ khi gửi chỉ xem tệp của mình. Fuzz icalendar, contacts 150 s (seed 20261223) sạch sau BUG-398.
- BUG-399: Kết nối hub đang mở được kiểm lại khi mất quyền/thu hồi phiên (như IMAP); thành viên chỉ quyền gửi không theo dõi được.
- BUG-398: Tham số PARTSTAT/ROLE, RECURRENCE-ID và địa chỉ trong lời mời của người lạ không chèn được vào iCalendar mình gửi.
- BUG-397: Gộp danh bạ trùng chỉ nạp các tập trùng, theo lô 1000.
- BUG-396: Tổng hợp TLS-RPT cộng trong SQL thay vì đọc mọi dòng.
- BUG-395: Xuất danh bạ CSV ghi từng thẻ ra tệp tạm, đọc dòng dạng luồng.
- Còn mở (cần quyết, gắn với quyết định storage_quota): hạn dung lượng hộp thư chỉ kiểm lúc RCPT/APPEND rồi mới ghi; nhiều kết nối MX cùng lúc tới một hộp thư vượt được khoảng (số kết nối × 50 MB) một lần (20/IP, 2000 tổng). Sửa đúng cần kiểm nguyên tử trong transaction giao thư và chọn cách xử lý thư đã nhận ở RCPT (trả 452/552 cuối DATA hay thư báo lỗi).
- Giới hạn chấp nhận (rà kiểm-rồi-ghi 2026-12-22): vượt bằng số yêu cầu song song rồi dừng: thư trả lời vắng mặt 500/ngày, người gửi tin ảnh 2000 (lần sau tự cắt), trần 50 000 sự kiện; giới hạn người dùng tenant chỉ ở seeder (tài khoản do BlueID).
- BUG-394: Trần sự kiện từ thư đặt chỗ giữ đúng khi nhiều thư đến cùng lúc.
- BUG-393: Trần từ chối lời mời tự động giữ đúng khi nhiều lời mời đến cùng lúc.
- BUG-392: Trần báo cáo tổng hợp mỗi ngày giữ đúng khi nhiều báo cáo đến cùng lúc.
- BUG-391: Trả lời lời mời của người lạ trùng UID không chiếm được cuộc họp đã có trong lịch.
- Fuzz 2026-12-22 seed 20261222: smtp, dns 180 s mỗi đích, sạch (sau BUG-388/390/380).
- Giới hạn chấp nhận (không phải lỗi): quy tắc đăng bài nhóm cho thành viên bên ngoài tin địa chỉ người gửi khi SPF/DMARC đạt, mà SPF/DKIM/DMARC chỉ chứng minh tên miền: bob@partner.com gửi qua máy chủ của partner.com có thể đăng như alice@partner.com. Mọi hệ thư đều vậy; nhóm cần chặt hơn thì để "chỉ thành viên nội bộ" hoặc kiểm duyệt.
- BUG-390: MX giới hạn số người nhận bị từ chối theo mạng mỗi giờ, qua mọi kết nối.
- Rà 2026-12-22 không thấy lỗi: web client (không có HTML thô ngoài DOMPurify, link chỉ https/mailto, postMessage kiểm origin; thêm `ViewableTypesTests` giữ danh sách kiểu tệp được hiển thị, vì bản ngoại tuyến mở tệp từ blob: cùng origin), cách ly tenant/người dùng (521 chỗ IgnoreQueryFilters, đường từ yêu cầu), bí mật và dữ liệu cá nhân trong log/lỗi trả về/audit (prod: URI của HttpClient đã che query `?*`).
- BUG-389: Câu trả lời lời mời họp được dọn 30 ngày sau khi lời mời rời hộp thư.
- BUG-388: SMTP đóng kết nối sau 100 từ chối tạm.
- BUG-387: Bộ ba greylisting đã qua bị xóa sau 35 ngày không thấy lại.
- BUG-386: Báo lại chỉ nhận chuỗi thư của hộp thư, mỗi chuỗi một dòng.
- BUG-385: Hộp thư chung bị khóa không còn dùng làm From.
- BUG-384: Link tải bản xuất chỉ sống 5 phút.
- BUG-383: Phiên IMAP kiểm lại quyền 5 phút một lần, không chỉ khi có tin Valkey.
- BUG-382: Tắt IMAP/SMTP trên thẻ BlueAdmin đóng phiên đang mở, báo sau khi commit.
- BUG-381: Thư hẹn giờ được kiểm lại loại tệp bị chặn lúc gửi.
- BUG-380: Thư viện DNS hỏi tên Unicode bằng dạng xn-- thay vì thay chữ bằng `?`.
- BUG-379: Tên miền IDN dạng Unicode không còn lách DMARC, kiểm tên miền của mình và danh sách chặn/an toàn.
- BUG-378: Tổng HTML chữ ký của một người tối đa 2 triệu ký tự.
- BUG-377: Xem thư liệt kê tối đa 500 tệp đính kèm mỗi thư.
- BUG-376: Một lần liệt kê việc trả tối đa 4 triệu ký tự.
- BUG-375: Tổng HTML mẫu thư của một người tối đa 10 triệu ký tự.
- BUG-374: Một lần xem lịch trả tối đa 5000 lần lặp và 4 triệu ký tự.
- BUG-373: Xuất lịch thành tệp dùng chung trần và cổng với lịch công khai.
- BUG-372: Lịch công khai có trần 2 triệu ký tự và tối đa 2 lượt dựng cùng lúc mỗi tiến trình.
- BUG-371: Bắt tay TLS (SMTP ra ngoài, IMAP nhập), ghi SMTP và lời chào IMAP có hạn; việc nhập quá hạn thành FAILED.
- BUG-370: Một hộp thư tin tối đa 2000 người gửi ảnh, quên người cũ nhất.
- BUG-369: Bản sao của một thư khi nhập ghi tối đa 50 khóa nguồn.
- BUG-368: Một việc nhập lưu tối đa 1000 dòng lỗi, vẫn đếm đủ số thư hỏng.
- BUG-367: Nhập thư từ tệp lấy lượt nhập theo giờ như nhập từ IMAP.
- BUG-366: Thu hồi thư của hộp thư dùng chung cần quyền gửi từ hộp thư đó.
- BUG-365: Một người giao cho một đồng nghiệp tối đa 100 việc đang mở.
- BUG-364: Bounce gửi về qua địa chỉ SRS: tối đa 10 mỗi ngày cho một người gửi gốc.
- BUG-363: Mỗi người giữ tối đa 20 chứng thư số S/MIME.
- BUG-362: Bounce và biên nhận từ ngoài vào Inbox người gửi được kiểm, quét virus và gắn nhãn như thư bên ngoài; biên nhận một lần cho mỗi người nhận.
- BUG-361: Valkey ngừng không còn làm API trả 500 (lỗi của bản sửa BUG-357): thu hồi giữ cả trong bộ nhớ tiến trình.
- BUG-360: Lời mời họp và thư chuyển tiếp tới đồng nghiệp được tính vào hạn mức gửi hằng ngày như thư soạn trên web.
- BUG-359: Báo lừa đảo chuyển mỗi thư một lần và tối đa 50 bản/giờ mỗi người vào hộp thư bảo mật.
- BUG-358: Phiên hỗ trợ của BlueID chỉ đọc ở mọi API, không đăng nhập IMAP/SMTP (trước đó gửi thư, đặt chuyển tiếp, xuất dữ liệu thay người dùng được).
- BUG-357: Thu hồi của BlueID (đổi mật khẩu, đăng xuất mọi nơi) dùng chung qua Valkey: IMAP/SMTP từ chối token cũ, API không quên khi khởi động lại.
- BUG-356: Service worker không còn lưu trang của máy chủ (bảng điều khiển job, đăng nhập) làm vỏ ứng dụng; cache cũ được xoá.
- BUG-355: Trang của site khác không còn đăng xuất được người dùng qua `/signout` (kiểm `Sec-Fetch-Site`).
- BUG-354: Huỷ đăng ký một chạm gửi tối đa 60 POST mỗi giờ mỗi người.
- BUG-353: "Download my data" giữ tối đa 3 bản còn hạn mỗi người (không còn chất bản sao hộp thư lên kho lưu trữ).
- BUG-352: Nhập bộ lọc Gmail nhiều lần cùng lúc vẫn giữ giới hạn 1000 bộ lọc mỗi hộp thư (khoá hộp thư như khi lưu từng bộ lọc).
- BUG-351: Xoay khoá DKIM mỗi lúc chỉ một lần cho mỗi tên miền (ràng buộc DB); bấm hai lần cùng lúc nhận 409 thay vì lỗi 500.
- BUG-350: Mỗi lúc chỉ một lần xuất dữ liệu cho mỗi người, kể cả khi yêu cầu gửi song song (ràng buộc trong DB).
- BUG-349: Proxy ảnh ngoài tải tối đa 2000 ảnh mỗi giờ mỗi người (một link ảnh gọi lặp lại không còn thành luồng yêu cầu tới trang khác).
- BUG-348: Xem trước đường link bị giới hạn 60 lần mỗi giờ mỗi người (BlueMail không còn bị dùng để dồn yêu cầu vào trang của người khác).
- BUG-347: Thử đăng nhập máy chủ IMAP để nhập thư bị giới hạn 20 lần mỗi giờ mỗi người (BlueMail không còn bị dùng để dò mật khẩu máy chủ khác).
- BUG-346: Khoá làm mới token theo phiên BlueID được gỡ khi không còn ai dùng (bộ nhớ API không tăng mãi theo số lần đăng nhập).
- BUG-345: Quản trị viên quyết định việc công khai lịch (chính sách `calendar_publishing`, `calendar_publishing_details`; mặc định chỉ giờ bận), áp cả cho liên kết đã tạo.
- BUG-344: Danh bạ chỉ đưa thư vào tab Chính và đánh dấu quan trọng khi From được xác nhận (DMARC, hoặc DKIM/SPF của chính miền From).
- BUG-343: Thư chỉ nối luồng theo tiêu đề khi người gửi thuộc miền đã có trong luồng (chặn chiếm luồng).
- BUG-342: Gợi ý người nhận chỉ gồm người gửi mà hộp thư đã trả lời (không còn gợi ý địa chỉ của thư lừa đảo).
- BUG-341: Mỗi người gửi tối đa 10 000 người nhận mỗi ngày (web, SMTP, thư tự động), kể cả khi tổ chức chưa đặt hạn mức.
- BUG-340: Thư chuyển tiếp không đi được (không giữ bản sao) quay về Inbox thay vì nằm mãi trong Trash.
- BUG-339: REFRESH của khách mời được trả lời một lần mỗi giờ cho mỗi phiên bản cuộc họp.
- BUG-338: Hủy đăng ký bằng mailto chỉ gửi tới miền đã xác thực thư, với nội dung cố định.
- BUG-337: Dòng ghi thư họp bị xóa theo khi thư bị xóa hẳn.
- BUG-336: Trả lời vắng mặt tối đa 500 người gửi mỗi ngày; từ chối họp tự động tối đa 100 mỗi ngày (không tiêu hết hạn mức gửi của tổ chức).
- BUG-335: Thư gắn cờ từ ngoài chỉ tạo task khi người nhận còn dưới 1000 task đang mở.
- BUG-334: Outbound quên các miền nhàn rỗi khi theo dõi quá 10 000 miền.
- BUG-333: Cache MTA-STS và DNSSEC của outbound có trần (10 000 miền, 64 dòng mx mỗi policy).
- BUG-332: Nhãn charset dài quá 64 ký tự không được tra và không vào cache.
- BUG-331: Tên đăng nhập IMAP/SMTP dài quá 254 ký tự bị từ chối ngay, chỉ tính cho mạng, không ghi khóa Valkey chứa tên.
- BUG-330: Snooze đã kết thúc và job lọc/hàng loạt đã xong được dọn sau 30 ngày.
- BUG-329: Mỗi hộp thư tạo tối đa 2000 nhãn một ngày, tính cả nhãn đã xóa.
- BUG-328: Dòng người dùng tự xóa (bộ lọc, danh sách chặn/an toàn, nhóm, chia sẻ, công việc…) được xóa hẳn sau 90 ngày; gộp danh bạ xóa hẳn bản trùng.
- BUG-327: Lịch mỗi người tối đa 50 000 mục; mục đã xóa được dọn sau 90 ngày.
- BUG-326: Mô hình Bayes của người dùng/tổ chức có trần số token; rút lại bài học xóa token không còn đếm.
- BUG-325: Bộ đếm báo cáo DMARC có trần dòng theo miền và theo ngày; bên gửi báo cáo đọc từng miền một.
- BUG-324: Nhật ký thay đổi nhãn được dọn mỗi giờ; IMAP không còn đọc cả lịch sử vào bộ nhớ (cần chạy lại imaptest khi bật được tools container).
- BUG-323: Lệnh đăng ký nhận cập nhật trực tiếp (hub) bị giới hạn 60 lần mỗi người mỗi phút.
- BUG-322: Nháp có nhiều tệp chuyển tiếp từ một thư chỉ đọc thư đó một lần mỗi lần lưu.
- BUG-321: Tải mọi tệp của thư thành ZIP và Lưu vào Drive chỉ đọc thư một lần thay vì một lần cho mỗi tệp.
- BUG-320: Gói thư ngoại tuyến chỉ mang thân 10 thư mới nhất mỗi hội thoại; mỗi người dựng một gói tại một lúc.
- BUG-319: Thư mời họp và thư chuyển tiếp gửi ra ngoài cũng bị tính vào hạn mức gửi mỗi ngày của tổ chức.
- BUG-318: Tệp tải lên bị ngắt giữa lúc quét virus không còn được gửi đi khi chưa quét; được quét lại khi trình duyệt hỏi lại.
- BUG-317: Tìm kiếm IMAP của mỗi người cũng chỉ chạy 2 lượt cùng lúc.
- BUG-316: Tìm kiếm thư: mỗi người tối đa 2 truy vấn cùng lúc, mỗi truy vấn tối đa 15 s (quá thì báo "tìm kiếm chạy quá lâu").
- BUG-315: Mỗi người tối đa 20 kết nối hub thời gian thực trên API.
- BUG-314: MX/submission chỉ chờ mỗi lệnh 10 s khi gần hết kết nối, kết nối giữ chỗ bằng NOOP không còn chặn được thư vào.
- BUG-313: IMAP giới hạn số kết nối đã đăng nhập của mỗi tài khoản (mặc định 30).
- BUG-312: Trần bộ lọc, người bị chặn, nhãn, việc và chia sẻ lịch/danh bạ giữ được khi gửi nhiều request cùng lúc.
- BUG-311: Trần bài học Bayes của tổ chức mỗi người mỗi ngày giữ được khi báo spam nhiều lần cùng lúc.
- BUG-310: Trải lịch lặp (RRULE) có ngân sách công việc cho mỗi sự kiện và mỗi request: luật không khớp không còn giữ CPU hàng giây.
- BUG-309: Gửi ra ngoài chỉ thử vài MX/địa chỉ đầu của miền nhận và không nối tới địa chỉ nội bộ.
- BUG-308: IMAP giới hạn số thư các thư mục đang mở giữ trong RAM (cả máy chủ và mỗi người); vượt thì SELECT trả NO [LIMIT].
- BUG-307: Mọi giới hạn đếm theo người (upload, danh bạ, nhóm, chuyển tiếp, chữ ký, mẫu thư) giữ được khi gửi nhiều request cùng lúc.
- BUG-306: Giới hạn 3 job mỗi người giữ được cả khi gửi nhiều request cùng lúc (khóa theo người khi đếm và thêm).
- BUG-305: Khiếu nại ARF tới địa chỉ feedback chỉ được tính cho người nhận thuộc tên miền mà thư báo cáo được xác thực (người nhận khác không còn làm chặn được địa chỉ của nhau).
- BUG-304: Thân JSON lớn của API chờ phần bộ nhớ trước khi được đọc (vài request 30 MB cùng lúc không còn làm API hết RAM).
- BUG-303: Nhập danh bạ lớn giữ chỗ trong ngân sách bộ nhớ trước khi đọc (nhiều lần nhập cùng lúc không còn làm API hết RAM).
- BUG-302: Outbound chỉ đọc 64 KB chính sách MTA-STS và không đọc câu trả lời TLS-RPT (máy chủ lạ không còn làm đầy bộ nhớ).
- BUG-301: SMTP DATA không còn giữ cả dòng dài trong RAM (DATA không xuống dòng từng làm MX tăng bộ nhớ vô hạn).
- BUG-300: băm thân thư DKIM theo luồng (thư một dòng 30 MB từng chiếm 98 MB+).
- BUG-299: IMAP mặc định 1500 kết nối (đo 20–140 KB mỗi kết nối chưa đăng nhập; 5000 có thể vượt 384 MiB).
- BUG-298: xuất danh bạ ghi từng thẻ ra file tạm (40 liên hệ có ảnh từng chiếm 322 MB RAM của API).
- BUG-297: IMAP URLFETCH/GENURLAUTH giữ chỗ bộ nhớ như FETCH; xác nhận đã đọc chỉ đọc phần đầu thư.
- BUG-296: sắp xếp bộ lọc với id lặp trả 400 thay vì 500; danh sách id có giới hạn.
- BUG-295: bộ quét file có ngân sách bộ nhớ riêng (96 MB/tiến trình); lần quét lớn chờ nhau thay vì làm MX hết RAM.
- BUG-294: bộ quét đưa thành phần zip/gzip lớn ra file tạm (zip lồng 1,8 MB từng chiếm 240 MB RAM của MX).
- BUG-293: MX/API chỉ đọc phần đầu thân thư cho chỉ mục, spam và hiển thị (thư HTML 40 MB từng làm MX tăng 320 MB).
- BUG-292: thư HTML rất dài chỉ hiện phần đầu (256 K ký tự, như Gmail), có nút tải bản gốc; trước: 2 GB/48 s cho thư 10 MB.
- BUG-291: kiểm đuôi bị chặn trong thư đính kèm đọc qua tệp tạm (trước: 92 MB cho thư 22 MB).
- BUG-290: endpoint ẩn danh có trần body nhỏ (thư mật 4 KB, logout 64 KB); trang thư mật đọc qua tệp tạm.
- BUG-289: upload và link tải tệp lớn giải mã thẳng từ S3 theo luồng (64 KB), không giữ khúc 8 MB.
- BUG-288: báo cáo lừa đảo và phát hành thư cách ly giữ chỗ trong ngân sách bộ nhớ của API.
- BUG-287: dispatcher giữ chỗ bộ nhớ theo kích thước tệp thật, không theo số client khai trong nháp.
- BUG-286: tải tệp đính kèm và zip giải mã qua tệp tạm, không giữ cả tệp trong RAM.
- BUG-285: thư soạn có trần dung lượng nhúng (tệp thành link khi tổng vượt 25 MB, nháp không mang tệp lớn, inline tối đa 50 MB).
- BUG-284: upload và BlueDrive không giữ cả tệp trong RAM (tệp tạm, từng khúc, ngân sách bộ nhớ cho khúc tus).
- BUG-283: di chuyển từ Gmail kiểm kích thước trước khi tải, giải mã thư theo luồng ra tệp tạm.
- BUG-282: bản xuất đọc thư qua tệp tạm (thư lớn không làm sập worker).
- BUG-281: nhập thư từ file mbox/eml/zip qua tệp tạm, không giữ thư trong RAM worker (tệp lớn hoặc zip bomb không làm sập việc nền).
- BUG-280: proxy ảnh ngoài tải tối đa 4 ảnh cùng lúc, cache 32 MB (thư nhiều ảnh lớn không làm sập API).
- BUG-279: gói thư offline có giới hạn dung lượng thân thư mỗi thread.
- BUG-278: client IMAP ngừng đọc không còn giữ phiên và bộ nhớ mãi (timeout ghi theo tiến triển).
- BUG-277: IMAP SEARCH/FETCH không giữ nhiều thư lớn trong RAM (tìm kiếm cả INBOX không làm sập IMAP).
- BUG-276: xoá vĩnh viễn một người cũng xoá bản xuất dữ liệu của chính họ.
- BUG-275: script deploy VM xoá image BlueMail cũ (giữ bản hiện tại và bản trước).
- BUG-274: API đọc thư lớn qua tệp tạm (mở hoặc tải thư lớn không làm API hết RAM).
- BUG-273: outbound cũng dùng ngân sách bộ nhớ (thư lớn gửi nhiều domain không làm kẹt toàn bộ thư đi).
- BUG-272: MX, submission và IMAP chia một ngân sách bộ nhớ cho thư lớn (nhiều thư lớn cùng lúc phải chờ, không làm sập container).
- BUG-271: IMAP APPEND/CATENATE giới hạn kích thước thư ghép và bộ nhớ (không làm sập IMAP).
- BUG-270: hub thời gian thực chỉ nhận kết nối từ chính web BlueMail (chặn trang của app khác cùng tên miền).
- BUG-269: thư IMAP APPEND From người khác không còn được coi là thư từ bên trong.
- BUG-268: script deploy VM đợi mọi service chạy (không chỉ API) và chỉ nhận mã commit.
- BUG-267: bản Đã gửi, bản nội bộ, thư thả khỏi cách ly và thư chuyển tiếp mang trạng thái quét tệp (không còn UNSCANNED).
- BUG-266: IMAP APPEND quét tệp đính kèm; tệp độc bị từ chối.
- BUG-265: lớp mã băm mã độc và luật của người vận hành giờ thấy cả tệp đính kèm mã hoá base64/QP (trước đó thấy tệp rỗng).
- BUG-264: thư nộp qua SMTP được quét mã độc như ở MX.
- BUG-263: thư bị luật routing của quản trị giữ lại/từ chối được ghi đúng lý do `routing_rule`.
- BUG-262: thư từ tổ chức khác cùng nền tảng chịu luật chiều vào, đuôi tệp bị chặn và danh sách chặn của tổ chức nhận.
- BUG-261: container của BlueMail bỏ mọi capability và bật no-new-privileges.
- BUG-260: thư cách ly không ai quyết bị xoá sau 30 ngày; dòng đã quyết xoá sau 182 ngày.
- BUG-259: log tiến trình trong Postgres (`logs.app_logs`) chỉ giữ 30 ngày.
- BUG-258: client IMAP (nhập thư) giới hạn tổng literal mỗi dòng.
- BUG-257: trên VM, `web` chỉ còn trong mạng `bluemail_edge`.
- BUG-256: Valkey đẩy khoá gần hết hạn trước (volatile-ttl), không đẩy dấu thu hồi phiên.
- BUG-255: Valkey production đòi mật khẩu (dấu thu hồi phiên, bộ đếm đăng nhập sai).
- BUG-254: MX đóng kết nối sau 20 người nhận không tồn tại (chống dò danh bạ).
- BUG-253: image web (Caddy) chạy bằng user 10001, không còn root.
- BUG-252: MX từ chối thư quá 50 hop (vòng lặp giữa nhóm của hai tenant).
- BUG-251: chữ ký DKIM không bảo chứng thư có thêm bản thứ hai (chưa ký) của Subject/To/Date/From.
- BUG-250: chặn SMTP smuggling: chỉ CRLF "." CRLF kết thúc DATA ở MX và submission.
- BUG-249: Caddy dùng chung chỉ còn tới được api và web (mạng `bluemail_edge`), không còn thấy PostgreSQL/Valkey/S3.
- BUG-248: bản sao lưu chỉ chủ đọc được (umask 077, thư mục 700).
- BUG-247: nhật ký không còn ghi token của link tự mang quyền (lịch, tệp lớn, thư bảo mật, nội dung, bản xuất).
- BUG-246: tenant dùng thử dùng được IMAP/SMTP; chỉ tenant tạm ngưng bị khoá.
- BUG-245: tenant tạm ngưng không còn phục vụ lịch công khai, link tệp lớn, thư bảo mật; mở lại thì chạy tiếp.
- BUG-244: web giải phóng thân phản hồi không đọc (kiểm phiên, 401, lỗi tải tệp); trang lại "rảnh mạng".
- BUG-243: SMTP (465/STARTTLS) hết hạn bắt tay TLS không còn là lỗi chưa xử lý.
- BUG-242: chứng chỉ theo yêu cầu cho host phụ (mta-sts/autoconfig/autodiscover) của tên miền khách, qua `/tls/ask`.
- BUG-241: vé bảng điều khiển job 15 phút, không sống lâu hơn vai trò quản trị nền tảng.
- BUG-240: thiếu quyền trên hộp thư đã mở trả 403 thay vì 500.
- BUG-239: khoá Data Protection niêm phong bằng khoá chủ trong CSDL; bản sao CSDL một mình không còn làm được vé bảng điều khiển job.
- BUG-238: bắt tay TLS của IMAP 993 có giới hạn thời gian; khách bỏ đi giữa chừng không còn ghi thành lỗi.
- BUG-237: nhóm liên hệ tối đa 500 mỗi người, cả khi tạo tay, nhập vCard và di chuyển từ đám mây.
- BUG-236: nhập bộ lọc Gmail giữ giới hạn 1000 bộ lọc như khi tạo từng cái.
- BUG-235: ngày hoạt động của từng người chỉ giữ 182 ngày (cộng ngày mới nhất); nhóm 1 xanh.
- Fuzz `icalendar` 2 × 4 phút (seed mới + mặc định) sạch (docs/06 P13-27); 16 đích còn lại 2 phút mỗi đích với seed mới sạch (P13-28).

**Ghi chú:**
- Đã rà, không phải lỗi: `identity.login_events` giữ theo hạn của `PruneLogsAsync` như nhật ký bảo mật; chia sẻ lịch/danh bạ cấp cho
  người đã xoá chỉ còn id.

**Chờ người dùng:**
- Sau khi máy khởi động lại, Windows giữ riêng dải cổng TCP 55991–56090 (`netsh interface ipv4 show excludedportrange protocol=tcp`):
  container `doitac` không mở được 55993 (test nhập IMAP lỗi; test M365 nay dùng cổng trống chọn lúc chạy, `3b9121c`, đã xanh). Cần quyền admin: `net stop winnat` rồi `net start winnat`,
  sau đó khởi động lại `bluemail-dev-doitac-1`.
- Build lại container mx, outbound, imap, submission (bị chặn quyền ở phiên này; cần cho BUG-190, 198, 206, 208, 212, 216, phần SMTP 552
  của BUG-220):
  `BM_BLUEID_KEY_FILE=D:/Source/BlueID/deploy/dev/products/bluemail.key.pem BM_BLUEID_CA_FILE=D:/Source/_dev/blueid-dev-root.crt docker compose -f deploy/docker-compose.dev.yml up -d --build mx outbound imap submission`
- Quyết định: áp `storage_quota_bytes` của tenant (hiện chưa áp); ảnh liên hệ ngoài hạn mức; thời gian giữ sự kiện/việc đã xoá và thư
  cách ly chưa xử lý.
