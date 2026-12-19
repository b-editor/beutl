using System.Collections.Specialized;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Serialization;

namespace Beutl.Services;

internal sealed class SharedMediaFoldersChangedEventArgs(
    Beutl.Serialization.SharedMediaFolders previous,
    Beutl.Serialization.SharedMediaFolders current) : EventArgs
{
    public Beutl.Serialization.SharedMediaFolders Previous { get; } = previous;

    public Beutl.Serialization.SharedMediaFolders Current { get; } = current;
}

// Keeps the shared media folders of the editor current with the setting, and lets the editor name and move folders on
// this computer.
internal sealed class SharedMediaFolderService : ISharedMediaFolderHost, IDisposable
{
    private readonly EditorConfig _editorConfig;
    private bool _disposed;

    public SharedMediaFolderService(EditorConfig editorConfig)
    {
        ArgumentNullException.ThrowIfNull(editorConfig);
        _editorConfig = editorConfig;
        Current = editorConfig.CreateSharedMediaFolders();
        editorConfig.SharedMediaFolders.CollectionChanged += OnFoldersChanged;
    }

    public Beutl.Serialization.SharedMediaFolders Current { get; private set; }

    public event EventHandler<SharedMediaFoldersChangedEventArgs>? Changed;

    public string Add(string folderPath)
        => SharedMediaFolderNaming.Add(_editorConfig.SharedMediaFolders, folderPath);

    public void SetLocation(string name, string folderPath)
        => SharedMediaFolderNaming.SetLocation(_editorConfig.SharedMediaFolders, name, folderPath);

    public void Remove(string name)
    {
        _editorConfig.SharedMediaFolders.Remove(name);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _editorConfig.SharedMediaFolders.CollectionChanged -= OnFoldersChanged;
    }

    private void OnFoldersChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_disposed) return;
        Beutl.Serialization.SharedMediaFolders previous = Current;
        Current = _editorConfig.CreateSharedMediaFolders();
        Changed?.Invoke(this, new SharedMediaFoldersChangedEventArgs(previous, Current));
    }
}
