# InputGuard — Khóa bàn phím/chuột & Trung tâm Tiện ích Liquid Glass

Ứng dụng Windows Desktop (`.NET 10` / WPF + Win32 & WinRT Interop, đóng gói 1 file `.exe` độc lập) kết hợp bảo vệ thao tác bàn phím/chuột với bộ công cụ làm việc hàng ngày: Thanh lệnh nhanh, Clipboard & Snippets, Chụp vùng đọc chữ OCR offline, Hút mã màu màn hình, Tiện ích cửa sổ và Điều khiển máy tính từ xa qua Điện thoại (Phone Web Remote nội bộ Wi-Fi/LAN).

## Giao diện minh họa (UI Preview)

| Khóa & Bảo mật theo từng thiết bị / hàng phím | Thanh lệnh nhanh (Command Palette) |
| --- | --- |
| ![Cài đặt khóa thiết bị](docs/screenshots/settings-lock.jpg) | ![Thanh lệnh nhanh](docs/screenshots/command-palette.png) |

| Widget nổi Liquid Glass trên Desktop | Mở khóa vân tay / Windows Hello |
| --- | --- |
| ![Widget nổi Desktop](docs/screenshots/desktop-widget.png) | ![Hộp thoại mở khóa vân tay](docs/screenshots/unlock-dialog.jpg) |

## Tính năng thực tế

### A. 🎨 Studio Chủ đề Đa sắc, Bộ Icon Vector & Hệ thống Widget Liquid Glass
- **10 Chủ đề Giao diện Sáng & Tối đổi nóng tức thì (*Live Theme Hot-Swap & Chuẩn tương phản WCAG AA/AAA*)**:
  - **7 Chủ đề Tối**: **Obsidian Sapphire**, **Cyber Neon Violet**, **Emerald Aurora**, **Sunset Rose Gold**, **Solar Amber Gold**, **Crimson Ruby**, **Nordic Frost**.
  - **3 Chủ đề Sáng dịu mắt**: **Pearl Daylight ☀️**, **Warm Latte ☀️** (kem yến mạch ấm) và **Sakura Blossom ☀️** (hồng anh đào trong trẻo).
  - Đi kèm **9 bảng màu nhấn hào quang** tự động cân chỉnh độ tương phản chữ/viền theo nền Sáng/Tối (không đối màu), đồng bộ luôn màu thanh tiêu đề DWM của Windows 11 và **6 bộ biểu tượng linh vật/huy hiệu Vector** (*Chấm sáng iOS, Khiên Bảo Vệ, Lõi Lục Giác, Tinh Thể Sao, Mèo Neko, Hành Tinh*).
- **🧩 Hệ thống Widget Kép siêu nhẹ (0% CPU khi nghỉ)**:
  - **Mini-Widget ngay trên Viên thuốc Dynamic Island**: Tùy chọn hiển thị *Đồng hồ & Thứ ngày*, *Đồng hồ + % Pin*, *CPU % & RAM %*, hoặc *Khẩu hiệu mục tiêu cá nhân*.
  - **Floating Desktop Widget trên mặt bàn** (kéo thả tự do, hỗ trợ chế độ xuyên chuột *Click-through*): Chuyển đổi 1 chạm giữa 4 phong cách **🕰️ StandBy Flip Clock**, **📊 System Pulse CPU/RAM**, **🎵 Đĩa than Nhạc Vinyl xoay** và **⚡ Thẻ Bento Đa năng**.

