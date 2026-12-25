# MCP tool extension guide

`McpToolExtension` offers tools to AI agents through the MCP servers that Beutl provides. Agents reach them through the `beutl-agent` MCP server installed from the AI Agents settings page, which runs the tools itself, without an editor, and forwards a call that names an `instanceId` to that running Beutl, where the same tools run with the editor. The public contract lives in Beutl.Extensibility (`src/Beutl.Extensibility/McpTool*.cs`). The host side is shared: `src/Beutl.AgentToolkit/Extensions/` lists the tools and runs the calls, `src/Beutl/AgentHost/EditorExtensionToolRunner.cs` runs them in the editor, and `src/Beutl.Api/Services/HeadlessExtensionLoader.cs` loads the packages for the installed server.

## Defining tools

```csharp
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Extensibility;
using Beutl.ProjectSystem;

[Export]
public sealed class SceneInfoToolExtension : McpToolExtension
{
    public override string? Capabilities
        => "Counts the elements on a layer of the scene that is open in the Beutl editor.";

    public override IReadOnlyList<McpToolDefinition> Tools { get; } =
    [
        new McpToolDefinition(
            "count_elements",
            "Counts the elements on one layer of the scene open in the Beutl editor.",
            JsonDocument.Parse("""
                {
                  "type": "object",
                  "properties": { "layer": { "type": "integer", "description": "Zero-based layer index." } },
                  "required": ["layer"]
                }
                """).RootElement)
        {
            ReadOnlyHint = true
        }
    ];

    public override ValueTask<McpToolResult> InvokeAsync(McpToolCall call, CancellationToken cancellationToken)
    {
        if (call.EditorContext?.GetService(typeof(Scene)) is not Scene scene)
            return new(McpToolResult.Error("Open a scene in the Beutl editor first."));

        int layer = call.Arguments.GetProperty("layer").GetInt32();
        int count = scene.Children.Count(element => element.ZIndex == layer);
        var value = new JsonObject { ["layer"] = layer, ["count"] = count };
        return new(McpToolResult.Json(JsonSerializer.SerializeToElement(value)));
    }
}
```

`Tools` is read when the extension is registered and again whenever the set of loaded extensions changes, possibly from a background thread; the host copies the metadata, so return the same definitions every time and do not touch UI state there. One extension can declare several tools and dispatch on `McpToolCall.Name`.

## Where a tool runs

- **In a running Beutl.** Each editor's live endpoint lists the tools of the extensions it has loaded. `InvokeAsync` runs on the UI thread and `McpToolCall.EditorContext` is the editor.
- **In the installed server (`Beutl.AgentToolkit.Mcp`).** A call without an `instanceId` runs in the server itself, on a thread pool thread, and `McpToolCall.EditorContext` is `null`. A call with an `instanceId` goes to that Beutl instead and runs there with its editor. A tool that needs the editor should say so in its description and answer `McpToolResult.Error` when `EditorContext` is `null`; a tool that takes what it works on from its arguments, such as the folder to write to, serves both.

What the installed server loads, and how:

- When it starts, it loads the assemblies of every extension package the profile has installed (`installedPackages.json`), in the order of the package names, so that the types of the objects in a project, such as the drawables and effects an extension adds, resolve when a project is opened and draw as they do in the editor. It creates only public types with `[Export]` that derive from `McpToolExtension` and, in a package that has one, those that derive from `RuntimeComponentExtension`, so that a tool can have the [software](runtime-components.md) it needs installed. The package's other extensions are for the editor and are not created. Their `Load` does not run there; instead the host adds the concrete drawables, effects, brushes, transforms, easings and other engine types the package declares to its library, so `get_schema` describes them as it does in the editor. A package that never references `McpToolExtension` is loaded for its types and not scanned for extensions.
- `Extension.Load` and `Extension.Unload` run as in the editor, and the extension's settings are restored from the profile's `extensionsSettings.json` and saved there when they change. The context that `Load` receives has only the extension provider and the `RuntimeComponentManager` among its services. `Unload` runs when the server ends, after the calls that are still running finish (the server waits up to 5 seconds).
- The installed server's standard output carries the protocol, so it redirects `Console.Out` to standard error. Do not write to the process's raw standard output from a tool.
- `McpToolCall.Services` in the installed server offers `ExtensionProvider` for looking up other extensions through leases, and `TryGetService` resolves it as `IExtensionProvider`, and the `RuntimeComponentManager`. Nothing else resolves, since there is no editor service.
- A package that cannot load there, for example one that uses APIs this Beutl does not have, is skipped and logged without stopping the server or the other packages. One extension that cannot load there is skipped and logged without stopping the other extensions of its package, and the types of its package still resolve. For example, an extension whose type uses the editor's UI types cannot load, and its package's other extensions still do; the editor still lists the tools of that extension.
- An object in a project whose type the server cannot load, because its package was skipped or because the type needs what the server lacks, is kept as data and not drawn. `open_project` returns it as a `TypeNotFound` recovery incident, and its warning names the installed package that holds the type, and why it could not be used, instead of saying that the extension is not installed.
- The server reads the installed packages once, when it starts. A package installed afterwards is listed from the next start, and side-loaded and development builds (`reload_extension`) are not loaded there. A running Beutl lists those, and a call with its `instanceId` reaches them.

## Names and schemas

