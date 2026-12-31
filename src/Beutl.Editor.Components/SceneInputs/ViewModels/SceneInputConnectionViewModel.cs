using System.ComponentModel;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics.Transitions;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.SceneInputs.ViewModels;

// A property that follows an input, or the ones that one row joins, or a field in a node graph that a wire of the input leads to.
internal sealed class SceneInputConnectionViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly SceneInputConnectionsViewModel _connections;
    private readonly IEditorContext _editorContext;
    private readonly Scene _scene;
    private readonly IReadOnlyList<IProperty> _properties;
    private readonly Connection? _wire;
    private readonly CoreObject? _owner;
    private readonly Element? _element;
    private readonly SceneInput? _input;
    private readonly IDisposable? _editability;

    public SceneInputConnectionViewModel(
        SceneInputConnectionsViewModel connections,
        IEditorContext editorContext,
        Scene scene,
        IReadOnlyList<IProperty> properties,
        Connection? wire = null)
    {
        _connections = connections;
        _editorContext = editorContext;
        _scene = scene;
        _properties = properties;
        _wire = wire;
        var port = wire?.Input.Value.Value;
        _owner = port?.FindHierarchicalParent<GraphNode>() ?? properties.FirstOrDefault()?.GetOwnerObject();
        _element = (_owner as IHierarchical)?.FindHierarchicalParent<Element>(includeSelf: true);
        _input = (_owner as IHierarchical)?.FindHierarchicalParent<SceneInput>();

        ElementLabel = _element is not null ? GetElementLabel(_element) : _input?.Name.Value ?? Strings.Element;
        PropertyPath = _owner is GraphNode node && port is not null
            ? $"{GetNodeLabel(node)} › {port.Display.Value?.GetName() ?? port.Name.Value}"
            : string.Join(" › ", [.. GetOwnerNames(), SceneInputOperations.GetRowName(properties)]);
        CanUnlink = true;
        _editability = _element is null ? null : ElementEditability.Observe(_element, scene).Subscribe(SetCanUnlink);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    // The element, or another input whose value follows this one.
    public string ElementLabel { get; }

    // The way from the element's object to the property, such as "Fill › Color".
    public string PropertyPath { get; }

    public bool CanUnlink { get; private set; }

    public static string GetElementLabel(Element element)
    {
        string label = ToolTabHeaderHelper.ElementLabel(element.Name.Value, element);
        return string.IsNullOrWhiteSpace(label) ? Strings.Element : label;
    }

    private static string GetNodeLabel(GraphNode node)
        => !string.IsNullOrWhiteSpace(node.Name.Value) ? node.Name.Value
            : GraphNodeRegistry.FindItem(node.GetType())?.DisplayName ?? FallbackHelper.GetTypeName(node);

    public void Reveal()
    {
        if (_owner is GraphNode node && node.FindHierarchicalParent<GraphModel>() is { } graph)
        {
            _editorContext.GetService<ISceneLocator>()?.Locate(
                new SceneLocation
                {
                    Scene = _scene,
                    Element = _element,
                    RootGraph = node.EnumerateAncestors<GraphModel>().Last(),
                    ContainingGraph = graph,
                    GraphNode = node,
                },
                SceneLocateOptions.OpenNodeGraph);
            return;
        }

        // The row of the other input is in the list that the popup was opened from.
        if (_input is not null)
        {
            ScenePanelHelper.Show(_editorContext)?.Inputs.Reveal(_input);
            return;
        }

        _editorContext.GetService<ISceneLocator>()?.Locate(
            new SceneLocation
            {
                Scene = _scene,
                Element = _element,
                PropertyOwner = _owner,
                PropertyName = _properties[0].Name,
                TransitionEdge = FindTransitionEdge(),
            },
            SceneLocateOptions.RevealProperties | SceneLocateOptions.OpenTransitionEditor);
    }

    // The edge of the element whose transition has the property, or null. The element's own tab does not show transitions.
    private ElementEdge? FindTransitionEdge()
        => (_owner as IHierarchical)?.FindHierarchicalParent<ClipTransition>(includeSelf: true) is { } transition
            ? ReferenceEquals(transition, _element?.EnterTransition.Value) ? ElementEdge.Start : ElementEdge.End
            : null;

    public void Unlink()
    {
        if (!CanUnlink) return;

        MediaTime time = _editorContext.GetService<IEditorClock>()?.CurrentTime.Value ?? MediaTime.Zero;
        if (_wire is not null)
            SceneInputOperations.Disconnect(_wire, time);
        else
            SceneInputOperations.Unlink(_properties, time);
        _editorContext.GetService<HistoryManager>()?.Commit(CommandNames.UnlinkSceneInput);
        _connections.Reload();
    }

    private void SetCanUnlink(bool value)
    {
        if (CanUnlink == value) return;

        CanUnlink = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanUnlink)));
    }

    // The objects between the element's own object, which the element's label stands for, and the property.
    private List<string> GetOwnerNames()
    {
        var names = new List<string>();
        for (CoreObject? current = _owner;
             current is IHierarchical { HierarchicalParent: CoreObject parent } && parent is not (Element or SceneInput);
             current = parent)
        {
            names.Insert(0, GetChildName(parent, current));
        }

        return names;
    }

    // The property that holds child as its value names it. An item of a list goes by its own name or its type's.
    private static string GetChildName(CoreObject parent, CoreObject child)
    {
        IProperty? holder = parent.Properties.FirstOrDefault(property
            => property is not IListProperty
               && property is not IExpressionProperty { IsReference: true }
               && ReferenceEquals(property.Value, child));
        if (holder is not null) return Property.GetLocalizedName(holder);

        string? name = child.Name.Value;
        return string.IsNullOrWhiteSpace(name) ? TypeDisplayHelpers.GetLocalizedName(child.GetType()) : name;
    }

    public void Dispose() => _editability?.Dispose();
}