### B. 🏝️ Dynamic Island Liquid Glass & Vật lý Tương tác Lò xo (Siêu nhẹ — 0% CPU khi nghỉ)
- **Hệ hiệu ứng vật lý lấy cảm hứng từ iPhone 16 Pro (`CASpringAnimation`) & Android 15 (`Material You`)**:
  - **Biến hình lò xo VSync (`60–120Hz`) tự ngắt**: Mọi chuyển đổi kích thước (`Width`, `Height`, `CornerRadius`, `Scale`, `Offset`) giữa *Viên thuốc thu gọn ↔ Thanh HUD ↔ Banner thông báo ↔ Bảng điều khiển mở rộng* chạy bằng hệ phương trình lò xo giảm chấn thời gian thực và **tự động ngắt khỏi vòng lặp khung hình ngay khi lò xo đứng yên (`0.00% CPU` khi nghỉ)**.
  - **Nhấn lún đàn hồi & Kéo dây thun (*Rubber-band Pull-to-Expand*)**: Rê chuột vào Đảo tạo hiệu ứng nổi từ tính kèm **ánh sáng phản chiếu Specular chạy theo mũi chuột**; nhấn giữ làm viên thuốc lún nhẹ, kéo xuống dưới để bung mở Bảng điều khiển hoặc kéo lệch sang ngang rồi thả tay để bật nảy đàn hồi về tâm.
  - **Gợn sóng chạm Android Material Ripple, Sóng viền Siri Rim Sweep & Đổi màu theo Ảnh bìa nhạc**: Tự động trích xuất màu chủ đạo từ bìa Album để nhuộm hào quang bóng đổ, viền kính và sóng nhạc 5 cột đa tần số; quét sóng sáng cầu vồng quanh viền mỗi khi có thông báo/bài hát mới.
- **Đảo nổi thích ứng chính giữa cạnh trên màn hình**:
  - **Trình phát nhạc thời gian thực (`GSMTC` event-driven)**: Hiển thị ảnh bìa Album (`96px` tiết kiệm RAM ~36KB, tự phóng nổi khi phát và thu nhẹ khi tạm dừng), tên bài hát, nghệ sĩ, sóng nhạc 5 cột (tự dừng hoàn toàn khi tạm dừng nhạc để không tốn GPU) và nút điều khiển `⏮` `⏯` `⏭` cho Spotify, YouTube, Edge, Chrome, Apple Music, VLC...
  - **Ghi đè thanh Âm lượng mặc định của Windows, Độ sáng, Chuyển nhanh Loa/Tai nghe & Khóa Microphone (`Ctrl + Alt + M`)**: Chặn thanh OSD góc trái cũ của Windows khi mở khóa, hiển thị thanh trượt **Âm lượng (`CoreAudio`)** và **Độ sáng (`Kernel Power + \\.\LCD`)** mượt trên Dynamic Island; hỗ trợ **đổi nhanh đầu ra âm thanh Loa ngoài ↔ Tai nghe (`🎧`)** chỉ 1 chạm và **Tắt/Bật tiếng Microphone toàn hệ thống** kèm đèn báo đỏ `🎙️✕` trực tiếp trên viên thuốc.
  - **Bắt trọn Thông báo Đa Ứng Dụng xuyên Chế độ Tập trung (Focus Assist / Do Not Disturb)**:
    - Kênh 1 (`wpndatabase.db-shm` + `winsqlite3.dll` chỉ đọc, `0%` CPU khi rỗi): Bắt mọi thông báo hệ thống, trình duyệt Web Push (`Edge`, `Chrome`, `Facebook`, `ChatGPT`, `Gmail`...), Electron (`Antigravity`, `FMess`) và Store (`Telegram`) **kể cả khi đang BẬT Focus Assist / Không làm phiền của Windows**.
    - Kênh 2 (`SetWinEventHook` + OCR vùng popup): Bắt thêm các ứng dụng dùng popup góc màn hình hoặc huy hiệu tin nhắn chưa đọc riêng không đi qua Windows Action Center (như `Zalo PC`, `Viber`, `WeChat`, `Messenger`).
    - Đi kèm **hàng đợi hiển thị tuần tự chống đè thông báo**, **ngăn Lịch sử Thông báo gần đây** ngay trong bảng mở rộng Dynamic Island và nút **Giả lập loạt thông báo Đa Ứng Dụng 1 chạm** để kiểm tra trực quan.
  - **Tự động ẩn khi Fullscreen & Tôn trọng Chế độ Tàng hình**: Tự ẩn khi đang chơi game/xem phim toàn màn hình, và ẩn 100% khi đang khóa ở chế độ ẩn biểu tượng ổ khóa.
  - **📥 Khay giữ File tạm kéo-thả (*Drop Zone Shelf*) & Truyền File/Ảnh 2 chiều Wi-Fi AirDrop**: Kéo file từ bất kỳ thư mục nào thả vào Dynamic Island để giữ tạm (chuyển sang cửa sổ khác rồi kéo thả ra) hoặc tải ngay về Điện thoại; ngược lại từ Điện thoại có thể bắn thẳng ảnh/file gốc không nén lên PC (`Downloads\InputGuard_Drop` & hiện ngay trên Dynamic Island).
  - **🔋 Cảnh báo Pin & Mạng thời gian thực (0% CPU)**: Tự động báo trên Dynamic Island khi cắm/rút sạc, cảnh báo pin yếu (`≤ 20%`) và khi kết nối/mất mạng Wi-Fi/LAN.

