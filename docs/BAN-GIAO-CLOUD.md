# Bàn giao để làm tiếp ở máy khác (2026-12-26)

Đọc trước: `CLAUDE.md`, `docs/08-so-loi.md` (sổ lỗi), `docs/17-tien-do.md` (tiến độ và các việc thiết kế còn mở).

## Trạng thái
- `main`: mã đến BUG-757 (`9c450e2`), đã kiểm và đã lên production ngày 2026-12-26: health 200, bảy dịch vụ chạy, không có lỗi trong nhật ký.
  Commit sau đó trên `main` chỉ là tài liệu này.
- `wip/cloud-handoff`: BUG-758 và BUG-759, **chưa kiểm đủ, chưa triển khai**. Tài liệu 08 và 17 của hai lỗi này cũng ở nhánh đó.

## Phiên cloud (2026-12-26)
- BUG-760 đến BUG-768 (chỉ web) đã vào `main`: phép thử web 311/311 và kiểm kiểu xanh; **chưa triển khai**, đã xem trên Chromium ở 1366 và 375 px với API giả (trừ BUG-761 và BUG-766, chỉ có phép thử đơn vị), chưa chạy e2e.
- BUG-758: phần `AuditWriter` đã thử riêng trên PostgreSQL 16 (Serializable và RepeatableRead: mã cũ hỏng chuỗi, mã mới giữ đúng); bộ kiểm chuỗi chỉ đúng dòng bị sửa. Việc `audit-chain-check` (BUG-759) vẫn chưa được build.
- Máy cloud thiếu `GITHUB_PACKAGES_TOKEN`, nên chưa build được Application, Api và chưa chạy được bộ test .NET; `wip/cloud-handoff` chưa đưa vào `main`.
- BUG-769 đến BUG-863 (chỉ web) đã vào `main`: phép thử web 427/427, kiểm kiểu và bản build sản phẩm xanh; 32 trang mở trên Chromium với API giả ở 375 px (tiếng Việt) và 1366 px (tiếng Anh) không còn chỗ tràn, chưa bấm hết mọi nút. **Chưa chạy e2e, chưa triển khai.**
- Phần máy chủ (BUG-758/759, thư viện mail, IMAP và gửi từ chương trình mail, quản trị, lịch và đọc thư): khoảng 70 lỗi đã sửa trong máy cloud, **chưa vào `main`**, chưa có số lỗi. Mới build và thử với gói BlueID thay thế tạm, **chưa kiểm với gói thật**.
- **Phải chạy trước khi triển khai phần máy chủ:** (1) build và đủ bộ đơn vị, tích hợp với gói `BlueID.AspNetCore` thật (cần `GITHUB_PACKAGES_TOKEN`); (2) `sh scripts/dev-phase11-check.sh` (IMAP đổi nhiều, imaptest phải giữ 0/460), rồi các script `dev-phase*-check.sh` khác; (3) e2e với BlueID thật trên máy của Hung; (4) bộ interop và fuzz.
- Còn ở máy chủ: `latestMessageId` của danh sách hội thoại có thể là thư nháp của chính người dùng, nên bấm chuột phải rồi Trả lời là trả lời thư nháp; `MailHtml.LooksDeceptive` coi chữ `report.pdf` trong liên kết là lừa đảo; `TaskRecurrence.NextWeekday` luôn tính tuần từ thứ Hai.
- Số lỗi kế tiếp là BUG-864.

## Phần dở trên `wip/cloud-handoff`
| Phần | Đã kiểm | Chưa kiểm |
|---|---|---|
| BUG-758: chuỗi băm nhật ký rẽ nhánh khi ghi trong giao dịch Serializable (`AuditWriter.LastHashAsync`) | Phép thử `Audit_chain_stays_valid…` đỏ trên mã cũ, xanh trên mã mới. Hai trong bốn phần của bộ tích hợp: 107/107 và 150/151 (lỗi còn lại đã biết, xem dưới) | Hai phần còn lại của bộ tích hợp; unit test |
| Dòng nhật ký khi sửa, xoá liên hệ nằm cùng giao dịch (`AdminCenter/Contacts.cs`) | Đã build; `AdminCenterTests` nằm trong phần 107/107 | Không có phép thử riêng |
| BUG-759: việc `audit-chain-check` kiểm chuỗi mỗi đêm (`PeriodicJobs.CheckAuditChainAsync`) và phép thử của nó | Chưa có gì | **Chưa build, chưa chạy lần nào** |

