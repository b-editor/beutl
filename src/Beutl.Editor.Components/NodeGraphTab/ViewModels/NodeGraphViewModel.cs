using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Language;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.NodeGraph.Nodes.Group;
using Beutl.NodeGraph.Nodes.Shaders;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.Editor.Components.NodeGraphTab.ViewModels;

public sealed partial class NodeGraphViewModel : IDisposable, IJsonSerializable
{
    private readonly CompositeDisposable _disposables = [];
    private readonly ReactivePropertySlim<bool> _canEdit = new(true);

    public NodeGraphViewModel(GraphModel graph, IEditorContext editorContext)
    {
        NodeGraph = graph;
        EditorContext = editorContext;
        // Set before the node view models, which read it.
        ElementEditability.Observe(graph.FindHierarchicalParent<Element>())
            .Subscribe(editable => _canEdit.Value = editable)
            .DisposeWith(_disposables);
        _canEdit.DisposeWith(_disposables);
        graph.Nodes.ForEachItem(
                (idx, item) =>
                {
                    var viewModel = new GraphNodeViewModel(item, this);
                    Nodes.Insert(idx, viewModel);
                },
                (idx, _) =>
                {
                    GraphNodeViewModel viewModel = Nodes[idx];
                    Nodes.RemoveAt(idx);
                    viewModel.Dispose();
                },
                () =>
                {
                    foreach (GraphNodeViewModel item in Nodes.AsSpan())
                    {
                        item.Dispose();
                    }

                    Nodes.Clear();
                })
            .DisposeWith(_disposables);

        graph.AllConnections.ForEachItem(
                item =>
                {
                    // NodePortViewModel側が既に追加している場合はスキップする
                    if (AllConnections.Any(i => i.Connection.Id.Value == item.Id.Value)) return;

                    var viewModel = new ConnectionViewModel(this, item);
                    AllConnections.Add(viewModel);
                },
                item =>
                {
                    ConnectionViewModel? viewModel = AllConnections.FirstOrDefault(i => i.Connection == item);
                    if (viewModel != null)
                    {
                        AllConnections.Remove(viewModel);
                        viewModel.Dispose();
                    }
                },
                () =>
                {
                    foreach (ConnectionViewModel conn in AllConnections)
                    {
                        conn.Dispose();
                    }

                    AllConnections.Clear();
                })
            .DisposeWith(_disposables);
    }

    public IEditorContext EditorContext { get; }

    // False while the clip holding the graph is locked or recovery keeps its file: the tab is then read-only.
    public IReadOnlyReactiveProperty<bool> CanEdit => _canEdit;

    /// <summary>Why the last group template could not be saved or added, for the toolbar.</summary>
    public ReactivePropertySlim<string?> TemplateError { get; } = new();

    public CoreList<GraphNodeViewModel> Nodes { get; } = [];

    internal bool DeleteNodes(GraphNodeViewModel[] nodes)
    {
        GraphNodeViewModel[] removable = [.. nodes.Where(node => node.Delete.CanExecute())];
        if (removable.Length == 0) return false;

        // As Undo does. The delete takes the dragged node off the screen, which would confirm its move halfway through.
        EditorContext.GetService<HistoryManager>()?.TryCancelGesture();

        if (removable.Length == 1)
            removable[0].Delete.Execute();
        else
            EditorContext.GetRequiredService<INodeGraphMutationService>()
                .RemoveNode(NodeGraph, removable.Select(node => node.GraphNode).ToArray());
        return true;
    }

    public CoreList<ConnectionViewModel> AllConnections { get; } = [];

    public ReactiveProperty<Matrix> Matrix { get; } = new(Avalonia.Matrix.Identity);

    internal ReactivePropertySlim<GraphNodeViewModel?> PendingReveal { get; } = new();

    public GraphModel NodeGraph { get; }

    internal void RevealNode(GraphNode node)
    {
        if (Nodes.FirstOrDefault(item => item.GraphNode == node) is not { } target) return;
        foreach (GraphNodeViewModel item in Nodes)
            item.IsSelected.Value = item == target;
        PendingReveal.Value = target;
    }

    public NodePortViewModel? FindNodePortViewModel(INodePort port)
    {
        foreach (GraphNodeViewModel node in Nodes.AsSpan())
        {
            foreach (NodeMemberViewModel item in node.EnumerateMembers())
            {
                if (item.Model == port)
                {
                    return item as NodePortViewModel;
                }
            }
        }

        return null;
    }

    /// <summary>Where group templates are kept; replaced in tests.</summary>
    internal Beutl.NodeGraph.Nodes.Group.GroupNodeTemplates Templates { get; set; } =
        Beutl.NodeGraph.Nodes.Group.GroupNodeTemplates.Default;

    /// <summary>Adds a copy of a saved group at <paramref name="point"/>.</summary>
    public bool AddTemplate(Beutl.NodeGraph.Nodes.Group.GroupNodeTemplate template, Point point)
    {
        if (Templates.Instantiate(template) is not { } group)
        {
            TemplateError.Value = NodeGraphStrings.Template_LoadFailed;
            return false;
        }

        TemplateError.Value = null;
        return EditorContext.GetRequiredService<INodeGraphMutationService>()
            .AddNode(NodeGraph, group, point.X, point.Y);
    }

