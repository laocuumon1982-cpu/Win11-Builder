# Win11 Builder (by Duy Anh)

Tool portable (1 file exe, chạy trên Windows 10/11 có sẵn .NET Framework 4.8) để tích hợp **driver Intel RST / VMD** và **driver Wi-Fi** vào bộ cài Windows 10/11. Bộ cài làm ra dùng được cho nhiều máy có cấu hình khác nhau.

## Mới ở v1.14
- Mục 5 có nút **Tải Rufus mới nhất**: lấy bản portable từ GitHub chính thức của Rufus, lưu `rufus.exe` ngay cạnh tool.
- Mục 5 có nút **Tải và cài Windows ADK**: chỉ hiện khi máy chưa có ADK. Tool cài phần Deployment Tools để có oscdimg tạo ISO.
- Phần mềm nền có tùy chọn **"Cài sẵn trong lúc cài Windows"** (mặc định bật): C++, Java, Python, .NET 4.8.1 được cài bằng quyền SYSTEM ở bước specialize (khi bật autounattend) và qua SetupComplete.cmd, trước màn hình đăng nhập. Vào Desktop là đã có. Nếu vì lý do nào đó chưa cài được, tool tự cài lại ở lần đăng nhập đầu.

## Mới ở v1.13
- Nút **Kiểm tra cập nhật** ở góc phải trên. Mỗi lần mở tool sẽ tự kiểm tra âm thầm; có bản mới thì nút chuyển xanh lá, bấm vào để tải và tự thay file exe rồi mở lại.
- Bỏ tên và mật khẩu Wi-Fi viết cứng trong mã nguồn. Bạn nhập 1 lần trong "Thiết lập...", tool nhớ trong `config.json` (file này không đưa lên GitHub).

## Mới ở v1.12
- Tab Driver có nút **Tải** cạnh từng mục RST (4 đời CPU) và Intel Wi-Fi. Tool đọc trang tải của Intel để lấy link bản mới nhất; nếu không đọc được thì dùng link dự phòng. File tải về nằm trong thư mục `drivers` cạnh tool và được tự điền vào ô bên trái.
- Có thêm nút "Tải tất cả RST" và "Mở thư mục driver". Link "Trang" vẫn mở trang Intel để tải tay khi cần.

## Mới ở v1.11
- Tab 3 có thêm mục **Phần mềm nền**, mỗi mục có nút "Tải" bộ cài mới nhất rồi tích chọn để đưa vào ISO:
  - Visual C++ AIO (abbodi1406)
  - Java 8 (Eclipse Temurin JRE x64)
  - Python 3 x64
  - .NET Framework 3.5 (bật từ ISO, không cần tải)
  - .NET Framework 4.8.1
  Bộ cài lưu trong thư mục `runtimes` cạnh tool và tự cài im lặng ở lần đăng nhập đầu.
- Dưới "Thư mục vào C:\" có thêm mục **App mở lần đầu**: chọn 1 file .exe/.msi trong thư mục đó, kèm **thông số tự cài**. Tool tự nhận ra bộ cài NSIS, Inno, MSI, InstallShield hoặc WiX và điền sẵn thông số cài im lặng. Có tùy chọn chờ có mạng rồi mới mở app.
- Thứ tự ở lần đăng nhập đầu: mở lại Windows Update → Wi-Fi → tinh chỉnh → phần mềm nền → app mở lần đầu → script.

## Mới ở v1.10
- OOBE không còn kiểm tra / tải cập nhật: Wi-Fi không nạp lúc cài nữa mà chỉ nạp và kết nối ở lần đăng nhập đầu.
- Tùy chọn "Không kiểm tra / tải cập nhật trong lúc cài và OOBE" (mặc định bật): chặn Windows Update tạm thời từ bước specialize, kể cả khi cắm dây LAN; tự mở lại ở lần đăng nhập đầu. Tinh chỉnh "Tắt Windows Update tự động" (nếu bật) vẫn giữ nguyên.