### B. Trung tâm Tiện ích Công việc & Điều khiển từ xa (Productivity & Remote Hub)
- **📸 Chụp màn hình Đánh dấu nhanh & Che mờ Pixelate (`Ctrl + Alt + S`)**:
  - Kéo chọn vùng màn hình → vẽ **Mũi tên**, **Khung viền**, **Bút dạ quang** hoặc **Che mờ Pixelate không thể khôi phục** cho mật khẩu/dữ liệu nhạy cảm → nhấn `Enter` / `Ctrl + C` để chép ảnh thẳng vào Clipboard trong 2 giây.
- **🪟 Chia bố cục cửa sổ chuẩn viền DWM & 🛡️ Màn chắn riêng tư (*Privacy Blur / Boss Key*)**:
  - Phím tắt chia nhanh cửa sổ **`1/2 Trái` (`Ctrl + Alt + Left`)**, **`1/2 Phải` (`Ctrl + Alt + Right`)**, **`Căn giữa 78%` (`Ctrl + Alt + Up`)** và **`1/3`** (tự bù viền bóng tàng hình của Windows để khít sát mép 100%).
  - **`Ctrl + Alt + B` (*Privacy Blur / Boss Key*)**: Phủ kính mờ toàn màn hình kèm tự động tắt tiếng tạm thời khi có người lại gần bàn làm việc.
- **🤖 Tự động khóa khi rời máy & 🌙 Lọc ánh sáng xanh Bảo vệ mắt ban đêm**:
  - Tự động khóa `InputGuard` sau `N` phút không chạm chuột/phím (`GetLastInputInfo`, có cảnh báo trước 12 giây và tự bỏ qua khi đang bật *Keep Awake*).
  - Lớp phủ ấm giảm ánh sáng xanh ban đêm (`WS_EX_TRANSPARENT | WS_EX_LAYERED`, `0% GPU`), hỗ trợ hẹn lịch tự động `21:00 – 06:00`.
- **⚡ Thanh lệnh nhanh Liquid Glass (`Ctrl + Alt + Space` — Command Palette, Hẹn giờ & Máy tính đời thường)**:
  - Mở nhanh mọi tiện ích, đặt hẹn giờ đếm ngược linh hoạt (`5m pha trà`, `90s`, `1h30m đọc tài liệu` báo thẳng lên Dynamic Island), tính nhanh hậu tố tiền/phần trăm (`350k * 4`, `1.5tr - 280k`, `15% of 2.4tr`, `500k + 10%`) và quy đổi đơn vị/mã màu offline (`2048 mb to gb`, `24px to rem`, `100c to f`, `#38BDF8` ↔ `rgb`).
