# Test suite guide

Most projects under `tests/` are NUnit (+ Moq where needed); the exception is the BenchmarkDotNet project `Beutl.Benchmarks`. Use this index when picking the right project for a new test.

## Where new tests go

| Production code under… | Test project |
|---|---|
| `src/Beutl.Engine/Graphics/`, `Animation/`, `Audio/`, `Composition/`, etc. (non-3D) | `tests/Beutl.UnitTests/` |
| `src/Beutl.Engine/Graphics3D/` | `tests/Beutl.UnitTests/Engine/Graphics3D/` |
| `src/Beutl.Engine.SourceGenerators/` | `tests/SourceGeneratorTest/` |
| Public authoring contracts | `tests/Beutl.PublicApiContractTests/` |
| `src/Beutl.FFmpegIpc/` and IPC-level contract tests against `Beutl.FFmpegWorker` | `tests/Beutl.FFmpegIpc.Tests/` |
| `src/Beutl.FFmpegWorker/` direct in-process FFmpeg-native types (e.g. `FFmpegEncodingController`) | `tests/Beutl.FFmpegWorker.Tests/` |
| `src/Beutl.Html/`, `src/Beutl.CefWorker/` | `tests/Beutl.Html.Tests/` |
| `src/Beutl.Editor*/` | `tests/Beutl.UnitTests/Editor*/` |
| `src/Beutl.NodeGraph/` | `tests/Beutl.UnitTests/NodeGraph/` |
| `src/Beutl.AgentToolkit/` | `tests/Beutl.AgentToolkit.Tests/` |
| `src/Beutl.Agents*/` | `tests/Beutl.Agents.Tests/` (embedded worker and local mock provider processes) |
| `src/Beutl.Extensions.AVFoundation/` (macOS only) | `tests/Beutl.Extensions.AVFoundation.Tests/` |
| `src/Beutl.Extensions.MediaFoundation/` (pure-logic tests run on every OS; native fixtures use `[Platform("Win")]`) | `tests/Beutl.Extensions.MediaFoundation.Tests/` |
| `Beutl.Controls` property editors + UI-less domain workflows | `tests/Beutl.E2ETests/` (headless, no `src/Beutl` ref) |
| Full app-shell flows (project / editor / export orchestration) | `tests/Beutl.HeadlessUITests/` (headless, references `src/Beutl`) |

`tests/Beutl.Graphics3DTests/` is a Vulkan-gated NUnit suite for GPU-backed Graphics3D rendering checks — its tests self-skip (`Assert.Ignore`) when no Vulkan/MoltenVK device is available, so they are safe to run in CI. GPU-free Graphics3D logic tests (hit-testing, render-scale, density, etc.) still go under `tests/Beutl.UnitTests/Engine/Graphics3D/`.

`tests/Beutl.FFmpegWorker.Tests/` covers the GPL worker's direct in-process FFmpeg-calling types (e.g. `FFmpegEncodingController`). Because the worker is GPL-3.0 and MIT projects must not `ProjectReference` it, this project reaches those types by **source-linking** them (`<Compile Include>` under `BEUTL_FFMPEG_WORKER`) — never a `ProjectReference`. It is `IsPackable=false` (never distributed), and its native tests self-skip (`Assert.Ignore`) when the FFmpeg shared libraries are not available.

CI's `other` shard, which runs `Beutl.FFmpegWorker.Tests` and `Beutl.FFmpegIpc.Tests`, installs the FFmpeg 8 shared libraries and sets `BEUTL_REQUIRE_FFMPEG=1`. `.github/scripts/ci_tests.py` then fails the shard when a test skips because FFmpeg is missing. It recognizes such a skip by its reason: "FFmpeg native…", "FFmpeg natives", "FFmpeg shared libraries" or "FFmpeg worker…", followed later by "unavailable", "not available" or "not present", as in "FFmpeg native libraries are not available.". Keep that wording for new FFmpeg-backed tests, and word other reasons, such as a missing encoder, differently. A test that starts the FFmpeg worker as a process, for example to encode through `FFmpegEncodingControllerProxy` or to generate a proxy, goes in `Beutl.FFmpegIpc.Tests`: it is the project that copies the worker into its output, and `Beutl.UnitTests` runs in a shard without FFmpeg.

