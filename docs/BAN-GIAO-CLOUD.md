# Bàn giao để làm tiếp ở máy khác (2026-12-26)

Đọc trước: `CLAUDE.md`, `docs/08-so-loi.md` (sổ lỗi), `docs/17-tien-do.md` (tiến độ và các việc thiết kế còn mở).

## Trạng thái (2026-12-31)
- **Production:** `e865afdd` (mã đến BUG-1045), triển khai ngày 2026-12-28 (docs/14). Bản trước: `36bd28d2`. Chưa đăng nhập thử bằng tài khoản thật, chưa tạo thử phòng họp hay hộp thư chung ở đó.
- **`main`:** hơn production một bản sửa: BUG-1046 (2026-12-31, không có bước nâng cấp cơ sở dữ liệu). Chưa triển khai, chờ Hung. Số lỗi kế tiếp: BUG-1047.
- **Không có phần dở nào ngoài `main`.** `wip/cloud-mail-libs` đã nằm trong `main`. `wip/cloud-handoff` còn một commit cũ ghi "WIP" (BUG-758, BUG-759); bản hoàn chỉnh của hai lỗi này đã ở `main`, đừng gộp nhánh đó.
- **Phép thử của `e865afdd` trên GitHub:** đơn vị 2035/2035, tích hợp 677/677, web 493/493.
- **Chạy lại cho mã này ngày 2026-12-31, trên container dựng mới:** phase 3, 6, 7, 11, 12 đạt (90 mục, 0 hỏng), imaptest 0/460 (phần mở rộng 8/374 như mức đã ghi), interop 68/68.
- **E2e chưa chạy lại:** ngày 2026-12-31 máy thiếu RAM nên bị dừng ở tệp đầu tiên, chưa có kết quả nào. Lần cuối ở `523237c4` hoặc ngay trước đó, 34 trong 37 tệp; từ đó mã chỉ đổi hai tệp đồng bộ danh bạ (BUG-1045). Chưa chạy lần nào: e2e `drive`, `office-view`, `migration-real`.
- **Để sau:** P-MAIL-29 (chờ BlueMail có tính năng dùng thử, docs/15). So sánh với Outlook (docs/11) không còn dòng nào ghi thiếu.

## Kết quả thử trên máy cloud
Máy cloud không có `GITHUB_PACKAGES_TOKEN`. Phần máy chủ build và thử với một gói BlueID thay thế tạm, không có trong repo.

| Phần | Kết quả |
|---|---|
| Đơn vị (.NET) | 2024/2024 |
| Tích hợp | 630/632. `An_endpoint_BlueMail_does_not_offer…` đỏ, đã sửa, chạy lại nhóm liên quan 121/121. `Imap_import_keeps_folders…` cần container dev; riêng nó đã xanh một lần với Dovecot chạy tại chỗ |
| Fuzz | 19/19 đích, 30 giây mỗi đích |
| imaptest | cơ bản 0/460; phần mở rộng 8/374 như mức đã ghi. Chạy trên nhánh IMAP, trước lần gộp cuối |
| Gửi, nhận bằng chương trình mail (`imap_submission_checks.py`) | 18/18, trước lần gộp cuối |
| Interop | 56/68, trước lần gộp cuối. 9 phép DNSSEC không tra được DNS gốc, 2 phép thiếu máy thử (MX, ClamAV), 1 phép DANE có kỳ vọng cũ: đã sửa phép thử, **chưa chạy lại** |
| e2e trên máy tính, đăng nhập giả | Dừng giữa chừng: 89 xanh, 12 đỏ, 9 bỏ qua; chạy lại 10 phép đỏ thì 5 xanh. Còn: `outlook-audit3:43`, `outlook-batch:6`, `outlook-audit2-calendar:85` (làm tay thì được), `delivery-receipt`, `outlook-extras:377` (phép thử sai), `recall` (chưa rõ), `outlook-batch2:358` (cần container `tools`). Chạy trước khi `main` có BUG-864 đến BUG-882 |
| e2e trên điện thoại | **Chưa chạy** |

**Chưa kiểm:** gói BlueID thật, BlueID thật, các script `dev-phase*-check.sh`, Outlook và điện thoại thật, trình đọc màn hình.

