# Đo độ phủ và rà soát headless LanChat

## Chạy lại

Trên Windows với PowerShell 7, .NET Framework 4.8 và các gói NuGet đã được restore trước:

~~~powershell
.\scripts\Test-HeadlessCoverage.ps1 -TestThreads 1
~~~

- Dùng cùng số luồng và cùng danh sách `scripts/LanChat.Headless.Tests.txt` cho hai lần đo so sánh. Mỗi dòng là một phương thức đã rà soát; một theory có thể chạy nhiều bộ dữ liệu. Không tự động đưa phương thức mới vào danh sách.
- `-ListOnly` chỉ dựng và khám phá test, không thực thi test. Có thể truyền `-SourceRoot <snapshot>` cho một bản sao nguồn đã lưu (cần có cùng fixture an toàn trong `tests/LanChat.Tests/NodeFixture.cs`).
- Trình chạy dùng cache NuGet sẵn có, cố định Coverlet collector 6.0.4 và không tải gói qua Internet. Không ký, xuất bộ cài hay chạy ứng dụng WinForms.
- Không sửa nguồn sản phẩm đang làm việc. Trình chạy chụp một bản sao mới dưới Temp, ghi manifest SHA-256, chỉ vá **bản sao** để dịch vụ TCP/UDP lắng nghe loopback, không phát broadcast LAN và từ chối kết nối không phải loopback. Fixture test không lấy danh sách card mạng thật trong phiên này. Riêng biến `LANCHAT_HEADLESS_ISOLATED=1` **không** đủ để cô lập TCP/UDP khi chạy ngoài trình chạy.
- Mỗi phiên dùng thư mục dữ liệu giả riêng trong Temp; báo cáo và log được để lại để đối chiếu cả khi thất bại. Trình chạy không tự xóa dữ liệu, không tác động app/DB đã cài và không thay đổi firewall.

## Đọc kết quả

- `discovered.txt` là số test khám phá được, không phải số test đã chạy. `Headless.trx` ghi chính xác passed/fail/skip của profile; báo cáo thực tế có thể thấp hơn bộ test đầy đủ.
- `coverage-summary.csv` ghi tử số/mẫu số line và branch của từng assembly có mặt trong report. `uncovered-by-class.csv` giúp chọn phần cần kiểm tra thêm. Giữ cả Cobertura/JSON gốc để kiểm chứng. Assembly không được Coverlet báo cáo không được tính như đã kiểm hết.
- Các loại test bị loại khỏi profile: khởi chạy hoặc điều khiển giao diện Windows, chụp bằng chứng desktop/screen, thao tác Clipboard/remote-input thực, tình huống cố ý truy cập ngoài dữ liệu thử hoặc phụ thuộc môi trường host. Những ca đã kiểm với loopback không chứng minh hoạt động trên NIC, firewall hay mạng LAN vật lý. Không suy diễn coverage thành phần trăm tính năng “đúng”.

## Ghi nhận lần rà soát

Hồ sơ so sánh dùng đúng 148 phương thức đã rà soát và một luồng mỗi phiên. Danh sách khám phá trước thay đổi là 416 dòng test; sau thay đổi là 429. Trong đó 188 và 201 dòng tương ứng khớp hồ sơ; 228 dòng không được chạy theo hồ sơ headless, không tính chúng là đạt hoặc đã kiểm.

Chạy thăm dò bản nền trước khi giới hạn tải xUnit: **185 đạt, 3 lỗi** trong 188 dòng thực thi. Coverlet ghi nhận **4.967/6.824 dòng (72,78%)**, **3.385/5.803 nhánh (58,33%)** trên 4 assembly báo cáo: `LanChat.Application.dll`, `LanChat.Domain.dll`, `LanChat.Infrastructure.dll` và `LanChat.Signing.exe`. **Không đo được `LanChat.WinForms.exe` trong báo cáo Coverlet này**; không lấy kết quả test logic giao diện làm số đo giao diện Windows. Đây là lần thăm dò, không phải phép so sánh chuẩn 1 luồng.

Dùng `scripts/Read-HeadlessCoverage.ps1 -ResultsPath <thư mục r>` để tạo bảng chính xác từ JSON Coverlet. Bảng nhánh dùng JSON gốc vì Cobertura có thể gộp nhiều nhánh trên cùng dòng.

### So sánh cùng hồ sơ Coverlet

Hai phiên chạy x64 .NET Framework 4.8, Release, với cùng allowlist và một luồng xUnit. Bản nền: **188/188 đạt** (4 phút 51 giây); bản sau sửa: **201/201 đạt** (4 phút 41 giây). Cả hai có 0 thất bại, 0 bỏ qua trong TRX. Đây là thời gian chạy quan sát được, không phải benchmark hiệu năng. Ba lỗi của lần chạy thăm dò song song bên trên không xuất hiện trong hai phiên tuần tự.

| Assembly | Dòng nền | Dòng sau sửa | Nhánh nền | Nhánh sau sửa |
| --- | ---: | ---: | ---: | ---: |
| LanChat.Application.dll | 252/408 | 252/408 | 153/415 | 153/415 |
| LanChat.Domain.dll | 153/153 | 153/153 | 7/8 | 7/8 |
| LanChat.Infrastructure.dll | 4.577/6.190 | 4.614/6.231 | 3.231/5.270 | 3.258/5.292 |
| LanChat.Signing.exe | 0/73 | 0/73 | 0/110 | 0/110 |
| **Tổng 4 assembly đo được** | **4.982/6.824 (73,01%)** | **5.019/6.865 (73,11%)** | **3.391/5.803 (58,44%)** | **3.418/5.825 (58,68%)** |

Không có số đo cho `LanChat.WinForms.exe`. `LanChat.Signing.exe` được liệt kê nhưng không có dòng hoặc nhánh nào được chạy trong hồ sơ được phép. Số đo bao gồm chênh lệch mẫu số do mã xử lý tệp mới, không phải việc loại bỏ mã chưa được kiểm. Các số liệu được tính lại từ JSON gốc và đối chiếu tổng với Cobertura; phần báo cáo xử lý các bản đính kèm có cùng nội dung thành một báo cáo duy nhất.
