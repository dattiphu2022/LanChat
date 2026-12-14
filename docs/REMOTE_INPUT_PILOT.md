# LanChat: thử chuột/phím trong hỗ trợ 1:1

Đây là chế độ chỉ thao tác vào ô soạn thảo Notepad được người chia sẻ chọn, tách khỏi [điều khiển cả màn hình đã chọn](REMOTE_DESKTOP_PILOT.md). Mở hộp **Điều khiển từ xa** ở đầu chat riêng, gần **Chọn nhiều** và **Tìm tin**. Không tìm mục thử trong menu **Kết nối**.

Đây là chế độ thử nghiệm, mặc định **tắt** và không lưu lựa chọn sau khi thoát LanChat. Tính năng **Chỉ xem màn hình** hoạt động riêng với giao thức xem cũ.

1. Hai bên mở phiên bản hỗ trợ thử nghiệm trên cùng mạng LAN trực tiếp. Trong chat riêng, chọn **Điều khiển từ xa → Bật thử trong Notepad** ở cả hai máy.
2. Người hỗ trợ chọn **Điều khiển từ xa → Xem và xin thao tác trong Notepad**. Người chia sẻ chọn đúng màn hình và đồng ý chia sẻ như bình thường.
3. Khi hình ảnh đã hiện, người hỗ trợ mới chọn **Xin thao tác**. Ở máy chia sẻ, mở tài liệu thử không nhạy cảm trong Notepad. Chọn **Chọn ô Notepad…** ở thanh trạng thái chia sẻ, rồi trong 5 giây nhấp vào đúng ô soạn thảo muốn cấp quyền. Các bản Notepad hoặc ứng dụng khác không có ô soạn thảo được hỗ trợ sẽ không cấp quyền.
4. Người hỗ trợ có thể nhấp để đặt con trỏ, cuộn, nhập ký tự hoặc dùng phím di chuyển/sửa văn bản trong ô đó. Chức năng không chuyển con trỏ hệ thống, không kéo thả, truyền bảng nhớ tạm, chạy lệnh, dùng phím tắt hay điều khiển ngoài ô đã chọn. Gõ tiếng Việt phụ thuộc bộ gõ ở máy người hỗ trợ, không truyền ký tự điều khiển.
5. Người chia sẻ bấm **Dừng điều khiển** để giữ phiên ở chế độ chỉ xem, hoặc **Dừng chia sẻ** để dừng cả hai. Mất vị trí/khung/focus của ô, đóng ứng dụng, khóa máy, ngắt kết nối hoặc quá hai phút cũng thu hồi quyền; không tự cấp lại trong phiên. Cửa sổ phủ lên ô không nhận thao tác.

Giữ quyền chạy thường, không chạy LanChat hay Notepad dưới quyền quản trị cho bài thử. Không sử dụng pilot với tài liệu thật trước khi kiểm tra trên hai máy. Kiểm thử tự động sử dụng khung và nơi nhận đầu vào giả lập, không chứng minh khả năng tương thích của bản Notepad trên mỗi máy hoặc hiệu năng mạng thực.

## Trước khi mở rộng phạm vi

Cảnh báo NuGet ghi nhận ở bản dùng 10.0.15 là thông tin lịch sử. Mã nguồn hiện tại khai báo System.Text.Json và Microsoft.Bcl.Cryptography 11.0.1. Khi đóng gói lại cần xác minh phụ thuộc đã khôi phục, thông báo giấy phép và kiểm thử .NET Framework 4.8. Kiểm thử giả lập không thay thế kiểm tra với đúng phiên bản Notepad trên hai máy.