## Cách dùng
1. Chạy `Win11Builder.exe` (tự xin quyền Administrator, mở toàn màn hình).
2. **Chọn ISO** Windows gốc. Phiên bản nào bỏ tick sẽ bị xóa khỏi bộ cài.
3. Tab **2. Driver**
   - Driver Intel RST/VMD theo đời CPU (Core Ultra 3, Gen 12–15, Gen 10–11, Gen 8–9): `SetupRST.exe`, `.zip` hoặc thư mục.
   - **Intel Wi-Fi** (zip Driver64 cho IT Admins).
   - **Driver khác** (LAN, chipset, Serial IO, touchpad...): `.zip` hoặc thư mục `.inf`, quét cả thư mục con.
   - **Lấy từ máy này...**: xuất toàn bộ driver của máy đang chạy (`dism /online /export-driver`) rồi tự điền vào ô Driver khác.
4. Tab **3. Thêm vào bộ cài**
   - **Thư mục vào C:\**: nhúng thư mục vào bộ cài, sau khi cài nằm ở `C:\<tên thư mục>`.
   - **Script lần đầu đăng nhập**: `.cmd`, `.bat`, `.ps1` hoặc `.exe`, chạy 1 lần ở lần đăng nhập đầu với quyền admin.
   - **autounattend.xml**: ngôn ngữ, tên máy, tài khoản, bỏ qua TPM / tài khoản Microsoft... (bấm *Thiết lập...*).
   - **Bản cập nhật (.msu/.cab)**: tích hợp bằng `/Add-Package`. Với Win 11 24H2 có nhiều file `.msu`, để chung 1 thư mục rồi chọn thư mục.
   - **Font chữ**: file `.zip` (hoặc `.ttf`/`.otf`/`.ttc`, hoặc thư mục). Tool tự giải nén, kể cả zip lồng trong zip, chép vào `Windows\Fonts` của bộ cài và đăng ký vào registry. Font trùng tên file với font có sẵn của Windows sẽ được bỏ qua.
   - **.NET Framework 3.5**: bật offline từ `sources\sxs` của ISO.
5. Tab **4. Tinh chỉnh và gỡ app** (2 bảng giống NTLite)
   - **TUỲ CHỈNH WINDOWS** (29 mục, gạt bật/tắt, có ô tìm, lọc "Đã bật", nút Mặc định / Hết / Bỏ, rê chuột vào ⓘ xem giải thích):
     .NET 3.5 & 4.8, đồng bộ giờ, tắt Windows Update tự động, Hyper-V, tắt Cortana / Bing Search, hiện giây đồng hồ, gpedit.msc cho bản Home,
     tắt Core Isolation, Taskbar trong suốt, Share Data LAN, Auto Share Printer, chuột phải kiểu Win 10, hiện file ẩn, This PC & Control Panel ra Desktop,
     tắt Widgets, **Tiện ích chuột phải** (Take Ownership, CMD/PowerShell Admin tại đây, Copy To / Move To, Khởi động lại Explorer), tắt UAC (giảm Yes/No),
     tắt Telemetry & app nền, hiện đuôi file, tắt Fast Startup, đường dẫn dài, Num Lock, bỏ màn hình chào Edge, hiệu ứng giao diện,
     tắt BitLocker tự mã hóa, tắt quảng cáo, High Performance.
   - Nút **Tích hợp cập nhật các gói KB vào ISO** (chuyển sang ô chọn .msu ở tab 3) và **Ngôn ngữ Windows** (tích hợp gói tiếng Việt).
   - **GỠ BLOATWARE** (37 app, nhãn An toàn / Nên giữ / Tùy chọn, lọc theo nhóm, ô tìm, menu Chọn ▾). Gạt tắt = gỡ khi build.
     **Quét ISO** mở thử install.wim (chỉ đọc) để biết app nào thật sự có trong ISO.
   - Registry được ghi thẳng vào bộ cài (offline), áp dụng cho mọi tài khoản tạo mới.
