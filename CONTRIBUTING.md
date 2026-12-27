## Guidelines for Contributing to Beutl

__English__ / [日本語](docs/i18n/ja-JP/CONTRIBUTING.md) / [简体中文](docs/i18n/zh-CN/CONTRIBUTING.md) / [한국어](docs/i18n/ko-KR/CONTRIBUTING.md) / [Español](docs/i18n/es/CONTRIBUTING.md) / [Deutsch](docs/i18n/de/CONTRIBUTING.md) / [Français](docs/i18n/fr/CONTRIBUTING.md) / [Italiano](docs/i18n/it/CONTRIBUTING.md) / [Polski](docs/i18n/pl/CONTRIBUTING.md) / [Português (Brasil)](docs/i18n/pt-BR/CONTRIBUTING.md) / [Русский](docs/i18n/ru/CONTRIBUTING.md) / [Türkçe](docs/i18n/tr/CONTRIBUTING.md) / [Tiếng Việt](docs/i18n/vi/CONTRIBUTING.md)

Thanks for your interest in contributing! This guide covers how to set up a
local build, how to test and format your changes, and the conventions we follow.

### Prerequisites

- **.NET SDK** — version `11.0.100` or newer is pinned in
  [`global.json`](global.json) (`rollForward: latestFeature`). Install the
  matching SDK so the build resolves the same version CI uses.
- **Git** with the ability to push a feature branch.
- **Node.js 24** or later with **pnpm** or **npm** on `PATH`, to build the app
  (see [external agent runtime](docs/development/external-agents.md)).
- FFmpeg is **not** a build prerequisite: it runs as a separate
  `Beutl.FFmpegWorker` process reached over IPC, and is installed at runtime.

Beutl dual-targets `net11.0` and `net11.0-windows`. Windows-only targets build
on Windows; on Linux/macOS use `-f net11.0` where a single framework is needed.

### Build / Test / Format

```bash
dotnet build Beutl.slnx                                            # build
dotnet test Beutl.slnx -f net11.0 --settings coverlet.runsettings  # test
dotnet run build/format.cs                                         # format
./build.sh <Target>                                                # Nuke (same as CI)
```

`dotnet run build/format.cs` is enforced in CI ([Format check](.github/workflows/format-check.yml)),
so run it before pushing.

### Running / Debugging

The application entry point is the `src/Beutl` project. Run it with
`./build.sh dev` (`.\build.ps1 dev` on Windows), which selects the target
framework for the current platform, or with
`dotnet run --project src/Beutl -f net11.0` (`-f net11.0-windows` on Windows).
You can also set it as the startup project in your IDE.

### Pull request

To avoid duplicating work that may already be in progress, it is recommended to
open an issue before submitting a PR. If the changes are minor, you may not need
to open an issue.

To keep the history clean, **do not forget to rebase and force push.**

The PR template asks for a description, affected areas, a test plan, and any
breaking changes — please fill it in. A few rules CI and reviewers enforce:

- **New logic ships with a NUnit test** under `tests/` (e.g.
  `tests/Beutl.UnitTests/`, `tests/SourceGeneratorTest/`).
- **New XAML uses compiled bindings** (`x:CompileBindings="True"` +
  `x:DataType`).
- **Do not cross the GPL/MIT boundary**: MIT projects must not take a
  `ProjectReference` to `Beutl.FFmpegWorker`; reach it only via IPC.
- **Say when existing files look or sound different.** Such a change is
  allowed; describe it under the template's breaking changes so that the
  release notes mention it.

The complete build, test, coverage, and architecture requirements are listed in
the [development quality gates](docs/development/quality-gates.md).
Packaging changes that include the FFmpeg worker must also follow the
[GPL/MIT distribution requirements](docs/development/gpl-mit-boundary.md).

### Public API design

Prefer a clearly better design over preserving an awkward API by default. Keep
public abstractions orthogonal, and favor interfaces, virtual hooks, and
composable primitives that let plugin authors support use cases outside the
current application.

Do not add `[Obsolete]` shims, duplicate `V2` types, legacy parameters, or
compatibility wrappers merely to avoid updating call sites. Update in-tree call
sites in the same change. A published extensibility contract may use a
deprecation window only when maintainers explicitly choose one and the PR
documents the removal target. When the trade-off is non-obvious, explain it in
the PR instead of silently choosing either compatibility or a sweeping rewrite.

A member added to a public interface is abstract, with no default
implementation: update the in-tree implementations in the same change.
`PackageApiChecker` reports an extension built for another Beutl version that
lacks the member when it loads.
Pass host services such as decoders and fonts as required parameters, never
optional ones. When a method starts to need a service, change its signature
instead of keeping a form that runs without the service.

### Where new code goes

- **`Beutl.Editor`**: editing logic without UI, which a headless host or a
  test without the shell can use. It ships in the extension SDK, so its public
  types are public API. Its one kind of view model is the Avalonia-free base of
  the property editors (`PropertyEditors/`), which extensions derive from.
- **`Beutl.Editor.Components`**: tool tabs, editor views and their view models.
  The SDK does not include it.
- **`Beutl`** (the app): composition of the above and what only the app uses.

Tool tabs and editors ask `IEditorContext` for capability interfaces, such as
`IHistoryNavigator`, instead of using `EditViewModel`. `EditViewModel`
registers them in its service registry (`EditViewModel.Services.cs`). Add a new
capability as `internal` first; a public one in `Beutl.Editor` becomes SDK API.

When you move a type whose name is saved, such as an extension or a serialized
type, add `[FormerPersistedName]` with its old name so that saved layouts,
settings and files still load it.

### Change scope and branch safety

Finish defects and regressions that belong to the stated change. If work is
genuinely separate or blocked by information only a maintainer can provide,
describe that boundary explicitly instead of leaving an undocumented TODO.

Do not change existing files under `.github/workflows/` without explicit
maintainer approval. Never force-push `main` or `master`; use a feature branch.

### Commit messages

We follow [Conventional Commits](https://www.conventionalcommits.org/):

- `fix:` — bug fix
- `feat:` — new feature
- `refactor:` — behavior-preserving refactor
- `docs:` — documentation

Breaking changes use a `feat!:` / `refactor!:` subject and a `BREAKING CHANGE:`
footer describing the migration.

### Code Guidelines

We use the [.NET Coding Style](https://github.com/dotnet/runtime/blob/main/docs/coding-guidelines/coding-style.md).

**UI Implementation**
- If the event handler of a UserControl becomes complex, separate it into a Behavior or split the file using `partial`.

XAML Files
- Use four spaces for indentation.
- When adding properties to a control, place the first property on the same line as the element, and align all subsequent properties on separate lines with the first property.
- When using `Binding`, use [compiled bindings](https://docs.avaloniaui.net/docs/data-binding/compiled-bindings).
```xaml
<UserControl x:CompileBindings="True"
             x:DataType="viewModel:MyViewModel">
    <TextBox Foreground="White"
             MaxWidth="240"
             Text="{Binding Text.Value}" />
</UserControl>
```

### Further documentation

- The [project structure guide](docs/development/project-structure.md) describes
  module responsibilities and dependency boundaries.
- The [UI design rules](docs/development/ui-design.md) and the
  [UI text conventions](docs/development/ui-text-conventions.md) apply to every
  change to the user interface.
- The [extension authoring guides](docs/extension-authoring/README.md) cover
  rendering, tool tabs, MCP tools, and migrations for breaking changes. Read the
  matching guide before implementing or updating an extension.
- Packaging materials or object templates for the store is described in
  [data packages](docs/data-packages.md).
