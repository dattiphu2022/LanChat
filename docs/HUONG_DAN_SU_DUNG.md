# Hướng dẫn sử dụng LanChat

**LanChat 2.2.0 · Hướng dẫn theo mã nguồn hiện tại.** Trong ứng dụng, mở **Hướng dẫn bắt đầu → Hướng dẫn sử dụng** để đọc ngoại tuyến. Một bộ cài cùng phiên bản có thể được tạo từ mã cũ hơn; nếu chưa thấy nút mô tả dưới đây, hãy hỏi người cung cấp bộ cài.

[Thiết lập](#cài-đặt-và-kết-nối-lần-đầu) · [Nhắn tin](#nhắn-tin-riêng-và-theo-nhóm) · [Gửi ảnh và tệp](#gửi-ảnh-tệp-và-thư-mục) · [Thư mục luôn chia sẻ](#các-thư-mục-luôn-được-chia-sẻ) · [Hỗ trợ từ xa](#xem-màn-hình-và-điều-khiển-từ-xa) · [Cập nhật](#cập-nhật-và-thoát-ứng-dụng)

![Hội thoại LanChat với giao diện sáng](screenshots/chat.png)

Ảnh được chụp từ giao diện mã nguồn ngày 14/12/2026 với dữ liệu mô phỏng. Bản cài cũ có thể khác đôi chút về hình thức; các thao tác vẫn theo tên nút trong từng mục bên dưới.

| Màn hình | Mở từ |
| --- | --- |
| [Hướng dẫn bắt đầu](screenshots/getting-started.png) | **Hướng dẫn bắt đầu** trên thanh công cụ |
| [Hội thoại ở giao diện tối](screenshots/chat-dark.png) | **Cài đặt → Chung → Giao diện → Tối** |
| [Trung tâm tệp](screenshots/transfer-center.png) | **Tệp** trên thanh công cụ |
| [Thư mục luôn chia sẻ](screenshots/shared-folders.png) | **Thư mục** trên tiêu đề hội thoại riêng |
| [Hỗ trợ từ xa](screenshots/remote-support.png) | **Điều khiển** trên tiêu đề hội thoại riêng |
| [Xem trước mã QR](screenshots/qr-preview.png) | **Chọn nhiều → Xuất QR** trong hội thoại |
| [Cài đặt cập nhật](screenshots/update-settings.png) | **Cài đặt → Cập nhật** |

## Cài đặt và kết nối lần đầu

1. Tải **LanChat-Setup-Windows-x64.exe** từ GitHub Releases hoặc nhận bộ cài nội bộ đã được duyệt. Máy cần Windows 10 từ bản 1903 hoặc Windows 11, bản 64 bit, và .NET Framework 4.8.
2. Mở **Cài đặt**, sửa **Tên** và **Đơn vị**. Tên hiển thị theo thứ tự đơn vị rồi đến tên người dùng.
3. Nếu đã được cấp mã, mở **Mạng chat**, dán mã vào ô **Mã tham gia**, rồi bấm **Thêm mã**. Có thể dán nhiều mã, mỗi mã một dòng.
4. Nếu bắt đầu mạng mới, chọn **Mạng chat → Tạo mạng**. Chọn mạng vừa tạo, mở **Chi tiết → Hiện mã mời tham gia**, sao chép mã và gửi riêng cho những người được phép tham gia.
5. Các máy dùng cùng mã và có đường kết nối đến nhau trong LAN sẽ xuất hiện trong **Danh bạ**. Chọn **Quét tất cả** khi cần tìm lại máy.

Mỗi tab tương ứng với một mạng. Khi gỡ mạng rồi nhập lại đúng mã, LanChat có thể mở lại dữ liệu đã lưu trên máy đó. Bản cài nội bộ có thể được cấp sẵn một mạng mặc định.

## Nhắn tin riêng và theo nhóm

1. Chọn người dùng trong **Danh bạ** hoặc mở tin nhắn từ danh sách hội thoại. Dùng **Ctrl+F** hoặc **Ctrl+K** để tới ô tìm tên người trong **Tin nhắn**.
2. Nhập tin, nhấn **Enter** để gửi hoặc **Shift+Enter** để xuống dòng. Ô nhập tự giãn theo chữ quấn và xuống dòng, tối đa 8 dòng; khi cửa sổ nhỏ hoặc nội dung dài, cuộn trong ô nhập. Tin được lưu trên máy và sẽ tiếp tục gửi khi kết nối trở lại.
3. Để tạo nhóm chat, mở **Nhóm → Nhóm mới**, tích chọn thành viên rồi bấm **Tạo nhóm**.
4. Trong **Nhóm**, chọn nhóm để xem dấu tích cạnh từng thành viên ở cột **Thành viên nhóm**. Bạn cũng có thể mở **Tin nhắn → chọn nhóm → Thông tin → Thành viên**. Ở cả hai nơi, chủ nhóm có thể tích để thêm, bỏ tích để bớt rồi bấm **Lưu thành viên**. Thay đổi thành viên cần đủ số máy điều phối của mạng.

Khi mạng thiếu phiếu và chỉ hai máy kết nối được với nhau, LanChat chọn một máy điều phối. Nếu cả hai máy chạy v1.2.3 trở lên, bạn có thể tạo nhóm mới cho hai người và chat ngay. Việc sửa nhóm đã có vẫn cần đủ phiếu. Khi đủ phiếu và máy tạo nhóm đang kết nối, nhóm mới được ghi vào nhật ký chung để các máy v1.2.2 nhận được.

Từ v1.2.5, các máy thành viên tự đồng bộ lịch sử nhóm sau khi kết nối. Chỉ cần một máy thành viên còn giữ và đọc được lịch sử đang trực tuyến, các thành viên hiện tại có thể nhận lại tin cũ, kể cả khi người gửi gốc đã tắt máy. Danh sách thành viên cần được đồng bộ trước. Dùng v1.2.5 trở lên; nên dùng cùng bản đang được đơn vị triển khai. Tệp và thư mục đính kèm tự tải về khi còn máy giữ bản gốc đang trực tuyến.

Nhấp phải hội thoại để ghim, tắt thông báo hoặc **Xóa hội thoại phía tôi**. Thay đổi này áp dụng trên máy của bạn. Bấm thông báo Windows để mở hội thoại tương ứng.

## Nhắc tên trong nhóm

- Gõ **@**, tìm theo tên có hoặc không dấu rồi chọn từ gợi ý. Đơn vị và tên máy giúp phân biệt người trùng tên. Mũi tên di chuyển; **Enter** chọn gợi ý trước khi gửi; **Esc** đóng gợi ý.
- Chọn **@All** để nhắc tất cả thành viên tại lúc gửi. Mọi thành viên nhóm đều được dùng. Người được nhắc thấy tên mình tô xanh và thông báo **đã nhắc tới bạn**, kể cả khi nhóm đã tắt thông báo; hội thoại có dấu **@** cho lời nhắc chưa đọc.
- Chữ @ tự nhập/dán mà không chọn gợi ý chỉ là văn bản. Sửa vào bên trong tên đã chọn làm mất liên kết; hãy chọn lại từ gợi ý. Email không tạo lời nhắc.
- Bấm thông báo để đến đúng tin. Đang đọc ở cuối hội thoại sẽ không bật toast; sửa tin cập nhật phần tô xanh nhưng không thông báo lần nữa. Các máy cũ vẫn đọc chữ @ nhưng cần v1.2.8 trở lên để nhận thông báo nhắc tên.

## Chuyển tiếp nhiều tin đến nhiều người

- Menu **Chuyển tiếp** mở toàn bộ danh bạ của mạng đang chọn, kể cả người chưa từng nhắn và đang offline. Có tab **Nhóm** để chọn nhóm hiện có. Tích nhiều người/nhóm; tìm theo tên, đơn vị hoặc máy vẫn giữ dấu tích.
- Muốn chuyển tiếp nhiều tin, bấm **Chọn nhiều** trên tiêu đề chat, tích tin rồi bấm **Chuyển tiếp**. Tin gửi theo thứ tự lịch sử. Giới hạn 500 byte chỉ áp dụng cho QR.
- Danh sách kết quả cho biết từng người/từng tin **Đã lưu chờ gửi**, lỗi hoặc đã hủy. Ngoại tuyến có thể chờ gửi; trạng thái này chưa xác nhận người nhận đã nhận. Nếu thiếu khóa, cần người nhận mở LanChat để đồng bộ khóa.
- **Hủy lượt** dừng phần chưa gửi và giữ phần đã lưu. **Thử lại mục chưa gửi** chỉ gửi phần chưa hoàn tất. Bản nháp và hội thoại đang xem được giữ. Chuyển tiếp chữ @ không tạo lời nhắc mới.

## Trả lời và tìm tin cũ

- Bấm biểu tượng dấu trích dẫn trên tin nhắn để trả lời. Bấm biểu tượng trái tim để chọn cảm xúc. Menu chuột phải có thêm các thao tác như sao chép, chuyển tiếp, sửa và thu hồi.
- Khi chọn **Chuyển tiếp** cho tin có ảnh, tệp hoặc thư mục, LanChat chuẩn bị bản gốc trên máy trước khi gửi. Thư mục được kiểm tra cả các tệp bên trong. Có thể bấm **Hủy** nếu quá trình tải mất thời gian. Nội dung chuyển tiếp dùng bản gốc đã nhận, kể cả khi bạn đã chỉnh sửa bản mở trên máy.
- Bấm khung trích dẫn trong tin trả lời để tới tin gốc. Có thể chọn khung bằng bàn phím rồi nhấn **Enter**. Với tin gốc đã thu hồi hoặc bị xóa phía bạn, khung báo trạng thái của tin.
- Bấm **Quay về tin nhắn mới** để trở lại cuối hội thoại. Bản nháp được giữ khi bạn xem tin cũ.
- Khi **Sửa** tin nhắn, bản nháp trước đó được giữ, gồm cả ảnh, tệp và tin đang trả lời. Hủy sửa hoặc lưu sửa thành công sẽ khôi phục bản nháp đó. Nếu gửi lỗi, nội dung vẫn còn để thử lại.
- Bấm **Tìm tin** trong hội thoại. Chọn một kết quả để mở vị trí của tin trong lịch sử.

## Gửi ảnh, tệp và thư mục

- Bấm **Thêm tệp** hoặc **Thêm thư mục** cạnh ô soạn. Nếu thanh soạn đang thu gọn, mở nút **+** để thấy các công cụ này. Bạn cũng có thể kéo ảnh, tệp hoặc thư mục từ Explorer vào ô soạn tin.
- Chọn **Dán ảnh** để lấy ảnh trong bảng nhớ tạm. **Ctrl+V** dán ảnh khi bảng nhớ tạm chỉ có ảnh. Khi có cả chữ và ảnh, **Ctrl+V** dán chữ.
- Chọn **Chụp vùng màn hình (ẩn LanChat)** để chụp nội dung phía sau cửa sổ hoặc **Chụp vùng màn hình (có LanChat)** để giữ cửa sổ trong vùng chụp. Kéo chuột để chọn vùng rồi nhả để chụp. Nhấn **Esc** để hủy.
- Ảnh dán hoặc chụp xuất hiện dưới dạng PNG trong bản nháp. Kiểm tra bản xem trước, gỡ tệp nếu cần, rồi bấm **Gửi**. Mỗi tin có thể đính kèm tối đa 20 mục.
- Khi gửi hoặc nhận tin, LanChat tự tải ảnh, tệp và toàn bộ nội dung thư mục về nền, kể cả khi bạn đang xem hội thoại khác. Bấm tên tệp hoặc thư mục để mở bản đã chuẩn bị trên máy. Nếu máy giữ tệp đang ngoại tuyến, ứng dụng tự thử lại và tiếp tục kiểm tra tệp còn thiếu khi mở lại LanChat.
- Khi **Mở**, **Mở thư mục** hoặc **Lưu về máy** cần thời gian, hộp tiến độ hiển thị các bước chờ, tải, kiểm tra và chuẩn bị. Bạn có thể bấm **Hủy**. Lượt chuẩn bị chung vẫn tiếp tục nếu còn người khác chờ. LanChat thử nguồn khác khi máy nguồn hết thời gian phản hồi.
- Bấm ảnh trong tin nhắn để xem lớn. Dùng phím mũi tên để chuyển ảnh, cuộn chuột để phóng to và nhấn **Esc** để đóng.

**Thấy người gửi trực tuyến nhưng tệp chưa về?** Chấm trực tuyến báo máy còn liên lạc, không bảo đảm máy đó còn giữ bản tệp nguyên vẹn. Với tệp lớn, máy nguồn cần đọc kiểm tra trước khi số byte bắt đầu tăng. Hãy xem mục **Tệp** để biết đang kết nối, đang tải hay đang kiểm tra.

Nếu mạng chập chờn, LanChat tự thử đường kết nối khác đã biết. Khi đường truyền thực sự đứt, phần tệp chưa hoàn chỉnh không được dùng: lần thử kế tiếp tải lại **riêng tệp đó từ đầu**, không tải lại những tệp đã hoàn tất. Nếu vẫn không được, hãy mở LanChat trên máy còn giữ bản gốc hoặc máy đã tải thành công. Cập nhật cả hai đầu để cùng hưởng cải tiến, đặc biệt khi truyền tệp lớn trong thời gian dài.

Khi danh sách nội dung thư mục đã có trên máy và được xác minh, trung tâm truyền hiển thị tổng dung lượng và số tệp. Dấu **—** nghĩa là chưa xác định. Đóng trung tâm truyền vẫn cho phép tải nền tiếp tục.

## Các thư mục luôn được chia sẻ

Dùng mục này nếu muốn người đang chat riêng mở bản mới nhất của cùng một thư mục nhiều lần. **Thêm thư mục** ở ô soạn vẫn là gửi một bản của thư mục trong tin nhắn, không cấp quyền xem các thay đổi về sau.

1. Người chia sẻ mở chat riêng với đúng người nhận. Trên đầu khung chat, cạnh **Chọn nhiều** và **Tìm tin**, bấm **Các thư mục luôn được chia sẻ**. Bấm **Chia sẻ thư mục**, chọn thư mục nguồn và chỉ cấp quyền cho người cần dùng. Hộp này có thể đóng mà không ảnh hưởng đến chat.
2. Người nhận mở cùng mục, chọn thư mục và bấm **Mở**. LanChat kiểm tra với máy chia sẻ và cập nhật cây tệp vào bản sao chỉ đọc trên máy nhận trước khi mở. LanChat không đồng bộ theo thời gian thực: để lấy thay đổi mới, bấm **Mở** lại trong LanChat.
3. **Ghim** đặt thư mục lên đầu danh sách trong hộp chia sẻ; biểu tượng trên đầu chat báo khi có ghim. **Bỏ ghim** đưa về thứ tự thường. Ghim chỉ ảnh hưởng máy này, không thay đổi quyền.
4. Nếu máy chia sẻ ngoại tuyến hoặc cập nhật thất bại, LanChat báo rõ mốc bản tải gần nhất và tình trạng kiểm tra. Có thể mở bản đã xác minh nếu còn; nếu LanChat cảnh báo bản chưa thể xác minh, đừng dùng bản đó để đối chiếu dữ liệu mới. **Dọn bản tải** chỉ dọn bản sao trên máy nhận, không xóa thư mục nguồn hay bỏ quyền.
5. Chủ thư mục bấm **Ngừng chia sẻ** để thu hồi quyền. Khi nhận được thu hồi, LanChat chặn mở từ chat và cố gắng dọn bản tải. Bản sao đã chép ra ngoài LanChat không thể thu hồi; phía nhận mất kết nối có thể chưa nhận thông báo ngay.

Người nhận không có quyền sửa thư mục trên máy chia sẻ. Nếu cần chỉnh tài liệu, hãy làm trên một bản sao riêng và gửi lại bằng tin nhắn.

## Xem màn hình và điều khiển từ xa

Hai máy phải mở LanChat, cùng mạng IPv4 nội bộ trực tiếp, dùng bản có hỗ trợ và đã xác minh đúng thiết bị. Trong chat riêng, mở **Điều khiển từ xa** cạnh **Chọn nhiều** và **Tìm tin**. Không có mục điều khiển thử trong menu **Kết nối**. Hộp điều khiển có thể đóng mà vẫn tiếp tục chat.

- **Chỉ xem màn hình**: Người hỗ trợ bấm nút này. Người đang cần hỗ trợ chọn màn hình, bấm **Bắt đầu chia sẻ** hoặc **Từ chối**. Chỉ chia sẻ hình ảnh của một màn hình; máy xem không gửi được chuột, bàn phím hoặc bảng nhớ tạm. Đây là lựa chọn nên dùng khi bạn chỉ cần chỉ dẫn.
- **Điều khiển máy khác**: Ở máy cần hỗ trợ, tích **Cho phép điều khiển**, đọc và chấp nhận nhắc bật thử nếu có, rồi chọn màn hình, thời lượng và mật khẩu nếu cần. Bấm **Cho phép** là đồng ý cho một yêu cầu của đúng thiết bị đã xác minh trong 2 phút chờ; nút trên đầu chat nhấp nháy để nhắc bạn đang mở quyền.
- Người hỗ trợ bấm **Điều khiển máy khác** và nhập mật khẩu nếu máy kia yêu cầu. Nếu đúng thiết bị, đúng mật khẩu (nếu có) và màn hình đã chọn không thay đổi, phiên bắt đầu mà không hỏi Cho phép/Từ chối lần nữa. Nên đóng nội dung riêng tư trước khi cấp quyền; bỏ tích để hủy yêu cầu đang chờ.
- Trong cửa sổ xem, bấm vào vùng hình để thao tác. **Toàn màn hình** hoặc **Ctrl+Shift+F11** để đổi chế độ; **Mở chat** mở khung nhắn với đúng người đang hỗ trợ mà không gửi phím gõ sang máy kia.
- Máy được điều khiển có viền đỏ mảnh 1 pixel vật lý ở màn hình đã chọn. Bấm **Dừng điều khiển** trong khung chat, bấm chuột phải biểu tượng LanChat ở khay → **Dừng điều khiển**, hoặc nhấn **Ctrl+Alt+Shift+F10** để dừng ngay. Khi phiên đã hoạt động, X để ẩn cửa sổ chính xuống khay hệ thống không dừng phiên của máy chia sẻ nếu viền cảnh báo và lối dừng ở khay còn hoạt động. Đổi hội thoại hoặc chuyển tab mạng không kết thúc phiên đã thiết lập nếu máy chia sẻ còn viền cảnh báo và lối dừng ở khay; quyền vẫn gắn với thiết bị và màn hình ban đầu. Thoát LanChat thực sự, mất điều kiện an toàn, hết thời lượng hoặc khóa máy sẽ kết thúc phiên và bỏ tích. **24 giờ** giữ thời lượng của phiên đã cấp quyền trong tối đa một ngày kể từ lúc bắt đầu. **Không giới hạn** chỉ bỏ hẹn giờ; cả hai không bỏ điều kiện dừng an toàn (nhất là khóa Windows/thoát/dừng) và không cho phép tự bật lại quyền sau khi phiên kết thúc.
- Mật khẩu lưu chỉ dùng với đúng thiết bị đã xác minh. Trong hộp chọn mật khẩu, dùng **Đặt và lưu cho riêng người này**, **Dùng mật khẩu đã lưu** hoặc **Xóa mật khẩu đã lưu**. Mật khẩu lưu không tự bật điều khiển; người ở máy chia sẻ vẫn cấp quyền một lần cho từng phiên.
- Nếu đang điều khiển và rớt mạng ngắn, **Đang kết nối lại** tự thử xác thực lại kết nối đúng phiên trong tối đa 60 giây, không cộng thêm thời gian điều khiển và không gửi lại phím/chuột cũ. Nếu không nối lại được, hoặc chỉ đang **Chỉ xem màn hình**, kết nối lại LAN rồi gửi yêu cầu mới.
- Gián đoạn LAN ngắn và việc chuyển/đóng cửa sổ thông thường trong phiên đã được duyệt không cần xác nhận lại. LanChat bỏ thao tác cũ và chỉ nhận thao tác mới trên hình ảnh mới. Nếu desktop Windows thông thường mất focus sau khi đóng ứng dụng, có thể bấm chuột trái để lấy lại focus trên desktop đã xác minh; không gửi phím khi chưa có cửa sổ phù hợp. Nếu Windows hoặc phần mềm bảo mật từ chối thao tác, nhờ người ở máy chia sẻ xử lý tại chỗ. Với cảnh báo chứng chỉ HTTPS, cần kiểm tra chứng chỉ và chuỗi tin cậy qua bộ phận quản trị được phép, không bỏ qua cảnh báo. Khi LanChat hiện **Tiếp tục chia sẻ**, người tại máy đó bấm để trở lại. LanChat không điều khiển màn hình khóa, UAC/màn hình bảo mật hoặc ứng dụng nâng quyền, không đồng bộ clipboard, không kéo tệp giữa hai máy và không gửi Ctrl+Alt+Del.

**Bật thử trong Notepad** là một chế độ riêng để thử thao tác trong một ô soạn thảo Notepad được chọn, không phải cấp quyền toàn màn hình. Nếu mới dùng, hãy bắt đầu bằng **Chỉ xem màn hình**; chỉ bật điều khiển khi thực sự cần và có người trực tại máy chia sẻ.

## Lưu đính kèm và mở lại bản đã sửa

- **Mở** dùng ứng dụng mặc định của Windows cho tài liệu và ảnh. Bấm vào ảnh trong tin nhắn để xem ảnh gốc trong LanChat.
- **Mở thư mục** nằm giữa **Mở** và **Lưu về máy**. Với tệp và ảnh, nút này mở thư mục chứa bản đang làm việc trong File Explorer. Với một thư mục đính kèm, nút này mở chính thư mục đó.
- Với tệp thực thi, tập lệnh và bộ cài như `.exe`, `.cmd`, `.bat` và `.msi`, bấm **Mở** hoặc bấm tên tệp sẽ mở thư mục chứa tệp. Bạn tự chạy tệp trong File Explorer. LanChat kiểm tra phần mở rộng của cả tên gốc và tên đang lưu trên máy.
- **Lưu về máy** lưu bản đang làm việc, gồm các chỉnh sửa bằng Word, Excel hoặc trình sửa ảnh. Tệp dùng hộp thoại chọn tên và nơi lưu, giữ đầy đủ tên nhiều dấu chấm như **abc.z.exe**. Chấp nhận tên gợi ý sẽ giữ nguyên đuôi; Windows hỏi trước khi ghi đè. Thư mục dùng hộp thoại chọn nơi lưu, rồi giữ nguyên thư mục con và nội dung đang làm việc. Dòng trạng thái và tooltip hiển thị vị trí đã lưu.
- Lần lưu đầu chuyển bản làm việc của LanChat ra vị trí đã chọn. Nếu lưu tiếp sang nơi khác, ứng dụng tạo bản sao mới và giữ bản đã lưu trước. Từ đó, **Mở** luôn dùng vị trí mới nhất, kể cả khi khởi động lại. Đóng tệp trong ứng dụng khác nếu Windows báo tệp đang bận, rồi thử lưu lại.
- Với tin có nhiều đính kèm, mở menu **… → Lưu tất cả đính kèm của tin…**. Chỉ chọn thư mục một lần cho cả ảnh, tệp và thư mục của tin đó. Trong khung xem ảnh, menu **… → Lưu tất cả ảnh của tin…** chỉ lưu ảnh cùng tin với ảnh đang chọn. Các thao tác tương ứng cũng có ở bảng **Thông tin hội thoại** và cửa sổ xem tệp.
- Lưu hàng loạt tự thêm `(2)`, `(3)` nếu trùng tên; nếu đích đúng là bản đang dùng thì giữ nguyên. Có thể **Hủy** trong cửa sổ tiến độ. Những mục đã lưu được giữ; lỗi một mục không ngăn các mục còn lại. Cửa sổ kết quả ghi rõ vị trí hoặc lỗi của từng mục. Lưu không tự mở tệp.
- Nếu bản đã lưu bị mất hoặc ổ đĩa chưa kết nối, chọn **Tìm lại tệp/thư mục…**, **Tạo lại từ bản gốc** hoặc **Hủy**. Tìm lại giữ các chỉnh sửa của bản bạn chọn. Tạo lại chỉ lấy nội dung gốc trong tin nhắn và không thể phục hồi chỉnh sửa cục bộ đã mất. Ứng dụng giữ vị trí cũ cho đến khi bạn chọn cách xử lý.
- Bản gốc dùng để đồng bộ, chuyển tiếp và xem ảnh trong chat được giữ riêng. Muốn chia sẻ nội dung đã sửa, đính kèm lại tệp thành tin mới. Khi sao lưu dữ liệu, sao lưu thêm các bản làm việc đã lưu bên ngoài thư mục LanChat.

## Chọn nhiều tin và xuất QR

1. Bấm **Chọn nhiều** trên tiêu đề chat. Tích checkbox của các tin cần chia sẻ. Tin đã thu hồi có checkbox bị khóa.
2. **Chọn tất cả** chọn các tin trong phần lịch sử đang hiển thị; tải thêm tin cũ nếu cần. **Bỏ chọn** xóa lựa chọn và giữ chế độ. **Hủy chọn** hoặc **Esc** thoát chế độ; bản nháp được giữ. Chuyển hội thoại sẽ hủy lựa chọn.
3. Dòng trạng thái hiển thị số tin và dung lượng UTF-8, tối đa **500 byte**, gồm cả dấu phân cách. Khi vượt giới hạn, **Xuất QR** bị khóa; bỏ chọn bớt tin để tiếp tục. Ứng dụng không tự cắt hoặc thay đổi nội dung.
4. Bấm **Xuất QR** để xem mã và văn bản sẽ chia sẻ. Văn bản ghép theo thời gian tăng dần bằng hai dấu xuống dòng LF, không thêm metadata. QR dùng Plain Text UTF-8, sửa lỗi M, tối đa Version 18, không có BOM.
5. Chọn **Xuất PNG…**, nhập nơi lưu và tên tệp. Hộp thoại Windows hỏi trước khi ghi đè. Không tự mở hay gửi ảnh QR ra ngoài. Tạo và xuất QR hoàn toàn trên máy, không dùng dịch vụ bên ngoài.

## Cập nhật và thoát ứng dụng

Mở **Cài đặt → Cập nhật**. Chọn nguồn rồi bấm **Lưu cấu hình** để áp dụng cho toàn ứng dụng.

- **Online — GitHub** cần Internet. Tự kiểm tra tối đa một lần trong 24 giờ; có thể bấm kiểm tra thủ công.
- **Máy trong LAN** hoạt động offline. Chọn mạng chat đang kết nối, rồi chọn **Tên · Đơn vị · Tên máy**. Nếu chưa thấy máy, quét mạng hoặc bật **Nhập IP và cổng (nâng cao)**, nhập IPv4 và cổng TCP của máy nguồn. Bấm **Kiểm tra kết nối máy nguồn** trước khi lưu. LanChat ghi nhớ định danh máy và khóa đã ghim, nên trùng tên không làm chọn nhầm máy. Nếu IP đổi, ứng dụng ưu tiên địa chỉ mới đã tìm thấy của cùng máy. Nếu nguồn chưa bật chia sẻ, chưa hỗ trợ tính năng hoặc không kết nối được, giữ cấu hình và thử lại sau.
- **Bộ cài trên máy này** dùng EXE bộ cài LanChat đã có. Chọn tệp để kiểm tra thông tin sản phẩm, phiên bản và dung lượng. LanChat tạo bản riêng, giữ nguyên tệp bạn chọn; chỉ cho cài phiên bản mới hơn máy đang dùng.

Muốn một máy cung cấp cập nhật cho các máy khác, bật **Máy này cung cấp cập nhật qua LAN**, chọn bộ cài và tích các mạng được phép nhận. Khi bật, mạng đang sử dụng được chọn sẵn để bạn xác nhận. Chia sẻ mặc định tắt và độc lập với nguồn cập nhật: máy nguồn có thể kiểm tra GitHub hoặc tự cài gói trên máy này. Gói bằng phiên bản máy nguồn vẫn chia sẻ được cho máy cũ hơn. Giữ LanChat và mạng được chọn đang chạy; chỉ các máy cùng mạng chat mới nhận được bộ cài. Cả hai máy cần phiên bản hỗ trợ cập nhật LAN; máy v1.2.6 trở về trước cần cài bản mới bằng EXE hoặc GitHub trước.

Máy nhận tin cậy bộ cài do máy nguồn đã chọn cung cấp. Chữ ký thiết bị xác minh đúng máy nguồn, còn SHA-256 kiểm tra tệp truyền nguyên vẹn; chúng không xác nhận bộ cài có nguồn gốc GitHub. Tối đa bốn máy tải cùng lúc. Khi thay bộ cài, lượt tải đang chạy tiếp tục dùng bản cũ; lượt chưa bắt đầu cần kiểm tra lại. Máy nguồn phải chờ tải xong trước khi tự cài hoặc thoát. Khi đang kiểm tra, tải hoặc xác minh, hoàn tất/hủy tác vụ trước khi lưu thay đổi nguồn.

1. LanChat tự kiểm tra cập nhật khi khởi động và tiếp tục kiểm tra trong lúc chạy. Khi có bản mới hơn, ứng dụng tự tải nền. Nút **Có bản cập nhật** trên thanh công cụ mở thẳng tab **Cập nhật** và thu gọn thành biểu tượng tải xuống ở cửa sổ hẹp. Chọn **Kiểm tra ngay** trong tab để kiểm tra thủ công.
2. Bạn có thể đóng Cài đặt để tiếp tục chat trong lúc tải nền, hoặc chọn **Hủy tải**. Mở lại tab **Cập nhật** để xem tiến độ hiện tại. Nếu tải lỗi hoặc đã hủy, chọn **Tải lại**.
3. Tải xong, LanChat kiểm tra kích thước và SHA-256 rồi chờ bạn chọn **Cài đặt ngay**. Hoàn tất hoặc hủy tác vụ đang chạy, xử lý bản nháp theo lời nhắc để tiếp tục. Ứng dụng xác minh lại bộ cài trước khi thoát để cài đặt.
4. Mở lại tab **Cập nhật** sau khi cài để đối chiếu phiên bản. Có thể cài thủ công EXE từ GitHub Releases bằng cùng tài khoản Windows đang dùng LanChat.

LAN và bộ cài cục bộ được kiểm tra mỗi phút, khi khởi động, sau khi áp dụng cấu hình hoặc khi bấm kiểm tra. GitHub được kiểm tra tự động tối đa một lần trong 24 giờ. Bộ cài đã tải và xác minh vẫn có thể cài khi nguồn ngoại tuyến. Ứng dụng chỉ cài khi bạn nhấn **Cài đặt ngay** và giữ nguyên nguồn cập nhật đã chọn. Nhắn tin và truyền tệp giữa những máy đã kết nối sử dụng mạng nội bộ. Nút **X** hoặc **Thu nhỏ** đưa ứng dụng xuống khay hệ thống. Nhấp đúp biểu tượng để mở lại hoặc nhấp phải rồi chọn **Thoát LanChat**.

Các hộp thoại có nút **Hủy/Đóng** và hỗ trợ **Esc**. Khi có tác vụ ghi đang chạy, chờ hoàn tất trước khi đóng. Ứng dụng hỏi trước khi bỏ nội dung chưa lưu; bản nháp chỉ được giữ trong phiên làm việc hiện tại. Nếu bấm thông báo tin nhắn lúc đang mở hộp thoại, LanChat đưa hộp thoại lên trước và chuyển tới tin nhắn sau khi bạn đóng hộp thoại đó.

Bản đóng gói lại mà vẫn mang cùng số phiên bản không xuất hiện như bản cập nhật mới. Nếu người phụ trách cấp bộ cài thử cùng phiên bản, hãy dùng EXE đã được duyệt sau khi chọn **Thoát LanChat** ở khay hệ thống. Không dùng bộ cài thử để chia sẻ cập nhật chung.

## Khi không thấy máy hoặc cần sao lưu

- Kiểm tra các máy đang chọn đúng tab mạng và có cùng mã. Máy tạo mạng nên mở LanChat trong lần kết nối đầu tiên.
- Bấm **Quét tất cả**. Nếu vẫn chưa tìm thấy, kiểm tra các máy mở LanChat, chọn cùng mã mạng và cùng mạng LAN, quyền tường lửa trên mạng tin cậy và cài đặt cô lập thiết bị của Wi-Fi.
- **Ngoại tuyến** nghĩa là LanChat chưa xác nhận được liên lạc với đúng máy kia, không nhất thiết máy kia đã tắt. Ứng dụng tự kiểm tra và cập nhật trở lại khi liên lạc được; lịch sử chat vẫn còn. Dùng **Kết nối → Xem chẩn đoán** nếu trạng thái kéo dài; không cần xóa mạng hoặc nhập lại mã chỉ vì gián đoạn.
- Khi sao lưu, chọn **Thoát LanChat** từ khay hệ thống rồi chép cả thư mục `%LOCALAPPDATA%\LanChat\Data` vào vị trí an toàn. Bản sao lưu có thể chứa dữ liệu chat đã giải mã. Khóa thiết bị gắn với tài khoản Windows hiện tại.


## Bố cục thích ứng và tùy chỉnh hiển thị

Bấm **Giới thiệu** hoặc **Hướng dẫn bắt đầu** ngay trên thanh công cụ.

- Cửa sổ hẹp hiển thị riêng danh sách hoặc nội dung chat. Chọn hội thoại để mở; dùng mũi tên quay lại hoặc **Alt+Trái** để về danh sách. Bản nháp được giữ khi đổi kích thước.
- Danh sách có **Tất cả / Chưa đọc / @ Tôi / Đã ghim**. Từ khóa tìm tên và bộ lọc được giữ khi dữ liệu cập nhật.
- Khi thanh soạn thu gọn, nút **+** mở các công cụ gửi ảnh và tệp. **Enter** gửi, **Shift+Enter** xuống dòng, **Ctrl+V** dán, **Esc** hủy trả lời hoặc sửa tin.
- **Tệp** mở trung tâm theo dõi của mạng hiện tại. Trong thông tin hội thoại, chọn một tệp rồi mở **Tùy chọn tệp đính kèm → Xem tiến độ truyền** để đến dòng tương ứng. Trong Trung tâm tệp, chọn **Về tin nhắn gốc** để quay về tin đính kèm. Đóng trung tâm vẫn tiếp tục tải nền.
- **Ctrl+F** hoặc **Ctrl+K** đưa con trỏ vào ô tìm hội thoại. Trong **Tìm tin**, bấm **Tìm trong toàn bộ lịch sử…** để dùng lại từ khóa trong phạm vi lịch sử được phép truy cập của mạng hiện tại. Chọn một kết quả để đến đúng tin.
- Mở menu của một tin rồi chọn **Chọn nhiều** để đánh dấu tin đó trước. Dùng thanh chọn để **Chuyển tiếp** hoặc **Xuất QR**.
- Menu **Kết nối** ở cuối cửa sổ cho phép quét mạng hiện tại. Nếu quét lỗi hoặc chưa thấy máy, chọn **Xem chẩn đoán** ngay tại thanh trạng thái. **Quét tất cả** trên thanh công cụ áp dụng cho mọi mạng đang mở. Khi cần khôi phục mạng mặc định, mở **Mạng chat → Khôi phục mạng mặc định**.
- **Cài đặt** cho đổi cỡ chữ tin nhắn (10/11/12/14 pt), mật độ (Gọn/Tiêu chuẩn/Thoải mái), giao diện (Sáng/Tối/Theo Windows) và ẩn nội dung trên thông báo. Các thay đổi áp dụng khi lưu và chỉ lưu trên máy này. Một số thành phần do Windows vẽ, như thanh tiêu đề, thanh cuộn và hộp thoại hệ thống, có thể giữ màu hệ thống.
- Bật **Tiết kiệm tài nguyên hệ thống** để LanChat dùng một bộ xử lý logic khi Windows cho phép. Ứng dụng làm mới ít thường xuyên hơn, dùng ảnh tĩnh cho gợi ý GIF và chỉ tải ảnh trong lịch sử khi bạn mở. Trong từng mạng, quét mạng, đồng bộ và tải tệp tự động giảm số tác vụ chạy song song nên có thể mất nhiều thời gian hơn. Thay đổi có hiệu lực khi bấm **Lưu**. Tắt tùy chọn để khôi phục giới hạn CPU ban đầu.
- Cửa sổ QR có **Sao chép văn bản**, giữ nguyên cả xuống dòng và Unicode; **Xuất PNG** vẫn tuân thủ giới hạn 500 byte UTF-8.
- Hướng dẫn bắt đầu dùng lại các màn hình hồ sơ và mạng hiện có. Có thể chọn **Để sau** và mở lại từ thanh công cụ hoặc menu khay hệ thống.


### Tải tiếp khi mạng chập chờn

Với tệp từ 1 MiB, nếu máy nhận và máy cấp bản sao đều hỗ trợ, LanChat giữ từng mảnh đã kiểm tra trong vùng tạm riêng. Ví dụ, nếu mạng đứt giữa mảnh thứ 11, mười mảnh đầu đã nhận đúng có thể được dùng tiếp. Khi mạng trở lại, bạn có thể bấm tải lại hoặc để hàng đợi tiếp tục. Nút hủy dừng thao tác hiện tại; phần hợp lệ vẫn có thể được dùng ở lần tải sau. Không xuất hiện tệp đích trước khi đủ số byte và khớp SHA-256 của tệp trong tin nhắn.

- Máy cũ, tệp nhỏ, hoặc khi phải tải qua máy trung gian vẫn dùng giao thức tải nguyên tệp cũ. Không cần nâng cấp cả mạng cùng lúc.
- LanChat giữ tối đa 32 lượt tải dở với tổng dung lượng dự trù 24 GiB; gặp giới hạn vẫn có thể tải nguyên tệp nếu ổ đĩa đủ chỗ. Phần tải dở không hoạt động quá 7 ngày được dọn khi phát sinh lượt tải tiếp sau đó. Khi ứng dụng tắt đột ngột, một vài MiB cuối chưa ghi mốc có thể phải tải lại.
- Tệp lớn có thể cần thời gian chuẩn bị tại máy gửi trước khi nhận byte đầu tiên. LanChat chờ theo kích thước thay vì bỏ cuộc sau cùng một khoảng thời gian cho mọi tệp. Ở mức tệp tối đa 20 GiB, thời hạn chờ phản hồi trực tiếp sau yêu cầu là 43 phút 10 giây; thời hạn chuẩn bị phía nguồn tối đa 45 phút. Khi tải qua trung gian, dữ liệu đọc được chuyển tiếp ngay mà không chờ đầy bộ đệm.
- Khi tải thư mục, LanChat dành tối đa 2 phút để thử đối chiếu và dùng lại các tệp cục bộ; sau đó tải các tệp còn thiếu từ nguồn có quyền chia sẻ. Với cập nhật qua LAN, thời gian chuẩn bị nguồn tăng theo kích thước bộ cài (tối đa 158 giây với 1 GiB), thời gian chờ không có byte mới trong lúc nhận vẫn là 30 giây.
- Đây là truyền nội bộ giữa các máy LanChat đã biết, không dùng tracker hoặc chia sẻ lên mạng torrent công cộng.
