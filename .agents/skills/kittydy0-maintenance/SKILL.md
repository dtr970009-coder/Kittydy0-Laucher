---
name: kittydy0-maintenance
description: Maintains KittyDy0 Network website, API, Windows launcher, and related releases. Use whenever changing, fixing, updating, versioning, publishing, or deploying any KittyDy0 project.
---

# KittyDy0 Maintenance Skill

Dùng skill này mỗi khi người dùng yêu cầu sửa lỗi, thêm tính năng, thay giao diện/nội dung, cập nhật phiên bản, thay link tải, chuẩn bị release hoặc triển khai bất kỳ phần nào của hệ sinh thái KittyDy0.

## 1. Nhận diện đúng dự án

Các repository thường liên quan:

- Website + API: `dtr970009-coder/kittydy0API`.
- Windows launcher (C# / .NET 8 / WPF): `dtr970009-coder/Kittydy0-Laucher` — giữ đúng cách viết tên repo.
- macOS launcher: `dtr970009-coder/Kittydy0-Laucher-macos`.

Không giả định chỉ có một repo. Trước khi sửa, xác định nơi chứa chức năng và các repo có dữ liệu phụ thuộc. Nếu yêu cầu liên quan nhiều repo, kiểm tra cả các repo đó.

## 2. Quy trình bắt buộc trước khi sửa

1. Đọc yêu cầu hiện tại và tận dụng bối cảnh đã có; không hỏi lại điều người dùng đã cung cấp.
2. Xác định repo, branch mặc định, file liên quan và commit gần nhất. Kiểm tra file hiện tại trước khi ghi.
3. Tìm mọi chỗ sử dụng thành phần/symbol/URL/dữ liệu sắp sửa để tránh chỉ sửa một nơi trong khi nơi khác vẫn dùng giá trị cũ.
4. Đọc style, kiến trúc, tên biến, theme và cách tổ chức hiện tại. Giữ nguyên quy ước của dự án.
5. Xác định thay đổi có ảnh hưởng chéo website ↔ API ↔ launcher ↔ macOS/Android hay không.
6. Chỉ sửa phạm vi cần thiết. Không ghi đè cả file lớn bằng nội dung rút gọn hoặc thay thế hàng loạt khi chưa hiểu đầy đủ file.

Nếu công cụ không truy cập được repo/file, nói rõ giới hạn; không đoán nội dung và không tuyên bố đã sửa.

## 3. Quy tắc chung khi triển khai

- Ưu tiên bản sửa nhỏ, có mục tiêu, tương thích ngược và dễ kiểm tra.
- Giữ nguyên hệ thống đăng nhập, session/cookie, xác thực, rank, phân quyền Owner/Admin/Moderator, AuthMe và các luồng API hiện có trừ khi người dùng yêu cầu rõ ràng thay đổi chúng.
- Không mở lại chức năng đăng bài công khai, không bỏ kiểm tra quyền, không làm lộ dữ liệu riêng tư.
- Không xóa dữ liệu, database, migration, instance, cấu hình người dùng hoặc tài nguyên hiện có chỉ để làm sạch code. Với thao tác có nguy cơ mất dữ liệu, cần có backup và phải được người dùng cho phép.
- Không hard-code token, API key, mật khẩu, cookie, private key hoặc secret. Không đưa nội dung `.env` hay credential vào commit, log, README hoặc output.
- Không dùng force push, reset phá hủy, xóa hàng loạt hoặc sửa lịch sử commit để giải quyết lỗi thông thường.
- Không thay thư viện/kiến trúc lớn nếu bản sửa cục bộ đủ đáp ứng.
- Nội dung hiển thị cho người dùng cuối ưu tiên tiếng Việt, đúng dấu, dễ hiểu. Giữ nguyên các chuỗi kỹ thuật/API cần thiết.
- Tuân thủ style và theme đang có. Với nhận diện KittyDy0, ưu tiên tông vàng–đỏ/cam theo thiết kế hiện tại; không tự ý đổi toàn bộ palette hoặc đưa màu xanh lá vào làm màu trang trí chủ đạo.
- Không tự ý thay logo, ảnh, âm thanh, bố cục mobile/desktop hoặc tính năng ngoài phạm vi yêu cầu.

## 4. Ma trận kiểm tra liên kết giữa các dự án

### Khi thay đổi website hoặc nội dung website

- Kiểm tra `index.html` và các CSS/JS được trang thực sự nạp; không giả định mọi style đều nằm inline.
- Với thay đổi responsive, kiểm tra riêng mobile và desktop. Giữ các điều hướng/bố cục riêng biệt hiện có; không sửa mobile làm hỏng desktop hoặc ngược lại.
- Kiểm tra liên kết điều hướng, anchor, nút, modal, form, trạng thái tải và lỗi.
- Với thay đổi SEO, kiểm tra canonical, title/description, sitemap, robots và URL đích có liên quan; không tự suy luận rằng sitemap đã sửa thì chuyển hướng cũng đã đúng.
- Giữ nguyên PWA/install behavior, tài nguyên nền, logo và trải nghiệm hiện có nếu không nằm trong yêu cầu.
- Nếu nội dung thay đổi làm thông tin AI trên website lỗi thời, kiểm tra và cập nhật `ai-knowledge.json` cùng nguồn dữ liệu liên quan.

### Khi thay đổi API, tài khoản hoặc dữ liệu

- Đọc route, schema, validation, quyền truy cập và cách client đang gọi endpoint trước khi sửa.
- Giữ tương thích với website và launcher đang phát hành; kiểm tra cả response thành công lẫn lỗi.
- Không cho rằng dữ liệu trong SQLite/production giống dữ liệu local. Kiểm tra đường dẫn lưu trữ, backup và môi trường triển khai trước khi thay đổi schema hoặc dữ liệu.
- Bảo toàn quyền Owner/Admin và phạm vi nội dung công khai/riêng tư.
- Không đưa dữ liệu tài khoản, token hoặc nội dung riêng tư vào dữ liệu kiến thức công khai cho AI.

### Khi thay đổi Windows launcher

- Đây là ứng dụng C#/.NET 8/WPF theo MVVM; kiểm tra XAML, ViewModel, Services, Controls và Themes có liên quan.
- Giữ nguyên style, binding, command, localization tiếng Việt và theme Liquid Glass hiện có.
- Khi sửa resource dùng chung (brush/style/template), tìm mọi nơi sử dụng trước khi đổi vì ảnh hưởng có thể lan ra toàn launcher.
- Kiểm tra luồng tạo, mở, đổi tên, nhân bản, xóa và khởi chạy instance.
- Khi thay đổi đường dẫn/thư mục instance, phải bảo toàn instance cũ và có cơ chế tương thích/migration an toàn; không giả định mọi máy đều có cùng ID hoặc đường dẫn.
- Với Sunrise/Horizon/Rust, kiểm tra cả dữ liệu instance, build game, Java runtime, tài khoản dùng chung và xử lý lỗi/đường dẫn. Không làm hỏng luồng Minecraft Java thường.
- Khi thay đổi login, giữ lựa chọn Microsoft/Offline/Ely.by và cách chia sẻ tài khoản giữa các engine theo thiết kế hiện hành. Không lưu mật khẩu dạng văn bản.
- Với tab Tải về, kiểm tra cả nguồn Modrinth và CurseForge, loại nội dung Mods/Resource Pack/Modpack nếu thay đổi ảnh hưởng đến danh sách hoặc bộ lọc.

### Khi thay đổi release hoặc phiên bản launcher

Đây là quy trình liên kết bắt buộc khi phiên bản, tên asset hoặc link tải thay đổi:

1. Kiểm tra GitHub Release thực tế và đúng asset (tên file, tag, URL tải, trạng thái asset). Không dựng hoặc đoán URL từ quy tắc đặt tên.
2. Kiểm tra phiên bản và link trong trang tải website (`index.html` hoặc component/file thực tế đang render thẻ tải).
3. Kiểm tra `ai-knowledge.json`, đặc biệt `launchers.platforms`; cập nhật đúng nền tảng, version và `download_url`.
4. Kiểm tra README, release notes, thông tin About/version trong launcher và các nơi khác đang hiển thị phiên bản nếu chúng cần đồng bộ.
5. Chỉ cập nhật Windows khi Windows thay đổi; không tự ý thay link macOS Intel, Apple Silicon hoặc Android.
6. Giữ nguyên link cũ của nền tảng khác. Không xóa release/asset cũ nếu không được yêu cầu.
7. Sau khi ghi, đọc lại file và xác nhận URL, version, JSON hợp lệ. Kiểm tra URL trỏ đến đúng asset trên GitHub.

Không cập nhật version chỉ vì người dùng yêu cầu sửa một lỗi nhỏ nếu chưa có release mới. Không gắn nhãn “mới nhất” nếu chưa kiểm tra release thực tế.

### Khi thay đổi Tin tức / Sự kiện

- Kiểm tra endpoint API hiện tại, cấu trúc event/update và quy tắc hiển thị công khai.
- Kiểm tra launcher đang đọc các endpoint nào và binding trong ViewModel/XAML.
- Không thay đổi quyền đăng hoặc xóa bài ngoài yêu cầu.
- Nội dung sự kiện phải dễ đọc trên nền thẻ; kiểm tra tương phản màu chữ/nền ở cả trạng thái Glass và Flat nếu có.

## 5. Kiểm thử trước khi kết thúc

Chọn kiểm thử phù hợp với phần vừa sửa; không tuyên bố đã kiểm thử nếu chưa chạy:

### Windows launcher
- Kiểm tra diff và các binding XAML có liên quan.
- Nếu môi trường hỗ trợ Windows/.NET SDK, chạy build Release bằng solution/project thực tế của repo (ví dụ `dotnet build <project-or-solution> -c Release`).
- Chạy tests hiện có nếu repo cung cấp.
- Với lỗi UI, kiểm tra bố cục, trạng thái rỗng, nội dung dài, resize và theme liên quan.
- Với launcher/instance, kiểm tra dữ liệu cũ không bị mất và luồng khởi chạy không bị đổi ngoài ý muốn.

### Website / API
- Xác nhận cú pháp JSON của file JSON đã sửa.
- Chạy build/test/lint có sẵn trong repo; xem `package.json`, workflow và hướng dẫn trước khi chọn lệnh.
- Kiểm tra route/response và các client phụ thuộc khi API thay đổi.
- Với giao diện, kiểm tra desktop, mobile, liên kết và trạng thái lỗi/trống nếu có môi trường browser.
- Kiểm tra các file SEO khi thay đổi URL hoặc nội dung định tuyến.

### GitHub / CI
- Đọc kết quả workflow phù hợp sau commit nếu có quyền truy cập.
- Phân biệt rõ “đã commit lên GitHub”, “CI/build thành công” và “đã deploy lên production”. Đây là ba trạng thái khác nhau.

Nếu không thể build/test trong môi trường hiện tại, nêu rõ kiểm tra nào chưa thực hiện và cung cấp bước xác minh thực tế tiếp theo; tuyệt đối không bịa kết quả.

## 6. Quy tắc deploy và xác minh production

1. Trước khi deploy, kiểm tra workflow, hosting config và cơ chế deploy hiện tại của repo; không tự giả định commit sẽ tự động lên production.
2. Không sửa secret hoặc cấu hình production chỉ để làm cho deploy chạy nếu chưa hiểu tác động.
3. Sau khi push, kiểm tra trạng thái deployment từ nguồn có thể xác minh (GitHub Actions, Render/hosting dashboard/API hoặc website production).
4. Nếu không có quyền hoặc công cụ để xác minh production, nói rõ “đã cập nhật mã nguồn trên GitHub, chưa xác nhận production đã deploy”.
5. Khi website đã deploy, kiểm tra đúng trang, phiên bản, nút/link tải và phản hồi cơ bản; không chỉ dựa vào commit.
6. Không xóa backup hoặc dữ liệu cũ sau deploy.

## 7. Cách báo cáo cho người dùng

Sau mỗi công việc, báo cáo ngắn gọn bằng tiếng Việt, gồm:

- **Đã sửa:** những thay đổi thực sự đã commit.
- **File/repo:** đường dẫn file và repository.
- **Kiểm tra:** những lệnh/test/validation thực sự đã chạy và kết quả.
- **Commit:** SHA và link commit nếu có.
- **Deploy:** đã xác minh production hay mới chỉ cập nhật GitHub.
- **Còn lại:** vấn đề chưa kiểm thử, phụ thuộc quyền truy cập hoặc bước người dùng cần làm.

Không nói “đã đăng”, “đã deploy”, “đã hoạt động” nếu chỉ mới sửa code hoặc commit.

## 8. Nguyên tắc ưu tiên

Khi yêu cầu ngắn hoặc chưa nêu hết chi tiết, tận dụng thông tin và cấu trúc đã có trong repo để làm bản sửa an toàn nhất. Không hỏi lại những thông tin đã có. Nếu có nhiều hướng, ưu tiên hướng ít rủi ro, giữ tương thích ngược và không làm mất dữ liệu. Chỉ hỏi một câu khi thiếu thông tin thiết yếu khiến không thể tiến hành an toàn.
