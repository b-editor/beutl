using System.Collections.Specialized;
using Beutl.Configuration;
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
internal sealed class SharedMediaFolderService : IDisposable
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
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
        string path = Normalize(folderPath);
        foreach ((string existingName, string existingPath) in _editorConfig.SharedMediaFolders)
        {
            if (string.Equals(Normalize(existingPath), path, PathBoundary.Comparison))
                return existingName;
        }

        string baseName = SanitizeName(Path.GetFileName(path));
        string name = baseName;
        for (int suffix = 2; _editorConfig.SharedMediaFolders.ContainsKey(name); suffix++)
        {
            string tail = $" {suffix}";
            name = baseName.Length + tail.Length <= 255
                ? baseName + tail
                : baseName[..(255 - tail.Length)] + tail;
        }

        _editorConfig.SharedMediaFolders[name] = path;
        return name;
    }

    public void SetLocation(string name, string folderPath)
    {
        if (!Beutl.Serialization.SharedMediaFolders.IsValidName(name))
            throw new ArgumentException($"Invalid shared media folder name: '{name}'.", nameof(name));
        if (string.IsNullOrWhiteSpace(folderPath) || !Path.IsPathFullyQualified(folderPath))
            throw new ArgumentException("The folder path must be fully qualified.", nameof(folderPath));

        _editorConfig.SharedMediaFolders[name] = Normalize(folderPath);
    }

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

    private static string Normalize(string folderPath)
        => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folderPath));

    private static string SanitizeName(string name)
    {
        char[] chars = (name.Length > 255 ? name[..255] : name).ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            char c = chars[i];
            if (c < '\u0020' || c is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*')
                chars[i] = '_';
        }

        string result = new string(chars).TrimEnd('.', ' ');
        return result.Length == 0 || result is "." or ".." ? "_" : result;
    }
}
