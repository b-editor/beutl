using System.Collections.Specialized;
using System.ComponentModel;
using Beutl.Api.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.SceneSettingsTab.ViewModels;

// A row of the list: an input with the ordinary editor of its value, whose services it gives.
internal sealed class SceneInputItemViewModel : IServiceProvider, ISceneInputCommands, INotifyPropertyChanged, IDisposable
{
    private readonly IEditorContext _editorContext;
    private readonly Scene _scene;
    private bool _disposed;

    public SceneInputItemViewModel(IEditorContext editorContext, Scene scene, SceneInput input)
    {
        _editorContext = editorContext;
        _scene = scene;
        Input = input;
        input.Holder.ValueChanged += OnHolderChanged;
        input.PropertyNames.CollectionChanged += OnPropertyNamesChanged;
        input.Name.ValueChanged += OnNameChanged;
        Editor = CreateEditor();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public SceneInput Input { get; }

    public string Name => Input.Name.Value;

    // Null while the type that holds the value is missing.
    public PropertyEditorViewModel? Editor { get; private set; }

    public string FallbackMessage => FallbackHelper.GetFallbackMessage(Input.Holder.Value);

    public void Rename(string? name)
    {
        name = name?.Trim();
        if (_disposed || string.IsNullOrEmpty(name) || name == Input.Name.Value) return;

        Input.Name.Value = name;
        _editorContext.GetService<HistoryManager>()?.Commit(CommandNames.RenameSceneInput);
    }

    public void Delete()
    {
        if (_disposed) return;

        MediaTime time = _editorContext.GetService<IEditorClock>()?.CurrentTime.Value ?? MediaTime.Zero;
        IReadOnlyList<Element> locked = SceneInputOperations.Delete(_scene, Input, time);
        if (locked.Count == 0)
        {
            _editorContext.GetService<HistoryManager>()?.Commit(CommandNames.DeleteSceneInput);
            return;
        }

        string names = string.Join(", ", locked.Select(SceneInputConnectionViewModel.GetElementLabel).Distinct());
        _editorContext.GetService<INotificationService>()?.ShowWarning(
            Strings.SceneInputs,
            string.Format(CultureInfo.CurrentCulture, MessageStrings.SceneInput_LockedConnections, names));
    }

    public void ConnectProperties()
    {
        if (_disposed) return;
        _editorContext.GetService<IPropertyLinkSelection>()?.BeginPicking(
            new SceneInputPicker(_editorContext, _scene, Input));
    }

    public SceneInputConnectionsViewModel CreateConnections() => new(_editorContext, _scene, Input, this);

    public object? GetService(Type serviceType)
    {
        if (serviceType == typeof(Element) || serviceType == typeof(GraphNode))
            return null;
        if (serviceType == typeof(ISceneInputCommands))
            return this;

        return _editorContext.GetService(serviceType);
    }

    private void OnHolderChanged(object? sender, PropertyValueChangedEventArgs<EngineObject?> e) => UpdateEditor();

    private void OnPropertyNamesChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateEditor();

    private void OnNameChanged(object? sender, PropertyValueChangedEventArgs<string> e) => UpdateEditor();

    private void UpdateEditor()
    {
        PropertyEditorViewModel? previous = Editor;
        Editor = CreateEditor();
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        previous?.Dispose();
    }

    private PropertyEditorViewModel? CreateEditor()
    {
        IReadOnlyList<IProperty> properties = Input.GetValueProperties();
        if (Input.Holder.Value is not { } holder || properties.Count == 0
            || CoreObjectPropertyEditorBuilder.CreateRow(properties, holder, _editorContext.GetService<ExtensionProvider>())
                is not { } editor)
        {
            return null;
        }

        editor.RowName = Name;
        editor.Accept(new ChildVisitor(this));
        return editor;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Input.Holder.ValueChanged -= OnHolderChanged;
        Input.PropertyNames.CollectionChanged -= OnPropertyNamesChanged;
        Input.Name.ValueChanged -= OnNameChanged;
        Editor?.Dispose();
        Editor = null;
    }
}
