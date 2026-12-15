using System.Collections.ObjectModel;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Reactive.Bindings;

namespace Beutl.Editor.Components.SceneSettingsTab.ViewModels;

internal sealed class SceneInputConnectionsViewModel : IDisposable
{
    private readonly IEditorContext _editorContext;
    private readonly Scene _scene;
    private readonly SceneInput _input;
    private bool _disposed;

    public SceneInputConnectionsViewModel(IEditorContext editorContext, Scene scene, SceneInput input)
    {
        _editorContext = editorContext;
        _scene = scene;
        _input = input;
        Reload();
    }

    public string Name => _input.Name.Value;

    public ObservableCollection<SceneInputConnectionViewModel> Entries { get; } = [];

    public ReactivePropertySlim<bool> IsEmpty { get; } = new();

    internal void Reload()
    {
        if (_disposed) return;

        foreach (SceneInputConnectionViewModel entry in Entries)
            entry.Dispose();
        Entries.Clear();
        foreach (IReadOnlyList<IProperty> row in SceneInputOperations.FindFollowers(_scene, _input))
        {
            if (row.Count == 0) continue;
            Entries.Add(new SceneInputConnectionViewModel(this, _editorContext, _scene, row));
        }

        IsEmpty.Value = Entries.Count == 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (SceneInputConnectionViewModel entry in Entries)
            entry.Dispose();
        Entries.Clear();
        IsEmpty.Dispose();
    }
}
