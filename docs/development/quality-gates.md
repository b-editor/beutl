# Development requirements and quality gates

These requirements apply to all Beutl changes regardless of the editor, automation, or review tools used.

## Architecture requirements

- Keep the [GPL/MIT license boundary](gpl-mit-boundary.md) intact: MIT projects communicate with `Beutl.FFmpegWorker` only through `Beutl.FFmpegIpc`.
- Keep both `net11.0` and `net11.0-windows` targets building. A new target framework requires an explicit design decision and corresponding build configuration.
- Add NUnit coverage for new production logic in the matching project under `tests/` (see [`tests/README.md`](../../tests/README.md)). Write one representative test for each behavior. Add a variant only where it guards against lost data, a change of the saved format or of the public API, or a bug that was fixed, and write inputs that differ only in their values as `[TestCase]`. Do not test null checks of arguments, default values, or only that a call does not throw.
- Every new Avalonia `UserControl` must enable compiled bindings with `x:CompileBindings="True"` and declare `x:DataType`.
- Treat `.editorconfig`, `xamlstyler.json`, and `build/format.cs` as the source of truth for formatting.
- Keep `Beutl.Engine.SourceGenerators` and `tests/SourceGeneratorTest` green when generator inputs, outputs, or public generated contracts change.
- List a new fork or prebuilt native binary in [native-dependencies.md](native-dependencies.md), with its upstream and exit condition.
- Do not change existing `.github/workflows/*` files without explicit maintainer approval.
- Never force-push `main` or `master`; push rewritten history only to a feature branch.

## Quality gates

Before merging a pull request:

1. Run `dotnet run build/format.cs -- --check`.
2. Run `dotnet build Beutl.slnx` for every affected target framework.
3. Run `dotnet test Beutl.slnx -f net11.0 --settings coverlet.runsettings` and any required platform- or GPU-specific suites.
4. Review the generated coverage report for unexpected regressions. The repository does not currently enforce a fixed coverage threshold.
5. Address all review findings and leave no unresolved review threads.
6. Leave no orphaned TODO comments; describe deferred work in the pull request instead.