`tests/Beutl.Html.Tests/` has two kinds of tests. Those of the worker's request filter, file serving, command line, download and launcher links, and of the host library, run anywhere. Those that draw real pages start `Beutl.CefWorker` and need CEF: they run when CEF is installed (the folder `BEUTL_CEF_DIR` names, or the one the app installs it in) and skip otherwise with the reason "The HTML renderer's CEF is not installed on this machine". That wording is unlike the FFmpeg skips on purpose, so that `BEUTL_REQUIRE_FFMPEG` does not take it for a missing FFmpeg. CI does not install CEF, so those tests are skipped there; run them locally with `BEUTL_CEF_DIR=<folder> dotnet test tests/Beutl.Html.Tests`. A job that does install CEF can set `BEUTL_REQUIRE_CEF=1`, which turns that skip into a failure. The explicit `CefInstallFromServerTests` installs the pinned build from the real server for such a job (`BEUTL_CEF_INSTALL_HOME` names the folder). The tests that draw an HTML clip in a scene (`HtmlClipCefTests`, `HtmlClipReviewTests`, `HtmlSharedTextureTests`) also need a GPU, through `tests/TestGpu.cs`, and check for CEF first, so a job without CEF skips them with the CEF reason. What the clip does with a page, a failing page and variables is tested without CEF in `tests/Beutl.UnitTests/Engine/Html/`, with a fake browser (`FakeHtmlPageProvider`) that draws a picture whose red channel says the time; the frames that are textures of the GPU (macOS: `HtmlTextureFrameTests`, with IOSurfaces that the test makes) are tested there as well, and `HtmlSharedTextureTests` checks against real CEF (on macOS and Windows, where the worker hands textures over) that such a frame draws the pixels of the same frame from memory and that a texture that fails falls back to pixels; `tests/Beutl.AgentToolkit.Tests/Rendering/HtmlClipStillTests.cs` covers what a render tells an agent about a failed page.

`HtmlSandboxTests` checks that the processes of a page run in Chromium's sandbox. On Linux it reads the seccomp filter, the privileges and the namespaces of the page's renderers from `/proc`; on Windows the integrity level and the restrictions of the token of each process (renderers Untrusted and restricted, in a job; the GPU process Low) and that they run the bootstrap's own executable, not a .NET host. With `BEUTL_CEF_SANDBOX=0` it shows that the same check finds an unsandboxed renderer. On Windows it also checks that a bootstrap that does not start leaves the page drawn, without the sandbox. It needs the user namespaces that the sandbox is made of, so a container has to be started with `--security-opt seccomp=unconfined` (Docker's default profile refuses them), and where the system refuses them, or the tests run as root (Chromium does not run its sandbox for the root user, so the worker does not ask for it), the test says so and skips. `LinuxSandboxDecisionTests` and `WindowsSandboxDecisionTests` cover the decisions without CEF, and `HtmlWorkerProcessTests` the copies of the bootstrap that the host makes in the CEF folder.

GPU-backed tests go through `tests/TestGpu.cs`, which each GPU test project links. A test calls `TestGpu.RequireAnyDevice()` when any Vulkan device will do, SwiftShader included; `VulkanTestEnvironment.EnsureAvailable()` and `GpuTestEnvironment.EnsureAvailable()` call it. Without a device the test skips with a reason that starts with "No GPU device:". An expectation that holds only on a hardware GPU calls `TestGpu.RequireHardwareGpu(...)` instead, which skips on SwiftShader or another CPU implementation with a reason that starts with "Needs a hardware GPU:". CI's test shards and its Linux ARM64 job provide SwiftShader and set `BEUTL_REQUIRE_GPU=1`, so `ci_tests.py` fails them when a test skipped with "No GPU device:". Hardware-only skips do not fail them: no CI job has a hardware GPU. Only `ci_tests.py` reads `BEUTL_REQUIRE_GPU`; a plain `dotnet test` reports the skips and passes.

For each test host, `ci_tests.py` prints how many tests were not executed, grouped by reason, to the log and to the job summary. `--check-results <directory>` does the same for the TRX files of `dotnet test` runs that did not go through the script, and like a shard it fails a run that found no tests. Skips for a reason other than a capability the job declares are only counted.

`samples/PackageSample` is a sample app, not a test harness.

## Vulkan validation gate

Vulkan validation is off by default and enabled with `BEUTL_VULKAN_VALIDATION=1`, which requires
`VK_LAYER_KHRONOS_validation` to be installed. When it is on, `VulkanTestEnvironment.InvokeOnRenderThread`
and its `GpuTestEnvironment` twin read `VulkanValidationErrorLog.Shared` before and after every
render-thread invocation and fail the test that reported an error, so API misuse the driver is not required
to diagnose — a nested render pass instance, a handle from another device — cannot pass as green.

