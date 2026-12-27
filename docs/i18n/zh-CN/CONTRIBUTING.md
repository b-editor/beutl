## Beutl 贡献指南

[English](../../../CONTRIBUTING.md) / [日本語](../ja-JP/CONTRIBUTING.md) / __简体中文__ / [한국어](../ko-KR/CONTRIBUTING.md) / [Español](../es/CONTRIBUTING.md) / [Deutsch](../de/CONTRIBUTING.md) / [Français](../fr/CONTRIBUTING.md) / [Italiano](../it/CONTRIBUTING.md) / [Polski](../pl/CONTRIBUTING.md) / [Português (Brasil)](../pt-BR/CONTRIBUTING.md) / [Русский](../ru/CONTRIBUTING.md) / [Türkçe](../tr/CONTRIBUTING.md) / [Tiếng Việt](../vi/CONTRIBUTING.md)

感谢你有兴趣为本项目做出贡献！本指南介绍如何在本地构建、如何测试和格式化你的改动，以及我们遵循的约定。

### 前提条件

- **.NET SDK** — [`global.json`](../../../global.json) 中固定了 `11.0.100` 或更新的版本（`rollForward: latestFeature`）。请安装对应的 SDK，使构建解析到与 CI 相同的版本。
- **Git**，并且能够推送功能分支。
- 构建应用需要 `PATH` 中有 **Node.js 24** 或更新版本，以及 **pnpm** 或 **npm**（参见[外部代理运行时](../../development/external-agents.md)）。
- FFmpeg **不是**构建的前提条件：它作为独立的 `Beutl.FFmpegWorker` 进程运行、通过 IPC 访问，并在运行时安装。

Beutl 同时以 `net11.0` 和 `net11.0-windows` 为目标框架。仅限 Windows 的目标在 Windows 上构建；在 Linux/macOS 上，如果只需要单一框架，请使用 `-f net11.0`。

### 构建 / 测试 / 格式化

```bash
dotnet build Beutl.slnx                                            # 构建
dotnet test Beutl.slnx -f net11.0 --settings coverlet.runsettings  # 测试
dotnet run build/format.cs                                         # 格式化
./build.sh <Target>                                                # Nuke（与 CI 相同）
```

CI 会强制检查 `dotnet run build/format.cs`（[Format check](../../../.github/workflows/format-check.yml)），因此请在推送前运行它。

### 运行 / 调试

应用程序的入口是 `src/Beutl` 项目。可以用 `./build.sh dev`（Windows 上为 `.\build.ps1 dev`）运行它，该命令会为当前平台选择目标框架；也可以用 `dotnet run --project src/Beutl -f net11.0`（Windows 上为 `-f net11.0-windows`）运行。你还可以在 IDE 中将其设为启动项目。

### Pull request

为了避免与可能已在进行中的工作重复，建议在提交 PR 之前先创建一个 Issue。如果改动很小，可以不创建 Issue。

为了保持提交历史整洁，**请不要忘记 rebase 并强制推送（force push）。**

PR 模板要求填写说明、影响范围、测试计划以及任何破坏性变更——请认真填写。CI 和审阅者会强制执行以下几条规则：

- **新逻辑必须附带 NUnit 测试**，放在 `tests/` 下（例如 `tests/Beutl.UnitTests/`、`tests/SourceGeneratorTest/`）。
- **新的 XAML 使用编译绑定**（`x:CompileBindings="True"` + `x:DataType`）。
- **不要跨越 GPL/MIT 边界**：MIT 项目不得通过 `ProjectReference` 引用 `Beutl.FFmpegWorker`，只能通过 IPC 访问它。
- **如果现有文件的画面或声音发生变化，请明确说明。** 这类改动是允许的；请在模板的破坏性变更部分加以描述，以便发行说明中予以提及。

完整的构建、测试、覆盖率和架构要求列在[开发质量门槛](../../development/quality-gates.md)中。涉及 FFmpeg worker 的打包改动还必须遵守 [GPL/MIT 分发要求](../../development/gpl-mit-boundary.md)。

### 公共 API 设计

与其默认保留一个别扭的 API，不如选择明显更好的设计。保持公共抽象相互正交，优先采用接口、虚拟钩子和可组合的基础构件，让插件作者能够支持当前应用之外的使用场景。

