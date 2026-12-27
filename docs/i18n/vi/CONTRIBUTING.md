## Hướng dẫn đóng góp cho Beutl

[English](../../../CONTRIBUTING.md) / [日本語](../ja-JP/CONTRIBUTING.md) / [简体中文](../zh-CN/CONTRIBUTING.md) / [한국어](../ko-KR/CONTRIBUTING.md) / [Español](../es/CONTRIBUTING.md) / [Deutsch](../de/CONTRIBUTING.md) / [Français](../fr/CONTRIBUTING.md) / [Italiano](../it/CONTRIBUTING.md) / [Polski](../pl/CONTRIBUTING.md) / [Português (Brasil)](../pt-BR/CONTRIBUTING.md) / [Русский](../ru/CONTRIBUTING.md) / [Türkçe](../tr/CONTRIBUTING.md) / __Tiếng Việt__

Cảm ơn bạn đã quan tâm đến việc đóng góp! Hướng dẫn này nói về cách thiết lập
bản dựng cục bộ, cách kiểm thử và định dạng các thay đổi của bạn, cùng các quy
ước chúng tôi tuân theo.

### Yêu cầu trước

- **.NET SDK**: phiên bản `11.0.100` trở lên được ghim trong
  [`global.json`](../../../global.json) (`rollForward: latestFeature`). Hãy cài
  SDK tương ứng để bản dựng phân giải cùng phiên bản mà CI sử dụng.
- **Git**, với khả năng push một nhánh tính năng.
- **Node.js 24** trở lên cùng **pnpm** hoặc **npm** trong `PATH` để dựng ứng
  dụng (xem [môi trường chạy tác tử bên ngoài](../../development/external-agents.md)).
- FFmpeg **không** phải là điều kiện tiên quyết để dựng: nó chạy như một tiến
  trình `Beutl.FFmpegWorker` riêng, được truy cập qua IPC, và được cài đặt khi
  chạy.

Beutl nhắm đến hai framework là `net11.0` và `net11.0-windows`. Các đích chỉ
dành cho Windows được dựng trên Windows; trên Linux/macOS hãy dùng `-f net11.0`
khi cần một framework duy nhất.

### Dựng / Kiểm thử / Định dạng

```bash
dotnet build Beutl.slnx                                            # build
dotnet test Beutl.slnx -f net11.0 --settings coverlet.runsettings  # test
dotnet run build/format.cs                                         # format
./build.sh <Target>                                                # Nuke (same as CI)
```

`dotnet run build/format.cs` được CI bắt buộc ([Format check](../../../.github/workflows/format-check.yml)),
vì vậy hãy chạy nó trước khi push.

### Chạy / Gỡ lỗi

Điểm vào của ứng dụng là dự án `src/Beutl`. Hãy chạy nó bằng
`./build.sh dev` (`.\build.ps1 dev` trên Windows), lệnh này chọn framework đích
cho nền tảng hiện tại, hoặc bằng
`dotnet run --project src/Beutl -f net11.0` (`-f net11.0-windows` trên Windows).
Bạn cũng có thể đặt nó làm dự án khởi động trong IDE của mình.

### Pull request

Để tránh làm trùng công việc có thể đã đang được thực hiện, nên mở một issue
trước khi gửi PR. Nếu thay đổi nhỏ, có thể không cần mở issue.

Để giữ lịch sử gọn gàng, **đừng quên rebase và force push.**

Mẫu PR yêu cầu mô tả, các khu vực bị ảnh hưởng, kế hoạch kiểm thử và các thay
đổi phá vỡ tương thích (nếu có) — vui lòng điền đầy đủ. Một vài quy tắc mà CI và
người đánh giá áp dụng:

- **Logic mới đi kèm một bài kiểm thử NUnit** trong `tests/` (ví dụ
  `tests/Beutl.UnitTests/`, `tests/SourceGeneratorTest/`).
- **XAML mới dùng compiled binding** (`x:CompileBindings="True"` +
  `x:DataType`).
- **Không vượt qua ranh giới GPL/MIT**: các dự án MIT không được có
  `ProjectReference` đến `Beutl.FFmpegWorker`; chỉ truy cập nó qua IPC.
- **Hãy nói rõ khi các tệp hiện có trông hoặc nghe khác đi.** Loại thay đổi này
  được phép; hãy mô tả nó ở phần thay đổi phá vỡ tương thích của mẫu để ghi chú
  phát hành đề cập đến nó.

Toàn bộ yêu cầu về dựng, kiểm thử, độ phủ và kiến trúc được liệt kê trong
[các cổng chất lượng phát triển](../../development/quality-gates.md).
Các thay đổi đóng gói có bao gồm worker FFmpeg cũng phải tuân theo
[yêu cầu phân phối GPL/MIT](../../development/gpl-mit-boundary.md).

### Thiết kế API công khai

Hãy ưu tiên một thiết kế tốt hơn rõ rệt thay vì mặc định giữ nguyên một API
khó dùng. Giữ các abstraction công khai trực giao với nhau, và ưu tiên
interface, các điểm móc ảo và các thành phần cơ bản có thể kết hợp để tác giả
plugin hỗ trợ được các trường hợp sử dụng nằm ngoài ứng dụng hiện tại.

Không thêm lớp tạm `[Obsolete]`, kiểu `V2` trùng lặp, tham số kế thừa hay
wrapper tương thích chỉ để tránh phải cập nhật các nơi gọi. Hãy cập nhật các nơi
gọi trong kho trong cùng thay đổi. Một hợp đồng mở rộng đã công bố chỉ được dùng
giai đoạn ngừng hỗ trợ khi người bảo trì chủ động chọn và PR ghi rõ mục tiêu gỡ
bỏ. Khi sự đánh đổi không rõ ràng, hãy giải thích trong PR thay vì lặng lẽ chọn
giữa tương thích và viết lại toàn diện.