6. Chọn nơi lưu ISO, bấm **BẮT ĐẦU BUILD**. Tab **Nhật ký** tự mở để theo dõi.
7. **GHI USB (Rufus)**: mở Rufus với ISO vừa build được chọn sẵn (`rufus -i`). Nếu chưa có Rufus, tool tải bản portable mới nhất từ github.com/pbatard/rufus vào thư mục `tools` cạnh exe. Có thể tự chép `rufus*.exe` cạnh Win11Builder.exe để dùng offline. Trong Rufus, nếu hiện bảng "Windows User Experience" thì bỏ tick hết để giữ `autounattend.xml` của Win11 Builder.

**Ngôn ngữ Windows (tiếng Việt):** chọn thư mục chứa gói `.cab` tiếng Việt đúng bản Windows của ISO (gói ngôn ngữ `...Language-Pack...vi-vn.cab` + các gói `LanguageFeatures-*-vi-vn`). Lấy từ ISO "Languages and Optional Features" của Microsoft hoặc qua UUP dump. Tool thêm gói trước khi tích hợp bản cập nhật (đúng thứ tự Microsoft khuyên) và có thể đặt tiếng Việt làm ngôn ngữ mặc định. Cách đơn giản nhất vẫn là tải ISO Windows 11 tiếng Việt từ Microsoft (nút có sẵn trong hộp thoại).

**autounattend → Thiết lập...** chia 2 giai đoạn:
1. *Lúc cài từ USB:* tự bỏ qua chọn ngôn ngữ/bàn phím (tự nhận ngôn ngữ ISO), nhập key và chọn phiên bản (chọn sẵn phiên bản, mặc định bản Pro, dùng key cài đặt chung của Microsoft — không kích hoạt), điều khoản. **Chỉ dừng ở bước chọn ổ đĩa** để tự chọn ổ, tránh xóa nhầm dữ liệu.
2. *Lúc OOBE:* bỏ qua vùng, bàn phím, mạng, tài khoản, quyền riêng tư; tạo sẵn tài khoản Admin và tự đăng nhập lần đầu. **Wi-Fi** (tên, mật khẩu nhập 1 lần trong "Thiết lập...", tool tự nhớ trong config.json) được cài trong lúc Windows cài đặt và kết nối lại ở lần đăng nhập đầu, trước khi chạy script.

Script lần đầu đăng nhập, High Performance, mở tường lửa chia sẻ LAN / máy in chạy qua `FirstLogonCommands` trong `autounattend.xml`. Nếu không bật autounattend, tool tạo một file autounattend tối giản chỉ chứa các lệnh này (không đổi gì khác trong quá trình cài).

## Tool làm gì
- Giải nén driver (`SetupRST.exe -extractdrivers`, hoặc giải nén file zip).
- Mount ISO, chép file ra thư mục tạm `W11B_Temp` (nằm cạnh file ISO xuất, phải là ổ NTFS).
- Chuyển `install.esd` sang `install.wim` và chỉ giữ các phiên bản đã chọn.
- Thêm RST vào `boot.wim` (mọi index), để màn hình cài Win thấy được ổ cứng.
- Thêm RST và Wi-Fi vào `install.wim` (mọi index).
- Tối ưu dung lượng `install.wim` (tùy chọn).
- Đóng lại thành ISO boot được cả UEFI lẫn Legacy. Nếu có `oscdimg.exe` (từ Windows ADK, hoặc chép cạnh exe) thì dùng oscdimg; nếu không thì dùng IMAPI2 có sẵn trong Windows.

Cài đặt được lưu trong `config.json`, còn nhật ký chạy ghi vào `Win11Builder.log`; cả hai nằm cạnh file exe.

## Build từ mã nguồn
Linux (Mono): `./build.sh`. Windows: mở `Program.cs` bằng Visual Studio, tạo project WinForms nhắm .NET Framework 4.8.