- **📋 Lịch sử Clipboard, Gõ tắt Tự bung Toàn cục & Sao lưu 1 chạm (`Ctrl + Alt + V`)**:
  - Lưu lịch sử văn bản sao chép (tôn trọng cờ loại trừ của trình quản lý mật khẩu), tạo mẫu gõ tắt (`/mail`, `/stk`, `/ngay`...) hỗ trợ **biến động tự điền `{{date}}`, `{{isodate}}`, `{{time}}`, `{{datetime}}`, `{{day}}`, `{{clip}}`** và tự động bung ngay tại con trỏ khi gõ từ khóa + `Space`/`Tab`.
  - Hỗ trợ **Xuất / Khôi phục file Sao lưu di động (`.json`)** cho cấu hình phím tắt, kho gõ tắt Snippets, mục ghim & ghi chú nổi (tự động loại trừ mật khẩu và kiểm tra tính toàn vẹn nghiêm ngặt trước khi nhập).
- **🪶 Kiến trúc Siêu nhẹ & Tối ưu Đồ họa DirectX (*On-Demand Lazy Window + Zero-Alloc Hot Paths*)**:
  - Chỉ nạp nhân bảo mật, thanh Dynamic Island thu gọn và trì hoãn cả khay System Tray khi chạy ẩn (`0% CPU` khi nghỉ, `~6–8 MB` WorkingSet RAM).
  - Toàn bộ tài nguyên màu/cọ vẽ trong hệ giao diện Liquid Glass (thanh cuộn mảnh bán trong suốt, thanh trượt pill iOS, nút công tắc đàn hồi, mã QR bo góc, kính lúp hút màu `9×9` đọc mảng byte BGRA32 trực tiếp `0 allocation/frame`) đều được đóng băng tĩnh (`Frozen`) kèm chuyển động đóng/mở chống xung đột trạng thái (`WindowMotionHelper`).
- **📱 Phone Web Remote qua Wi-Fi / LAN (Quét mã QR, không cần cài thêm app điện thoại)**:
  - Máy chủ HTTP nội bộ chạy quyền người dùng chuẩn (`asInvoker`, chỉ chấp nhận địa chỉ IP mạng nội bộ LAN/loopback, bảo vệ bằng mã QR ghép nối xoay vòng hằng thời gian hoặc mã PIN/mật khẩu `InputGuard` kèm chống dò mật khẩu).
  - Giao diện di động Liquid Glass: **Mở / Khóa `InputGuard` từ xa 1 chạm**, **Bàn di chuột đa điểm (Trackpad)** (1 ngón di chuột/click trái, 2 ngón click phải & cuộn trang), **Gõ Tiếng Việt / giọng nói từ điện thoại lên PC**, **Đồng bộ Clipboard 2 chiều**, **Chỉnh Âm lượng / Media**, **Bật chống ngủ** và **Tắt màn hình từ xa**.
- **📋 Lịch sử Clipboard & Mẫu gõ tắt Snippets (`Ctrl + Alt + V`)**:
  - Lưu lịch sử văn bản sao chép (tự động tôn trọng cờ loại trừ dữ liệu nhạy cảm của trình quản lý mật khẩu), hỗ trợ ghim mục quan trọng, tạo mẫu gõ tắt (`Tiêu đề` + `Từ khóa` như `/mail`, `/addr`) và tự động dán thẳng vào cửa sổ đang làm việc.
