using System.Text.Json.Nodes;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Services.PrimitiveImpls;

namespace Beutl.ViewModels.Dialogs;

/// <summary>What a pane of a <see cref="DockLayoutSketch"/> holds, which decides how it is drawn.</summary>
public enum DockSketchPaneKind
{
    Tools,
    Preview,
    Timeline,
    Agent,
    ProjectList,
}

/// <summary>A part of a <see cref="DockLayoutSketch"/>, with its share of the split that holds it.</summary>
public abstract record DockSketchNode(double Proportion);

/// <summary>A dock shown in a sketch.</summary>
public sealed record DockSketchPane(DockSketchPaneKind Kind, double Proportion) : DockSketchNode(Proportion);

/// <summary>Panes or splits side by side, or one above another.</summary>
public sealed record DockSketchSplit(bool IsHorizontal, IReadOnlyList<DockSketchNode> Children, double Proportion)
    : DockSketchNode(Proportion);

/// <summary>
/// The arrangement of a dock layout, for drawing a picture of it: where the preview, the timeline and the other tools
/// sit, without the tools themselves, and the project list beside them when the layout has it open. Docks with
/// nothing in them take no room, as in the editor.
/// </summary>
public static class DockLayoutSketch
{
    // The share of the window's width the open project list takes, at the size the editor is commonly used.
    private const double ProjectListShare = 0.16;

    /// <summary>
    /// The arrangement BeutlDockFactory makes for <paramref name="layout"/>, with the project list when the layout
    /// has it open. The agent layout gives the agent <paramref name="agentShare"/> of the width.
    /// </summary>
    public static DockSketchNode For(BuiltInDockLayout layout, double agentShare)
    {
        DockSketchNode docks = DocksFor(layout, agentShare);
        return BuiltInDockLayouts.ShowsProjectList(layout) ? WithProjectList(docks) : docks;
    }

    private static DockSketchNode DocksFor(BuiltInDockLayout layout, double agentShare) =>
        layout switch
        {
            // Preview : tools column = 1 : 2, the tools row over the timeline.
            BuiltInDockLayout.Portrait => Split(
                true,
                1,
                Pane(DockSketchPaneKind.Preview, 1),
                Split(
                    false,
                    2,
                    Split(true, 1, Pane(DockSketchPaneKind.Tools, 1), Pane(DockSketchPaneKind.Tools, 1)),
                    Pane(DockSketchPaneKind.Timeline, 1)
                )
            ),
            // Preview over timeline = 3 : 2. The empty right dock takes no room.
            BuiltInDockLayout.Agent => Split(
                true,
                1,
                Pane(DockSketchPaneKind.Agent, agentShare),
                Split(false, 1 - agentShare, Pane(DockSketchPaneKind.Preview, 3), Pane(DockSketchPaneKind.Timeline, 2))
            ),
            _ => Split(
                false,
                1,
                Split(
                    true,
                    0.5,
                    Pane(DockSketchPaneKind.Tools, 0.25),
                    Pane(DockSketchPaneKind.Preview, 0.5),
                    Pane(DockSketchPaneKind.Tools, 0.25)
                ),
                Pane(DockSketchPaneKind.Timeline, 0.5)
            ),
        };

    /// <summary>
    /// The arrangement of a layout in the shape a scene's view state and <see cref="DockLayoutPresetItem"/> keep it,
    /// with the project list when the layout was saved with it open, or null when it holds no docks that show.
    /// </summary>
    public static DockSketchNode? FromLayout(JsonObject layout)
    {
        if (layout["DockLayout"] is not JsonObject root || root["children"] is not JsonArray children)
        {
            return null;
        }

        List<DockSketchNode> nodes = ReadChildren(children);
        DockSketchNode? docks = nodes.Count switch
        {
            0 => null,
            1 => nodes[0],
            _ => new DockSketchSplit(true, nodes, 1),
        };
        return docks is not null && DockLayoutProjectList.Find(layout) == true ? WithProjectList(docks) : docks;
    }

    // The project list runs down the window's left edge, beside everything the dock holds.
    private static DockSketchSplit WithProjectList(DockSketchNode docks) =>
        Split(
            true,
            1,
            Pane(DockSketchPaneKind.ProjectList, ProjectListShare),
            docks with
            {
                Proportion = 1 - ProjectListShare,
            }
        );

    private static List<DockSketchNode> ReadChildren(JsonArray children)
    {
        var nodes = new List<DockSketchNode>(children.Count);
        foreach (JsonNode? child in children)
        {
            if (child is JsonObject obj && Read(obj) is { } node)
                nodes.Add(node);
        }

        AssignUnsetProportions(nodes);
        return nodes;
    }

    // As Dock does: the docks without a proportion share what the others leave of the whole, and none of them gets
    // room when the others take it all.
    private static void AssignUnsetProportions(List<DockSketchNode> nodes)
    {
        int unset = nodes.Count(node => double.IsNaN(node.Proportion));
        if (unset == 0)
            return;

        double assigned = nodes.Where(node => !double.IsNaN(node.Proportion)).Sum(node => node.Proportion);
        double share = Math.Max(0, 1 - assigned) / unset;
        for (int i = 0; i < nodes.Count; i++)
        {
            if (double.IsNaN(nodes[i].Proportion))
                nodes[i] = nodes[i] with { Proportion = share };
        }
    }

    private static DockSketchNode? Read(JsonObject obj)
    {
        // A dock the layout has not sized yet keeps no proportion; its parent assigns one.
        double proportion =
            obj.TryGetPropertyValueAsJsonValue("proportion", out double value) && double.IsFinite(value) && value >= 0
                ? value
                : double.NaN;

        switch ((string?)obj["$type"])
        {
            case "proportional":
                if (obj["children"] is not JsonArray children)
                    return null;

                List<DockSketchNode> nodes = ReadChildren(children);
                bool horizontal = (string?)obj["orientation"] == "horizontal";
                return nodes.Count switch
                {
                    0 => null,
                    // A split left with one pane shows that pane in its room.
                    1 => nodes[0] with { Proportion = proportion },
                    _ => new DockSketchSplit(horizontal, nodes, proportion),
                };

            case "tool_dock":
                return obj["tools"] is JsonArray { Count: > 0 } tools
                    ? new DockSketchPane(KindOf(tools, obj), proportion)
                    : null;

            default:
                return null;
        }
    }

    // What the dock shows: the tab in front, or the first.
    private static DockSketchPaneKind KindOf(JsonArray tools, JsonObject dock)
    {
        if (tools.OfType<JsonObject>().Any(tool => (string?)tool["$type"] == "player"))
            return DockSketchPaneKind.Preview;

        int index =
            dock.TryGetPropertyValueAsJsonValue("activeDockableIndex", out int active)
            && active >= 0
            && active < tools.Count
                ? active
                : 0;
        if (
            tools[index] is JsonObject { } tool
            && tool["extension"] is JsonObject extension
            && extension.TryGetDiscriminator(out Type? type)
        )
        {
            if (type == typeof(TimelineTabExtension))
                return DockSketchPaneKind.Timeline;
            if (type == typeof(AgentTabExtension))
                return DockSketchPaneKind.Agent;
        }

        return DockSketchPaneKind.Tools;
    }

    private static DockSketchSplit Split(bool horizontal, double proportion, params DockSketchNode[] children) =>
        new(horizontal, children, proportion);

    private static DockSketchPane Pane(DockSketchPaneKind kind, double proportion) => new(kind, proportion);
}
