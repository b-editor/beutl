using Beutl.Api.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.Editor.Components.SceneInputs.ViewModels;

// A field for an input of the scene that a placement shows: the ordinary editor of the value there, whose services it gives.
// While several placements are edited together, placement is the one shown, and each of the others has a value of its own that
// takes the edits too. A node has a field for each property of the value, as each has a port, and gives its name as propertyName.
internal sealed class PlacedSceneInputViewModel : IServiceProvider, IPlacedSceneInputCommands, IDisposable
{
    private readonly PlacedSceneInput _input;
    private readonly PlacedSceneInput[] _others;
    private readonly IServiceProvider _services;
    private readonly string? _propertyName;
    private readonly ReactivePropertySlim<bool> _isChanged;
    private readonly SerialDisposable _preview = new();
    // Those whose value a preview made the placement's.
    private readonly HashSet<PlacedSceneInput> _keptByPreview = [];
    private IPropertyEditorMirror? _mirror;
    private bool _isPreviewing;

    public PlacedSceneInputViewModel(
        IScenePlacement placement, IReadOnlyList<IScenePlacement> others, Scene scene, SceneInput input, IServiceProvider services,
        string? propertyName = null)
    {
        _services = services;
        _propertyName = propertyName;
        _input = new PlacedSceneInput(placement, scene, input, GetTime);
        // As far into each placement as the playhead is into the one shown.
        _others = [.. others.Select(other => new PlacedSceneInput(
            other, scene, input, () => GetTime() + other.TimeRange.Value.Start - placement.TimeRange.Value.Start))];
        _isChanged = new ReactivePropertySlim<bool>(All.Any(each => each.IsChanged));
        foreach (PlacedSceneInput each in All)
            each.IsChangedChanged += OnIsChangedChanged;
        foreach (PlacedSceneInput other in _others)
        {
            other.Placement.InputValues.CollectionChanged += OnOtherValuesChanged;
            other.Replaced += OnOtherReplaced;
        }

        _input.Replaced += OnReplaced;
        input.Name.ValueChanged += OnNameChanged;
        Editor = CreateEditor();
    }

    // Raised with the editor that Editor takes the place of, which is to be disposed once no field shows it.
    public event EventHandler<PropertyEditorViewModel?>? EditorReplaced;

    public SceneInput Input => _input.Input;

    public PropertyEditorViewModel? Editor { get; private set; }

    public IReadOnlyList<IProperty> Properties => _propertyName is null
        ? _input.Value.GetValueProperties()
        : [.. _input.Value.GetValueProperties().Where(property => property.Name == _propertyName)];

    public IReadOnlyReactiveProperty<bool> IsChanged => _isChanged;

    // The one shown first: a value that another placement gets can make anew what this one shows while it has none, which an edit
    // has in hand already.
    private IEnumerable<PlacedSceneInput> All => _others.Prepend(_input);

    public void Keep()
    {
        if (All.All(each => each.IsKept)) return;

        KeepForEdit();
        _services.GetService<HistoryManager>()?.Commit(EditNames.Change(Input.Name.Value), EditNames.Expression);
    }

    public void KeepForEdit()
    {
        if (!All.All(each => each.IsKept)) OnEach(static each => each.Keep());
    }

    public void Revert()
    {
        if (!_isChanged.Value || Editor is not { CanEditProperty.Value: true }) return;

        OnEach(static each => each.Revert());
        _services.GetService<HistoryManager>()?.Commit(CommandNames.RevertToSceneValue);
    }

    public void Update() => _input.Update();

    public void Refresh()
    {
        foreach (PlacedSceneInput each in All)
            each.Refresh();
    }

    public void RefreshDerived()
    {
        foreach (PlacedSceneInput each in All)
            each.RefreshDerived();
    }

    // Lets the field take its services again, once those of the panel come from elsewhere.
    public void TakeServices() => Editor?.Accept(new ChildVisitor(this));

    public object? GetService(Type serviceType)
        => serviceType == typeof(IPlacedSceneInputCommands) ? this
            : serviceType == typeof(IPropertyEditorMirror) ? _mirror
            : _services.GetService(serviceType);

