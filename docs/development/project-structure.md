# Project structure and module boundaries

| Project | Responsibility |
|---|---|
| `Beutl.Utilities`, `Beutl.Threading` | Low-level helpers, and the `Dispatcher` with its scheduling primitives. |
| `Beutl.Core` | `CoreObject`/`IProperty`, serialization, file sources, collections, the layout of the [Beutl home](beutl-home.md), and the installation of software that Beutl or an extension needs and does not ship (`RuntimeComponents`). |
| `Beutl.Configuration` | Application settings (`GlobalConfiguration` and its sections). |
| `Beutl.Language` | Localized string resources; see `src/Beutl.Language/README.md` for which file to use. |
| `Beutl.Engine` | Core rendering, animation, audio, composition, and media abstractions. It must not depend on UI projects. |
| `Beutl.Engine.SourceGenerators` | Roslyn source generators and analyzers consumed by the engine and downstream projects. |
| `Beutl.Analyzers` | Standalone Roslyn analyzers that share repository-wide rules with the engine source generators. |
| `Beutl.ProjectSystem` | Project, scene, and element model, its persistence and recovery, and scene rendering. |
| `Beutl.Editor` | Non-UI editor logic, including undo/redo, packaging, and editing-pipeline services. |
| `Beutl.Editor.Components`, `Beutl.Controls`, `Beutl` | Avalonia views, controls, view models, and the application shell. |
| `Beutl.BundledFonts` | Embedded Noto fonts shared by the application UI and the rendering engine's text fallback. |
| `Beutl.Extensibility` | Plugin-facing abstractions. |
| `Beutl.NodeGraph` | Node editor model and evaluation. |
| `Beutl.Api` | Server API clients, package installation, and extension loading (`ExtensionProvider`). |
| `Beutl.AgentToolkit`, `Beutl.AgentToolkit.Mcp` | Agent-editing product functionality and its MCP host. Bundled skills and subagents are product assets under the toolkit project, not repository-wide development configuration. |
| `Beutl.Agents` | Managed external agent models, thread storage, permission routing, and worker IPC. |
| `Beutl.Agents.Worker`, `Beutl.Agents.NodeBridge` | Separate libnode process and TypeScript provider adapters for ACP, Codex App Server, and Claude Code. |
| `Beutl.Extensions.FFmpeg`, `Beutl.Extensions.FFmpeg.Core` | MIT FFmpeg decoding and encoding that runs the worker through IPC; `.Core` is the headless encoding part. |
| `Beutl.Extensions.MediaFoundation`, `Beutl.Extensions.AVFoundation` | Platform media backends for Windows and macOS. |
| `Beutl.FFmpegIpc` | MIT IPC transport and adapters used to communicate with the FFmpeg worker. |
| `Beutl.FFmpegWorker` | GPL-3.0-or-later worker process. MIT projects reach it only through `Beutl.FFmpegIpc`. |
| `Beutl.Html`, `Beutl.CefWorker` | MIT HTML rendering: `Beutl.Html` starts the worker, says how CEF is installed (`CefComponent`), asks for frames and implements the engine's `IHtmlPageProvider` that the HTML clip (`HtmlClip` in `Beutl.Engine`) draws with; `Beutl.CefWorker` is the process that runs CEF and draws a page at a time. It reuses the `Beutl.FFmpegIpc` transport. |
| `Beutl.Matting`, `Beutl.Speech` | The models that remove backgrounds and write down speech. They run on this computer with ONNX Runtime, which `Beutl.Matting` loads, and are downloaded when they are first needed. `Beutl.Speech` also has what edits a scene by the text of its speech, which the Transcript tab and the agent tools share. |
| `Beutl.ExceptionHandler`, `Beutl.PackageTools.UI` | Separate processes that show crash reports and install, update, or remove packages. |

More detailed invariants live beside the modules in `src/Beutl.Engine/README.md`, `src/Beutl.Editor/README.md`, `src/Beutl.NodeGraph/README.md`, `src/Beutl.FFmpegWorker/README.md`, and `src/Beutl.CefWorker/README.md`. `tests/README.md` maps each module to its test project.
