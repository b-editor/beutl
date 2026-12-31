using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.Components.SceneInputs.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Nodes;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.Editor.Components.NodeGraphTab.ViewModels;

// A row of the "Scene inputs" node: the field of the input itself, as in the settings of the scene.
internal sealed class SceneInputPortViewModel : OutputPortViewModel
{
    private readonly SceneInput? _input;

    private SceneInputPortViewModel(SceneInputsNode.IValuePort port, SceneInput? input, IPropertyEditorContext? editor, GraphNodeViewModel node)
        : base(port, editor, node)
    {
        _input = input;
        if (input is not null) input.Holder.ValueChanged += OnHolderChanged;
    }

    public static SceneInputPortViewModel Create(SceneInputsNode.IValuePort port, GraphNodeViewModel node)
    {
        IProperty? property = port.FindProperty();
        IPropertyEditorContext? editor = property?.GetOwnerObject() is { } holder
            ? node.EditorContext.GetRequiredService<IPropertyEditorFactory>().CreateNodeEditor(PropertyAdapterFactory.CreateAdapter(property, holder))
            : null;
        SceneInput? input = property is null ? null : SceneInput.Find(property);
        // Shown by a text as well, which leaves out the name of a property.
        if (editor is PropertyEditorViewModel row && input is not null) row.RowName = SceneInputPorts.GetLabel(input, property!);
        editor?.Accept(new ChildVisitor(new SceneServices(node)));
        return new SceneInputPortViewModel(port, input, editor, node);
    }

    private void OnHolderChanged(object? sender, PropertyValueChangedEventArgs<EngineObject?> e) => GraphNodeViewModel.Recreate(this);

    protected override void OnDispose()
    {
        if (_input is not null) _input.Holder.ValueChanged -= OnHolderChanged;
        base.OnDispose();
    }

    // The value belongs to the scene, so neither the node nor the element that the graph is in say anything about it.
    private sealed class SceneServices(GraphNodeViewModel node) : IServiceProvider
    {
        public object? GetService(Type serviceType)
            => serviceType == typeof(GraphNode) || serviceType == typeof(Element) ? null : node.GetService(serviceType);
    }
}

// A row of a node that draws a scene, for an input of that scene: the field that the panel of a placement has.
internal sealed class PlacedSceneInputPortViewModel : InputPortViewModel, IOptionalEditor
{
    private readonly PlacedSceneInputViewModel _input;
    private readonly ReactivePropertySlim<bool> _hasContent = new(true);

    public PlacedSceneInputPortViewModel(SceneNode.IInputValuePort port, PlacedSceneInputViewModel input, GraphNodeViewModel node)
        : base(port, input.Editor, node)
    {
        _input = input;
        input.EditorReplaced += OnEditorReplaced;
    }

    public PlacedSceneInputViewModel Input => _input;

    IReadOnlyReactiveProperty<bool> IOptionalEditor.HasContent => _hasContent;

    public void Show(bool value) => _hasContent.Value = value;

    private void OnEditorReplaced(object? sender, PropertyEditorViewModel? previous) => GraphNodeViewModel.Recreate(this);

    protected override void OnDispose()
    {
        _input.EditorReplaced -= OnEditorReplaced;
        _input.Dispose();
        base.OnDispose();
        _hasContent.Dispose();
    }
}

// Keeps the rows for the inputs of the scene that a node draws in step with the values of the node, the time and the scene.
internal sealed class SceneNodeInputs : IDisposable
{
    private readonly SceneNode _node;
    private readonly GraphNodeViewModel _owner;
    private readonly IDisposable? _clock;
    private Scene? _scene;
    private SceneInputUses? _uses;

    public SceneNodeInputs(SceneNode node, GraphNodeViewModel owner)
    {
        _node = node;
        _owner = owner;
        node.InputValues.CollectionChanged += OnValuesChanged;
        node.InputValues.Edited += OnValuesEdited;
        node.Time.Edited += OnTimingEdited;
        _clock = owner.EditorContext.GetService<IEditorClock>()?.CurrentTime.Subscribe(_ => RefreshDerived());
    }

    private IEnumerable<PlacedSceneInputPortViewModel> Rows => _owner.Items.OfType<PlacedSceneInputPortViewModel>();

    // Null where the scene is not there, or not the input: then the row only names the port.
    public PlacedSceneInputPortViewModel? CreateRow(SceneNode.IInputValuePort port)
    {
        Follow(_node.ShownScene);
        if (_scene?.Inputs.FirstOrDefault(input => input.Id.Value == port.InputId) is not { } input) return null;

        var row = new PlacedSceneInputPortViewModel(
            port, new PlacedSceneInputViewModel(_node, [], _scene, input, _owner, port.PropertyName), _owner);
        row.Show(Shows(input));
        return row;
    }

    public void Dispose()
    {
        _node.InputValues.CollectionChanged -= OnValuesChanged;
        _node.InputValues.Edited -= OnValuesEdited;
        _node.Time.Edited -= OnTimingEdited;
        _clock?.Dispose();
        Follow(null);
    }

    private void Follow(Scene? scene)
    {
        if (ReferenceEquals(scene, _scene)) return;

        if (_scene is not null)
        {
            _scene.Edited -= OnSceneEdited;
            _scene.Start.Edited -= OnTimingEdited;
        }

        _scene = scene;
        _uses = scene is null ? null : new SceneInputUses(scene);
        if (scene is null) return;

        scene.Edited += OnSceneEdited;
        scene.Start.Edited += OnTimingEdited;
    }

    // The node only draws. An input that nothing but the sounds of the scene use has a row while the node has a value for it.
    private bool Shows(SceneInput input)
        => _uses is not { } uses || uses.IsUsedByPictures(input) || !uses.IsUsedBySounds(input)
            || _node.InputValues.Any(value => value.InputId.Value == input.Id.Value);

    private void UpdateShown()
    {
        foreach (PlacedSceneInputPortViewModel row in Rows)
            row.Show(Shows(row.Input.Input));
    }

    private void OnSceneEdited(object? sender, EventArgs e)
    {
        if (_scene is null || _uses?.CanChangeWith(sender, e) != true) return;

        _uses = new SceneInputUses(_scene);
        UpdateShown();
    }

    private void OnValuesChanged(object? sender, EventArgs e)
    {
        foreach (PlacedSceneInputPortViewModel row in Rows.ToArray())
            row.Input.Update();
        UpdateShown();
    }

    // An input can read another one, whose value here is the node's.
    private void OnValuesEdited(object? sender, EventArgs e) => RefreshDerived();

    private void RefreshDerived()
    {
        foreach (PlacedSceneInputPortViewModel row in Rows)
            row.Input.RefreshDerived();
    }

    private void OnTimingEdited(object? sender, EventArgs e)
    {
        foreach (PlacedSceneInputPortViewModel row in Rows)
            row.Input.Refresh();
    }
}
