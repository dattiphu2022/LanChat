# Bộ cài LanChat cho Windows 10 và 11 x64

Máy build cần Inno Setup 6.3 trở lên và SDK hỗ trợ C# 13 cùng reference assemblies .NET Framework 4.8. Máy sử dụng cần Windows 10 từ phiên bản 1903 (build 18362) hoặc Windows 11 x64 đã có .NET Framework 4.8. Bộ cài chạy theo tài khoản hiện tại, mặc định cài vào `%LOCALAPPDATA%\Programs\LanChat`; không dùng .NET 9 runtime để chạy ứng dụng.

## Phát hành công khai từ Visual Studio

1. Đồng bộ phiên bản phát hành trong `Directory.Build.props`, `CurrentApplicationVersion` trong `src/LanChat.Application/Contracts.cs` và `AppVersion` trong `installer/LanChat.iss`.
2. Mở `LanChat.sln`. Trong **Solution Explorer**, nhấp phải project **LanChat.WinForms → Publish**.
3. Chọn profile **PublicRelease** và bấm **Publish**. Chờ thông báo `Public publish ready` trong **Output**.
4. Mở [LanChat.Public.iss](LanChat.Public.iss) trong Inno Setup Compiler. Chọn **Build → Compile** để tạo `artifacts/public-release/installer/LanChat-Setup-Windows-x64.exe`.
5. Tạo và xác minh bộ cài có chữ ký theo mục [Ký số phát triển](#ký-số-phát-triển-trước-khi-phát-hành). Push commit đã dùng để build và gắn tag trùng phiên bản, chẳng hạn `v2.0.0`. Tạo release ổn định từ tag đó, đính kèm cả `LanChat-Setup-Windows-x64.exe` và `release_note.md` (hai tài sản riêng), rồi chọn **Set as latest release**. [GitHub Releases](https://github.com/dattiphu2022/LanChat/releases)

Profile **PublicRelease** kiểm tra tài nguyên và tệp cấp mã mạng trước khi chuẩn bị bộ cài. `LanChat.Public.iss` lấy phiên bản và đường dẫn ứng dụng từ lần publish công khai thành công gần nhất. Với bản cập nhật, tăng phiên bản trong code rồi lặp lại Publish, Compile và tải EXE lên một tag mới.

## Phát hành công khai bằng lệnh

```powershell
pwsh -NoProfile -File scripts/Publish-Windows.ps1 -PublicRelease -DevelopmentSign
```

Script publish sang thư mục mới, kiểm tra tệp cấp mã và tài nguyên nhúng, rồi tạo `artifacts/installer/LanChat-Setup-Windows-x64.exe` và xác minh chữ ký. Đồng bộ phiên bản theo bước 1, build lại và đính kèm tệp EXE và `release_note.md` riêng vào bản GitHub Release ổn định có tag `vX.Y.Z`. LanChat dùng kích thước và SHA-256 để xác minh bộ cài trước khi mở. [GitHub Release Assets](https://docs.github.com/en/rest/releases/assets)

Bộ cài dùng cùng AppId để nâng cấp tại chỗ. Kiểm tra hồ sơ, cấu hình mạng và lịch sử khi thử nâng cấp từ bản trước bằng cùng tài khoản Windows. Người dùng cài lần đầu chọn **Mạng chat → Thêm mã** hoặc **Tạo mạng**. [Hướng dẫn sử dụng](../docs/HUONG_DAN_SU_DUNG.md)

Đầu ra publish, ZIP và bộ cài chứa `LICENSE.txt` và `THIRD-PARTY-NOTICES.txt`.
Trước khi publish, cập nhật nội dung [release_note.md](../release_note.md). Khi chuyển bộ cài EXE đến máy chia sẻ cập nhật qua LAN, giữ `release_note.md` cạnh bộ cài để LanChat đọc lúc chọn tệp. Máy nhận xem nội dung trong **Cài đặt → Cập nhật**.
Khi đổi phiên bản hoặc thêm gói NuGet, đối chiếu danh sách gói trực tiếp và bắc cầu
với DLL trong đầu ra publish. Cập nhật [thông báo bên thứ ba](../docs/THIRD-PARTY-NOTICES.txt)
từ giấy phép, thông báo bản quyền và tệp NOTICE đi kèm đúng phiên bản gói.
Các mục thông báo .NET lấy từ gói System.Text.Json và System.Threading.Channels.
Mục Inno Setup lấy từ tệp `license.txt` của công cụ dùng để tạo bộ cài.

Icon và bốn GIF gợi ý được vẽ từ hình học trong [tập lệnh tạo tài sản](../scripts/Generate-Artwork.py).
Chỉ cần Python với Pillow khi tạo lại ảnh. Các tệp đầu ra của tập lệnh đã có trong repo
nên quá trình build và publish bình thường dùng trực tiếp chúng.

## Ký số phát triển trước khi phát hành

Từ v1.2.7, build trên máy phát triển có thể tự ký EXE bằng SignTool khi cấu hình `CodeSigning.local.props` trỏ tới thumbprint của chứng thư LanChat đã sao lưu. Dùng `dotnet msbuild installer/BuildSignedInstaller.proj` sau khi publish payload công khai để ký/xác minh bộ cài Inno Setup và phần gỡ cài đặt. Không tải bộ cài chưa ký lên release. Đây là chứng thư tự ký dành cho phát triển; không phải chứng thư CA và không tự cài Trusted Root. Xem [hướng dẫn ký và khôi phục PFX](../docs/CODE_SIGNING.md).

## Đóng gói nội bộ

Publish dự án `LanChat.WinForms` bằng **FolderProfile** hoặc chạy `dotnet publish src/LanChat.WinForms -c Release` để biên dịch `LanChat.iss` và tạo bộ cài trong `artifacts/installer`. File `LanChat.iss` dùng thư mục từ lần publish nội bộ có tạo bộ cài gần nhất khi bạn mở và bấm **Compile** trong Inno Setup. Tên EXE nội bộ lấy theo cấu hình lúc đóng gói; kiểm tra đường dẫn mà lần build thực sự báo. Tên mặc định trong script Inno có hậu tố phiên bản sản phẩm, chẳng hạn `LanChat-Setup-Windows-x64-2.0.0.exe`. Bộ cài dùng các DLL đã đóng gói và .NET Framework 4.8 có sẵn trên Windows được hỗ trợ; không tải thành phần từ Internet trong khi cài.

Để bàn giao một bản thử, ghi rõ phiên bản, ngày build, hash, tình trạng chữ ký và cây mã dùng để build. Không coi hai EXE cùng phiên bản là hai tệp giống nhau. Bộ cài test đóng gói lại mà không tăng phiên bản không được tự động chào như bản nâng cấp: nếu được duyệt cài thử thì thoát LanChat từ khay hệ thống và chạy EXE đã xác minh. Không đưa bộ cài thử lên GitHub hoặc nguồn cập nhật LAN dùng chung.

Nếu Inno Setup ở vị trí tùy chỉnh, dùng `-p:InnoSetupCompiler="C:/duong-dan/ISCC.exe"` khi chạy `dotnet publish`. Dùng `-p:BuildInstaller=false` để chỉ xuất thư mục WinForms.

## Mã mạng mặc định nội bộ

- Cấp mã trước khi build lần đầu bằng `pwsh -NoProfile -File scripts/Set-DefaultNetwork.ps1 -CreatorMachine TEN-MAY`. Nếu bỏ tham số, máy build là máy khởi tạo cụm. Mở LanChat trên máy khởi tạo để cụm có thể bầu máy trung tâm và quản lý nhóm.
- Khi cần đổi mã, chạy lại lệnh với `-Rotate`, sau đó đóng gói lại và cập nhật các máy cùng đợt. Các lần build thông thường dùng lại mã hiện có.
- EXE nội bộ chứa thông tin tham gia mạng. Chỉ phân phối bản build này trong nội bộ và giữ bản sao tệp `src/LanChat.WinForms/Assets/DefaultNetwork.local.json` để tiếp tục build cùng mã. Git bỏ qua tệp này. Publish bộ cài nội bộ yêu cầu có tệp này để dùng cùng mã trên các máy.

## Khi Danh bạ chưa tìm thấy máy

- Trên hai máy, chọn tab đang sử dụng rồi vào **Mạng chat → Chi tiết → Điều phối và mã mời**. So sánh **ID mạng** và **Giao thức**. Các máy dùng cùng mã và cùng giao thức v4. Khi chuyển từ giao thức cũ, xem chính sách dữ liệu trong [hướng dẫn nâng cấp](../README.md#nâng-cấp).
- Nếu hai máy cùng ID và giao thức, kiểm tra Windows Firewall và việc Wi-Fi có cô lập các thiết bị hay không. Quản trị viên có thể chạy `scripts/Enable-LanChatFirewall.ps1 -AppPath "C:/duong-dan/LanChat.WinForms.exe"` trên từng máy. Quy tắc chỉ cho phép EXE này nhận kết nối từ subnet nội bộ trên profile Domain hoặc Private. Mạng mặc định ưu tiên UDP 54545 và TCP 54546. Mạng riêng dùng cổng TCP theo mã mạng.
