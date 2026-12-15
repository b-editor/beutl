using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Beutl.Editor.Components.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.Editor.Components.SceneSettingsTab.ViewModels;

internal sealed class SceneInputListViewModel : IDisposable
{
    private readonly IEditorContext _editorContext;
    private readonly Scene _scene;
    private readonly ReactivePropertySlim<bool> _isEmpty = new();

    public SceneInputListViewModel(IEditorContext editorContext, Scene scene)
    {
        _editorContext = editorContext;
        _scene = scene;
        UpdateItems();
        scene.Inputs.CollectionChanged += OnInputsChanged;
    }

    public ObservableCollection<SceneInputItemViewModel> Items { get; } = [];

    public IReadOnlyReactiveProperty<bool> IsEmpty => _isEmpty;

    public void TogglePickingNewInputs()
    {
        if (_editorContext.GetService<IPropertyLinkSelection>() is not { } linkSelection) return;
        if (linkSelection.IsSelectingLinkTarget.Value && linkSelection.Picker is SceneInputPicker { CreatesInputs: true })
        {
            linkSelection.FinishLinkSelection();
            return;
        }

        linkSelection.BeginPicking(new SceneInputPicker(_editorContext, _scene, null));
        if (_editorContext.GetService<IEditorSelection>() is { SelectedObject.Value: Element element } selection)
            selection.Select(element, notifyIfSelected: true);
    }

    public void Move(int oldIndex, int newIndex)
    {
        if (oldIndex == newIndex) return;

        _scene.Inputs.Move(oldIndex, newIndex);
        _editorContext.GetService<HistoryManager>()?.Commit(CommandNames.MoveSceneInput);
    }

    private void OnInputsChanged(object? sender, NotifyCollectionChangedEventArgs e) => UpdateItems();

    // The item of an input that stays is kept, and so are its editor and its row.
    private void UpdateItems()
    {
        for (int i = Items.Count - 1; i >= 0; i--)
        {
            SceneInputItemViewModel item = Items[i];
            if (_scene.Inputs.Contains(item.Input)) continue;

            Items.RemoveAt(i);
            item.Dispose();
        }

        for (int i = 0; i < _scene.Inputs.Count; i++)
        {
            SceneInput input = _scene.Inputs[i];
            if (Items.FirstOrDefault(candidate => ReferenceEquals(candidate.Input, input)) is not { } item)
                Items.Insert(i, new SceneInputItemViewModel(_editorContext, _scene, input));
            else if (!ReferenceEquals(Items[i], item))
                Items.Move(Items.IndexOf(item), i);
        }

        _isEmpty.Value = Items.Count == 0;
    }

    public void Dispose()
    {
        _scene.Inputs.CollectionChanged -= OnInputsChanged;
        foreach (SceneInputItemViewModel item in Items)
            item.Dispose();
        Items.Clear();
        _isEmpty.Dispose();
    }
}