Một thành viên thêm vào interface công khai là abstract, không có cài đặt mặc
định: hãy cập nhật các cài đặt trong kho trong cùng thay đổi.
`PackageApiChecker` báo cáo khi tải một tiện ích mở rộng được dựng cho phiên bản
Beutl khác mà thiếu thành viên đó.
Hãy truyền các dịch vụ của host như bộ giải mã và phông chữ dưới dạng tham số
bắt buộc, không bao giờ là tùy chọn. Khi một phương thức bắt đầu cần một dịch
vụ, hãy đổi chữ ký của nó thay vì giữ một dạng chạy được mà không có dịch vụ.

### Mã mới nên đặt ở đâu

- **`Beutl.Editor`**: logic chỉnh sửa không có giao diện, mà một host không
  giao diện hoặc một bài kiểm thử không có shell đều có thể dùng. Nó được phát
  hành trong SDK tiện ích mở rộng, nên các kiểu công khai của nó là API công
  khai. Loại view model duy nhất của nó là lớp cơ sở không phụ thuộc Avalonia
  của các trình chỉnh sửa thuộc tính (`PropertyEditors/`), mà các tiện ích mở
  rộng kế thừa.
- **`Beutl.Editor.Components`**: các tab công cụ, view của trình chỉnh sửa và
  view model của chúng. SDK không bao gồm nó.
- **`Beutl`** (ứng dụng): phần kết hợp các thành phần trên và những gì chỉ ứng
  dụng sử dụng.

Các tab công cụ và trình chỉnh sửa yêu cầu `IEditorContext` cung cấp các
interface năng lực, như `IHistoryNavigator`, thay vì dùng `EditViewModel`.
`EditViewModel` đăng ký chúng trong sổ dịch vụ của nó
(`EditViewModel.Services.cs`). Hãy thêm một năng lực mới ở dạng `internal`
trước; một năng lực công khai trong `Beutl.Editor` sẽ trở thành API của SDK.

Khi di chuyển một kiểu có tên được lưu, như một tiện ích mở rộng hoặc một kiểu
được tuần tự hóa, hãy thêm `[FormerPersistedName]` với tên cũ của nó để các bố
cục, cài đặt và tệp đã lưu vẫn tải được nó.

### Phạm vi thay đổi và an toàn của nhánh

Hãy hoàn tất các lỗi và hồi quy thuộc về thay đổi đã nêu. Nếu một công việc thực
sự tách biệt hoặc bị chặn bởi thông tin mà chỉ người bảo trì mới cung cấp được,
hãy mô tả rõ ranh giới đó thay vì để lại một TODO không có ghi chú.

Không thay đổi các tệp hiện có trong `.github/workflows/` nếu chưa có sự chấp
thuận rõ ràng của người bảo trì. Không bao giờ force push `main` hoặc `master`;
hãy dùng một nhánh tính năng.

### Thông điệp commit

Chúng tôi tuân theo [Conventional Commits](https://www.conventionalcommits.org/):

- `fix:`: sửa lỗi
- `feat:`: tính năng mới
- `refactor:`: tái cấu trúc giữ nguyên hành vi
- `docs:`: tài liệu

Các thay đổi phá vỡ tương thích dùng tiêu đề `feat!:` / `refactor!:` và phần
chân `BREAKING CHANGE:` mô tả cách di chuyển.

### Hướng dẫn về mã

Chúng tôi dùng [.NET Coding Style](https://github.com/dotnet/runtime/blob/main/docs/coding-guidelines/coding-style.md).

**Triển khai giao diện người dùng**
- Nếu trình xử lý sự kiện của một UserControl trở nên phức tạp, hãy tách nó thành một Behavior hoặc chia tệp bằng `partial`.

Tệp XAML
- Dùng bốn dấu cách để thụt lề.
- Khi thêm thuộc tính cho một điều khiển, hãy đặt thuộc tính đầu tiên trên cùng dòng với phần tử, và căn thẳng hàng tất cả các thuộc tính tiếp theo, mỗi thuộc tính một dòng, với thuộc tính đầu tiên.
- Khi dùng `Binding`, hãy dùng [compiled binding](https://docs.avaloniaui.net/docs/data-binding/compiled-bindings).
```xaml
<UserControl x:CompileBindings="True"
             x:DataType="viewModel:MyViewModel">
    <TextBox Foreground="White"
             MaxWidth="240"
             Text="{Binding Text.Value}" />
</UserControl>
```

### Tài liệu bổ sung

- [Hướng dẫn cấu trúc dự án](../../development/project-structure.md)
  mô tả trách nhiệm của từng mô-đun và các ranh giới phụ thuộc.
- [Quy tắc thiết kế giao diện](../../development/ui-design.md) và
  [quy ước văn bản giao diện](../../development/ui-text-conventions.md) áp dụng
  cho mọi thay đổi đối với giao diện người dùng.
- [Hướng dẫn dành cho tác giả tiện ích mở rộng](../../extension-authoring/README.md)
  bao quát kết xuất, tab công cụ, công cụ MCP và việc di chuyển khi có thay đổi
  phá vỡ tương thích. Hãy đọc hướng dẫn tương ứng trước khi triển khai hoặc cập
  nhật một tiện ích mở rộng.
- Việc đóng gói tài nguyên hoặc mẫu đối tượng cho cửa hàng được mô tả trong
  [gói dữ liệu](../../data-packages.md).
