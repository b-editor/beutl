# Extension authoring guides

Extensions build against the `Beutl.Extensibility.Sdk` release that matches the Beutl version they target.

Override `Load(IExtensionContext context)` and `Unload(IExtensionContext context)` to initialize and clean up an
extension. Resolve host services through `context.Services`. Beutl loads built-ins first, then installed packages by
name, then side-loaded extensions. It calls `Unload` even after a failed `Load`, so cleanup must tolerate partial
initialization and repeated calls. For commands and editor factories, resolve services from the invoking host or
editor. A shared extension instance can serve more than one host.

When a factory (`TryCreateContent`, `TryCreateContext`, `TryCreateControl`, `TryCreateEditor`, `RegisterEditors` and
the functions it registers, `GetIcon`) or a command of an extension from a package throws, Beutl logs it with the
package name, shows one notice and turns the extension off until it restarts.

Keep the files an extension writes for itself, such as its data and what it downloads, in
`BeutlEnvironment.GetExtensionDirectoryPath("Your.Package.Id")`, which is `extensions/<package ID>` in the Beutl home.
Create the folder before the first write. Beutl keeps it when the package is updated or uninstalled. Do not add files or
folders directly to the Beutl home, and do not read the files Beutl keeps there: their places can change.

## Guides

- [Resolution-independent rendering](resolution-independent-rendering.md): read before implementing drawables,
  filter effects, brushes, shaders, or render nodes.
- [Tool tabs](tool-tabs.md): adding a dockable editor tool.
- [MCP tools](mcp-tools.md): giving AI agents tools through Beutl's MCP servers, in the editor and in the installed server.
- [Browser downloads](browser-downloads.md): taking over files that pages in the browser tab offer for download.
- [Software an extension installs](runtime-components.md): having Beutl install a program or a library that the package
  needs and does not contain, with a row in the settings.
- [File source properties](file-source-properties.md): file pickers for custom file-source and `FileInfo`
  properties.
- [Element recovery](element-recovery.md): completing repairs of recovered elements from a plugin.
- [Libraries Beutl ships](host-libraries.md): using FluentIcons and the like without a second copy of them.

## Migration guides

- [Default font](default-font-migration.md): extensions compiled against the
  `FontFamily.Default` field.
- [Avalonia 12](avalonia-12-migration.md): extensions built for Avalonia 11 and FluentAvalonia 2.
- [Audio effect latency](audio-effect-latency-migration.md): overrides of `AudioEffect.GetLatencySamples`.
- [Resource reconcile](resource-reconcile-migration.md): overrides of `EngineObject.Resource.Update`, the
  generated `PreUpdate`/`PostUpdate` hooks, and the `CompareAndUpdate` helpers.
- [Property editor registration](property-editor-registration-migration.md): `PropertyEditorExtension` overrides
  of `MatchProperty`, `TryCreateContext*` and `TryCreateControl*`, and `IPropertyEditorFactory.MatchProperty`.
- [Drawing on resources](drawing-on-resources-migration.md): overrides of `FilterEffect.ApplyTo` and
  `Drawable.MeasureCore`, `OnDraw` and `Render`, which moved onto their `Resource` classes.

Material and template packages for the store are described in [data packages](../data-packages.md).