不要仅仅为了避免更新调用方，就添加 `[Obsolete]` 垫片、重复的 `V2` 类型、遗留参数或兼容性包装器。请在同一次改动中更新仓库内的调用方。只有在维护者明确决定采用弃用过渡期、并且 PR 写明了移除目标时，已发布的扩展契约才可以使用弃用过渡期。当取舍并不显而易见时，请在 PR 中加以解释，而不是悄悄地选择保持兼容或进行大范围重写。

添加到公共接口的成员是抽象的，不带默认实现：请在同一次改动中更新仓库内的实现。当为其他 Beutl 版本构建、缺少该成员的扩展被加载时，`PackageApiChecker` 会报告这一问题。
解码器、字体等宿主服务应作为必需参数传入，绝不能作为可选参数。当某个方法开始需要某项服务时，请修改它的签名，而不是保留一个在没有该服务时也能运行的形式。

### 新代码放在哪里

- **`Beutl.Editor`**：不含 UI 的编辑逻辑，可供无头宿主或不依赖外壳的测试使用。它包含在扩展 SDK 中，因此其公共类型就是公共 API。它唯一的一类视图模型是属性编辑器（`PropertyEditors/`）不依赖 Avalonia 的基类，供扩展派生使用。
- **`Beutl.Editor.Components`**：工具标签页、编辑器视图及其视图模型。SDK 不包含它。
- **`Beutl`**（应用程序）：对上述部分的组合，以及只有应用程序使用的内容。

工具标签页和编辑器应向 `IEditorContext` 请求 `IHistoryNavigator` 等能力接口，而不是直接使用 `EditViewModel`。`EditViewModel` 会把这些接口注册到它的服务注册表中（`EditViewModel.Services.cs`）。新的能力请先以 `internal` 添加；在 `Beutl.Editor` 中公开的能力会成为 SDK API。

当你移动一个名称会被保存的类型（例如扩展或可序列化类型）时，请加上带有其旧名称的 `[FormerPersistedName]`，以便已保存的布局、设置和文件仍能加载它。

### 改动范围与分支安全

完成属于本次改动范围内的缺陷和回归修复。如果某项工作确实是独立的，或者因为只有维护者才能提供的信息而受阻，请明确说明这一边界，而不是留下一个没有说明的 TODO。

未经维护者明确批准，不要修改 `.github/workflows/` 下的现有文件。绝不要强制推送 `main` 或 `master`；请使用功能分支。

### 提交信息

我们遵循 [Conventional Commits](https://www.conventionalcommits.org/)：

- `fix:` — 修复缺陷
- `feat:` — 新功能
- `refactor:` — 不改变行为的重构
- `docs:` — 文档

破坏性变更使用 `feat!:` / `refactor!:` 标题，并添加描述迁移方法的 `BREAKING CHANGE:` 脚注。

### 代码规范

我们采用 [.NET Coding Style](https://github.com/dotnet/runtime/blob/main/docs/coding-guidelines/coding-style.md)。

**UI 实现**
- 如果 UserControl 的事件处理程序变得复杂，请将其拆分为 Behavior，或使用 `partial` 拆分文件。

XAML 文件
- 使用四个空格缩进。
- 为控件添加属性时，将第一个属性写在元素所在的同一行，其余属性各占一行，并与第一个属性对齐。
- 使用 `Binding` 时，请使用[编译绑定](https://docs.avaloniaui.net/docs/data-binding/compiled-bindings)。
```xaml
<UserControl x:CompileBindings="True"
             x:DataType="viewModel:MyViewModel">
    <TextBox Foreground="White"
             MaxWidth="240"
             Text="{Binding Text.Value}" />
</UserControl>
```

### 更多文档

- [项目结构指南](../../development/project-structure.md)介绍了各模块的职责和依赖边界。
- 修改界面时，请遵循[界面设计规则](../../development/ui-design.md)和[界面文本约定](../../development/ui-text-conventions.md)。
- [扩展开发指南](../../extension-authoring/README.md)涵盖渲染、工具标签页、MCP 工具以及针对破坏性变更的迁移。在实现或更新扩展之前，请先阅读相应的指南。
- 如何为商店打包素材或对象模板，请参阅[数据包](../../data-packages.md)。
