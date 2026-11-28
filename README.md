# Theo dõi đấu thầu

Ứng dụng nội bộ giúp Phòng Đấu thầu tìm gói thầu phù hợp và nhận email tổng hợp theo nhóm từ khóa. Tiến trình nền mặc định quét mỗi 5 phút và lưu lịch sử xử lý trong PostgreSQL.

- **Theo dõi gói thầu** và lưu phiên bản mới khi thông tin thay đổi.
- **Đọc hồ sơ PDF** bằng Poppler và nhận dạng ký tự (OCR) với Tesseract cho trang scan.
- **Chấm điểm theo từ khóa** và gửi bản tin tổng hợp cho từng người nhận khi gói thầu đạt ngưỡng.

## Mục lục

- [Kho mã nguồn](#kho-mã-nguồn)
- [Chạy demo](#chạy-demo)
- [Triển khai Linux cho Plasma](#triển-khai-linux-cho-plasma)
- [Kiến trúc và dữ liệu](#kiến-trúc-và-dữ-liệu)
- [Gửi email qua Microsoft 365](#gửi-email-thật-qua-microsoft-365)
- [Nguồn DauThau.info API PRO](#nguồn-dauthauinfo-api-pro)
- [Kết nối trực tiếp cổng Mua sắm công](#kết-nối-trực-tiếp-cổng-mua-sắm-công)
- [Phát triển và kiểm thử](#phát-triển-và-kiểm-thử)

## Kho mã nguồn

| Thành phần | Công nghệ | Kho mã nguồn |
| --- | --- | --- |
| Backend | ASP.NET Core 8, PostgreSQL | [PlasmaMed/dauthau](https://github.com/PlasmaMed/dauthau) |
| Frontend | React, TypeScript, Vite | [PlasmaMed/dauthau-web](https://github.com/PlasmaMed/dauthau-web) |

## Chạy demo

### Docker Compose

Docker Compose khởi động giao diện, API, PostgreSQL và hộp thư thử Mailpit. Chuẩn bị mã nguồn của cả hai kho theo cấu trúc dưới đây. Nếu đã có bản clone backend, chỉ cần clone frontend vào thư mục `Dauthau_web` trong kho đó.

```sh
git clone https://github.com/PlasmaMed/dauthau.git
cd dauthau
git clone https://github.com/PlasmaMed/dauthau-web.git Dauthau_web
docker compose up -d --build
```

| Kiểm tra | Địa chỉ | Kết quả mong đợi |
| --- | --- | --- |
| Giao diện | [127.0.0.1:5080](http://127.0.0.1:5080) | Đăng nhập bằng `admin` và mật khẩu demo `DauThau-demo-2026` |
| API | [127.0.0.1:5080/health](http://127.0.0.1:5080/health) | Trả về `{"status":"up"}` |
| Hộp thư thử | [127.0.0.1:8025](http://127.0.0.1:8025) | Nhận một email tổng hợp gồm bốn gói thầu mẫu sau khi quét |

Đặt `DAUTHAU_DEMO_PASSWORD` để đổi mật khẩu demo. Sau khi đăng nhập, chọn **Quét ngay** rồi mở **Lịch sử quét** để xem kết quả. Trong **Gói thầu phù hợp**, `DEMO-260002` minh họa PDF scan có OCR và `DEMO-260003` minh họa PDF có lớp văn bản. Dữ liệu demo dùng mã `DEMO-*` và địa chỉ `example.test`.

Chạy kiểm tra tích hợp từ PowerShell tại thư mục backend. Kết quả thành công bắt đầu bằng `PASS:`.

```powershell
.\scripts\smoke-demo.ps1
```

Khi hoàn tất, dừng demo bằng `docker compose down`.

### Thử giao diện độc lập

Chế độ này dùng Node.js và lưu cấu hình, lịch sử mô phỏng trong trình duyệt. Có thể thử tìm gói thầu, xem đoạn trích OCR, chỉnh từ khóa, gán người nhận và chạy **Quét ngay** với dữ liệu mẫu.

```powershell
powershell.exe -NoProfile -File .\Start-UI-Demo.ps1
```

Chạy lệnh từ PowerShell tại thư mục backend có sẵn `Dauthau_web`, rồi mở giao diện demo tại [127.0.0.1:5179](http://127.0.0.1:5179).

### Windows với bộ công cụ portable

Mở PowerShell tại thư mục gốc. Nếu terminal đang ở dấu nhắc `sh$`, gõ `exit` để trở về PowerShell. Với bản dựng và bộ công cụ portable đã chuẩn bị trong workspace, chạy:

```powershell
powershell.exe -NoProfile -File .\Start-Demo.ps1
```

Script khởi động PostgreSQL, hộp thư thử và ứng dụng trên localhost. Có thể chạy lại cùng lệnh sau khi khởi động lại máy. Dữ liệu demo và nhật ký nằm trong `.tooling/local-demo`. Hộp thư thử trên Windows chỉ lưu email cục bộ.

Script sử dụng PostgreSQL, .NET, Node.js, Poppler và Tesseract trong `.tooling`, cùng bản dựng sẵn tại `dauthau_api/bin/Release/net8.0` và `Dauthau_web/dist`. Nếu sao chép riêng mã nguồn, dùng Docker Compose hoặc chuẩn bị các phụ thuộc theo phần **Phát triển và kiểm thử**.

Nếu Windows báo `0x800711C7`, kiểm tra `.tooling/local-demo/api.err.log` và sự kiện 3077 trong **CodeIntegrity → Operational**. Smart App Control có thể chặn tệp `DauThau.Api.dll` chưa ký. Trên máy có chính sách này, dùng bản phát hành được ký bằng chứng thư được tin cậy hoặc chạy Docker Compose trên môi trường đã được phê duyệt. [Tài liệu Smart App Control của Microsoft](https://learn.microsoft.com/en-us/windows/security/application-security/application-control/smart-app-control)

## Triển khai Linux cho Plasma

Cấu hình này dùng Docker Compose và Nginx trên cùng máy chủ Linux. Phòng Thầu mở `https://dauthau.plasma.vn` qua HTTPS cổng 443. Reverse proxy chuyển giao diện đến `127.0.0.1:8090` và các đường dẫn `/api/` đến `127.0.0.1:5083`. `https://api-dauthau.plasma.vn` cũng trỏ đến cổng `5083` cho các đường dẫn `/api/` và `/health`. Giao diện gửi yêu cầu API cùng tên miền để phiên đăng nhập dùng cookie hoạt động. Các cổng `8090` và `5083` chỉ nghe trên máy chủ.

1. Trỏ hai bản ghi DNS đến reverse proxy mà Phòng Thầu truy cập được và chuẩn bị chứng chỉ HTTPS cho cả hai tên miền. Nếu dùng DNS nội bộ, kiểm tra bằng máy kết nối mạng công ty hoặc VPN.
2. Trên server, chuẩn bị cả hai kho theo cấu trúc ở phần [Docker Compose](#docker-compose). Từ thư mục backend, tạo `.env.production` theo lệnh dưới đây. Điền hai mật khẩu riêng, dùng giá trị hex từ `openssl rand -hex 32` cho mật khẩu PostgreSQL và mật khẩu quản trị ít nhất 12 ký tự. Có thể để trống Microsoft 365 client secret trong lần kiểm tra giao diện. Khi cấu hình SMTP, nhập client secret trực tiếp trên server.

   ```bash
   (umask 077; cp -n .env.production.example .env.production)
   chmod 600 .env.production
   docker compose -p dauthau-production --env-file .env.production -f compose.production.yaml config --quiet
   docker compose -p dauthau-production --env-file .env.production -f compose.production.yaml up -d --build
   curl -fsS http://127.0.0.1:5083/health
   ```

3. Dùng [mẫu Nginx](deploy/nginx/dauthau.conf.example) để cấu hình hai hostname. Sửa đường dẫn chứng chỉ theo server, đặt cấu hình vào thư mục Nginx đang nạp, rồi chạy `sudo nginx -t` trước khi nạp lại Nginx. Kiểm tra `https://api-dauthau.plasma.vn/health` và đăng nhập tại `https://dauthau.plasma.vn`.

[Cấu hình Compose](compose.production.yaml) tạo hai volume riêng cho PostgreSQL và khóa cookie. Lần triển khai đầu tắt quét và dùng cơ sở dữ liệu trống. Bật nguồn e-GP sau khi đã kiểm chứng endpoint, phản hồi và khóa liên kết của mã yêu cầu báo giá theo mục **Kết nối trực tiếp cổng Mua sắm công**.

Sau khi `/health` trả trạng thái `up`, chạy lệnh dưới đây trên Linux từ thư mục dự án để nhập 19 cụm từ cần Phòng Đấu thầu duyệt. Nhóm mới tìm theo cụm từ trong tiêu đề, danh mục, mô tả và PDF, với ngưỡng khớp là một cụm. Lệnh chạy lại chỉ bổ sung cụm còn thiếu và giữ các quy tắc đã được chỉnh. Kiểm tra kết quả trong màn hình **Nhóm từ khóa**. [Tệp nhập từ khóa Plasma](deploy/plasma-keywords.sql)

```bash
docker compose -p dauthau-production --env-file .env.production -f compose.production.yaml \
  exec -T db psql -U dauthau -d dauthau -v ON_ERROR_STOP=1 < deploy/plasma-keywords.sql
```

### Thử nút Quét ngay trên máy chủ

[Tệp cấu hình quét thủ công](deploy/compose.manual-scan.yaml) mở nút **Quét ngay** và giữ lịch tự động tắt. Chuẩn bị một thư mục đọc được bởi container, có tệp `feed.json` mới theo định dạng `EgpUnifiedFile` và thư mục `attachments`. Bộ thu thập e-GP cung cấp tệp này, còn nút trên giao diện xử lý tệp đã có. Khai báo đường dẫn tuyệt đối của thư mục qua `DAUTHAU_EGP_INPUT_DIR`. Nhập secret Microsoft 365 trên server và gán `it2@plasma.vn` cho nhóm cần thử. Cấu hình thử giới hạn cả mục gửi mới và việc gửi thư chờ ở địa chỉ `it2@plasma.vn`.

```bash
docker compose -p dauthau-production --env-file .env.production \
  -f compose.production.yaml -f deploy/compose.manual-scan.yaml up -d --build --no-deps app
```

## Kiến trúc và dữ liệu

```mermaid
flowchart LR
    FE[React] --> API[ASP.NET Core Web API]
    API --> DB[(PostgreSQL)]
    W[Polling Worker] --> S[Adapter nguồn]
    S --> D[Lưu phiên bản và loại trùng]
    D --> P[Poppler và Tesseract theo trang]
    P --> M[Đối soát và chấm điểm]
    M --> O[Hàng đợi email]
    O --> E[SMTP digest]
    D --> DB
    M --> DB
    O --> DB
```

Backend là modular monolith trong [dauthau_api](dauthau_api). Các module Polling, Documents, Matching, Configuration, Notification và Audit chạy cùng tiến trình với Web API. Trong Docker image, ASP.NET Core phục vụ ứng dụng React và API trên cùng địa chỉ. [Kho mã frontend](https://github.com/PlasmaMed/dauthau-web)

| Bảng | Vai trò |
| --- | --- |
| `packages`, `package_versions` | Mã gói duy nhất và phiên bản duy nhất theo gói. Lưu dữ liệu chuẩn hóa, `raw_payload`, trạng thái xử lý và lịch thử lại. |
| `document_pages`, `matches` | Nội dung từng trang, phương pháp TEXT/OCR, điểm và bằng chứng theo nhóm từ khóa. |
| `keyword_groups`, `keywords`, `recipients`, `group_recipients` | Nhóm, từ khóa động, trọng số, ngưỡng, địa chỉ và quan hệ nhóm–người nhận. |
| `configuration_revision` | Phiên bản cấu hình để worker nạp lại cache sau khi quản trị viên lưu. |
| `poll_runs`, `source_errors` | Thời điểm, số liệu, trạng thái, lý do lỗi và phản hồi nguồn để chẩn đoán. |
| `notifications` | Hàng đợi, mã digest và trạng thái gửi. Khóa chính `(package_id, recipient_email)` áp dụng cho mọi phiên bản. |

[Schema PostgreSQL](dauthau_api/Database/schema.sql) được áp dụng lúc API khởi động. Khi đã có lưu lượng thật, dùng migration có phiên bản cho các thay đổi tiếp theo. Khóa advisory gắn với kết nối PostgreSQL giữ một chu kỳ tại một thời điểm giữa các tiến trình. Worker đặt thời hạn chạy 15 phút, chỉ xử lý tuần tự và tự ghi nhận chu kỳ bị gián đoạn khi tiếp quản. Cấu hình tải nguồn có timeout, exponential backoff và tôn trọng `Retry-After` trong thời hạn chu kỳ. Phiên bản có lỗi PDF còn trong hàng chờ để thử lại.

### Quy tắc đối soát

Hệ thống chuẩn hóa chữ hoa, dấu tiếng Việt (kể cả `đ`) và dấu phân cách, rồi so sánh ở ranh giới từ. `EXACT_PHRASE` yêu cầu các token đứng liền nhau và đúng thứ tự. `ALL_TOKENS` yêu cầu đủ token trong cùng vùng hoặc trang. `ANY_TOKEN` cần ít nhất một token. Các cụm AND/NOT được kiểm tra trên toàn bộ gói và từng trang PDF.

Điểm nhóm bằng tổng của **trọng số từ khóa × trọng số vùng**. Mỗi từ khóa chỉ cộng điểm một lần cho mỗi loại vùng, kể cả nội dung lặp trên nhiều trang. Giao diện ghi nhận vị trí khớp đầu tiên theo từng loại vùng. Thay đổi cấu hình áp dụng từ chu kỳ xử lý kế tiếp. Kết quả đã lưu vẫn phản ánh quy tắc tại thời điểm đối soát. Danh sách hiển thị phiên bản khớp gần nhất đã thu thập của từng gói.

### PDF và email

Poppler lấy lớp văn bản và giữ số trang. Trang ít chữ được dựng ảnh và đưa qua Tesseract với `vie+eng`. Cấu hình mặc định giới hạn 30 MiB và 300 trang mỗi tệp. Chất lượng ảnh, bố cục phức tạp hoặc trang có lớp chữ dày nhưng chứa nội dung scan có thể ảnh hưởng độ bao phủ. Khi gặp lỗi tải hoặc xử lý, gói được thử lại và chi tiết xuất hiện trong nhật ký.

Mỗi chu kỳ gom một digest cho từng địa chỉ đủ điều kiện. Email có phần HTML và văn bản, gồm số TBMT, thời gian đăng tải, chủ đầu tư, bên mời thầu, tên và giá gói thầu, tên dự án, địa điểm, thời điểm đóng thầu và lý do khớp. Dữ liệu còn thiếu được ghi rõ trong bảng. `Smtp:AppBaseUrl` là địa chỉ ứng dụng mà người nhận mở được, dùng để tạo liên kết **Theo dõi thông tin thầu**.

Bản tin HTML đặt số gói phù hợp, số nhóm và hạn gần nhất ở đầu thư. Các gói còn thời hạn được xếp theo hạn đóng thầu. Mỗi gói có phần giá, thời hạn, thông tin chung, tên hồ sơ và bằng chứng khớp nếu nguồn cung cấp. Mẫu HTML và PNG trong `dauthau_api/Notification/Assets` được nhúng vào bản dựng API. Logo trong chân thư được đính kèm nội tuyến bằng CID. [Logo trên website Plasma Việt Nam](https://plasma.vn/wp-content/uploads/2021/12/logo-ngang.png)

PostgreSQL lưu kết quả khớp và hàng đợi trong cùng giao dịch. Khi máy chủ SMTP xác nhận, hệ thống lưu trạng thái `SENT`. Lỗi kết nối hoặc xác thực giữ email ở `PENDING` để thử lại trong chu kỳ sau. Nếu mất xác nhận trong lúc gửi, trạng thái là `UNCERTAIN` để đối soát bằng tiêu đề `X-DauThau-Digest-Id` tại máy chủ thư. Chỉ thử gửi lại sau khi xác minh máy chủ chưa chấp nhận digest.

### Cấu hình email và tài khoản Phòng Đấu thầu

Quản trị viên có thể mở **Cấu hình → Cấu hình email** để bật hoặc tắt gửi bản tin, đặt máy chủ gửi, địa chỉ người gửi và URL website trong thư. Trang hỗ trợ Microsoft 365 OAuth2, tài khoản SMTP có TLS và relay không xác thực. Chọn **Lưu cấu hình** rồi **Kiểm tra kết nối** để xác minh SMTP bằng cấu hình đã lưu. Thao tác kiểm tra chỉ kết nối và xác thực. Worker nạp cấu hình ở lần gửi tiếp theo, kể cả với bản tin còn trong hàng chờ.

Trước lần lưu đầu tiên, ứng dụng dùng các biến `Smtp__*` hoặc `appsettings`. Sau khi lưu, cấu hình trên website được dùng ưu tiên và được mã hóa bằng ASP.NET Core Data Protection. Khi sao lưu hoặc di chuyển môi trường, giữ cả cơ sở dữ liệu lẫn thư mục khóa `Admin__KeyDirectory` (volume `/keys` với Docker). Giới hạn người nhận `Smtp__AllowedRecipient` được đặt trên máy chủ.

Cũng tại **Cấu hình email**, quản trị viên đặt mật khẩu riêng cho tài khoản **`phongdauthau`**. Tài khoản được kích hoạt sau lần đặt mật khẩu đầu tiên và có quyền xem tổng quan, tìm gói thầu và mở chi tiết. Khi quản trị viên đổi mật khẩu, các phiên đăng nhập cũ của tài khoản hết hiệu lực.

### Gửi email thật qua Microsoft 365

Quản trị viên IT cần cấp một hộp thư gửi, một ứng dụng Microsoft Entra có quyền ứng dụng Exchange Online `SMTP.SendAsApp` đã được cấp admin consent và đăng ký service principal trong Exchange. IT cấp quyền cần thiết trên hộp thư gửi và cho phép SMTP AUTH theo chính sách của tổ chức. [Hướng dẫn OAuth SMTP của Microsoft](https://learn.microsoft.com/en-us/exchange/client-developer/legacy-protocols/how-to-authenticate-an-imap-pop-smtp-application-by-using-oauth/)

Dùng mục `Smtp` từ [cấu hình Microsoft 365 mẫu](dauthau_api/Smtp.Microsoft365.example.json) trong cấu hình của môi trường chạy thật. Điền `From`, `Microsoft365:TenantId`, `Microsoft365:ClientId` và URL ứng dụng nội bộ. Cấp secret qua kho bí mật của môi trường hoặc biến `Smtp__Microsoft365__ClientSecret`. Sau khi cấp quyền, dùng `smtp.office365.com`, cổng 587, STARTTLS và OAuth2. [Tài liệu SMTP submission của Microsoft](https://learn.microsoft.com/en-us/exchange/mail-flow-best-practices/how-to-set-up-a-multifunction-device-or-application-to-send-email-using-microsoft-365-or-office-365)

Nếu triển khai trực tiếp trên máy, đặt `appsettings.Microsoft365.json` cạnh bản chạy API và chọn môi trường `Microsoft365` bằng `ASPNETCORE_ENVIRONMENT`. IT điền **một hộp thư gửi** đã được cấp quyền vào `Smtp:From`. Danh sách địa chỉ nhận được cấu hình ở mục **Người nhận email** và gán vào các nhóm từ khóa. Tệp theo môi trường này được loại khỏi Git và Docker build context. Với Docker, cấu hình các giá trị tương ứng khi triển khai container.

`Start-Demo.ps1` và Docker Compose mẫu định tuyến email vào hộp thư thử. Dùng cơ sở dữ liệu riêng cho môi trường gửi thật để giữ lịch sử và quy tắc chống trùng độc lập.

Sau khi cấp quyền cho hộp thư, chạy `.\scripts\Test-Microsoft365Smtp.ps1` trong PowerShell tại thư mục dự án để kiểm tra xác thực OAuth2. Script dùng client secret từ môi trường hoặc hỏi nhập ẩn trong phiên hiện tại, rồi gửi lệnh SMTP `NOOP` để kiểm tra kết nối đã xác thực.

Thêm `-SendTest` để gửi một thư kiểm tra SMTP đến `it2@plasma.vn`. Thư kiểm tra có tiêu đề bắt đầu bằng `[TEST] DauThau Microsoft 365` và gửi trực tiếp qua SMTP, ngoài hàng đợi thông báo của ứng dụng.

Sau khi thư kiểm tra đã đến Outlook, có thể kiểm tra toàn bộ luồng email HTML và lịch sử bằng `.\Start-Demo.ps1 -Microsoft365Test`. Chế độ này dùng cơ sở dữ liệu thử riêng, dữ liệu gói thầu mẫu và chỉ cho phép bật địa chỉ nhận `it2@plasma.vn`. Script hỏi nhập client secret nếu biến môi trường chưa có. Mở [lịch sử gửi của bản thử Microsoft 365](http://127.0.0.1:5081/#notifications) bằng tài khoản demo. Mỗi gói phù hợp có một dòng trạng thái và các gói trong cùng email dùng chung mã digest.

## Nguồn DauThau.info API PRO

Worker lấy hai danh sách `ListAllTbmt` và `ListAllKhlcnt` theo lịch `Polling__IntervalSeconds=300`. Mỗi lượt lấy các bản ghi mới công bố và các bản sửa đổi trong khoảng nhìn lại (mặc định 30 phút). Có thể tăng `Source__DauThauInfo__LookbackMinutes` để đọc bù sau gián đoạn, tối đa 10.080 phút. Nguồn vẫn dùng mã gốc và hậu tố phiên bản để chống gửi trùng. Danh sách API cung cấp thông tin thông báo và kế hoạch để lọc. Mã kế hoạch chỉ gắn vào bản ghi có mã kế hoạch được nguồn cung cấp. [Tài liệu API](https://github.com/vinades/api.dauthau.info/wiki/)

- **Thử local.** Chọn `Source__Mode=DauThauInfoSample` với cơ sở dữ liệu thử, cấu hình quy tắc và người nhận thử, rồi dùng SMTP cục bộ. Chế độ này đọc [phản hồi mẫu](dauthau_api/Demo/dauthau-info-api.json) và sử dụng cùng bộ đọc JSON của nguồn thật.
- **Nguồn thật.** Chọn phương thức `md5_verify` trên tài khoản API PRO và khai báo IP đi Internet theo yêu cầu nhà cung cấp. Cấp `Source__DauThauInfo__ApiKey` và `Source__DauThauInfo__ApiSecret` qua biến môi trường của tiến trình. Khi dùng Compose, truyền các biến qua mục môi trường của container hoặc tệp override riêng. Đặt `Source__Mode=DauThauInfo` và `Polling__Enabled=true` sau khi thử với khóa được cấp. Kiểm tra hạn mức, phí cho các lượt truy vấn phân trang và độ trễ đồng bộ trước khi chạy liên tục.

## Kết nối trực tiếp cổng Mua sắm công

Luồng vận hành mục tiêu là worker kiểm tra nguồn trực tiếp từ `muasamcong.mof.gov.vn` mỗi 5 phút (`Polling__IntervalSeconds=300`). Sau khi lưu các bản ghi, tool lọc theo từ khóa và gửi email cho người nhận đã cấu hình khi có gói phù hợp chưa được báo. Khi không có gói đủ điều kiện, tool chỉ lưu kết quả chu kỳ trong **Lịch sử quét**.

Mặc định của [appsettings.json](dauthau_api/appsettings.json) là `Disabled`. Compose dùng nguồn `Demo` và một cơ sở dữ liệu thử. [Mẫu cấu hình e-GP](dauthau_api/Source.Egp.example.json) đặt `muasamcong.mof.gov.vn` trong danh sách máy chủ được phép và để trống `Endpoint` đến khi có địa chỉ tích hợp được e-GP xác nhận. Trang tra cứu dùng reCAPTCHA cho thao tác tìm kiếm trên trình duyệt. [Tra cứu TBMT, KHLCNT và yêu cầu báo giá trên e-GP](https://muasamcong.mof.gov.vn/web/guest/contractor-selection?render=search)

Phản hồi tìm kiếm đã xem trong Chrome chứa danh sách tại `page.content` và thông tin phân trang như `page.currentPage`, `page.pageSize` và `page.totalPages`. Mẫu e-GP lưu đường dẫn danh sách đã quan sát. Cần kiểm chứng phương thức truy cập định kỳ và cách yêu cầu trang tiếp theo trước khi bật nguồn. Với mã yêu cầu báo giá, cần trường chứa mã trên bản ghi gói thầu hoặc mã định danh do e-GP cung cấp để liên kết hai bản ghi. Khi chưa xác minh được liên kết, email và chi tiết gói thầu để trống mã này.

Mẫu e-GP dùng `notifyNo` làm mã định danh và `notifyVersion` làm phiên bản, cần đối chiếu thêm với một gói có bản sửa đổi trước khi vận hành. `notifyNoStand` giữ số TBMT đầy đủ để hiển thị. Đường dẫn như `bidName.0` lấy phần tử đầu của mảng, áp dụng tương tự cho giá và địa điểm trong mẫu hiện tại. Mẫu diễn giải ngày giờ không kèm múi giờ theo giờ Việt Nam qua `DefaultUtcOffsetMinutes` bằng `420`. Ngày giờ có múi giờ ghi rõ giữ nguyên độ lệch từ nguồn.

Mẫu TBMT lưu cấu trúc POST quan sát được trên cổng với `pageSize` là `10`, `pageNumber` kiểu chuỗi, loại `es-notify-contractor` và bộ lọc `caseKHKQ not_in ["1"]`. Đồng thời kiểm tra loại bản ghi trước khi đọc để tránh dùng nhầm kết quả KHLCNT hoặc YCBG. Hai trang đã được xác nhận bằng kiểm thử mô phỏng. Đường truy cập trực tiếp và khoảng thời gian quét dữ liệu thật cần được xác minh trước khi bật nguồn.

[Mẫu kết quả KHLCNT](dauthau_api/Source.Egp.Khlcnt.example.json) đọc bản ghi `es-plan-project-p`. Mẫu dùng `planNo`, `planVersion`, `planNoStand` và đọc `investTotal` để hiển thị **Dự toán mua sắm**. Bản ghi kế hoạch giữ trống số TBMT và hạn đóng thầu nếu phản hồi chỉ có dữ liệu cấp kế hoạch. Cấu hình mẫu vẫn để trống `Endpoint` và dùng chế độ `Disabled` trong khi xác minh quyền truy cập từ worker.

Khi chọn **YCBG** trên cổng, e-GP trả bản ghi loại `es-ycbg`. [Mẫu đọc kết quả YCBG](dauthau_api/Source.Egp.Ycbg.example.json) kiểm tra loại bản ghi và ghép `notifyNo` với `notifyVersion` để hiển thị mã đầy đủ như `RQ2600109397-00`. Mẫu dùng `pageNumber` bắt đầu từ `0`, mỗi trang 10 kết quả, rồi đối chiếu `page.currentPage` và dừng ở `page.last`. Bản ghi YCBG giữ riêng đến khi nguồn cung cấp liên kết với một TBMT hoặc KHLCNT. Mẫu vẫn tắt và chưa chạy song song với lượt quét TBMT.

`HttpJson` hỗ trợ GET hoặc POST trang đầu, đường dẫn trường lồng nhau theo dấu chấm, danh sách tệp và liên kết trang tiếp theo bằng GET. Khi e-GP cung cấp nguồn JSON tương thích, chép mục `Source` từ mẫu e-GP vào `appsettings.Production.json` hoặc đặt biến môi trường tương ứng. Điền địa chỉ, phương thức, đường dẫn danh sách và ánh xạ trường theo phản hồi đã xác minh trước khi đổi `Mode` sang `HttpJson`. Xem [ví dụ ánh xạ JSON](dauthau_api/Source.example.json) để biết cú pháp. URL phải dùng HTTPS, cổng mặc định và hostname nằm trong `AllowedHosts`. Adapter hỗ trợ `Source__BearerHost` và `Source__BearerToken` nếu nguồn yêu cầu. Dùng mã gói ổn định qua các bản sửa đổi. Nếu nguồn thiếu mã phiên bản, adapter dùng checksum của dữ liệu chuẩn hóa. Khi tài liệu thay đổi tại nguyên URL, nguồn cần cung cấp mã phiên bản mới để kích hoạt xử lý.

Ánh xạ `noticeNumber` cho số TBMT, `planNumber` cho mã KHLCNT và `quotationRequestNumber` cho mã yêu cầu báo giá. Email và trang chi tiết gói thầu hiển thị các mã có trong dữ liệu nguồn. Ô tìm kiếm tra cứu được theo cả ba mã. Dùng đường dẫn trường thực tế trong dữ liệu nguồn để ánh xạ các giá trị này.

### Thử quét TBMT, KHLCNT và YCBG có nội dung chi tiết

`EgpUnifiedFile` đọc một tệp JSON đã được nguồn cung cấp hoặc quy trình xuất dữ liệu chuẩn hóa. Trong cấu hình local, dùng `Source__Mode=EgpUnifiedFile`, `Source__ExportPath` là đường dẫn tệp và `Polling__IntervalSeconds=300`, cùng PostgreSQL và SMTP thử. [Mẫu cấu hình](dauthau_api/Source.Egp.Unified.example.json) để chế độ `Disabled`.

Tệp gồm ba mục `tbmt`, `khlcnt` và `ycbg`. Mỗi mục có `complete` và `items`. Đặt `complete: true` sau khi đã đọc đủ phạm vi trang của lượt quét. Ví dụ tệp chỉ có một YCBG:

```json
{
  "tbmt": { "complete": true, "items": [] },
  "khlcnt": { "complete": true, "items": [] },
  "ycbg": {
    "complete": true,
    "items": [
      {
        "code": "RQ2600900001-00",
        "title": "Mua sắm bổ sung",
        "description": "",
        "goods": [{ "name": "Máy tiệt khuẩn plasma", "specifications": "Dung tích 100 lít" }],
        "attachments": [],
        "detailsComplete": true
      }
    ]
  }
}
```

- Dùng mã thực tế bắt đầu bằng `IB`, `PL` hoặc `RQ` tương ứng. `version`, `buyer`, `publishedAt`, `closesAt` và `detailUrl` là tùy chọn. Giá trị ngày giờ ISO 8601 nên ghi rõ múi giờ. Mã gốc dùng để chống gửi trùng cho từng người nhận, kể cả khi nội dung được cập nhật.
- Chỉ đặt `detailsComplete: true` sau khi đã kiểm tra mô tả, danh mục hàng hóa và hồ sơ. Trường đã được kiểm tra và thực sự trống dùng chuỗi hoặc mảng rỗng. Khi thiếu nội dung, lịch sử ghi trạng thái `PARTIAL` và chờ nhận lại bản ghi đó ở một lượt tiếp theo.
- Hồ sơ có dạng `{"name":"danh-muc.pdf","url":"https://..."}`. URL HTTPS phải thuộc máy chủ đã cấu hình. Khi dùng `Source__AttachmentDirectory`, `url` có thể là tên tệp PDF nằm trực tiếp trong thư mục này. Dùng tên mới hoặc URL mới khi thay tệp, hoặc cập nhật phiên bản bản ghi. Chuyển nội dung từ định dạng khác sang PDF ở đầu nguồn nếu cần đưa vào phạm vi quét.
- Worker dùng phạm vi `SCOPE` cho danh mục hàng hóa và thông số, `DESCRIPTION` cho mô tả và `PDF_CONTENT` cho hồ sơ. Có thể thêm `TITLE` trong quy tắc địa phương. Ví dụ thử với cụm chính xác `máy tiệt khuẩn plasma` và điểm tối thiểu bằng hoặc thấp hơn trọng số của từng phạm vi.
- Ghi tệp mới bên cạnh tệp đang dùng rồi đổi tên sau khi ghi hoàn tất. Tệp được kiểm tra tuổi và dung lượng theo cùng cơ chế với `EgpJsonFile`. Probe Chrome hiện xuất TBMT dạng `page.content`. Để vận hành cả ba loại, quy trình cấp dữ liệu cần xuất theo cấu trúc trên và hoàn tất từng trang chi tiết.

#### Xuất JSON từ Chrome trong bản thử local

Bộ xuất `.tooling/qa/egp-unified-export.cjs` mở Chrome có giao diện trên Windows, chọn từng loại trong tìm kiếm nâng cao, dùng lớp phân trang của e-GP và mở liên kết chi tiết do cổng hiển thị. Chế độ thử `--today` chọn ngày đăng tải hiện tại. `--pages` giới hạn số trang mỗi loại và `--details` giới hạn số bản ghi mở trong các trang đó. Mỗi loại ghi số trang đã đọc, số bản ghi trên danh sách và lỗi lấy chi tiết. Có thể dùng `--include-links` để đọc thêm một số bản ghi xác định trong QA từ tệp JSON có ba mục; mỗi mục là mảng `{"url":"https://muasamcong.mof.gov.vn/…","title":"Tên bản tin"}`. Các đường dẫn phải trỏ đến chi tiết công khai đúng loại trên e-GP.

```powershell
node .tooling/qa/egp-unified-export.cjs --today --pages 2 --details 2 --cycles 2 --output C:/Temp/egp-local/feed.json
```

Cài Node.js và Chrome. Nếu chưa có Playwright Core trong `.tooling/qa`, chạy `npm ci` tại thư mục đó. `--cycles 2` thực hiện hai lượt bắt đầu cách nhau 300 giây nếu lượt đầu hoàn tất trong khoảng đó. Dùng `--details` đủ lớn để mở tất cả bản ghi trong các trang đã chọn. Giữ worker đọc sau khi Chrome ghi xong tệp. Trong WSL, đặt `Source__ExportPath` thành `/mnt/c/Temp/egp-local/feed.json` và `Source__AttachmentDirectory` thành `/mnt/c/Temp/egp-local/attachments`. Giữ quy tắc nhận thư và SMTP ở cơ sở dữ liệu thử, với SMTP trên loopback.

Khi Windows đã chạy VNeGP Client Agent, thêm `--agent` để cho phép cổng e-GP kết nối với Agent trên localhost trong phiên Chrome thử. Bộ xuất thực hiện các lượt tải qua Agent tuần tự. Thêm `--convert-office-wsl` để chuyển tệp Word và Excel tải được sang PDF bằng LibreOffice trong Ubuntu WSL với mạng bị cô lập. Tệp chuyển đổi được lưu theo mã băm của tệp gốc để các lượt sau sử dụng lại. Cần [VNeGP Client Agent đã xác minh chữ ký số](https://muasamcong.mof.gov.vn/vi/web/guest/guideline-contractors) đang chạy trên Windows và LibreOffice trong bản phân phối Ubuntu nếu dùng chuyển đổi.

Bộ xuất lưu PDF tải thành công bằng mã băm nội dung và ghi rõ hồ sơ chưa lấy được. `Source__AcceptPartialDetails=true` cho phép worker thử lọc các trường đã đọc khi còn thiếu tệp. Lượt quét vẫn ghi `PARTIAL`, kể cả khi đã gửi cảnh báo cho một bản ghi có bằng chứng trùng khớp. Mặc định chỉ lọc bản ghi có chi tiết đầy đủ. Một số nút tải yêu cầu [VNeGP Client Agent của e-GP](https://muasamcong.mof.gov.vn/vi/web/guest/guideline-contractors). Trường hợp cổng yêu cầu Agent, đăng nhập hoặc xác thực được ghi vào kết quả.

#### Đo độ bao phủ và lưu hồ sơ chờ

```powershell
node .tooling/qa/egp-unified-export.cjs --coverage --agent --convert-office-wsl --overlap-minutes 30 --pages 16 --details 2 --cycles 2 --output C:/Temp/egp-coverage/feed.json
```

Chế độ `--coverage` tra cứu theo ngày đăng từ hôm qua đến hôm nay, không lọc trước bằng từ khóa. Mỗi loại có một mốc quét thành công riêng. Bộ xuất đọc đến khi gặp hai trang liên tiếp cũ hơn mốc đó trừ 30 phút hoặc hết danh sách. Mặc định đọc tối đa 16 trang mỗi loại. Bộ xuất đối chiếu lại trang đầu, ghi nhận phiên bản lặp giữa các trang và kiểm tra thứ tự ngày đăng. Nếu chạm trần mà chưa đủ độ bao phủ, trang đầu đổi, mốc nằm ngoài phạm vi ngày hoặc chưa kiểm chứng được thứ tự cần thiết, bộ xuất ghi `PARTIAL`, nêu nguyên nhân và giữ mốc cũ để đọc bù.

Trong JSON, báo cáo của mỗi loại có số trang, số phiên bản đã đọc, số mã phiên bản `00` có ngày đăng nằm giữa hai lượt quan sát, và danh sách `codesPublishedBetween` của các mã phiên bản trong khoảng đó. Dùng danh sách này để đối chiếu với `seen` và `pending` trong tệp trạng thái. Giá trị lượt đầu là `null` khi chưa có lượt trước để so sánh. Với lượt chưa đủ độ bao phủ, các số đếm chỉ phản ánh dữ liệu nhìn thấy. Trường ngày cập nhật riêng chưa được xác minh, nên số phiên bản khác dùng mốc ngày đăng mà danh sách trả về.

Hồ sơ còn chờ gồm bản ghi chưa mở, bản ghi đã mở cần thử lại và số tệp đã xác định còn thiếu. Tệp `feed.json.coverage-state.json` lưu trạng thái và hàng chờ qua lần khởi động lại. Phạm vi hàng chờ gồm các mã đã quan sát trong các trang quét, kể cả trang dùng để đối chiếu mốc cũ. Dùng cùng đường dẫn đầu ra để tiếp tục một đợt đo. Mỗi lượt xuất được lưu trong `feed.json.runs` để đọc bù nếu worker bỏ lỡ tệp mới nhất. Tệp `.lock` ngăn hai tiến trình dùng cùng trạng thái. Sau khi tiến trình thoát bất thường, xác nhận PID trong khóa đã dừng trước khi xóa khóa còn sót.

Giới hạn `--details` là số hồ sơ mở mỗi loại trong một lượt. Trong lần thử local, kiểm tra riêng hàng chờ trích xuất của worker trong bảng `package_versions` bằng số phiên bản có `processed_at IS NULL` và số phiên bản trong nhóm đó có `attempt_count > 0`. Chỉ số này đo phần worker đã nhận, còn số trong `coverage.detail` đo phần Chrome chưa lấy đủ.

#### Chạy riêng danh sách và hàng chờ chi tiết

Chạy hai lệnh trong hai cửa sổ PowerShell với cùng đường dẫn đầu ra. Có thể sao chép tệp trạng thái từ lần đo trước vào `feed.json.coverage-state.json` để tiếp tục hàng chờ. Tùy chọn `--state` cho phép giữ cùng trạng thái khi chuyển tệp đầu ra.

```powershell
node .tooling/qa/egp-unified-export.cjs --coverage --list-only --pages 16 --cycles 2 --output C:/Temp/egp-split/feed.json
node .tooling/qa/egp-unified-export.cjs --coverage --detail-only --agent --convert-office-wsl --details 6 --detail-minutes 12 --retry-minutes 10 --output C:/Temp/egp-split/feed.json
```

- **Danh sách** dùng chu kỳ 300 giây và ghi từng báo cáo vào thư mục `feed.json.lists`. Lượt này chỉ cập nhật các mã đang chờ và mốc độ bao phủ.
- **Chi tiết** mở luân phiên các loại, tối đa `--details` hồ sơ mỗi loại trong một đợt lấy việc. Hết thời lượng thử thì hoàn thành mục đang đọc và ngừng lấy mục mới. Hồ sơ thiếu dữ liệu được thử lại sau thời gian chờ. Khi có phiên bản mới trong lúc đọc, kết quả phiên bản cũ không gỡ mục mới khỏi hàng chờ.
- Mỗi kết quả chi tiết được ghi ngay vào `feed.json`, giữ các phiên bản đã xuất cho tới khi đổi tệp. Worker local có thể đọc tệp này theo lịch riêng. Nếu tệp đạt 10 MiB, lưu trữ và đổi đường dẫn đầu ra rồi tiếp tục với cùng tệp trạng thái. Cấu hình SMTP thử trên loopback khi cần kiểm tra email.

### Nhập JSON TBMT do trình duyệt xuất để thử local

Probe chẩn đoán trong `.tooling/qa/egp-public-check.cjs` có tùy chọn `--export <đường dẫn JSON>` để ghi TBMT lấy qua thao tác tìm kiếm bình thường. Dùng `--pages 2` để thử hai trang và `--keyword "máy chủ"` để chọn từ khóa. Probe đi qua các nút phân trang đến khi gặp trang cuối hoặc đạt số trang đã chọn. Tạo thư mục đích trước khi chạy. Tệp chỉ chứa các trường phục vụ ánh xạ TBMT và được thay thế sau khi tất cả các trang trong lượt đều được đọc thành công.

Sao chép mục `Source` từ `Source.Egp.example.json` vào cấu hình riêng để giữ ánh xạ và danh sách máy chủ. Đặt `Source__Mode=EgpJsonFile`, `Source__ExportPath` trỏ đến tệp đã xuất, rồi chạy với PostgreSQL thử và SMTP local. Worker báo lỗi nguồn nếu tệp quá 15 phút theo mặc định (`Source__ExportMaxAgeMinutes`). Worker đọc chung các bản ghi từ các trang đã xuất. Theo dõi `reachedLastPage` trong log Chrome để biết đã đến cuối kết quả hay mới quét một phần. Giữ lịch Chrome và worker cách nhau đủ để worker đọc tệp sau khi lượt Chrome hoàn tất. Kiểm chứng khả năng chạy trên Linux trước khi dùng để vận hành.

### Nhận bản tin chính thức khi chưa có endpoint chạy nền

Tài khoản vai trò Nhà thầu có thể mở **Trang cá nhân → Cơ hội đấu thầu tiềm năng → Tạo bộ lọc**, chọn TBMT hoặc KHLCNT và bật nhận qua email. Hướng dẫn mô tả việc gửi định kỳ mỗi ngày và có liên kết tải danh sách chi tiết. Kiểm tra lại tần suất trong giao diện đang sử dụng. Phạm vi YCBG qua email chưa được xác minh. [Cổng e-GP](https://muasamcong.mof.gov.vn/home) · [Hướng dẫn chức năng e-GP, bản PDF lưu trên website khác](https://dauthau.asia/uploads/news/2024_11/6co-hoi-dau-thau-tiem-nang.pdf)

Có thể dùng hộp thư thử của Plasma để nhận bản tin chính thức. [Mẫu cấu hình nhận bản tin](dauthau_api/Source.Egp.Mail.example.json) để nguồn ở `Disabled`. Kiểm tra một email thật trước để điền đúng người gửi, tiền tố tiêu đề và định dạng tệp. Phương án này nhận được dữ liệu theo lịch gửi của e-GP.

- `EgpEml` đọc bản sao `.eml` từ `Source__Mail__SamplePath`, đối chiếu `Source__Mail__SenderAddress` và `Source__Mail__SubjectPrefix`, sau đó lấy CSV đính kèm hoặc tải CSV qua link có nhãn `Tại đây` trên `muasamcong.mof.gov.vn`. Dùng cơ sở dữ liệu và SMTP cục bộ khi chạy thử. Các định dạng báo cáo khác cần kiểm tra trên mẫu thật.
- `EgpMail` định kỳ đọc hộp thư qua Microsoft Graph với `Source__Mail__Mailbox`, `Source__Mail__FolderId`, `Source__Mail__TenantId`, `Source__Mail__ClientId` và `Source__Mail__ClientSecret`. Dùng ứng dụng đọc thư được giới hạn vào hộp thư thử với quyền `Application Mail.Read` trong Exchange Application RBAC. Cấu hình client secret trực tiếp trong môi trường vận hành. Thư mục chỉ nhận bản tin e-GP phù hợp, vì worker xét tối đa 25 thư trong khoảng đọc. Worker đọc thư và dùng mã gói trong cơ sở dữ liệu để tránh gửi lại. Hai chế độ đọc bản tin chỉ xử lý TBMT và KHLCNT. [Microsoft Graph đọc MIME](https://learn.microsoft.com/en-us/graph/api/message-get?view=graph-rest-1.0) · [Exchange Application RBAC](https://learn.microsoft.com/en-us/exchange/permissions-exo/application-rbac)

Chế độ `EgpCsv` cho phép thử phần xử lý danh sách tải về. Chuẩn bị CSV UTF-8, phân cách bằng dấu phẩy, với hàng đầu là tiêu đề. Bảng mẫu TBMT có các cột `Mã TBMT`, `Tên gói thầu`, `Tên bên mời thầu`, `Ngày đăng tải`, `Ngày đóng thầu`. Có thể thêm `Mã KHLCNT`, `Mã YCBG` hoặc `Link chi tiết` khi có dữ liệu thực. Ngày dùng giờ Việt Nam theo dạng `dd/MM/yyyy HH:mm:ss`. Đặt `Source__Mode=EgpCsv` và `Source__ExportPath` trỏ đến tệp trên một bản local có cơ sở dữ liệu riêng. Bản thử dùng SMTP cục bộ hoặc để trống `Smtp__Host`. Chép xong tệp rồi bấm **Quét ngay**. Dùng nút tra cứu theo mã trong email khi CSV chưa có link chi tiết chính thức. Chế độ này đọc tệp tại máy mỗi lần quét và cần đầu vào CSV được chuẩn bị sẵn.

Trong môi trường vận hành, dùng HTTPS với reverse proxy, đặt mật khẩu quản trị ít nhất 12 ký tự, dùng kết nối PostgreSQL theo chính sách hạ tầng và lưu khóa cookie tại thư mục bền vững qua `Admin__KeyDirectory`. Thiết lập phạm vi dữ liệu bắt đầu tại nguồn theo chính sách Phòng Thầu trước lần quét thật đầu tiên vì các bản ghi đủ điều kiện trong lần nạp đầu cũng có thể tạo email.

## Phát triển và kiểm thử

Trên Windows, có thể dùng bản portable hoặc chạy cùng Dockerfile với Linux nếu máy có Docker. Worker cấu hình chu kỳ qua `Polling__IntervalSeconds`. Log console kèm giờ UTC, mã chu kỳ, số trang, HTTP status, số bản ghi đọc được và thời điểm kết thúc phân trang. HTTP `401` và `403` được ghi là lỗi quyền truy cập của nguồn. Log HTTP của nguồn ghi theo trang và status, tránh đưa URL hoặc thông tin xác thực vào log.

Nếu dùng Playwright để kiểm thử luồng tra cứu bằng trình duyệt, ghim cùng phiên bản Playwright và browser trên Windows và Linux. Chạy kiểm thử trình duyệt tách khỏi container API để giảm tài nguyên trên server. Token reCAPTCHA chỉ dùng cho xác minh của lượt tra cứu trên cổng. Worker cần kênh truy cập được e-GP cấp cho ứng dụng để quét trực tiếp theo lịch. [Playwright .NET trên Docker](https://playwright.dev/dotnet/docs/docker) · [Vòng đời token reCAPTCHA](https://developers.google.com/recaptcha/docs/verify#token_restrictions)

Cần .NET 8 SDK, Node.js 22, PostgreSQL, Poppler và Tesseract có `vie` và `eng` trong PATH. Tạo cơ sở dữ liệu trống và chạy backend trong thư mục dự án API. Ví dụ với PowerShell và cơ sở dữ liệu PostgreSQL local đã tạo sẵn:

```powershell
$env:ConnectionStrings__Postgres = 'Host=127.0.0.1;Database=dauthau;Username=dauthau;Password=your-local-password'
$env:Admin__Password = 'DauThau-demo-2026'
$env:Source__Mode = 'Demo'
cd dauthau_api
dotnet run --urls http://127.0.0.1:5080
```

Trong terminal khác:

```sh
cd Dauthau_web
npm ci
npm run dev
```

Vite proxy API tới cổng 5080. `npm run build` kiểm tra TypeScript và tạo bản dựng. Chạy kiểm tra tích hợp sau khi bật demo với cấu hình mẫu:

```powershell
./scripts/smoke-demo.ps1
```

Smoke test kiểm tra PDF văn bản và PDF scan ở trang 2, điều kiện AND/NOT, CRUD từ khóa, phân nhóm email và chạy lại với cùng dữ liệu. Khi tích hợp nguồn thật, kiểm tra thêm phân trang, lỗi HTTP 429/5xx, đổi cấu trúc phản hồi, cập nhật phiên bản, mất kết nối PostgreSQL và đối soát SMTP lỗi. Giám sát các trạng thái `PARTIAL`, `FAILED`, `INTERRUPTED`, `UNCERTAIN` và dung lượng các bảng lưu hồ sơ.
