## LanChat 2.2.0

- **Truyền tệp ổn định hơn khi LAN chập chờn:** Định thời theo hoạt động thực của luồng tải, thử đường kết nối khác đã xác thực khi đường ưu tiên chậm. Một máy đang trực tuyến vẫn có thể tạm thời bận hoặc không cung cấp được một tệp.
- **Tải tiếp có kiểm chứng:** Hai máy cùng hỗ trợ tính năng mới có thể tải lại từ phần đã xác minh của tệp tải trực tiếp từ 1 MiB trở lên khi kết nối bị gián đoạn hoặc mở lại LanChat. Dữ liệu từng phần được kiểm tra và giữ có giới hạn; chỉ xuất bản tệp hoàn chỉnh khi SHA-256 khớp. Máy cũ cùng giao thức v4 và truyền qua trung gian vẫn có thể tải theo cách cũ, bắt đầu lại từ đầu.
- **Nhiều tệp, thời gian dài:** Giữ chỗ kết nối cho tin nhắn và tín hiệu trực tuyến, giới hạn phiên truyền đồng thời, lùi nhịp thử lại tự động khi nguồn lỗi và giảm số cập nhật tiến độ giao diện. Khi tin nhắn không còn trong danh sách cần tải, dừng lượt tự tải tương ứng; thao tác nhập/tải thủ công không bị hủy theo.
- **Lưu tệp và chia sẻ thư mục:** Hạn chế sửa bản sao cục bộ trùng lúc, kiểm tra nguồn và nội dung trước khi phục hồi, làm mới giới hạn không hoạt động khi luồng chia sẻ thư mục có tiến triển. Giữ nguyên cơ chế xác thực, quyền chia sẻ và thu hồi.
- **Chờ tệp lớn và tuyến trung gian:** Thời gian chờ phản hồi trực tiếp sau khi gửi yêu cầu tăng theo kích thước tệp (30 giây + số MiB / 8, tối đa 43 phút 10 giây ở giới hạn tệp 20 GiB); việc chuẩn bị nguồn có giới hạn 45 phút. Máy trung gian chuyển tiếp ngay từng phần byte đọc được, không chờ đủ cả bộ đệm; giới hạn không hoạt động vẫn áp dụng.
- **Chia sẻ thư mục và cập nhật qua LAN:** Dành tối đa 2 phút thử dùng lại tệp cục bộ trước khi yêu cầu truyền các tệp còn thiếu; không cần bổ sung thông điệp giao thức cho máy cũ. Với bộ cài cập nhật LAN, thời gian chuẩn bị nguồn tăng theo kích thước (30 giây + số MiB / 8, tối đa 158 giây với 1 GiB), còn giới hạn không hoạt động trong lúc nhận nội dung vẫn là 30 giây. Không thay đổi đường cập nhật Internet.
- **Tương thích và cài đặt:** Giữ Windows 10 x64 từ 1903/Windows 11 x64, .NET Framework 4.8, giao thức v4 và giấy phép MIT. Cài đè bằng cùng tài khoản Windows, không xóa dữ liệu; nâng cấp cả hai máy để dùng đầy đủ khả năng tải tiếp mới.

Các thay đổi truyền tệp được kiểm thử trên Windows với môi trường loopback cô lập; chưa đo thông lượng trên hai PC vật lý. Không sử dụng mạng BitTorrent, tracker công cộng hay chia sẻ ngoài cơ chế LAN hiện có.

## LanChat 2.1.0

- **Tin nhắn và tệp đến sớm hơn:** Sau khi lưu tin, LanChat báo ngay cho máy nhận đang trực tuyến. Tin mới và thông báo tệp đính kèm không phải chờ đồng bộ xong lịch sử; một máy phản hồi chậm không giữ các cuộc trò chuyện khác. Với tệp lớn, nhìn thấy tin đính kèm không có nghĩa là đã tải xong nội dung.
- **Khi mạng chập chờn:** Tín hiệu hiện diện định kỳ (heartbeat) bổ sung cho việc gửi theo sự kiện. Tin còn chờ được lưu để thử lại khi kết nối trở lại, kể cả sau khi mở lại LanChat. Nếu tải tệp bị gián đoạn và còn đường kết nối phù hợp, ứng dụng thử đường khác; không hiển thị tệp tải dở như một bản đã nhận thành công.
- **Điều khiển trong LAN:** Người chia sẻ chấp thuận cho đúng thiết bị và màn hình một lần cho phiên đó. Chuyển ứng dụng thông thường hoặc đổi cuộc chat không tự kết thúc phiên đã thiết lập khi vẫn còn viền báo và cách dừng tại máy chia sẻ. Bấm **Dừng điều khiển** trong chat hoặc ở khay hệ thống, hoặc dùng **Ctrl+Alt+Shift+F10** để kết thúc. Quyền không chuyển sang người khác và không tự cấp lại cho phiên sau. Không cấp quyền quản trị, không điều khiển màn hình khóa, UAC hoặc ứng dụng nâng quyền.
- **Máy chạy bản cũ:** Giữ giao thức v4 cho nhắn tin và trao đổi tệp giữa các phiên bản tương thích. Một máy cũ dùng cùng giao thức không bị chặn chỉ vì khác số phiên bản. Nếu có cảnh báo không tương thích giao thức, hãy cập nhật máy được nêu; cập nhật cả hai đầu để có đầy đủ cải tiến.
- **Cập nhật tại chỗ:** Dùng `LanChat-Setup-Windows-x64.exe` với cùng tài khoản Windows, không cần gỡ bản cũ hoặc xóa hồ sơ, lịch sử và cấu hình mạng. Hỗ trợ Windows 10 x64 từ 1903 và Windows 11 x64 có .NET Framework 4.8; không cần Internet để cài. Nếu chia sẻ bản cập nhật qua LAN, đặt `release_note.md` cạnh bộ cài.

Tính năng điều khiển từ xa vẫn ở mức thử nghiệm; bản này chưa được nghiệm thu trên hai PC vật lý.

## LanChat 2.0.1

- Đưa nút **Dừng điều khiển** vào khung chat và menu biểu tượng LanChat ở khay hệ thống, bỏ nút nổi của chế độ điều khiển. Giữ viền đỏ mảnh 1 pixel và phím dừng Ctrl+Alt+Shift+F10.
- Cải thiện khả năng hiển thị cửa sổ nổi/lớp phủ thông thường mà Windows cho phép chụp trên màn hình đã chọn, kể cả khi đầu vào tạm dừng.
- Làm rõ trạng thái khi chuyển cửa sổ và thông báo về quyền điều khiển. Nếu LanChat đang chạy dưới quyền quản trị, ứng dụng cảnh báo trước khi bắt đầu điều khiển và hướng dẫn dùng **Chỉ xem màn hình** để người tại máy xử lý tác vụ quản trị. Phiên điều khiển không trao quyền quản trị cho máy đối diện.
- Đồng bộ hướng dẫn sử dụng và tiêu chí nghiệm thu theo giao diện hiện tại. Giữ Windows 10 từ 1903/Windows 11 x64, .NET Framework 4.8, giao thức v4 và giấy phép MIT; không bổ sung thư viện.

Bản kiểm thử 2.0.1: chưa phát hành công khai. Cài đặt ngoại tuyến trên Windows được hỗ trợ đã có .NET Framework 4.8. Điều khiển từ xa vẫn cần người chia sẻ chấp thuận và áp dụng giới hạn an toàn Windows; không điều khiển màn hình khóa, màn hình bảo mật hoặc ứng dụng nâng quyền. Cần nghiệm thu trên hai PC vật lý trước khi chốt phát hành.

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