    // As AddNodeUnderPointer, each one a little further than the one before, and as one step.
    internal void AddTemplatesUnderPointer(IEnumerable<string> filePaths, Point pointer)
    {
        var copy = new GraphModel();
        string? error = null;
        foreach (string path in filePaths)
        {
            if (Templates.Instantiate(new Beutl.NodeGraph.Nodes.Group.GroupNodeTemplate(Path.GetFileNameWithoutExtension(path), path)) is not { } group)
            {
                error = NodeGraphStrings.Template_LoadFailed;
                continue;
            }

            Point place = UnderPointer(group, pointer);
            group.Position.Value = (place.X, place.Y);
            copy.Nodes.Add(group);
            pointer += new Point(24, 24);
        }

        TemplateError.Value = error;
        if (copy.Nodes.Count == 0) return;

        var corner = new Point(copy.Nodes.Min(node => node.Position.Value.X), copy.Nodes.Min(node => node.Position.Value.Y));
        Add(copy, corner, default, CommandNames.AddNode);
    }

    public void AddNodePort(Type type, Point point)
        => AddNode((GraphNode)Activator.CreateInstance(type)!, point);

    /// <summary>Adds a node with the middle of its top edge under the pointer, whatever its width.</summary>
    public void AddNodeUnderPointer(Type type, Point pointer)
        => AddNodeUnderPointer(type, pointer, null);

    public void AddNodeUnderPointer(Type type, Point pointer, string? libraryItemId)
    {
        var node = (GraphNode)LibraryItemFactory.CreateInstance(
            EditorContext.GetService<LibraryService>(), libraryItemId, type);
        AddNode(node, UnderPointer(node, pointer));
    }

    private void AddNode(GraphNode node, Point point)
        => EditorContext.GetRequiredService<INodeGraphMutationService>()
            .AddNode(NodeGraph, node, point.X, point.Y);

    private static Point UnderPointer(GraphNode node, Point pointer)
        => new(pointer.X - (node.EditorSize.Value.Width ?? node.EditorWidth) / 2, pointer.Y);

    public bool AddNodeAndConnect(GraphNode node, Point point, INodePort existingPort, INodePort? newPort)
        => EditorContext.GetRequiredService<INodeGraphMutationService>()
            .AddNodeAndConnect(NodeGraph, node, point.X, point.Y, existingPort, newPort);

    internal bool TryAddSuggestedNode(CompatibleNodeFinder.Candidate candidate,
        CompatibleNodeFinder.PortChoice? choice, INodePort source, Point pointer)
    {
        if (!CompatibleNodeFinder.TryCreateSelection(candidate, choice, source,
                out GraphNode? node, out INodePort? port) || node == null)
            return false;

        bool added = false;
        try
        {
            added = AddNodeAndConnect(node, UnderPointer(node, pointer), source, port);
            return added;
        }
        finally
        {
            if (!added && node.FindHierarchicalParent<GraphModel>() is null)
                CompatibleNodeFinder.DisposeRejectedNode(node, candidate.Registry.Type);
        }
    }

    public void Dispose()
    {
        foreach (ConnectionViewModel conn in AllConnections)
        {
            conn.Dispose();
        }

        AllConnections.Clear();

        foreach (GraphNodeViewModel item in Nodes)
        {
            item.Dispose();
        }

        Nodes.Clear();

        PendingReveal.Dispose();
        _disposables.Dispose();
    }

    public void WriteToJson(JsonObject json)
    {
        var nodesJson = new JsonObject();
        foreach (GraphNodeViewModel item in Nodes)
        {
            var nodeJson = new JsonObject();
            item.WriteToJson(nodeJson);
            nodesJson[item.GraphNode.Id.Value.ToString()] = nodeJson;
        }

        json[nameof(Nodes)] = nodesJson;

        Matrix m = Matrix.Value;
        json[nameof(Matrix)] = string.Create(CultureInfo.InvariantCulture, $"{m.M11},{m.M12},{m.M21},{m.M22},{m.M31},{m.M32}");
    }

    public void ReadFromJson(JsonObject json)
    {
        JsonObject nodesJson = json[nameof(Nodes)]!.AsObject();
        foreach (GraphNodeViewModel item in Nodes)
        {
            if (nodesJson.TryGetPropertyValue(item.GraphNode.Id.Value.ToString(), out JsonNode? nodeJson))
            {
                item.ReadFromJson(nodeJson!.AsObject());
            }
        }

        if (json[nameof(Matrix)] is JsonValue mJson && mJson.TryGetValue(out string? m) && TryParseMatrix(m, out Matrix matrix))
        {
            Matrix.Value = matrix;
        }
    }

    // Earlier versions wrote the matrix in the user's culture, whose decimal commas make it unreadable.
    private static bool TryParseMatrix(string text, out Matrix matrix)
    {
        matrix = Avalonia.Matrix.Identity;
        string[] parts = text.Split(',');
        if (parts.Length != 6) return false;

        Span<double> v = stackalloc double[6];
        for (int i = 0; i < 6; i++)
        {
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out v[i]) || !double.IsFinite(v[i]))
                return false;
        }

        matrix = new Matrix(v[0], v[1], v[2], v[3], v[4], v[5]);
        return true;
    }
}
