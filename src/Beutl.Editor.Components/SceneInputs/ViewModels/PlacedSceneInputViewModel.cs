using Avalonia.Threading;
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
internal sealed class PlacedSceneInputViewModel : IServiceProvider, IPlacedSceneInputCommands, IDisposable
{
    private readonly PlacedSceneInput _input;
    private readonly IServiceProvider _services;
    private readonly ReactivePropertySlim<bool> _isChanged;
    private readonly SerialDisposable _preview = new();
    private bool _isPreviewing;
    private bool _keptByPreview;
    private bool _releases;
    private bool _isDraft;

    public PlacedSceneInputViewModel(IScenePlacement placement, Scene scene, SceneInput input, IServiceProvider services)
    {
        _services = services;
        _input = new PlacedSceneInput(
            placement, scene, input, () => services.GetService<IEditorClock>()?.CurrentTime.Value ?? MediaTime.Zero);
        _isDraft = _input.Value.DraftFor is not null;
        _isChanged = new ReactivePropertySlim<bool>(_input.IsChanged);
        _input.IsChangedChanged += OnIsChangedChanged;
        _input.Replaced += OnReplaced;
        input.Name.ValueChanged += OnNameChanged;
        Editor = CreateEditor();
    }

    // Raised with the editor that Editor takes the place of, which is to be disposed once no field shows it.
    public event EventHandler<PropertyEditorViewModel?>? EditorReplaced;

    public SceneInput Input => _input.Input;

    public PropertyEditorViewModel? Editor { get; private set; }

    public IReadOnlyList<IProperty> Properties => _input.Value.GetValueProperties();

    public IReadOnlyReactiveProperty<bool> IsChanged => _isChanged;

    public void Keep()
    {
        if (_input.Value.DraftFor is null) return;

        _input.Keep();
        _services.GetService<HistoryManager>()?.Commit(CommandNames.EditProperty);
    }

    public void Revert()
    {
        if (!_input.IsChanged || Editor is not { CanEditProperty.Value: true }) return;

        _input.Revert();
        _services.GetService<HistoryManager>()?.Commit(CommandNames.RevertToSceneValue);
    }

    public void Update() => _input.Update();

    public void Refresh() => _input.Refresh();

    public void RefreshDerived() => _input.RefreshDerived();

    // Lets the field take its services again, once those of the panel come from elsewhere.
    public void TakeServices() => Editor?.Accept(new ChildVisitor(this));

    public object? GetService(Type serviceType)
        => serviceType == typeof(IPlacedSceneInputCommands) ? this : _services.GetService(serviceType);

    public void Dispose()
    {
        Input.Name.ValueChanged -= OnNameChanged;
        _input.IsChangedChanged -= OnIsChangedChanged;
        _input.Replaced -= OnReplaced;
        _input.Dispose();
        _preview.Dispose();
        Editor?.Dispose();
        Editor = null;
        _isChanged.Dispose();
    }

    private PropertyEditorViewModel? CreateEditor()
    {
        if (_input.Value.Holder.Value is not { } holder || Properties is not { Count: > 0 } properties
            || CoreObjectPropertyEditorBuilder.CreateRow(properties, holder, _services.GetService<ExtensionProvider>()) is not { } editor)
        {
            _preview.Disposable = null;
            return null;
        }

        editor.RowName = Input.Name.Value;
        editor.Accept(new ChildVisitor(this));
        _keptByPreview = false;
        // A preview that ends without a change is not committed, and what it wrote would stay the placement's.
        _preview.Disposable = editor.ObservePreviewing().Subscribe(previewing =>
        {
            _isPreviewing = previewing;
            if (previewing || !_keptByPreview) return;

            _keptByPreview = false;
            _releases = true;
            try
            {
                _input.ReleaseUnchanged();
            }
            finally
            {
                _releases = false;
            }
        });
        return editor;
    }

    private void OnIsChangedChanged(object? sender, EventArgs e)
    {
        _keptByPreview = _isPreviewing && _input.IsChanged;
        UpdateIsChanged();
    }

    private void OnReplaced(object? sender, EventArgs e)
    {
        UpdateIsChanged();
        if (!_releases)
        {
            ReplaceEditor();
            return;
        }

        // The editor that ends its preview is still at work, as in a commit after it, which reads its services, so the new
        // one comes once that is done.
        PropertyEditorViewModel? ending = Editor;
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(Editor, ending)) ReplaceEditor(passesFocus: true);
        });
    }

    // Notifies also when only the draft status changed, which keeps IsChanged true for a partial or reordered value.
    private void UpdateIsChanged()
    {
        bool isChanged = _input.IsChanged;
        bool isDraft = _input.Value.DraftFor is not null;
        bool draftChanged = _isDraft != isDraft;
        _isDraft = isDraft;
        bool changed = _isChanged.Value != isChanged;
        _isChanged.Value = isChanged;
        if (draftChanged && !changed)
            _isChanged.ForceNotify();
    }

    private void OnNameChanged(object? sender, PropertyValueChangedEventArgs<string> e) => ReplaceEditor();

    private void ReplaceEditor(bool passesFocus = false)
    {
        PropertyEditorViewModel? previous = Editor;
        Editor = CreateEditor();
        // Before the row changes, while the old field is there: the focus stays in it, as with an editor that is kept.
        if (passesFocus && Editor is not null) previous?.PassFocus?.Invoke(Editor);
        EditorReplaced?.Invoke(this, previous);
    }
}
