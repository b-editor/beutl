using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;
using Beutl.Editor.Components.AgentTab;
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

    /// <summary>The agent at the left and the preview over the timeline at the right, with the project list open.</summary>
    Agent,
}

/// <summary>A built-in layout as the dock layout tab lists it.</summary>
public sealed record BuiltInDockLayoutItem(BuiltInDockLayout Layout, string Name);

/// <summary>What each <see cref="BuiltInDockLayout"/> is called and holds.</summary>
public static class BuiltInDockLayouts
{
    // The key a scene's view state names a built-in layout under, for a scene that has not been laid out yet.
    internal const string ViewStateKey = "builtin-dock-layout";

    public static IReadOnlyList<BuiltInDockLayout> All { get; } =
        [BuiltInDockLayout.Landscape, BuiltInDockLayout.Portrait, BuiltInDockLayout.Agent];

    public static string GetDisplayName(BuiltInDockLayout layout) => layout switch
    {
        BuiltInDockLayout.Portrait => Strings.DockLayout_Portrait,
        BuiltInDockLayout.Agent => AgentStrings.Title,
        _ => Strings.DockLayout_Landscape,
    };

    /// <summary>The layout a scene of this size opens in when no other layout was chosen for it.</summary>
    public static BuiltInDockLayout DefaultFor(int width, int height)
        => height > width ? BuiltInDockLayout.Portrait : BuiltInDockLayout.Landscape;

    /// <summary>Whether the layout has the project list open beside the editor; the others close it.</summary>
    public static bool ShowsProjectList(BuiltInDockLayout layout) => layout == BuiltInDockLayout.Agent;

    /// <summary>
    /// The tools the layout opens and the dock each goes to, or null when it opens the tools that open by default,
    /// each at its own anchor.
    /// </summary>
    public static IReadOnlyList<(Type ExtensionType, DockAnchor Anchor)>? GetTools(BuiltInDockLayout layout)
        => layout == BuiltInDockLayout.Agent
            ? [(typeof(AgentTabExtension), DockAnchor.Left), (typeof(TimelineTabExtension), DockAnchor.Bottom)]
            : null;

    /// <summary>A scene view state that opens the scene in <paramref name="layout"/>.</summary>
    public static JsonObject CreateViewState(BuiltInDockLayout layout)
        => new() { [ViewStateKey] = ToKey(layout) };

    internal static bool TryRead(JsonObject viewState, [NotNullWhen(true)] out BuiltInDockLayout? layout)
    {
        layout = viewState.TryGetPropertyValueAsJsonValue(ViewStateKey, out string? key) ? Parse(key) : null;
        return layout.HasValue;
    }

    private static string ToKey(BuiltInDockLayout layout) => layout switch
    {
        BuiltInDockLayout.Portrait => "portrait",
        BuiltInDockLayout.Agent => "agent",
        _ => "landscape",
    };

    private static BuiltInDockLayout? Parse(string? key) => key switch
    {
        "landscape" => BuiltInDockLayout.Landscape,
        "portrait" => BuiltInDockLayout.Portrait,
        "agent" => BuiltInDockLayout.Agent,
        _ => null,
    };
}
