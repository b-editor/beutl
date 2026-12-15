using System.Collections.Specialized;
using System.ComponentModel;
using Beutl.Api.Services;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.PropertyEditors.Services;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using Beutl.PropertyAdapters;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Beutl.Editor.Components.SceneSettingsTab.ViewModels;

internal sealed class SceneInputItemViewModel : IServiceProvider, ISceneInputCommands, INotifyPropertyChanged, IDisposable
{
    private readonly IEditorContext _editorContext;
    private readonly Scene _scene;
    private PropertyEditorViewModel? _editor;
    private bool _disposed;

    public SceneInputItemViewModel(IEditorContext editorContext, Scene scene, SceneInput input)
    {
        _editorContext = editorContext;
        _scene = scene;
        Input = input;
        input.Holder.ValueChanged += OnHolderChanged;
        input.PropertyNames.CollectionChanged += OnPropertyNamesChanged;
        input.Name.ValueChanged += OnNameChanged;
        RebuildEditor();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public SceneInput Input { get; }

    public string Name => Input.Name.Value;

    public PropertyEditorViewModel? Editor => _editor;

    public string FallbackMessage => FallbackHelper.GetFallbackMessage(Input.Holder.Value);

    public void Rename(string? name)
    {
        if (_disposed || string.IsNullOrWhiteSpace(name)) return;

        string trimmed = name.Trim();
        if (trimmed == Input.Name.Value) return;

        Input.Name.Value = trimmed;
        _editorContext.GetService<HistoryManager>()?.Commit(CommandNames.RenameSceneInput);
    }

    public void Delete()
    {
        if (_disposed) return;

        bool present = _scene.Inputs.Contains(Input);
        MediaTime time = _editorContext.GetService<IEditorClock>()?.CurrentTime.Value ?? MediaTime.Zero;
        IReadOnlyList<Element> locked = SceneInputOperations.Delete(_scene, Input, time);
        if (locked.Count > 0)
        {
            string labels = string.Join(", ", locked.Select(element =>
            {
                string label = ToolTabHeaderHelper.ElementLabel(element.Name.Value, element);
                return string.IsNullOrWhiteSpace(label) ? Strings.Element : label;
            }).Distinct());
            _editorContext.GetService<INotificationService>()?.ShowWarning(
                Strings.SceneInputs,
                string.Format(CultureInfo.CurrentCulture, MessageStrings.SceneInput_LockedConnections, labels));
            return;
        }

        if (present)
            _editorContext.GetService<HistoryManager>()?.Commit(CommandNames.DeleteSceneInput);
    }

    public SceneInputConnectionsViewModel CreateConnections()
        => new(_editorContext, _scene, Input);

    public object? GetService(Type serviceType)
    {
        if (serviceType == typeof(Element) || serviceType == typeof(GraphNode))
            return null;
        if (serviceType == typeof(ISceneInputCommands))
            return this;

        return _editorContext.GetService(serviceType);
    }

    private void OnHolderChanged(object? sender, PropertyValueChangedEventArgs<EngineObject?> e) => RebuildEditor();

    private void OnPropertyNamesChanged(object? sender, NotifyCollectionChangedEventArgs e) => RebuildEditor();

    private void OnNameChanged(object? sender, PropertyValueChangedEventArgs<string> e)
    {
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(FallbackMessage));
        RebuildEditor();
    }

    private void RebuildEditor()
    {
        if (_disposed) return;

        PropertyEditorViewModel? previous = _editor;
        _editor = CreateEditor();
        OnPropertyChanged(nameof(Editor));
        previous?.Dispose();
    }

    private PropertyEditorViewModel? CreateEditor()
    {
        IReadOnlyList<IProperty> properties = Input.GetValueProperties();
        if (Input.Holder.Value is not CoreObject holder || properties.Count == 0)
            return null;

        List<IPropertyAdapter> adapters =
            [.. properties.Select(property => PropertyAdapterFactory.CreateAdapter(property, holder))];
        var contexts = new List<IPropertyEditorContext>();
        if (_editorContext.GetService<ExtensionProvider>() is { } extensionProvider)
            CoreObjectPropertyEditorBuilder.CreateContexts(adapters, extensionProvider, contexts.Add);
        else
            PropertyEditorResolver.CreateContexts(adapters, [PropertyEditorExtension.Instance], PropertyEditorSurface.Panel, contexts.Add);

        PropertyEditorViewModel? editor = null;
        foreach (IPropertyEditorContext context in contexts)
        {
            if (context is PropertyEditorViewModel viewModel && editor is null)
            {
                editor = viewModel;
            }
            else
            {
                context.Dispose();
            }
        }

        if (editor is null)
            return null;

        editor.RowName = Name;
        editor.Accept(new ChildVisitor(this));
        return editor;
    }

    private void OnPropertyChanged(string propertyName)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Input.Holder.ValueChanged -= OnHolderChanged;
        Input.PropertyNames.CollectionChanged -= OnPropertyNamesChanged;
        Input.Name.ValueChanged -= OnNameChanged;
        _editor?.Dispose();
        _editor = null;
    }
}