## Việc tiếp theo, trên máy có BlueID dev
**Bước 1 đến 3 đã xong ngày 2026-12-27** (commit `36bd28d2`, gói BlueID và BlueID dev thật): đơn vị 2025/2025, tích hợp 649/649, interop 68/68, phase 3, 6, 7, 11, 12 đạt (imaptest 0/460),
e2e đủ bộ chạy trước BUG-1025..1027: 188 đạt, 64 bỏ qua, 2 đỏ; hai phép đỏ và các phép lịch đã chạy lại đạt. Ô ứng dụng với BlueAdmin dev thật: đạt. Chưa chạy ở đâu: Drive, Office, chuyển thư thật (P10-18).
Đã triển khai cùng ngày, sau khi Hung đồng ý (docs/14).

1. Trên `main`, đặt `GITHUB_PACKAGES_TOKEN`, build, chạy đủ bộ đơn vị và tích hợp với gói thật.
2. Build lại các container mail, rồi `sh scripts/dev-phase11-check.sh` (imaptest phải giữ 0/460), `dev-phase3`, `6`, `7`, `12`, rồi bộ interop.
3. e2e với BlueID thật, cả máy tính và điện thoại. Nhiều tên nút cho trình đọc màn hình và định dạng ngày đã đổi (BUG-869, BUG-876), nên vài phép thử có thể phải sửa theo.
4. Xanh hết thì triển khai theo `docs/14-chay-that.md`.
5. **Trước khi triển khai:** sao lưu cơ sở dữ liệu. Có hai bước nâng cấp mới: `ScrubExpungedMessagesRest` xoá dữ liệu còn sót của thư đã xoá vĩnh viễn (không hoàn lại được), `LabelChangesAddedIndex` tạo một chỉ mục và
   khoá ghi `mail.label_changes` trong lúc tạo. Kiểm chuỗi nhật ký kiểm tra ở production (chỉ đọc) xem BUG-758 đã làm hỏng gì chưa; lúc kiểm ngày 2026-12-26 chưa có dòng nào.

## Phần dở
- **Hai bản sửa bị loại**, giữ ở commit `b7e49a3` (commit sau gỡ ra):
  - Máy nhận im lặng trả lại lượt gửi, và giới hạn số thư mỗi tên miền trong một vòng: làm đỏ `A_pool_address_that_cannot_be_used…`, chưa thấy phép thử của nó đỏ trên mã cũ.
  - Mở kết nối nhật ký ngoài pool: vượt giới hạn kết nối của PostgreSQL trong phép thử.
- **Đã sửa nhưng chưa chạy phép thử trên mã cũ để thấy đỏ:** tên tệp khi tải nhiều đính kèm, chỗ hỏng cũ của chuỗi nhật ký không che chỗ mới, thư chờ duyệt lưu cùng dòng nhật ký, một phần của "thư đã xoá vĩnh viễn".

## Nghi vấn chưa xử lý
- **Gửi thư:** máy nhận im lặng sau lời chào giữ lượt gửi 5 đến 10 phút (đúng thời gian chờ của SMTP). Để nguyên: mỗi tên miền giữ tối đa 10 trong 32 lượt, phải có nhiều tên miền cùng im lặng mới chậm thư nơi khác. Bản chuyển tiếp hoặc thư thả khỏi cách ly tới địa chỉ đã hỏng chỉ ghi nhật ký; thư chuyển tiếp không giữ bản sao thì quay lại Hộp thư đến (đã đọc lại 2026-12-27, không mất thư).
- **IMAP:** khi thử tải nặng, máy khách đứng 16 đến 28 giây (Dovecot cũng vậy). APPEND từng báo "BAD Message literal expected" với hai thư mẫu lạ; thử lại 50 thư mẫu và 15 thư tự đặt (2026-12-27) không gặp lại.
- **Web:** khoảng 220 nút chưa được bấm thử khi lưu lỗi hoặc mất mạng. Nút không tự báo lỗi thì `UnhandledFailures` báo thay (đã rà mã ngày 2026-12-27, không thấy nút nào im lặng).
- **Cấu hình EF so với các bước nâng cấp:** `dotnet ef migrations has-pending-model-changes` không thấy khác (2026-12-27).

