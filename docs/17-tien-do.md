# Tiến độ (ghi khi tạm dừng)

## 2026-12-15 — tạm dừng đến hôm sau theo yêu cầu

**Đã xong (trên `main`):**
- `cd85bab` BUG-219..224 (giới hạn dữ liệu mỗi người, hạn mức trên mọi lối vào, xoá là mất hẳn); đủ 6 nhóm test tích hợp + 1354 unit test xanh.
- `3e65542` BUG-225 (tổng dung lượng upload đang mở của một người ≤ 20 GB).

**Đang dở (nhánh `wip/bug-226-228`, chưa vào `main`):**
- BUG-226: thư đã expunge còn tiêu đề/người gửi/nhận/đoạn trích/search_vector trong PostgreSQL → migration viết tay
  `20261215120000_ScrubExpungedMessages` (trigger xoá nội dung + tệp đính kèm + tiêu đề luồng rỗng, dọn dữ liệu cũ);
  `PersonalDataEraser` xoá thêm trusted image senders, invite messages/responses, URLAUTH keys, imported messages, import errors.
- BUG-227: xoá hẳn người để lại `cal.room_bookings` → xoá booking của sự kiện họ sở hữu.
- BUG-228: báo cáo DMARC/TLS-RPT nhận về không giới hạn, giữ mãi → 100 báo cáo / 100 000 dòng mỗi tenant mỗi ngày, giữ 400 ngày.
- Đã build, 1354 unit test xanh. **Chưa** chạy test tích hợp, **chưa** kiểm đỏ (Docker Desktop không khởi động được sau khi ổ C: đầy).
  Migration chỉ vào `main` sau khi chạy xanh (không sửa migration đã commit).

**Phát hiện sau khi tạm dừng (chưa sửa):**
- BUG-229: xoá hẳn người không xoá mô hình Bayes riêng của họ (`spam.bayes_tokens`/`bayes_totals`, scope User = user id; băm từ
  trong thư, dò lại được bằng từ điển); xoá tenant không xoá mô hình scope Tenant. Sửa: `PersonalDataEraser` xoá hai bảng theo
  scope/scope_id ở `EraseUserAsync` và `EraseTenantAsync`; test trong `BlueIdErasureTests` (seed một token + total mỗi scope).
- BUG-230 (cần cân nhắc): nhãn người dùng tự đặt (`mail.labels`, tên có thể là thông tin riêng) còn lại sau khi xoá hẳn người.
  Chỉ xoá được nhãn không còn thư chưa expunge (thư bị giữ theo hold vẫn mang nhãn).
- Đã rà, không phải lỗi: `identity.login_events` (IP, user agent) giữ theo hạn của `PruneLogsAsync` như nhật ký bảo mật;
  chia sẻ lịch/danh bạ cấp cho người đã xoá chỉ còn id.

**Việc tiếp theo:**
1. Docker chạy (`docker ps` thành công) và RAM trống ≥ 4 GB → `git checkout wip/bug-226-228`.
2. Chạy `BlueIdErasure` và `Received_aggregate_reports`, kiểm đỏ từng lỗi (bỏ phần sửa → test đỏ → trả lại).
3. Chạy đủ 6 nhóm test tích hợp (kể cả 3 test S/MIME từng lỗi vì ổ C: hết chỗ).
4. Gộp vào `main`, push, xoá nhánh wip. Rồi tiếp tục rà soát bảo mật / bảo vệ dữ liệu.

**Chờ người dùng:**
- Khởi động lại Docker Desktop (Quit rồi mở lại; phiên này không tắt tiến trình của phiên khác).
- Build lại container (bị chặn quyền ở phiên này; cần cho BUG-190, 198, 206, 208, 212, 216, phần SMTP 552 của BUG-220):
  `BM_BLUEID_KEY_FILE=D:/Source/BlueID/deploy/dev/products/bluemail.key.pem BM_BLUEID_CA_FILE=D:/Source/_dev/blueid-dev-root.crt docker compose -f deploy/docker-compose.dev.yml up -d --build mx outbound imap submission`
- Quyết định: áp `storage_quota_bytes` của tenant (hiện chưa áp); ảnh liên hệ ngoài hạn mức; thời gian giữ sự kiện/việc đã xoá và thư cách ly chưa xử lý.