Every `Beutl.UnitTests` and `Beutl.Graphics3DTests` test runs twice in CI: once normally, and once in a
validation shard with the layer installed. Neither pass filters by category: a category has to be
remembered, and a GPU test that forgets one is exactly the test the gate would then not cover. Locally:

```bash
BEUTL_VULKAN_VALIDATION=1 dotnet test tests/Beutl.Graphics3DTests/Beutl.Graphics3DTests.csproj -f net11.0
```

`VulkanValidationGateTests.WhenTheJobAsksForValidation_TheInstanceEnabledIt` fails when the variable is set
but the layer did not load, because a gate that observes nothing must not report success. Without the
Vulkan SDK it will fail for that reason — install the layer before enabling the variable.

Vulkan builds use the libSkiaSharp binaries pinned under `src/Beutl.Engine/runtimes/`. Their patches and
how to update them are described in `native/SkiaSharp/README.md`.

## Headless E2E tests

The end-to-end suites are built on `Avalonia.Headless.NUnit` (they run on headless CI without xvfb or a GPU). Shared helpers live in the non-test library `tests/Beutl.Testing.Headless/`.

- `tests/Beutl.E2ETests/` references only `Beutl.*` libraries — UI-less domain scenarios (Scene / serialization / undo-redo via `Beutl.Editor` services) and headless control tests for `Beutl.Controls` property editors. Its `TestApp` loads only FluentAvalonia + `Beutl.Controls` styles.
- `tests/Beutl.HeadlessUITests/` references `src/Beutl` (the only suite that does) and drives the real shell: `ProjectService` / `EditorService` / `MainViewModel` / `EditViewModel`. Its `TestApp` reproduces `App.RegisterServices` (handlers, registrars, primitive-extension load) minus the startup tasks that `App.Initialize` runs (auth / update / restore I/O). The notification and tutorial service handlers are settable through public registration surface; the property-editor handler is still internal, so two `InternalsVisibleTo` grants (Beutl, Beutl.Extensibility) let the harness wire it.

