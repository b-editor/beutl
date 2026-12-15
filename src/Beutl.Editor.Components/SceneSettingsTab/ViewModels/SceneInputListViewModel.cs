using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.ProjectSystem;
using Microsoft.Extensions.DependencyInjection;
using Reactive.Bindings;

namespace Beutl.Editor.Components.SceneSettingsTab.ViewModels;

internal sealed class SceneInputListViewModel : IDisposable
{
    private readonly IEditorContext _editorContext;
    private readonly Scene _scene;
    private readonly ObservableCollection<SceneInputItemViewModel> _items = [];
    private bool _disposed;

    public SceneInputListViewModel(IEditorContext editorContext, Scene scene)
    {
        _editorContext = editorContext;
        _scene = scene;
        Items = _items;
        foreach (SceneInput input in scene.Inputs)
            _items.Add(CreateItem(input));
        IsEmpty.Value = _items.Count == 0;
        scene.Inputs.CollectionChanged += OnInputsChanged;
    }

    public ObservableCollection<SceneInputItemViewModel> Items { get; }

    public ReactivePropertySlim<bool> IsEmpty { get; } = new();

    public void Move(int oldIndex, int newIndex)
    {
        if (_disposed || oldIndex == newIndex) return;
        if (oldIndex < 0 || oldIndex >= _scene.Inputs.Count) return;
        if (newIndex < 0 || newIndex >= _scene.Inputs.Count) return;

        ((ICoreList<SceneInput>)_scene.Inputs).Move(oldIndex, newIndex);
        _editorContext.GetService<HistoryManager>()?.Commit(CommandNames.MoveSceneInput);
    }

    private SceneInputItemViewModel CreateItem(SceneInput input)
        => new(_editorContext, _scene, input);

    private void OnInputsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_disposed) return;

        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add:
                for (int i = 0; i < e.NewItems!.Count; i++)
                    _items.Insert(e.NewStartingIndex + i, CreateItem((SceneInput)e.NewItems[i]!));
                break;
            case NotifyCollectionChangedAction.Remove:
                for (int i = e.OldItems!.Count - 1; i >= 0; i--)
                    RemoveAt(e.OldStartingIndex + i);
                break;
            case NotifyCollectionChangedAction.Move:
                _items.Move(e.OldStartingIndex, e.NewStartingIndex);
                break;
            case NotifyCollectionChangedAction.Replace:
                for (int i = 0; i < e.OldItems!.Count; i++)
                    RemoveAt(e.OldStartingIndex + i);
                for (int i = 0; i < e.NewItems!.Count; i++)
                    _items.Insert(e.NewStartingIndex + i, CreateItem((SceneInput)e.NewItems[i]!));
                break;
            case NotifyCollectionChangedAction.Reset:
                Sync();
                break;
        }

        IsEmpty.Value = _items.Count == 0;
    }

    private void RemoveAt(int index)
    {
        SceneInputItemViewModel item = _items[index];
        _items.RemoveAt(index);
        item.Dispose();
    }

    private void Sync()
    {
        var existing = new Dictionary<SceneInput, SceneInputItemViewModel>(ReferenceEqualityComparer.Instance);
        foreach (SceneInputItemViewModel item in _items)
        {
            if (!existing.ContainsKey(item.Input))
                existing[item.Input] = item;
            else
                item.Dispose();
        }

        var desired = new List<SceneInputItemViewModel>(_scene.Inputs.Count);
        foreach (SceneInput input in _scene.Inputs)
        {
            if (existing.Remove(input, out SceneInputItemViewModel? item))
                desired.Add(item);
            else
                desired.Add(CreateItem(input));
        }

        foreach (SceneInputItemViewModel gone in existing.Values)
            gone.Dispose();

        for (int i = _items.Count - 1; i >= 0; i--)
        {
            if (!desired.Contains(_items[i]))
            {
                SceneInputItemViewModel gone = _items[i];
                _items.RemoveAt(i);
                gone.Dispose();
            }
        }

        for (int i = 0; i < desired.Count; i++)
        {
            if (i < _items.Count && ReferenceEquals(_items[i], desired[i])) continue;
            int current = _items.IndexOf(desired[i]);
            if (current < 0)
                _items.Insert(i, desired[i]);
            else
                _items.Move(current, i);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _scene.Inputs.CollectionChanged -= OnInputsChanged;
        foreach (SceneInputItemViewModel item in _items)
            item.Dispose();
        _items.Clear();
        IsEmpty.Dispose();
    }
}
