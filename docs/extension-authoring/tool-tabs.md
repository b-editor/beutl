# Tool-tab extension guide

`ToolTabExtension` adds a dockable tool to the Beutl editor. Existing in-tree examples live under `src/Beutl.Editor.Components/*Tab/`. The public contract is defined in [`src/Beutl.Extensibility/ToolTabExtension.cs`](../../src/Beutl.Extensibility/ToolTabExtension.cs).

## Extension and context responsibilities

A tool tab has two cooperating types:

- A `ToolTabExtension` supplies metadata and creates the view and context through `TryCreateContent` and `TryCreateContext`.
- An `IToolContext` owns per-tab state, subscriptions, persistence, services, and deterministic cleanup.

The extension defines:

- `CanMultiple`: whether more than one context may be open.
- `Header`: the label in the tool pickers (the new-tab page a dock's add button opens, the tool menu, and the tab switcher); `null` hides the tool from them.
- `GetIcon`: the icon drawn left of the tab title and beside the tool in the pickers; `null` leaves the tab text-only. The host calls it for each opened tab and for the lists that offer the tool (the tab switcher's create list and the new-tab page), so keep it cheap and return a new icon source each time.
- `DefaultAnchor`: the initial `Left`, `Right`, `Bottom`, or `Player` dock.
- `DefaultOrder`: ordering among tools with the same anchor.
- `OpenByDefault`: whether a new editor opens the tool automatically.
- `ReuseContentAcrossActivation`: whether the host may reuse the control across activation cycles.

The context implements `Extension`, `IsSelected`, and the reactive per-instance `Header`, together with `IDisposable`, `IJsonSerializable`, and `IServiceProvider`. A multi-instance tool must give each context a distinguishable tab title.

## Registration

In-tree primitive tabs expose a stable singleton `Instance` and add that instance to `LoadPrimitiveExtensionTask.PrimitiveExtensions` in `src/Beutl/Services/StartupTasks/LoadPrimitiveExtensionTask.cs`.

Out-of-tree extensions use `[Export]` and are discovered by the extension loader. They should inject the current `ToolTabExtension` instance into their `IToolContext` instead of defining a global singleton.

Use localized resources for `DisplayName`, menu `Header`, and the context's tab title. Keep `Name` stable and non-localized.

## Lifecycle and persistence

- The `IToolContext` owns subscriptions and state that must survive view unload/reload. Dispose them from `IToolContext.Dispose` when the dockable closes.
- A reused content control may still leave and re-enter the visual tree; do not use view attachment as the lifetime of editor services.
- When reused content implements `IDisposable`, the dock host disposes it before its `IToolContext`. Make disposal idempotent and do not share externally owned resources with the view.
- Save per-tab state in `WriteToJson` and restore it in `ReadFromJson`.
- Resolve editor services through the supplied `IEditorContext`; forward `GetService` when the context itself is used as a service provider.
- Push reactive UI state, including a changing tab title, on the UI thread.

## Keeping the project loaded while a tab works

Beutl unloads a project that is open in the background and has been idle for a while, which closes its tool tabs. When a
tab runs work of its own that this would end, such as a download or a shell, hold an activity while it runs:

```csharp
using IDisposable? activity = IToolActivityHost.Begin(editorContext);
```

Dispose it when the work ends, fails, or the tab closes. It is `null` for an editor with no project to keep loaded.

## Text input and the Edit menu

Plain keys such as Space, J, K and L are editor shortcuts. A `TextBox` keeps them for typing. On any other control that
takes typed text, set `ContextCommandInput.IsTextInput`.

The Edit menu's Cut, Copy, Paste and Select All then reach the control as the key press of their standard shortcut. A
control that uses those keys for something else, such as a terminal, implements `IStandardEditTarget` and carries the
actions out itself. The macOS menu bar always sends the key press.

## Docking and opening

`DefaultAnchor` only selects the initial dock. Users may re-dock the tab afterward. The host filters menu entries by non-null `ToolTabExtension.Header` and orders them by extension name. Programmatic callers open and close contexts through `IEditorContext.OpenToolTab` and `IEditorContext.CloseToolTab`. A context opened that way joins the dock of an open tab of the same tool, if there is one.

## Pinning a tab to its target

A tool that shows one target at a time, such as the selection or an object a property editor opens in it, can implement `IPinnableToolContext` (`src/Beutl.Extensibility/IPinnableToolContext.cs`). The host then adds **Pin Tab** to the tab's context menu and puts an unpin button on a pinned tab's header.

- `HasTarget` enables the menu item. Clear `IsPinned` when the target goes away, so a pinned tab is never left empty.
- While pinned, ignore the editor selection and never show another target. Code that opens a target in an existing tab must skip pinned tabs and open a new one instead, so the tool needs `CanMultiple`.
- Name the target in `Header` while pinned, so pinned tabs can be told apart.
- Save the pin together with its target in `WriteToJson`, and restore it only when the target still exists.

`ElementPropertyTabViewModel` and `CurvesTabViewModel` are in-tree examples.

## Implementation references

- `src/Beutl.Editor.Components/ProxiesTab/ProxiesTabExtension.cs` and `ViewModels/ProxiesTabViewModel.cs`: single-instance right-side tool with service subscriptions and persisted context state.
- `src/Beutl.Editor.Components/FileBrowserTab/`: multi-instance context pattern.
- `src/Beutl.Editor.Components/VersionControlTab/VersionControlTabExtension.cs`: conditional content/context creation.
- `src/Beutl/ViewModels/Dock/BeutlDockFactory.cs` and `src/Beutl/ViewModels/DockHostViewModel.cs`: host placement, opening, and closing behavior.

New views must enable Avalonia compiled bindings with both `x:CompileBindings="True"` and `x:DataType`.
