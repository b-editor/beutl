using System.Text.Json.Nodes;

namespace Beutl.Editor.Components.DockLayoutTab;

/// <summary>
/// Whether the project list is open beside the editor, as a captured dock layout keeps it next to its docks.
/// </summary>
public static class DockLayoutProjectList
{
    internal const string Key = "project-list-expanded";

    /// <summary>
    /// Whether <paramref name="layout"/> opens the project list, or null when it does not say: a layout saved before
    /// layouts kept it, or one a template brought.
    /// </summary>
    public static bool? Find(JsonObject layout)
        => layout.TryGetPropertyValueAsJsonValue(Key, out bool expanded) ? expanded : null;
}
