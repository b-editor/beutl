using System.Collections.ObjectModel;
using Beutl.Editor.Services;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using Reactive.Bindings;

namespace Beutl.Editor.Components.SceneInputs.ViewModels;

// The properties that follow an input, as they are when the popup opens and after it unlinks one.
internal sealed class SceneInputConnectionsViewModel : IDisposable
{
    private readonly IEditorContext _editorContext;
    private readonly Scene _scene;
    private readonly SceneInput _input;
    private readonly ReactivePropertySlim<bool> _isEmpty = new();

    public SceneInputConnectionsViewModel(IEditorContext editorContext, Scene scene, SceneInput input)
    {
        _editorContext = editorContext;
        _scene = scene;
        _input = input;
        Reload();
    }

    public string Name => _input.Name.Value;

    public ObservableCollection<SceneInputConnectionViewModel> Entries { get; } = [];

    public IReadOnlyReactiveProperty<bool> IsEmpty => _isEmpty;

    public void PickProperties() => SceneInputPicker.Start(_editorContext, _scene, _input);

    internal void Reload()
    {
        Clear();
        foreach (IReadOnlyList<IProperty> row in SceneInputOperations.FindFollowers(_scene, _input))
            Entries.Add(new SceneInputConnectionViewModel(this, _editorContext, _scene, row));
        foreach (Connection wire in SceneInputOperations.FindWires(_scene, _input))
            Entries.Add(new SceneInputConnectionViewModel(this, _editorContext, _scene, [], wire));

        _isEmpty.Value = Entries.Count == 0;
    }

    private void Clear()
    {
        foreach (SceneInputConnectionViewModel entry in Entries)
            entry.Dispose();
        Entries.Clear();
    }

    public void Dispose()
    {
        Clear();
        _isEmpty.Dispose();
    }
}
