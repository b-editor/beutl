# 🎬 Beutl

[English](../../../README.md) / [日本語](../ja-JP/README.md) / [简体中文](../zh-CN/README.md) / [한국어](../ko-KR/README.md) / [Español](../es/README.md) / [Deutsch](../de/README.md) / [Français](../fr/README.md) / [Italiano](../it/README.md) / [Polski](../pl/README.md) / [Português (Brasil)](../pt-BR/README.md) / [Русский](../ru/README.md) / [Türkçe](../tr/README.md) / __Tiếng Việt__

![](https://img.shields.io/github/issues/b-editor/beutl)
![](https://img.shields.io/github/forks/b-editor/beutl)
![](https://img.shields.io/github/stars/b-editor/beutl)
![](https://img.shields.io/github/license/b-editor/beutl)
![](https://img.shields.io/github/downloads/b-editor/beutl/total)
![](https://img.shields.io/github/v/release/b-editor/beutl)
![](https://img.shields.io/github/repo-size/b-editor/beutl)
[![Daily build](https://github.com/b-editor/beutl/actions/workflows/daily-build.yml/badge.svg)](https://github.com/b-editor/beutl/actions/workflows/daily-build.yml)
[![Discord](https://img.shields.io/discord/868076100511760385.svg?label=&logo=discord&logoColor=ffffff&color=7389D8&labelColor=6A7EC2)](https://discord.gg/Bm3pnVc928)

**Sáng tạo. Chuyển động. Mang dấu ấn của riêng bạn.**

Beutl (phát âm /bjútəl/) là phần mềm dựng và ghép video miễn phí, mã nguồn mở cho **Windows, macOS và Linux**. Kết hợp video, hình khối, văn bản và âm thanh với khung hình chính, đồ thị nút, hiệu ứng và shader.

[Tải xuống](https://beutl.beditor.net/en#download) · [Trang web](https://beutl.beditor.net/en) · [Tài liệu](https://docs.beutl.beditor.net) · [Tiện ích mở rộng](https://beutl.beditor.net/en/store)

https://github.com/user-attachments/assets/fb259985-06c1-48a4-8e35-baf43ec21ea9

_Trình chỉnh sửa của Beutl: tinh chỉnh một hoạt ảnh chữ có sẵn với hiệu ứng hé lộ bằng cắt xén, khung hình chính, tay cầm spline đối xứng, thu phóng có easing và căn chỉnh văn bản, rồi phát kết quả hoàn chỉnh._

## 📖 Tính năng

![Trình chỉnh sửa Beutl hiển thị bản xem trước của một hoạt ảnh chữ và timeline nhiều lớp của nó](../../../assets/screenshots/screenshot-light-dark.png)

_Một hoạt ảnh chữ trong Beutl. Ảnh chụp từ một phiên bản đang phát triển._

### Timeline và ghép hình

Sắp xếp video, hình khối, văn bản và âm thanh thành các lớp riêng biệt trên timeline. Lồng các cảnh vào nhau để giữ cho các bố cục phức tạp gọn gàng, và thoải mái thử nghiệm với chỉnh sửa không phá hủy và hoàn tác.

### Đồ thị nút

Kết nối hình khối, hiệu ứng, giá trị ngẫu nhiên và công tắc để tạo hình ảnh theo thủ tục. Chỉnh một giá trị và để các nút được kết nối truyền thay đổi đó qua toàn bộ bố cục của bạn.

### Khung hình chính và easing

Tạo hoạt ảnh cho từng đối tượng, từ mờ dần và trượt đến chữ chuyển động (kinetic typography). Định hình nhịp điệu bằng các hàm easing như Back, Bounce và Elastic, hoặc tinh chỉnh chuyển động bằng đường cong spline.

### Hiệu ứng, shader và script

Xếp chồng các hiệu ứng tích hợp như làm mờ, đổ bóng, LUT, chroma key, sắp xếp pixel và bản đồ dịch chuyển. Viết shader SKSL hoặc GLSL và script C# khi bạn cần một hiệu ứng tùy chỉnh.

### Âm thanh và trực quan hóa

Trộn nhạc và hiệu ứng âm thanh với EQ, compressor, limiter và delay. Biến âm thanh thành hình ảnh với các bộ trực quan hóa dạng sóng, phổ và phổ đồ.

### Văn bản và kiểu chữ

Tạo kiểu cho văn bản bằng các thẻ về độ đậm, chữ nghiêng, kích thước, màu sắc và khoảng cách giữa các chữ. Tạo phụ đề và chú thích, hoặc tách văn bản thành từng ký tự riêng và tạo hoạt ảnh cho chúng bằng khung hình chính.

### Kết xuất GPU và xuất video

Sử dụng kết xuất GPU dựa trên Vulkan, với MoltenVK trên macOS và phương án dự phòng bằng phần mềm khi không có GPU. Làm việc với bản xem trước thu nhỏ, rồi xuất với supersampling. Các định dạng đầu ra được hỗ trợ gồm MP4, MOV, MKV và WebM.

### Thêm công cụ sáng tạo

- **Hình khối và cọ:** đường cong Bézier, cung tròn, gradient, và các loại cọ ảnh, lát và nhiễu.
- **Hạt:** bộ phát cho các hiệu ứng như lửa, khói và tia lấp lánh.
- **Chỉnh màu:** đường cong tông màu, LUT `.cube`, và quản lý màu HDR / gam màu rộng.
- **Biểu thức:** liên kết các thuộc tính và tính tham số từ các giá trị khác.
- **Cảnh 3D:** kết hợp bố cục 2D với camera, ánh sáng, lưới và vật liệu PBR.

### Tác nhân AI

Một tác nhân AI có thể dựng một bản chỉnh sửa trong dự án bạn đang mở trong khi bạn theo dõi. Mọi thứ nó tạo ra đều xuất hiện trên timeline dưới dạng các lớp, khung hình chính và hiệu ứng thông thường, nên bạn có thể tiếp quản bất cứ lúc nào và làm tiếp. Các chỉnh sửa của nó và của bạn dùng chung một lịch sử hoàn tác.

https://github.com/user-attachments/assets/ba4720a7-014f-4b61-9cfd-6c88c66a425c

_Tab Agent của Beutl phát lại tua nhanh các chỉnh sửa đã ghi của một tác nhân. Tác nhân sửa một lỗi mà nó phát hiện trong chính bản kết xuất của mình, sau đó chính dự án đó được tinh chỉnh bằng tay._

Để dùng một tác nhân bên ngoài tab Agent, hãy chọn **Install** bên cạnh ứng dụng khách của bạn trong **Settings → AI Agents → External agents** để đăng ký `beutl-agent`. Nếu ứng dụng khách của bạn không có trong danh sách, hãy dùng **Choose where to install**. Với một số ứng dụng khách, chẳng hạn OpenCode, Beutl không thể đăng ký máy chủ: hãy tự thêm máy chủ vào phần cài đặt của ứng dụng khách, bằng lệnh hiển thị trong **Choose where to install → Advanced**. Các ứng dụng khách hỗ trợ Skills qua MCP sẽ khám phá các skill đi kèm thông qua kết nối đó. Công cụ `get_started` cung cấp các URI tài nguyên, và tùy chọn **Skills** cài đặt các bản sao cục bộ. [MCP Skills extension](https://github.com/modelcontextprotocol/ext-skills)

### Tiện ích mở rộng

Thêm hiệu ứng, đối tượng, codec và giao diện người dùng qua [cửa hàng tiện ích mở rộng](https://beutl.beditor.net/en/store). Bạn cũng có thể tự phát triển và xuất bản các tiện ích mở rộng của riêng mình.

### Quản lý phiên bản

Theo dõi lịch sử chỉnh sửa của một dự án bằng Git, khôi phục các phiên bản trước, tạo các nhánh thử nghiệm và sao lưu công việc lên kho lưu trữ từ xa ngay trong Beutl.

## 📥 Cài đặt

Chọn bản tải xuống cho hệ điều hành của bạn trên [trang web](https://beutl.beditor.net/en#download), rồi làm theo [hướng dẫn cài đặt](https://docs.beutl.beditor.net/get-started/install). Ghi chú phát hành và các phiên bản trước có trên [GitHub Releases](https://github.com/b-editor/beutl/releases).

## Phát triển

Chạy ứng dụng từ thư mục gốc của kho lưu trữ bằng các script đi kèm, không cần công cụ Nuke toàn cục.

macOS/Linux:

```sh
./build.sh dev
```

Windows (PowerShell):

```powershell
.\build.ps1 dev
```

Lệnh này chạy `src/Beutl` ở cấu hình Debug, tự động chọn `net11.0-windows` trên Windows và `net11.0` trên macOS/Linux. Nếu bạn đã cài công cụ Nuke toàn cục, bạn cũng có thể dùng `nuke dev`.

[Mã nguồn của phiên bản cũ (BEditor)](https://github.com/b-editor/beutl/tree/old/develop)

## Giấy phép

Dự án này được cấp phép theo **Giấy phép MIT** ([LICENSE](https://github.com/b-editor/beutl/blob/main/LICENSE)).

**Beutl.FFmpegWorker** là một tệp thực thi riêng biệt liên kết với FFmpeg được cấp phép GPL và được phân phối theo **GNU General Public License v3** ([LICENSE.GPL](https://github.com/b-editor/beutl/blob/main/LICENSE.GPL)). Nó chạy như một tiến trình độc lập và giao tiếp với ứng dụng chính qua IPC, nên GPL không áp dụng cho phần còn lại của mã nguồn.

## Nhà tài trợ

- ozero
- [darthaunty1](https://www.patreon.com/user/creators?u=89848438)
- [calloc134](https://github.com/calloc134)
- [Bony_Chops](https://github.com/BonyChops)
- [Hayashi Tomonari](https://www.patreon.com/user/creators?u=62872137)
