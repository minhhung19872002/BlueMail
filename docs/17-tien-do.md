# Tiến độ

## 2026-12-16

**Đã xong (trên `main`):**
- `cd85bab` BUG-219..224, `3e65542` BUG-225.
- BUG-226 (thư đã expunge không còn nội dung trong PostgreSQL; migration `20261215120000_ScrubExpungedMessages`), BUG-227 (đặt phòng
  của người bị xoá hẳn), BUG-228 (giới hạn và thời hạn giữ báo cáo DMARC/TLS-RPT nhận về), BUG-229 (mô hình Bayes của người/tổ chức
  bị xoá hẳn). Mỗi lỗi kiểm đỏ (bỏ phần sửa → test đỏ đúng chỗ). Test tích hợp: nhóm 1 (53), 2 (40), 4 (47), 5 (48), 6 (50, cả S/MIME)
  xanh; nhóm 3: 45/47, hai test nhập IMAP/M365 lỗi do môi trường (xem dưới).

**Còn mở:**
- BUG-230 (cần cân nhắc): nhãn người dùng tự đặt (`mail.labels`) còn lại sau khi xoá hẳn người. Chỉ xoá được nhãn không còn thư
  chưa expunge (thư bị giữ theo hold vẫn mang nhãn).
- Đã rà, không phải lỗi: `identity.login_events` giữ theo hạn của `PruneLogsAsync` như nhật ký bảo mật; chia sẻ lịch/danh bạ cấp cho
  người đã xoá chỉ còn id.

**Chờ người dùng:**
- Sau khi máy khởi động lại, Windows giữ riêng dải cổng TCP 55991–56090 (`netsh interface ipv4 show excludedportrange protocol=tcp`):
  container `doitac` không mở được 55993 và test M365 không bind được 55996. Cần quyền admin: `net stop winnat` rồi `net start winnat`,
  sau đó khởi động lại `bluemail-dev-doitac-1`.
- Build lại container mx, outbound, imap, submission (bị chặn quyền ở phiên này; cần cho BUG-190, 198, 206, 208, 212, 216, phần SMTP 552
  của BUG-220):
  `BM_BLUEID_KEY_FILE=D:/Source/BlueID/deploy/dev/products/bluemail.key.pem BM_BLUEID_CA_FILE=D:/Source/_dev/blueid-dev-root.crt docker compose -f deploy/docker-compose.dev.yml up -d --build mx outbound imap submission`
- Quyết định: áp `storage_quota_bytes` của tenant (hiện chưa áp); ảnh liên hệ ngoài hạn mức; thời gian giữ sự kiện/việc đã xoá và thư
  cách ly chưa xử lý.