- A tool name is 1 to 128 ASCII letters, digits, `_`, `-`, or `.`; `McpToolDefinition` throws otherwise.
- Beutl lists each tool as `<prefix>.<name>`, so that tools of different extensions, and an extension's tool and a built-in tool, never share a name. The prefix is the ID of the package that holds the extension, which is the same in every version of the package and is what `list_installed_extensions` shows. An extension that is not from a package uses its `Extension.Name`. Characters other than letters, digits, `_`, `-`, and `.` in the prefix become `_`. `McpToolCall.Name` is still the name you declared, without the prefix.
- A name that already starts with `<prefix>.` is listed as it is, so a tool that was named `Vendor.Voice.speak` in the package `Vendor.Voice` stays `Vendor.Voice.speak`. A tool named `speak` there becomes `Vendor.Voice.speak`. A tool whose listed name would be longer than 128 characters is skipped and logged. If two tools still compose to the same listed name, such as two extensions of one package declaring `speak`, the first is listed and the other is skipped and logged.
- Listed names are a contract for the agents and skills that call them: a tool that was listed as `myext.count_elements` before the prefix existed is now listed as `<PackageId>.myext.count_elements` unless its name already carried the prefix.
- The input schema must be a JSON Schema object with `"type": "object"`. Omit it for a tool without arguments.
- Arguments that are neither in `properties` nor matched by a `patternProperties` pattern are rejected with `validation_rejected` before your code runs, as for built-in tools. Patterns use ECMAScript regular expressions, as in JSON Schema. Set `additionalProperties` to anything but `false` to accept any argument name. Schemas that combine subschemas at the top level (`allOf`, `anyOf`, `oneOf`, `if`/`then`/`else`, `dependentSchemas`) or use `$ref` there are not checked, because the host does not resolve them.
- `instanceId` is reserved: Beutl adds it to every tool to route calls between running Beutl instances, and removes it before your code sees the arguments. A tool that declares an `instanceId` property is skipped.
- `tools/list` shows the extension tools loaded in the server or instance the agent is connected to; through the installed server it merges its own tools with those of every running instance (a tool both have is listed once, with an optional `instanceId`; the oldest instance's definition wins a name collision among instances) and announces changes with `notifications/tools/list_changed` as editors start and exit and as packages add or remove tools in them. Instances that share a profile load the same packages at startup, but a package installed or removed while several instances run is listed only by the instances where it is loaded, and a call routed with `instanceId` to an instance without the tool fails.
- `ReadOnlyHint`, `DestructiveHint`, `IdempotentHint`, and `OpenWorldHint` become MCP tool annotations, which clients use when deciding whether to ask the user before a call.

## Telling agents what the extension can make

Override `Capabilities` with one line, written for the agent, that says what the extension can make with its tools, for example `Synthesizes speech with the installed voices and writes WAV audio and WebVTT cue timings.` An agent reads it before the tool list: `get_started` lists each installed extension that offers tools under `extensions`, with the extension's prefix, this line, and the listed names of its tools. An extension without a line is listed by its tool names alone, and one that offers no tool is not listed. Line breaks become spaces, and a line over 300 characters is cut. `get_started` from the installed server lists the extensions that server loaded; called with an `instanceId`, it lists those of that instance.

Describe what the extension is good for and what it cannot do, in the words an agent would look for; the tool descriptions carry the details of each call.

## Handing media to the agent

Beutl defines no format of its own for what a tool makes. Write standard files and return their paths:

- WAV for audio, such as synthesized speech.
- WebVTT for cue timings, such as the captions of that speech, so that a page can show them in sync with the audio.
- PNG for pictures, and WebM for video.

Take the folder to write to from an argument of the tool, for example a folder inside the project that the agent passes, so that the tool works with or without an editor. Return the absolute paths in the result, as text or as a JSON object, together with what the agent needs to place them, such as a duration. The agent puts the files on the timeline with `apply_edit`, and an HTML clip reads them like any other file.

## Running a call

- In the editor, `InvokeAsync` runs on the UI thread, so editor objects can be read and changed directly. In the installed server it runs on a thread pool thread. Move CPU-heavy or blocking work to a background thread.
- `McpToolCall.EditorContext` is the editor of the tab that was selected when the call started, or `null` when no editor is open or the call runs in the installed server. Resolve editor services through it, for example `Scene` and `HistoryManager`. Commit edits with `HistoryManager.Commit` so the user can undo them as one step.
- The call leases your extension, not the editor. If the user closes the tab while your code awaits, the editor is disposed and `GetService(typeof(Scene))` returns `null` from then on. Do the editor work before the first await, or resolve the scene again after each await and stop when it is `null`; do not keep using objects you resolved before the await.
- `McpToolCall.Services` gives access to the extension provider and host services, as `IEditorContextServices` does for editor extensions.
- Honor the `CancellationToken`; it is canceled when the agent cancels the request.

## Results and errors

- `McpToolResult.Text`, `Json`, and `Image` build common results. `Json` also returns a JSON object as structured content. Construct `McpToolResult` directly to return several content blocks.
- Return `McpToolResult.Error(message)` for failures the agent can act on, such as a missing editor or an out-of-range argument. The message is shown to the agent as is.
- An exception becomes an `extension_tool_failed` error that carries the exception message, and is logged.
- A call to a tool whose package was unloaded after the agent listed it returns `extension_tool_unavailable`.
- Both errors are marked as MCP tool errors (`isError: true`), like `McpToolResult.Error`.

## Lifetime

Tools appear and disappear with their package without restarting a running Beutl's endpoint. A running call keeps its extension leased, so uninstalling waits until the call finishes. Beutl then removes the package without a restart, unless objects from it are still in use.

The installed server keeps the assemblies of the packages it loaded for as long as it runs. On Windows, the files of such a package can stay locked while an agent keeps the server running, so removing or updating the package may only finish once the server ends.
