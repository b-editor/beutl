# External agent runtime

`Beutl.Agents` owns thread metadata, the normalized timeline, and host permission decisions. It communicates with `Beutl.Agents.Worker` over UTF-8, newline-delimited JSON-RPC 2.0. The worker embeds Node.js on its own thread. The TypeScript adapters exchange JSON strings with that thread. Worker diagnostics go to stderr.

## Build and verify

Use the repository's .NET SDK and Node.js 24 or later with pnpm or npm on PATH. `@types/node` has the major version of the Node.js inside `Microsoft.JavaScript.LibNode`, which runs the bridge, and moves with it. MSBuild builds the locked TypeScript project with esbuild and copies `bridge.mjs` into the worker output for both build and publish.

```sh
dotnet build src/Beutl.Agents.Worker
dotnet test tests/Beutl.Agents.Tests
```

The tests use local mock CLIs for the three provider protocols and have run on Windows x64 and Ubuntu x64 under WSL. Nuke places the worker beside the Beutl executable in release output and in `Beutl.app/Contents/MacOS` on macOS. Development builds copy it to the `Beutl.Agents.Worker` subdirectory. The installed .NET host can also launch a framework-dependent worker DLL.

What is published goes without libnode, which would be its largest file. `libnode.json` takes its place: it names the NuGet package with the library for that platform, and its SHA-512. `NodeComponent` downloads that package when the worker is first needed, which is when the user begins to write to an agent, opens the model picker or sends a message, and unpacks it to `<BEUTL_HOME>/node`. What happens without the user, such as asking for the limits of a plan when a thread opens, checks `HasNode` first and downloads nothing. One download serves everything that needs the worker. A notice above the composer shows it, and offers to try again when it has failed. The settings list Node.js under Additional Components, where the user can install and uninstall it. The library of another version is deleted when nothing has used it for 14 days, as another version of Beutl may still need it. A development build has libnode beside the worker and downloads nothing.

The release smoke test checks that the output carries no libnode, that the published worker loads the one of the package that `libnode.json` names, from the packages NuGet has restored, and that it exits cleanly after a JSON-RPC shutdown. Run `python3 build/smoke_test_output.py output/Beutl` against a publish for the current platform on a machine without FFmpeg 8 installed.

## Embedding verification

On Windows x64, `Microsoft.JavaScript.NodeApi` 0.9.44 and `Microsoft.JavaScript.LibNode` 26.1.7 loaded Node.js 26.13.1 under .NET SDK 11.0.100. A standalone probe dynamically imported an ES module and awaited a managed callback with `runtime-async=on`. The worker also needed to replace Node's stdin with an empty stream. Importing `node:process` while the managed reader held the Windows stdin pipe delayed module initialization until EOF. [Embedding API source](https://github.com/microsoft/node-api-dotnet/tree/5b149325b1dad00b4c70446fc2a6564a01c152ca)

Inside the embedded runtime, `process.execPath` points to the .NET process. The Claude adapter supplies `pathToClaudeCodeExecutable` and launches the resolved Claude CLI through the shared provider process tracker. Use Claude Code 2.1.358 or newer for the SDK's stdin MCP configuration. Codex uses the App Server stdio protocol, including Codex's wire format without a `jsonrpc` field. ACP uses the `client()` API of `@agentclientprotocol/sdk` 2.16.1 over ACP v1 and negotiates HTTP MCP and session loading with each provider. [Claude Agent SDK](https://github.com/anthropics/claude-agent-sdk-typescript) · [Codex App Server protocol](https://learn.chatgpt.com/docs/app-server) · [ACP TypeScript SDK](https://github.com/agentclientprotocol/typescript-sdk)

The app supplies the project path and MCP server configuration when starting a turn. The thread index and JSONL timeline are stored in `<BEUTL_HOME>/state/agent-threads/<project-hash>`. The index retains the external session ID for resuming. ACP mode mappings can be supplied with a custom provider definition when an agent advertises compatible mode IDs.

The AI agent settings page offers one-click presets for the ACP agents whose launch command is known: Gemini CLI, Antigravity, GitHub Copilot CLI, Cursor, OpenCode, Qwen Code, Cline, Kimi Code CLI and Mistral Vibe. Adding one writes a custom provider with the preset's command line, so the only prerequisite is that the CLI is installed and signed in. The preset list and the presets' install commands live in `AgentProviderPresets`; the install commands of Claude Code and Codex, which a diagnostic can also copy, are in `AgentDiagnosticClassifier.GetInstallCommand`.

The models that each provider last reported are stored in `<BEUTL_HOME>/cache/agent-models`, one file per provider setup: its command, arguments and environment. The Agent tab shows the stored models at once and asks the CLI again when its model picker opens. Before a provider first answers, the tab shows the list built into `AgentModelCatalog`.

"Project instructions" in the Agent tab edits the `AGENTS.md` of the folder where the sessions of a project start (`AgentProjectInstructions`). Codex and OpenCode read that file. Claude Code reads it only when neither that folder nor one above it has a `CLAUDE.md`, `.claude/CLAUDE.md` or `CLAUDE.local.md` with a text, or when a `CLAUDE.md` imports it with `@AGENTS.md`, which the dialog offers to add. Claude Code 2.1.355, Codex 0.180.0 and OpenCode 2.6.7 read the files only as a session starts, so a session is closed and resumed with its next turn once the `AGENTS.md` or `CLAUDE.md` of the folder has changed, whoever changed it.