- **🔍 Chụp vùng đọc chữ OCR Đa Ngôn Ngữ (`Ctrl + Alt + O` + Nút Tải Tiếng Việt / Đa Ngữ 1 chạm) & 🎨 Kính lúp Hút mã màu (`Ctrl + Alt + C`)**:
  - Chế độ **Tự động Đa ngôn ngữ thông minh** quét đồng thời các gói OCR (`Tiếng Việt`, `Tiếng Trung zh-Hans-CN`, `Tiếng Anh en-US`...) và **tự động ghép nhận diện hỗn hợp (`vie+chi_sim`) ngay cả khi trong cùng 1 câu có cả Tiếng Việt có dấu + Tiếng Trung + Tiếng Anh**.
  - Bù đắp việc Microsoft không phát hành gói `Windows.Media.Ocr` cho `vi-VN` trong Windows Settings bằng **nút 1 chạm tải Tiếng Việt / gói Đa ngữ Việt + Trung Offline** ngay trong Cài đặt & cửa sổ kết quả OCR (tải nhân `Tesseract 5` + dữ liệu vào `%LocalAppData%\InputGuard\ocr-addons\`, chạy 100% offline, cho phép đổi ngôn ngữ nhận diện lại ngay trên ảnh vừa chụp).
  - Hút mã màu màn hình với kính lúp phóng đại `9×9 pixel` thời gian thực, chép nhanh `#RRGGBB` hoặc `rgb(R, G, B)`.
- **📌 Tiện ích Cửa sổ, Ghi chú nổi & Tập trung**:
  - Ghim / bỏ ghim cửa sổ bất kỳ luôn nổi trên cùng (**Always-on-Top**, `Ctrl + Alt + T`), làm mờ xuyên thấu cửa sổ (`80%`, `60%`, `100%`), chế độ **Keep Awake (Caffeine)** chống ngủ máy, **Tắt màn hình nhanh**, **Ghi chú nổi Liquid Glass (Sticky Note)** tự lưu nguyên tử và đồng hồ **Pomodoro**.
  - Toàn bộ phím tắt và cửa sổ tiện ích tự động tạm ngắt/ẩn khi máy chuyển sang trạng thái khóa để giữ nguyên ranh giới bảo mật.

### B. Bảo vệ Bàn phím, Chuột & Xác thực Sinh trắc học

- **Hiển thị Liquid Glass kín đáo & Luồng lọc chuyên biệt chống tuột khóa (`InputGuardHookPump`)**: Bộ lọc phím/chuột chạy trên **luồng Win32 ưu tiên cao tách biệt hoàn toàn khỏi giao diện WPF** kèm tự phục hồi qua sự kiện mở khóa phiên/nguồn (`< 0.05 ms`, không bao giờ bị Windows `LowLevelHooksTimeout` ngắt hook khi nhấn `Win+D`, `Alt+Tab` hay gõ phím). Hỗ trợ tắt hẳn thông báo khóa hoặc **chỉ nháy nhẹ ~2 giây lúc mới khóa rồi tự ẩn hoàn toàn** (không treo chữ trên Dynamic Island).
- **Chặn cả hiệu ứng rê chuột (Hover Shield)**: Lớp chắn trong suốt (`alpha = 1/255`) nằm trên thanh Taskbar và các cửa sổ nền giúp di chuột thoải mái nhưng **không kích hoạt trạng thái hover**, không bật thanh điều khiển video và không hiện thumbnail cửa sổ trên Taskbar.
- **Chế độ Tàng hình (Ẩn/Hiện ổ khóa) & Mở khóa nhanh không cần hộp thoại**:
  - Tùy chọn **ẩn hoàn toàn biểu tượng ổ khóa** trên màn hình để người ngoài không biết máy đang khóa hay bị đơ/hỏng phím chuột.
  - Khi đang khóa, bạn có thể **gõ liền mạch dãy mật khẩu** trên bàn phím hoặc **chạm thẳng vào cảm biến vân tay** để mở khóa ngay lập tức mà không cần bật hộp thoại.
- **Hộp thoại mở khóa Liquid Glass trong suốt + Bàn phím ảo tích hợp**:
  - Đảm bảo chiếm quyền focus bàn phím chuẩn (`AttachThreadInput` + định tuyến phím dự phòng từ hook) và tích hợp sẵn **Bàn phím ảo Liquid Glass** ngay trong hộp thoại mật khẩu.
  - Tự động nhận diện phương thức mật khẩu đã chọn (Mật khẩu ứng dụng / Mật khẩu Windows / Vân tay).
  - Đọc cảm biến vân tay trực tiếp qua **Windows Biometric Framework (`winbio.dll`)** — chạm vân tay là **mở khóa ngay, không hiện popup Windows Hello**; tự động nhả cảm biến tức thì khi chuyển sang màn hình bảo mật hệ thống (`Win + L`, `Ctrl + Alt + Del`, UAC) để không bao giờ xung đột với `LogonUI.exe`.
  - Đi kèm hệ thống chuyển động mượt (elastic spring pop-in, modal bloom, rung lắc khi nhập sai, công tắc gạt trượt kiểu iOS và nhãn báo mở khóa Liquid Glass tự mờ).
- **Ẩn hoàn toàn khỏi System Tray & Chống thoát/kill trái phép**:
  - Mặc định **ẩn biểu tượng dưới khay hệ thống (System Tray)** để chạy ngầm không dấu vết.
  - Mở lại Cài đặt bất kỳ lúc nào bằng tổ hợp phụ **`Ctrl + Alt + Shift + U`** hoặc bấm đúp lại file `InputGuard.exe`.
  - Mọi thao tác **Thoát hẳn ứng dụng** (`--exit` / nút Thoát / đóng mềm `WM_CLOSE`), **Cập nhật đè bản mới** hoặc **Mở lại Cài đặt** đều yêu cầu xác thực bằng **Mật khẩu đã cài, Vân tay trực tiếp hoặc Windows Hello**.
- **Phím tắt toàn cục chạy ngầm**: Nhấn `Ctrl + Alt + U` (hoặc phím tùy chỉnh) bất kỳ lúc nào để khóa ngay lập tức, và nhấn lại để gọi khung mở khóa.
- **Khởi động theo hệ thống & giữ nguyên trạng thái cuối cùng**: Tự chạy cùng Windows và giữ đúng trạng thái trước khi tắt/khởi động lại máy (nếu trước đó đang mở thì nằm gọn ở System Tray; nếu trước đó đang khóa thì tự khóa lại ngay khi vào Windows).
- **Vô hiệu hóa đơn lẻ linh hoạt (Theo từng thiết bị & từng hàng bàn phím)**:
  - Hỗ trợ khóa riêng biệt: **Chỉ Bàn phím**, **Chỉ Chuột**, **Chỉ Phím On (bàn phím gắn sẵn Laptop)**, **Chỉ Phím Rời (USB / Bluetooth)**, **Chỉ Touchpad** (chặn chạm/bấm hoặc khóa luôn cả di trỏ Touchpad), **Chỉ Numpad** (cả khi bật hoặc tắt `NumLock`).
  - Hỗ trợ chọn khóa riêng từng hàng phím: **Hàng F**, **Hàng số ngang**, **Hàng cơ sở 1 (`QWERTY`)**, **Hàng cơ sở 2 (`ASDF`)**, **Hàng cơ sở 3 (`ZXCV`)**, **Hàng dưới (`Ctrl/Win/Alt/Space`)**, **Cụm điều hướng & chức năng**.
- **Đa định dạng mã PIN kiểu Windows Hello**:
  - Tùy chọn **PIN 4 số**, **PIN 6 số** (kèm bàn phím số ảo 3×4 và tự động mở ngay khi nhập đủ chữ số), hoặc **PIN kết hợp chữ, số & ký tự đặc biệt**.
- **Cam kết chống kẹt máy — Đảm bảo luôn khôi phục được**:
  - Tổ hợp mở khóa luôn hoạt động từ **mọi bàn phím** kể cả trên bàn phím/hàng phím đang bị vô hiệu.
  - Cử chỉ cứu hộ khẩn cấp bằng chuột/Touchpad: **Giữ đồng thời Chuột Trái + Phải trong 3 giây** luôn mở hộp thoại xác thực kèm **Bàn phím ảo** (kể cả khi đã ẩn biểu tượng ổ khóa trên màn hình), và trong hộp thoại mở khóa mọi chuột/Touchpad/bàn phím đều được cấp quyền nhập mật khẩu.
- **Khóa bấm chuột nhưng vẫn cho di chuột**:
  - Di chuyển con trỏ chuột mượt (`O(1)` fast-path trong `WH_MOUSE_LL`), chặn toàn bộ click trái/phải/giữa/nút phụ (`XButton`) và cuộn chuột (`Wheel`) ngoài hộp thoại mở khóa.
- **Hỗ trợ đa phương thức mật khẩu**:
  1. **Windows Hello / Tài khoản Windows**: Xác thực qua hộp thoại hệ thống Windows Security (`UserConsentVerifier` — hỗ trợ PIN, vân tay, khuôn mặt) hoặc mật khẩu tài khoản Windows (`LogonUserW`).
  2. **Mật khẩu / mã PIN riêng của ứng dụng**: Băm bằng `PBKDF2-SHA256` (`210,000` vòng lặp, salt ngẫu nhiên 16 byte, so sánh hằng thời gian `FixedTimeEquals`).
  3. Chống dò mật khẩu (rate-limit tăng dần sau 4 lần nhập sai liên tiếp).
- **Chặn tắt máy mềm & tự khôi phục sau khi khởi động lại**:
  - Đăng ký `ShutdownBlockReasonCreate` + chặn `WM_QUERYENDSESSION` khi đang khóa để ngăn lệnh Restart/Shutdown/Sign-out mềm.
  - Lưu trạng thái khóa nguyên tử (`AtomicJsonStore`) tại `%LocalAppData%\InputGuard` và tự động bật lại khóa ngay khi đăng nhập Windows nếu máy bị tắt nguồn cứng / khởi động lại khi đang khóa.

## Giới hạn bảo mật của hệ điều hành Windows (OS Boundaries)

- Tổ hợp **`Ctrl + Alt + Del`** là *Secure Attention Sequence (SAS)* được nhân Windows (`Winlogon`) xử lý trực tiếp ở tầng hệ thống để đảm bảo an toàn cho chủ máy. Theo thiết kế bảo mật chuẩn của Microsoft, ứng dụng user-mode không can thiệp hoặc vô hiệu hóa SAS hay chỉnh sửa chính sách Registry hệ thống (`DisableTaskMgr`), giúp đảm bảo máy không bao giờ rơi vào tình trạng kẹt vĩnh viễn nếu người dùng quên mật khẩu.
- Nút nguồn vật lý giữ cứng 5–10 giây do bo mạch chủ (ACPI/UEFI) ngắt điện trực tiếp; phần mềm xử lý trường hợp này bằng cơ chế tự động khôi phục trạng thái khóa ngay khi đăng nhập lại Windows.

## Cấu trúc dự án

- `src/InputGuard.Core`: Logic miền độc lập UI (`InputFilterPolicy`, `UnlockChordTracker`, `PasswordHasher`, `AuthAttemptLimiter`, `UnlockAuthenticator`, `AtomicJsonStore`, `LockCoordinator`).
- `src/InputGuard.App`: Giao diện WPF, System Tray, Win32 Low-Level Hooks (`SetWindowsHookExW`), `ShutdownBlockReasonCreate`, tích hợp `Windows Hello` & `LogonUserW`.
- `tests/InputGuard.Tests`: Bộ kiểm thử tự động xUnit cho toàn bộ invariant bảo mật, phục hồi lỗi file hỏng, chống tự khóa nhầm và giới hạn thử mật khẩu.

## Cách chạy & đóng gói file `.exe`

```powershell
# Kiểm tra build và chạy toàn bộ unit test
dotnet build InputGuard.slnx
dotnet test InputGuard.slnx

# Chạy trực tiếp ứng dụng
dotnet run --project src/InputGuard.App/InputGuard.App.csproj

# Xuất bản thành 1 file thực thi .exe độc lập (Self-contained Single-file cho Windows x64, không cần cài .NET)
dotnet publish src/InputGuard.App/InputGuard.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=none -p:DebugSymbols=false -o publish
```