Production chưa có dòng nhật ký kiểm tra nào lúc kiểm (2026-12-26), nên BUG-758 chưa làm hỏng gì ở đó. Bản đang chạy vẫn còn lỗi này.

## Việc tiếp theo
1. Chuyển sang `wip/cloud-handoff`, build cả solution, chạy `Audit_chain_stays_valid…`, rồi unit test và cả bộ tích hợp (`AuditWriter` là phần dùng chung).
2. Đạt thì đưa vào `main`. Push mã lên `main` sẽ build image trên GitHub Actions; triển khai theo `docs/14-chay-that.md`, rồi xem health và nhật ký lỗi.
3. Đi tiếp việc soát lỗi; số lỗi kế tiếp xem mục Phiên cloud. Phần mã BlueAdmin (P-MAIL-19 đến 26) đã đọc lại: nhóm, liên hệ, báo cáo, cài đặt, thẻ người dùng, bước nghỉ việc.

Mỗi lỗi: phép thử đỏ trên mã cũ, sửa, một dòng ở docs/08 và docs/17, commit, push, triển khai, kiểm lại.

## Chạy phép thử
- `dotnet build BlueMail.slnx`, rồi `dotnet test tests/BlueMail.UnitTests` và `dotnet test tests/BlueMail.IntegrationTests` (cần Docker). Web: trong `web/`, `npx tsc -b` và `npx vitest run`.
- Restore cần biến môi trường `GITHUB_PACKAGES_TOKEN` (quyền đọc gói BlueID).
- Đỏ đã biết khi không có container dev `tools` và `doitac`: `ComplianceMigrationTests.Imap_import_keeps_folders…`, `DnssecLiveTests.Agrees_with_dnspython_on_real_zones`.
- Vài phép thử đo thời gian (`RegexTimeTests`, `FuzzRegressionTests`, `LzmaTests`) có thể đỏ khi máy quá tải: chạy lại riêng.

## Chỉ có trên máy cũ
- Các script trợ giúp ở `D:/Source/_dev/tmp-bluemail` (chạy test, chia phần, triển khai). Không cần để làm tiếp; các lệnh ở trên thay được.
- Khoá và chứng chỉ dev của BlueID, mật khẩu ứng dụng dev, khoá SSH vào VM: không nằm trong repo. Máy mới cần được cấp riêng.

## Đang chờ chủ dự án
- Sao lưu trên VM: chỉ có một bản, ngày 2026-12-16. Cần quyết định chạy ngay, đặt lịch hằng ngày và nơi giữ bản ngoài VM.
- `mail.bluestar.com.vn`: bản ghi TXT xác minh ở BlueID; sau đó mới lấy được khoá công khai DKIM để tạo bản ghi. PTR và các cổng thư vào do nhà mạng.
- Có chặn tệp `.library-ms`, `.search-ms`, `.appref-ms`, `.rdp` không (đề xuất: có); có báo người tổ chức khi lời mời bị từ chối nhận không (đề xuất: có).
- P10-18 (thử chuyển thư từ tenant thật): cần người có quyền tự đăng nhập và xác thực MFA.
- Các việc khác: `docs/17-tien-do.md`.

## Giới hạn đã được chủ dự án đặt
- Không ghi gì lên tenant Microsoft 365 thật; không sửa DNS gốc `bluestar.com.vn`; không đưa mật khẩu hay token vào chat hoặc repo.
- Trên VM dùng chung: không đụng ứng dụng khác; cơ sở dữ liệu production chỉ đọc; không tạo dữ liệu thử trên tenant thật.
- Hỏi trước khi xoá dữ liệu production, làm việc tốn tiền, hoặc sửa crontab của VM.
