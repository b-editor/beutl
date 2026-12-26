using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Services.PrimitiveImpls;

namespace Beutl.Editor.Components.DockLayoutTab;

/// <summary>A dock layout that comes with Beutl.</summary>
public enum BuiltInDockLayout
{
    /// <summary>
    /// The library and files at the left, the preview in the middle, the properties and output at the right, and
    /// the timeline under them, with the project list closed: the layout a landscape scene opens in.
    /// </summary>
    Landscape,

    /// <summary>
    /// The preview at the left, and the tools over the timeline at the right, with the project list closed: the
    /// layout a portrait scene opens in.
    /// </summary>
    Portrait,

    /// <summary>
    /// The agent at the left and the preview over a low timeline at the right, with the project list open. How they
    /// share the width depends on the window (<see cref="BuiltInDockLayouts.GetAgentShare"/>).
    /// </summary>
    Agent,
}

/// <summary>A built-in layout as the dock layout tab lists it.</summary>
public sealed record BuiltInDockLayoutItem(BuiltInDockLayout Layout, string Name);

/// <summary>What each <see cref="BuiltInDockLayout"/> is called and holds.</summary>
public static class BuiltInDockLayouts
{
    // The key a scene's view state names a built-in layout under, for a scene that has not been laid out yet.
    internal const string ViewStateKey = "builtin-dock-layout";

    // The widest window that the agent layout divides in the middle. The screens of MacBooks are narrower, at most 1728 at
    // their default scaling. A full HD display is wider, and a third of the editor is room enough for the agent there.
    private const double MaxHalvedWindowWidth = 1800;

    public static IReadOnlyList<BuiltInDockLayout> All { get; } =
    [BuiltInDockLayout.Landscape, BuiltInDockLayout.Portrait, BuiltInDockLayout.Agent];

    public static string GetDisplayName(BuiltInDockLayout layout) =>
        layout switch
        {
            BuiltInDockLayout.Portrait => Strings.DockLayout_Portrait,
            BuiltInDockLayout.Agent => AgentStrings.Title,
            _ => Strings.DockLayout_Landscape,
        };

    /// <summary>The layout a scene of this size opens in when no other layout was chosen for it.</summary>
    public static BuiltInDockLayout DefaultFor(int width, int height) =>
        height > width ? BuiltInDockLayout.Portrait : BuiltInDockLayout.Landscape;

    /// <summary>Whether the layout has the project list open beside the editor; the others close it.</summary>
    public static bool ShowsProjectList(BuiltInDockLayout layout) => layout == BuiltInDockLayout.Agent;

    /// <summary>
    /// The tools the layout opens and the dock each goes to, or null when it opens the tools that open by default,
    /// each at its own anchor.
    /// </summary>
    public static IReadOnlyList<(Type ExtensionType, DockAnchor Anchor)>? GetTools(BuiltInDockLayout layout) =>
        layout == BuiltInDockLayout.Agent
            ? [(typeof(AgentTabExtension), DockAnchor.Left), (typeof(TimelineTabExtension), DockAnchor.Bottom)]
            : null;

    /// <summary>
    /// The agent's share of the editor's width in the agent layout, which leaves the rest to the preview. A window of a
    /// laptop's size is divided in the middle: the project list and the agent have one half, and the preview has the
    /// other. In a wider window the agent has a third of the editor, which is also the least it gets.
    /// </summary>
    public static double GetAgentShare(double windowWidth, double projectListWidth)
    {
        const double Third = 1.0 / 3;
        return windowWidth is > 0 and <= MaxHalvedWindowWidth
            ? Math.Clamp(((windowWidth / 2) - projectListWidth) / (windowWidth - projectListWidth), Third, 0.5)
            : Third;
    }

    // Changes a tool that the layout has just opened to what the layout needs of it.
    internal static void SetUpTool(BuiltInDockLayout layout, IToolContext tool)
    {
        // The timeline shares the width with the agent, so its layer headers are only just wide enough for the handle and
        // the name. The one more makes up for rounding to the pixels of the display, which can take half of one away.
        if (layout == BuiltInDockLayout.Agent && tool is TimelineTabViewModel timeline)
            timeline.HeaderWidth.Value = LayerHeader.NameMinWidth + 1;
    }

    /// <summary>A scene view state that opens the scene in <paramref name="layout"/>.</summary>
    public static JsonObject CreateViewState(BuiltInDockLayout layout) => new() { [ViewStateKey] = ToKey(layout) };

    internal static bool TryRead(JsonObject viewState, [NotNullWhen(true)] out BuiltInDockLayout? layout)
    {
        layout = viewState.TryGetPropertyValueAsJsonValue(ViewStateKey, out string? key) ? Parse(key) : null;
        return layout.HasValue;
    }

    private static string ToKey(BuiltInDockLayout layout) =>
        layout switch
        {
            BuiltInDockLayout.Portrait => "portrait",
            BuiltInDockLayout.Agent => "agent",
            _ => "landscape",
        };

    private static BuiltInDockLayout? Parse(string? key) =>
        key switch
        {
            "landscape" => BuiltInDockLayout.Landscape,
            "portrait" => BuiltInDockLayout.Portrait,
            "agent" => BuiltInDockLayout.Agent,
            _ => null,
        };
}
