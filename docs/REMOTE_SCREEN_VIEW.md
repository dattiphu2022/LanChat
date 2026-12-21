# LanChat: xem màn hình 1:1 qua mạng LAN

## Cách sử dụng

1. Hai máy mở LanChat và kết nối trong cùng mạng IPv4 nội bộ trực tiếp. Cả hai máy cần chạy bản hỗ trợ tính năng trên Windows 10 từ 1903 hoặc Windows 11 x64 với .NET Framework 4.8.
2. Trên máy cần xem, mở cuộc trò chuyện riêng của đúng người, rồi bấm **Điều khiển từ xa → Chỉ xem màn hình** ở đầu cuộc trò chuyện. Hộp nằm gần **Chọn nhiều** và **Tìm tin** và không có trong chat nhóm.
3. Máy bên kia thấy tên và mã rút gọn của thiết bị đang yêu cầu. Hãy đóng hoặc che nội dung riêng tư, chọn một màn hình trong danh sách, rồi bấm **Bắt đầu chia sẻ**. Bấm **Từ chối** hoặc bỏ qua để không chia sẻ. Yêu cầu hết hạn sau 35 giây.
4. Màn hình chia sẻ chỉ để xem. Máy xem không gửi chuột, phím hay clipboard. LanChat không ghi hình, lưu phiên hoặc tự tiếp tục sau khi đã dừng.
5. Máy chia sẻ dùng nút **Dừng chia sẻ** trên nút nổi ở góc màn hình đã chọn. Máy xem dùng **Dừng xem** hoặc đóng cửa sổ xem. Khóa Windows, đăng xuất, ngắt phiên màn hình, chuyển trạng thái nguồn hoặc mất kết nối cũng kết thúc phiên tùy sự kiện. Nếu muốn xem lại, gửi yêu cầu mới. Cơ chế nối lại phiên ngắn chỉ áp dụng cho [Điều khiển máy khác](REMOTE_DESKTOP_PILOT.md), không áp dụng cho chế độ chỉ xem.

Mỗi lần chỉ có một người xem, một màn hình và một phiên. Tính năng không dùng relay, không tự mở cổng hay cài dịch vụ mới; tận dụng kết nối LanChat hiện tại. Thiết bị ngang hàng phải được LanChat nhận diện, ký xác nhận trong cuộc trò chuyện riêng và được người chia sẻ bấm đồng ý tại máy đó. Không gửi ảnh trước khi hoàn tất các bước này.

## Chất lượng và hiệu năng

- Nguồn 1920×1080 giữ nguyên 1080p; nguồn nhỏ không bị phóng lên, nguồn lớn thu theo tỷ lệ trong giới hạn 1920×1080. Tốc độ không cố định ở 30 hình/giây: tối đa 5 lần lấy ảnh/giây khi thay đổi và 2 lần/giây khi tĩnh, giảm thêm theo tốc độ kết nối và máy xem.
- Dùng API GDI có sẵn của Windows, gồm cả cửa sổ lớp phủ thông thường mà Windows cho phép chụp trên màn hình đã được người dùng chọn; không chụp màn hình bảo mật hoặc nội dung bị Windows loại khỏi ảnh. Không có bộ mã hóa GPU hoặc thư viện mới. Sau khung đầu chỉ gửi các vùng khác ảnh trước, không gửi lại ảnh tĩnh. Một khung tối đa đang truyền/đợi máy xem xác nhận, không xếp hàng khung cũ.
- Giới hạn dữ liệu ảnh ở khoảng 2 MiB/giây. Ảnh nhiều nhiễu hoặc toàn bộ màn hình liên tục thay đổi có thể cập nhật chậm hơn để nhường băng thông cho LanChat. Không phù hợp phát video/màn hình chơi game tốc độ cao.
- Định dạng tương thích .NET Framework 4.8/MIT của LanChat. Có kiểm thử tự động bằng ảnh tổng hợp cho đường truyền, đồng ý/từ chối, ngắt kết nối, chống giả thiết bị và kích thước 1080p. Các số đo thực tế phụ thuộc hai máy và mạng.

## Xử lý nhanh

- Yêu cầu không bắt đầu: kiểm tra cả hai máy đang mở LanChat, ở cùng mạng trực tiếp, đang dùng bản hỗ trợ và đang chat riêng. Bản cũ vẫn dùng chat/gửi tệp bình thường nhưng không có tính năng này.
- Máy xem đang chờ: nhắc phía chia sẻ kiểm tra hộp yêu cầu và chọn màn hình trước khi bấm **Bắt đầu chia sẻ**.
- Muốn đổi màn hình: dừng phiên và gửi yêu cầu mới. Không chuyển màn hình ngầm giữa phiên.

Xem [hướng dẫn chung](HUONG_DAN_SU_DUNG.md#xem-màn-hình-và-điều-khiển-từ-xa). Khi chưa cần thao tác chuột/phím, ưu tiên **Chỉ xem màn hình**.
