using System.Text.Json.Nodes;
using Beutl.Editor.Components.DockLayoutTab;

namespace Beutl.ViewModels.Dialogs;

/// <summary>
/// A dock layout a new project can open in: a built-in one, a layout saved from the dock layout tab, or the one the
/// selected template keeps.
/// </summary>
public sealed class DockLayoutOption
{
    private DockLayoutOption(string name, DockSketchNode? sketch, BuiltInDockLayout? builtIn, JsonObject? layout)
    {
        Name = name;
        Sketch = sketch;
        BuiltIn = builtIn;
        Layout = layout;
    }

    public string Name { get; }

    public DockSketchNode? Sketch { get; }

    public BuiltInDockLayout? BuiltIn { get; }

    /// <summary>Gets a saved or template layout, in the shape a scene's view state keeps it, or null for a built-in one.</summary>
    public JsonObject? Layout { get; }

    /// <summary>Gets whether the layout opens the project list beside the editor, as the agent layout does.</summary>
    public bool ShowsProjectList => BuiltIn is { } builtIn && BuiltInDockLayouts.ShowsProjectList(builtIn);

    public static DockLayoutOption ForBuiltIn(BuiltInDockLayout layout)
        => new(BuiltInDockLayouts.GetDisplayName(layout), DockLayoutSketch.For(layout), layout, null);

    public static DockLayoutOption ForPreset(DockLayoutPresetItem preset)
        => new(preset.Name.Value, DockLayoutSketch.FromLayout(preset.Layout), null, preset.Layout);

    public static DockLayoutOption ForTemplate(JsonObject layout)
        => new(Strings.DockLayout_Template, DockLayoutSketch.FromLayout(layout), null, layout);

    /// <summary>A view state that opens a new scene in this layout.</summary>
    public JsonObject CreateSceneViewState()
        => BuiltIn is { } builtIn
            ? BuiltInDockLayouts.CreateViewState(builtIn)
            : (JsonObject)Layout!.DeepClone();
}
