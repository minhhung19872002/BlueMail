# Bàn giao để làm tiếp ở máy khác (2026-12-26)

Đọc trước: `CLAUDE.md`, `docs/08-so-loi.md` (sổ lỗi), `docs/17-tien-do.md` (tiến độ và các việc thiết kế còn mở).

## Trạng thái
- `main`: mã đến BUG-757 (`9c450e2`), đã kiểm và đã lên production ngày 2026-12-26: health 200, bảy dịch vụ chạy, không có lỗi trong nhật ký.
  Commit sau đó trên `main` chỉ là tài liệu này.
- `wip/cloud-mail-libs`: toàn bộ phần sửa máy chủ, gồm cả BUG-758 và BUG-759, **chưa kiểm với gói BlueID thật, chưa vào `main`, chưa triển khai**. Đây là nhánh cần làm tiếp.
- `wip/cloud-handoff`: nhánh cũ, đã nằm trong `wip/cloud-mail-libs`; không cần dùng nữa.

## Phiên cloud (2026-12-26)
- BUG-760 đến BUG-768 (chỉ web) đã vào `main`: phép thử web 311/311 và kiểm kiểu xanh; **chưa triển khai**, đã xem trên Chromium ở 1366 và 375 px với API giả (trừ BUG-761 và BUG-766, chỉ có phép thử đơn vị), chưa chạy e2e.
- BUG-758: phần `AuditWriter` đã thử riêng trên PostgreSQL 16 (Serializable và RepeatableRead: mã cũ hỏng chuỗi, mã mới giữ đúng); bộ kiểm chuỗi chỉ đúng dòng bị sửa. Việc `audit-chain-check` (BUG-759) đã build và thử với gói thay thế.
- Máy cloud thiếu `GITHUB_PACKAGES_TOKEN`: phần máy chủ chỉ build và thử được với một gói BlueID thay thế tạm (không có trong repo).
- BUG-769 đến BUG-885 (chỉ web) đã vào `main`: phép thử web 460/460, kiểm kiểu và bản build sản phẩm xanh; 32 trang mở trên Chromium với API giả ở 375 px (tiếng Việt) và 1366 px (tiếng Anh) không còn chỗ tràn, chưa bấm hết mọi nút. **Chưa chạy e2e, chưa triển khai.**
- Phần máy chủ (BUG-758/759, thư viện mail, IMAP và gửi từ chương trình mail, nhận và gửi thư, quản trị, lịch và đọc thư): khoảng 100 lỗi đã sửa, ở nhánh `wip/cloud-mail-libs`, **chưa vào `main`**, phần lớn chưa có số lỗi. Mới build và thử với gói BlueID thay thế tạm, **chưa kiểm với gói thật**.
- **Phải chạy trước khi triển khai phần máy chủ:** (1) build và đủ bộ đơn vị, tích hợp với gói `BlueID.AspNetCore` thật (cần `GITHUB_PACKAGES_TOKEN`); (2) `sh scripts/dev-phase11-check.sh` (IMAP đổi nhiều, imaptest phải giữ 0/460), rồi các script `dev-phase*-check.sh` khác; (3) e2e với BlueID thật trên máy của Hung; (4) bộ interop và fuzz.
- Số lỗi kế tiếp là BUG-886.

## Nhật ký kiểm tra ở production
Production chưa có dòng nhật ký kiểm tra nào lúc kiểm (2026-12-26), nên BUG-758 chưa làm hỏng gì ở đó. Bản đang chạy vẫn còn lỗi này: kiểm lại chuỗi (chỉ đọc) trước khi triển khai.

## Việc tiếp theo
1. Trên `wip/cloud-mail-libs`, có gói BlueID thật: chạy các bước (1) đến (4) ở mục Phiên cloud.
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