    public void Dispose()
    {
        Input.Name.ValueChanged -= OnNameChanged;
        _input.Replaced -= OnReplaced;
        foreach (PlacedSceneInput other in _others)
        {
            other.Placement.InputValues.CollectionChanged -= OnOtherValuesChanged;
            other.Replaced -= OnOtherReplaced;
        }

        foreach (PlacedSceneInput each in All)
        {
            each.IsChangedChanged -= OnIsChangedChanged;
            each.Dispose();
        }

        _preview.Dispose();
        Editor?.Dispose();
        Editor = null;
        _isChanged.Dispose();
    }

    private MediaTime GetTime() => _services.GetService<IEditorClock>()?.CurrentTime.Value ?? MediaTime.Zero;

    // Runs command on the value of each placement. A list of values does not tell by the places in it which are for the same
    // input, so what is done to the one shown is not repeated on the others.
    private void OnEach(Action<PlacedSceneInput> command)
    {
        if (_mirror is null) Run();
        else _mirror.RunAlone(Run);

        void Run()
        {
            foreach (PlacedSceneInput each in All)
                command(each);
        }
    }

    // What the placement that has the list of values takes an edit in.
    private SceneInputValue? FindValue(IProperty values)
        => Array.Find(_others, other => ReferenceEquals(other.Placement.InputValues, values)) is { } other
            ? other.Value
            : (values as IListProperty<SceneInputValue>)?.FirstOrDefault(value => value.InputId.Value == Input.Id.Value);

    private PropertyEditorViewModel? CreateEditor()
    {
        IPropertyEditorMirror? mirror = _services.GetService<IPropertyEditorMirror>();
        _mirror = mirror?.WithCounterparts(_input.Value, _input.Placement.InputValues, FindValue);
        if ((_mirror is null) != (mirror is null)
            || _input.Value.Holder.Value is not { } holder || Properties is not { Count: > 0 } properties
            || CoreObjectPropertyEditorBuilder.CreateRow(
                properties, holder, _services.GetService<ExtensionProvider>(),
                _propertyName is null ? PropertyEditorSurface.Panel : PropertyEditorSurface.Node, _mirror is not null) is not { } editor)
        {
            _preview.Disposable = null;
            return null;
        }

        editor.RowName = Input.Name.Value;
        editor.Accept(new ChildVisitor(this));
        _keptByPreview.Clear();
        // A preview that ends without a change is not committed, and what it wrote would stay the placement's.
        _preview.Disposable = editor.ObservePreviewing().Subscribe(previewing =>
        {
            _isPreviewing = previewing;
            if (previewing || _keptByPreview.Count == 0) return;

            PlacedSceneInput[] kept = [.. _keptByPreview];
            _keptByPreview.Clear();
            OnEach(each =>
            {
                if (kept.Contains(each)) each.ReleaseUnchanged();
            });
        });
        return editor;
    }

    private void OnIsChangedChanged(object? sender, EventArgs e)
    {
        var changed = (PlacedSceneInput)sender!;
        if (_isPreviewing && changed.IsKept)
            _keptByPreview.Add(changed);
        else
            _keptByPreview.Remove(changed);
        // Some of the value can have been the placement's already, and what follows the value has to know that it is another one.
        if (_isChanged.Value == All.Any(each => each.IsChanged)) _isChanged.ForceNotify();
        else UpdateIsChanged();
    }

    private void OnReplaced(object? sender, EventArgs e)
    {
        UpdateIsChanged();
        ReplaceEditor();
    }

    private void OnOtherReplaced(object? sender, EventArgs e) => UpdateIsChanged();

    private void OnOtherValuesChanged(object? sender, EventArgs e)
    {
        foreach (PlacedSceneInput other in _others)
            other.Update();
    }

    private void UpdateIsChanged() => _isChanged.Value = All.Any(each => each.IsChanged);

    private void OnNameChanged(object? sender, PropertyValueChangedEventArgs<string> e) => ReplaceEditor();

    private void ReplaceEditor()
    {
        PropertyEditorViewModel? previous = Editor;
        Editor = CreateEditor();
        EditorReplaced?.Invoke(this, previous);
    }
}