Conventions:
- UI tests use `[AvaloniaTest]` (not `[Test]`) and run on the Avalonia UI thread; pure domain tests use `[Test]`.
- The headless `Application` uses Skia rendering (`UseHeadlessDrawing = false`) so real templates (FontIcon glyphs, text) inflate; a layout-only suite can keep the default stub drawing.
- Shell tests share one `MainViewModel`, which owns the project, editor and extension services (`TestShell.Project`, `TestShell.Editor`, …); there are no static singletons. Await `TestReset.ResetShellAsync()` at the START of each `[AvaloniaTest]` body that uses that state, NOT in `[SetUp]`/`[TearDown]` — those run off the UI thread, where mutating Avalonia / reactive state silently fails. Control- and domain-level tests that never touch the shell (e.g. the `Beutl.E2ETests` property-editor tests, which don't even reference `src/Beutl`) need no such reset.
- A `MainView` bound to `TestShell.MainViewModel` goes on running the shell's commands after its window has closed. Set its `DataContext` to null before closing the window. `BoundMainViewCheckAttribute` fails a test that leaves one bound.
- `BEUTL_HOME` is isolated to a per-assembly temp dir via a `[SetUpFixture]` calling `BeutlHomeIsolation`. In a suite that
  builds a `BeutlApiApplication`, the fixture also replaces `DeviceKeyProtector.Default` and `ChipKeys.Default`, so that a
  sign-in stays out of the keychain of whoever runs the tests and does not depend on the chip of their computer.
- Avalonia's test runner does not run `[TearDown]` when the body of an `[AvaloniaTest]` throws, which a failed assertion, `Assert.Ignore` and `Assume.That` all do. What `[SetUp]` changed for the whole process then stays for the tests after it. Put a limit to one platform in `[Platform]` instead of the body.
- Delete a test's folder with `TestFolders.Delete` when it holds a Git repository or a file that another process read: Windows refuses to delete read-only and open files. The projects that need it link `tests/TestFolders.cs`.
- GPU-preview tests start with `TestGpu.RequireAnyDevice()`, which skips them when no GPU is available. FFmpeg-export tests must self-skip (`Assert.Ignore` + `TestContext.WriteLine` the reason) when the worker is unavailable.

## Format manifest

`tests/Beutl.HeadlessUITests/FormatManifest.txt` lists the names that Beutl writes into project files and its stores
and resolves by exact match when it reads them back (#2875). For every `ICoreSerializable` class in the assemblies
built from `src/` it records the `$type`, whether a member declared as the class writes `$type` (not when the class is
sealed) and the top-level keys of a default instance. It lists the enums those classes write, with the number or name
each member is written as, and the keys of each struct that System.Text.Json writes as an object; a pull request that
changes them says whether it needs a migration or a raised format floor. It also records the names that built-in
extensions put into dock layouts, tool tab pins, `keymap.json`, the decoder and editor priorities, output profiles and
presets, and `extensionsSettings.json`. `FormatManifestTests` builds the list by reflection and fails when it differs
from the file, so a rename shows up in the diff of the pull request that makes it.

When the change is intended, regenerate the file and commit it with the change:

```bash
BEUTL_UPDATE_FORMAT_MANIFEST=1 dotnet test tests/Beutl.HeadlessUITests/Beutl.HeadlessUITests.csproj -f net11.0 \
  --filter "FullyQualifiedName~FormatManifestTests"
```

A new project under `src/`, at any depth, goes into `FormatManifest.ScannedProjects`, or into `SkippedProjects` with the
reason it is left out. `Beutl.HeadlessUITests` references `Beutl.Extensions.MediaFoundation` so that the manifest is the
same on every OS. Like the app, a Windows ARM64 build leaves that x64-only decoder out, and the comparison is skipped
there.

## 3D golden images

`tests/Beutl.Graphics3DTests/Golden/Images/` holds eleven small 256x144 PNGs of representative 3D scenes:
PBR material grid, directional/point/spot shadows, procedural skybox, lighting from a skybox, transparency,
primitives with and without MSAA, extrusion, and camera depth of field. `Scene3DGoldenTests` renders each scene through the
same `Scene3DRenderNode` and `RenderNodeRenderer` path the editor uses, including camera depth of field,
and compares the linearized picture with the committed PNG copied to the output directory. The CPU-only
`GoldenImageTests` cover the comparison itself.

The comparison uses two limits in linear light over the RGB channels. `MeanError` (mean absolute error
over every pixel and channel) catches a systematic shift in shading, lighting, or tone; it must stay at
0.003 or below. `OutlierRatio` is the share of pixels whose largest channel difference exceeds 0.04, and
must stay at 0.003 or below; it allows small silhouette and shadow-edge shifts, MSAA interpolation
differences, and half-float rounding between SwiftShader and hardware drivers while still catching a
changed shape or shadow, or lost anti-aliasing. On failure the test writes `<scene>.actual.png` and an 8x difference picture
`<scene>.diff.png` under the test work directory's `golden-failures` folder and attaches both.

When the change is intended, regenerate the pictures and commit the new PNGs with the change:

```bash
BEUTL_UPDATE_3D_GOLDENS=1 dotnet test tests/Beutl.Graphics3DTests/Beutl.Graphics3DTests.csproj -f net11.0 \
  --filter "FullyQualifiedName~Scene3DGoldenTests"
```

Update mode fails instead of writing a picture when more than 0.5% of its pixels have a channel above
1.0, since clipping hides lighting changes; lower the scene's light intensities first. A pull request
that changes a picture on purpose commits the regenerated PNG and shows the before and after pictures
in the description.

## CI shards

CI builds the solution once and shares its binaries with parallel test shards in `.github/workflows/dotnet.yml`. Each
shard is one runner, and `.github/scripts/ci_tests.py` starts four test hosts on it. A host gets a share of one test
assembly; the assemblies without shards of their own run whole in `other`. The shares take about equally long, by the
measured seconds in `.github/scripts/test_seconds.json`. Every test belongs to exactly one host, also a new one that the
file does not list, so the file only has to be renewed when the shards have become uneven. Take two or three runs, the
newest last, because some runners are half as fast again as others:

```bash
gh run download <run id> --pattern 'TestDiagnostics-*' --dir <directory>    # for each run
python3 .github/scripts/ci_tests.py --measure <directory> <directory>
```

`FAMILIES` in `ci_tests.py` says how many runners an assembly gets; the workflow takes its jobs from there.

A test therefore shares its machine with three other test processes. It must not use a fixed port or a fixed path that it
writes to, and it has to wait for what it needs instead of for a time in which that usually happens.

## NUnit conventions

- `[TestFixture]` on the class, `[Test]` on each method
- Use `[TestCase(...)]` over data-driven loops inside a single `[Test]`
- `Assert.That(...)` (constraint API), not `Assert.AreEqual` — match existing files
- Moq matchers: prefer `It.IsAny<T>()` only when the argument is genuinely irrelevant; otherwise capture and assert explicitly

## Tests that do not fail now and then

A test host shares four cores with three others in CI, and it has been seen to stand still for seconds. A test that goes
by how long something usually takes passes a hundred times and then stops an unrelated pull request. So:

- **Wait for the thing itself**, a signal, a task or a state, and only then assert. The limit of such a wait is there for a
  hang, never for the usual duration: `TestLimits.Hang`, or `await TestLimits.UntilAsync(() => condition)`
  (`tests/TestLimits.cs`, in every test project). `HeadlessTestHelpers.WaitUntilAsync` has that limit by default.
- **Do not race two times against each other**, such as a delay of 100 ms against a timeout of 150 ms. Give the code a
  `TimeProvider` and the test a `FakeTimeProvider`, or let the test end the delay itself through a seam.
- **Drive an animation by its frames.** `FrameClock` (`tests/Beutl.Testing.Headless`) advances the animations of a window by
  the time that the test says. A `Task.Delay` in front of an assertion about a frame shows whatever frame it hits.
- **Let the other threads finish.** Changing an object starts evaluations on the render thread, which may touch the object
  that the test goes on to change. `RenderThreadDrain` (`Beutl.HeadlessUITests`) waits for them.
- **Await NUnit's asynchronous assertions.** `Assert.ThrowsAsync`, `CatchAsync`, `ThatAsync` and `MultipleAsync` return a task
  since NUnit 5. Without an `await` the test ends before the assertion has run, and what it runs disturbs the next test.
- **Do not assert that something is quick.** To show that a call does not wait, hold back for good what it must not wait for.

`build/check_test_waits.py` finds the forms of this that can be told from the source, and CI runs it. A wait that is short on
purpose, such as one for something that must *not* happen, says why: `// short wait: <reason>`.

To see whether a new test waits for all it needs, slow down the threads beside it. A test that does not then fails most of
the time instead of once in a hundred runs:

```bash
BEUTL_TEST_SLOW_THREADS=1 dotnet test tests/Beutl.HeadlessUITests/Beutl.HeadlessUITests.csproj --filter "FullyQualifiedName~<substring>"
```

`SlowThreads.cs` does it for the unit, headless UI, agent toolkit and 3D tests. When a test does fail now and then, find out
what it did not wait for. Running it again, a longer delay or `[Retry]` leaves the next pull request with the same failure.

## Keeping tests fast

- Run expensive preparation once per distinct scenario. Assertions about the same generated output
  belong in one `Assert.Multiple` block; keep different inputs and regression scenarios independent.
- Source-generator/analyzer tests share immutable framework metadata and baseline compilations.
  Add a fresh source tree and analyzer/driver for each scenario, and retain the compiler-error check.
  Do not cache analyzer results or discover references from the assemblies earlier tests happened to load.
- Coordinate asynchronous work with completion signals. When an async call has synchronously reached
  a blocked operation before returning, assert its pending state directly instead of sleeping first.
  Keep bounded waits for real completion/deadline behavior, and release blocked work in `finally`.
- Keep a fresh Git repository per integration test. Fixed fixture configuration is written together;
  the Git commands whose behavior is under test still run against the real executable.
- Independent Git fixtures opt into `ParallelScope.Self`: fixtures can overlap, but their test
  cases still run sequentially. Tests that change process-wide environment variables must stay
  `[NonParallelizable]`; `GitCliRunnerTests` remains sequential as a whole. Stopwatch-based
  performance fixtures also stay non-parallel so other tests cannot consume their timing budget.
- Package crash-recovery tests start the unit-test executable with `--package-install-worker`.
  This skips VSTest startup, discovery, and assembly setup in each child; the worker validates its
  isolated home before initializing the installer. Keep real process termination, lock contention,
  recovery, and repeat-recovery assertions. Normal test runs still use `dotnet test`.

## Running

```bash
dotnet test Beutl.slnx -f net11.0 --settings coverlet.runsettings              # all
dotnet test tests/Beutl.UnitTests/Beutl.UnitTests.csproj --filter "FullyQualifiedName~<substring>"
dotnet test tests/SourceGeneratorTest/SourceGeneratorTest.csproj
```

For repeated runs without source changes, add `--no-build` to the project command. A filter on the
whole solution still builds and starts unrelated test projects. To compare execution time, build
each revision first, run the same project with `--no-build --logger trx` without other builds/tests
running, and compare several runs. Report the executed test count as well as time; a skipped GPU or
native suite is not a speed improvement.

No CI job runs these platform-only tests, so run them locally when you change what they cover:
`MediaFoundationFallbackIntegrationTests` in `Beutl.FFmpegIpc.Tests` (Windows with FFmpeg installed) and the
`[Platform("MacOSX")]` tests in `Beutl.Graphics3DTests/ShaderDescriptionSpirvEquivalenceTests.cs` (macOS).
