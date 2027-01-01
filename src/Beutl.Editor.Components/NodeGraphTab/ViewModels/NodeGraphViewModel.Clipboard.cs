using System.Runtime.CompilerServices;
using Avalonia;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Logging;
using Beutl.NodeGraph;
using Beutl.Serialization;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Beutl.Editor.Components.NodeGraphTab.ViewModels;

// Cutting, copying, pasting and duplicating nodes, with the connections between them.
public sealed partial class NodeGraphViewModel
{
    // How far a copy is from the node it would cover otherwise.
    private const double CopyStep = 24;
    // A node is as tall as its content, which is not known before it shows.
    private const double EstimatedNodeHeight = 100;
    private static readonly ILogger s_logger = Log.CreateLogger<NodeGraphViewModel>();

    internal GraphNodeViewModel[] SelectedNodes => [.. Nodes.Where(node => node.IsSelected.Value)];

    internal async Task<bool> CopyNodesAsync(GraphNodeViewModel[] nodes, IClipboardGateway? clipboard)
    {
        if (nodes.Length == 0 || clipboard is null) return false;
        try
        {
            return await CoreObjectClipboard.CopyAsync(clipboard, Take(nodes), BeutlClipboardFormats.GraphNodes);
        }
        catch (Exception ex)
        {
            s_logger.LogError(ex, "Failed to copy nodes.");
            EditorContext.GetRequiredService<INotificationService>().ShowError(Strings.Copy, MessageStrings.UnexpectedError);
            return false;
        }
    }

    internal async Task CutNodesAsync(GraphNodeViewModel[] nodes, IClipboardGateway? clipboard)
    {
        GraphNodeViewModel[] removable = [.. nodes.Where(node => node.Delete.CanExecute())];
        if (await CopyNodesAsync(removable, clipboard))
            DeleteNodes([.. removable.Where(Nodes.Contains)]);
    }

    // at is where the upper left corner of what is pasted goes. Without it the nodes go where they were copied, or into visible,
    // the part of the graph that shows, when they would be out of it.
    internal async Task<bool> PasteNodesAsync(IClipboardGateway? clipboard, Point? at, Rect visible)
    {
        if (!CanEdit.Value || clipboard is null) return false;
        try
        {
            string? json = await CoreObjectClipboard.TryGetJsonAsync(clipboard, BeutlClipboardFormats.GraphNodes);
            return !_disposables.IsDisposed && CanEdit.Value
                && CoreObjectClipboard.TryDeserializeJson(json, out GraphModel? copy)
                && Add(copy, at, visible, CommandNames.PasteNode);
        }
        catch (Exception ex)
        {
            s_logger.LogError(ex, "Failed to paste nodes.");
            EditorContext.GetRequiredService<INotificationService>().ShowError(Strings.Paste, MessageStrings.UnexpectedError);
            return false;
        }
    }

    internal bool DuplicateNodes(GraphNodeViewModel[] nodes, Rect visible)
    {
        if (!CanEdit.Value || nodes.Length == 0) return false;

        GraphModel taken = Take(nodes);
        ObjectRegenerator.Regenerate(taken, taken.GetType(), out ICoreSerializable copy);
        return Add((GraphModel)copy, null, visible, CommandNames.DuplicateNode);
    }

    private GraphModel Take(GraphNodeViewModel[] nodes) => GraphNodeCopies.Take(NodeGraph, nodes.Select(node => node.GraphNode));

    private bool Add(
        GraphModel copy, Point? at, Rect visible, string name, [CallerArgumentExpression(nameof(name))] string? expression = null)
    {
        GraphNodeCopies.LeaveOutUnfit(NodeGraph, copy);
        if (copy.Nodes.Count == 0) return false;

        HistoryManager history = EditorContext.GetRequiredService<HistoryManager>();
        // As Undo does: a node that is being dragged goes back first.
        history.TryCancelGesture();
        Vector offset = FindOffset(copy, at, visible);
        GraphNode[] added = [];
        history.ExecuteInTransaction(
            () => added = GraphNodeCopies.MoveInto(NodeGraph, copy, offset.X, offset.Y), name, expression);

        foreach (GraphNodeViewModel node in Nodes)
            node.IsSelected.Value = added.Contains(node.GraphNode);
        return true;
    }

    private Vector FindOffset(GraphModel copy, Point? at, Rect visible)
    {
        Point[] corners = [.. copy.Nodes.Select(PositionOf)];
        var corner = new Point(corners.Min(point => point.X), corners.Min(point => point.Y));
        if (at is { } place) return place - corner;

        var area = new Rect(corner, new Point(
            copy.Nodes.Max(node => node.Position.Value.X + (node.EditorSize.Value.Width ?? node.EditorWidth)),
            corners.Max(point => point.Y) + EstimatedNodeHeight));
        Vector offset = visible.Intersects(area) ? default : visible.Center - area.Center;
        Point[] taken = [.. NodeGraph.Nodes.Select(PositionOf)];
        while (corners.Any(point => taken.Any(other => Covers(point + offset, other))))
            offset += new Vector(CopyStep, CopyStep);
        return offset;

        static Point PositionOf(GraphNode node) => new(node.Position.Value.X, node.Position.Value.Y);
        static bool Covers(Point a, Point b) => Math.Abs(a.X - b.X) < CopyStep / 2 && Math.Abs(a.Y - b.Y) < CopyStep / 2;
    }
}
