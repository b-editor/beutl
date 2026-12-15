using System.Collections.ObjectModel;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;
using Reactive.Bindings;

namespace Beutl.Editor.Components.SceneSettingsTab.ViewModels;

// The properties that follow an input, as they are when the popup opens and after it unlinks one.
internal sealed class SceneInputConnectionsViewModel : IDisposable
{
    private readonly IEditorContext _editorContext;
    private readonly Scene _scene;
    private readonly SceneInput _input;
    private readonly ISceneInputCommands _commands;
    private readonly ReactivePropertySlim<bool> _isEmpty = new();

    public SceneInputConnectionsViewModel(
        IEditorContext editorContext, Scene scene, SceneInput input, ISceneInputCommands commands)
    {
        _editorContext = editorContext;
        _scene = scene;
        _input = input;
        _commands = commands;
        Reload();
    }

    public string Name => _input.Name.Value;

    public ObservableCollection<SceneInputConnectionViewModel> Entries { get; } = [];

    public IReadOnlyReactiveProperty<bool> IsEmpty => _isEmpty;

    internal void ConnectProperties() => _commands.ConnectProperties();

    internal void Reload()
    {
        Clear();
        foreach (IReadOnlyList<IProperty> row in SceneInputOperations.FindFollowers(_scene, _input))
            Entries.Add(new SceneInputConnectionViewModel(this, _editorContext, _scene, row));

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