## Chạy phép thử
- **Trên GitHub (từ 2026-12-27):** `.github/workflows/tests.yml` chạy đơn vị, tích hợp và web mỗi khi push mã, hoặc `gh workflow run tests`. Xem kết quả: `gh run list -w tests`. Không gồm hai phép thử cần container dev, bộ interop, các phase và e2e.
- `dotnet build BlueMail.slnx`, rồi `dotnet test tests/BlueMail.UnitTests` và `dotnet test tests/BlueMail.IntegrationTests` (cần Docker). Web: trong `web/`, `npx tsc -b` và `npx vitest run`.
- Restore cần biến môi trường `GITHUB_PACKAGES_TOKEN` (quyền đọc gói BlueID).
- Đỏ đã biết khi không có container dev `tools` và `doitac`: `ComplianceMigrationTests.Imap_import_keeps_folders…`, `DnssecLiveTests.Agrees_with_dnspython_on_real_zones`.
- Vài phép thử đo thời gian (`RegexTimeTests`, `FuzzRegressionTests`, `LzmaTests`) có thể đỏ khi máy quá tải: chạy lại riêng.

## Chỉ có trên máy cũ
- Các script trợ giúp ở `D:/Source/_dev/tmp-bluemail` (chạy test, chia phần, triển khai). Không cần để làm tiếp; các lệnh ở trên thay được.
- Khoá và chứng chỉ dev của BlueID, mật khẩu ứng dụng dev, khoá SSH vào VM: không nằm trong repo. Máy mới cần được cấp riêng.

## Đang chờ chủ dự án
- **`GITHUB_PACKAGES_TOKEN`** (chỉ quyền `read:packages`) nếu còn dùng máy cloud: đặt ở môi trường Default trên claude.ai/code, không dán vào chat.
- BlueID mở lại một tổ chức mà quản trị BlueMail đã tự tạm ngưng: hiện BlueMail mở theo. Đề xuất: ghi nhớ bên nào đã ngưng, chỉ bên đó mở lại được.
- Cảnh báo "tên miền hỏng" không tới ai từ khi đăng nhập bằng BlueID: ghi nhớ quyền quản trị lúc đăng nhập (đề xuất), hay xin danh sách từ BlueID.
- Hỏi trước khi đóng hộp thoại còn chữ chưa lưu (đề xuất: có). Máy nhận hỏng TLS thì gửi không mã hoá (đề xuất: không). Báo người gửi khi địa chỉ nhận đang bị chặn gửi (đề xuất: có). Máy nhận từ chối ngay lời chào thì thử máy kế (đề xuất: có).
- Đã làm theo đề xuất, bạn đảo lại được: thư tự gửi cho mình từ Outlook vào Hộp thư đến; chuyển tiếp không giữ bản sao vẫn trả lời tự động.
- Sao lưu trên VM: mới chỉ có các bản chạy tay (mới nhất ngày 2026-12-28, trước khi triển khai). Cần quyết định lịch hằng ngày và nơi giữ bản ngoài VM.
- Câu hỏi khảo sát "có giới thiệu BlueMail không" đang bật theo mặc định (chính sách `nps_survey`): giữ hay tắt.
- `mail.bluestar.com.vn`: bản ghi TXT xác minh ở BlueID; sau đó mới lấy được khoá công khai DKIM để tạo bản ghi. PTR và các cổng thư vào do nhà mạng.
- Có chặn tệp `.library-ms`, `.search-ms`, `.appref-ms`, `.rdp` không (đề xuất: có); có báo người tổ chức khi lời mời bị từ chối nhận không (đề xuất: có).
- P10-18 (thử chuyển thư từ tenant thật): cần người có quyền tự đăng nhập và xác thực MFA.
- Các việc khác: `docs/17-tien-do.md`.

## Giới hạn đã được chủ dự án đặt
- Không ghi gì lên tenant Microsoft 365 thật; không sửa DNS gốc `bluestar.com.vn`; không đưa mật khẩu hay token vào chat hoặc repo.
- Trên VM dùng chung: không đụng ứng dụng khác; cơ sở dữ liệu production chỉ đọc; không tạo dữ liệu thử trên tenant thật.
- Hỏi trước khi xoá dữ liệu production, làm việc tốn tiền, hoặc sửa crontab của VM.
