## LanChat 2.0.0

- Làm mới giao diện WinForms sáng/tối: giữ bố cục quen thuộc, bo góc nút, phân biệt trạng thái hover/nhấn/vô hiệu hóa, đồng bộ menu, tab, ô nhập và màu thanh trạng thái.
- Hỗ trợ xem màn hình và điều khiển từ xa 1:1 trong LAN, sau khi người đối diện cho phép. Chọn màn hình và cấp quyền một lần cho đúng thiết bị, không cần xác nhận lặp. Giữ phiên đang hoạt động khi máy chia sẻ ẩn cửa sổ chính xuống khay; có thời hạn phiên, mật khẩu, toàn màn hình, khung chat và nút dừng nổi; giữ giới hạn Windows đối với màn hình bảo mật và ứng dụng nâng quyền.
- Khi kết nối điều khiển rớt ngắn không do người dùng dừng, ứng dụng có thể thử xác thực lại kết nối đúng phiên trong tối đa 60 giây, không yêu cầu xác nhận lại chỉ vì rớt LAN. Nút nổi Dừng điều khiển được thu gọn. Giảm gián đoạn khi chuyển/đóng cửa sổ thông thường, hỗ trợ lấy lại focus bằng chuột trái trên desktop thông thường đã xác minh, không hiện yêu cầu xác nhận thừa; bổ sung mốc phiên 24 giờ. Khắc phục các trường hợp trạng thái/hình ảnh đến trễ hoặc đổi grant làm giữ nút chuột cũ ở máy xem. Tạm dừng đầu vào khi desktop không an toàn, dừng khi hết hạn, khóa Windows hoặc thu hồi quyền.
- Cải thiện xác định trực tuyến theo đúng thiết bị; tự cập nhật hiện diện khi kết nối hồi phục, không xóa danh bạ và lịch sử.
- Thư mục luôn chia sẻ vẫn ánh xạ một chiều và làm mới khi mở; hai mục Thư mục và Điều khiển nằm trong hộp riêng tại tiêu đề chat.
- Cập nhật hướng dẫn sử dụng và ảnh minh họa, giữ .NET Framework 4.8, Windows 10/11 x64, giao thức v4 và giấy phép MIT.

Bản 2.0.0 phát hành chính thức. Điều khiển từ xa vẫn là tính năng thử nghiệm có chấp thuận tại máy chia sẻ; không hỗ trợ đăng nhập hoặc thao tác màn hình khóa/bảo mật. Nên kiểm tra trên hai máy thật theo hướng dẫn nghiệm thu trước khi sử dụng thường xuyên.
## LanChat 1.2.18

- Thêm mục **Các thư mục luôn được chia sẻ** trong chat riêng. Người nhận bấm **Mở** để tải cây thư mục mới nhất vào bản sao chỉ đọc trên máy mình. Thao tác trên bản sao không ghi vào thư mục nguồn.
- Ghim hoặc bỏ ghim thư mục ngay trong hộp chia sẻ. Thư mục ghim lên đầu danh sách; trạng thái ghim được lưu trên máy của người dùng và không đổi quyền chia sẻ.
- Khi máy gửi ngoại tuyến hoặc cập nhật lỗi, LanChat giữ bản tải thành công gần nhất, hiển thị mốc cập nhật và cảnh báo nếu bản cục bộ đã thay đổi hoặc chưa xác minh được.
- Khi nhận thông báo thu hồi, LanChat chặn mở lại qua cuộc chat và thử dọn bản tải trên máy nhận. Bản sao đã chép ra ngoài LanChat không bị thu hồi.

## LanChat 1.2.17

- Xem nội dung bản phát hành trong Cài đặt → Cập nhật, kể cả khi nhận bản cập nhật qua LAN.
- Danh bạ khi chuyển tiếp tin nhắn được xếp theo tên Đơn vị rồi theo tên cá nhân.
- Đồng bộ lịch sử nhóm ưu tiên khôi phục tin nhắn còn thiếu và gửi tin mới, biểu cảm giữa các trang lịch sử.
