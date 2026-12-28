using System.Text.Json;
using Avalonia.Threading;
using Beutl.Configuration;
using Beutl.Editor.Components.PropertyEditors.ViewModels;

namespace Beutl.Editor.Components.LibraryTab.ViewModels;

// The pinned items of the library and whether it shows tiles, which the pickers of the property panel have in common with it.
internal sealed class LibraryPins : IDisposable
{
    private List<string> _names = [];

    public LibraryPins()
    {
        Read();
        Preferences.DefaultStore.Edited += OnEdited;
    }

    // Raised on the UI thread after a picker or the library changed them.
    public event Action? Changed;

    public bool ShowTiles { get; private set; }

    // In the order they were pinned.
    public IReadOnlyList<string> Names => _names;

    public void SetPinned(string name, bool isPinned)
    {
        // As it is stored now: settings sync changes it without a notice.
        List<string> names = [.. ReadNames().Where(other => other != name)];
        if (isPinned)
            names.Add(name);

        Preferences.Default.Set(SelectLibraryItemDialogViewModel.PinnedItemsKey, JsonSerializer.Serialize(names));
    }

    public void SetShowTiles(bool showTiles)
        => Preferences.Default.Set(SelectLibraryItemDialogViewModel.ShowTilesKey, showTiles);

    // Reads what may have changed without a notice, such as by settings sync.
    public void Refresh()
    {
        (IReadOnlyList<string> names, bool showTiles) = (_names, ShowTiles);
        Read();
        if (showTiles != ShowTiles || !names.SequenceEqual(_names))
            Changed?.Invoke();
    }

    public void Dispose()
    {
        Preferences.DefaultStore.Edited -= OnEdited;
        Changed = null;
    }

    private void OnEdited(string key)
    {
        if (key is not (SelectLibraryItemDialogViewModel.PinnedItemsKey or SelectLibraryItemDialogViewModel.ShowTilesKey))
            return;

        if (Dispatcher.UIThread.CheckAccess())
            Refresh();
        else
            Dispatcher.UIThread.Post(Refresh);
    }

    private void Read()
    {
        ShowTiles = Preferences.Default.Get(SelectLibraryItemDialogViewModel.ShowTilesKey, true);
        _names = ReadNames();
    }

    private static List<string> ReadNames()
    {
        string json = Preferences.Default.Get(SelectLibraryItemDialogViewModel.PinnedItemsKey, "[]");
        return [.. (JsonSerializer.Deserialize<string?[]>(json) ?? [])
            .OfType<string>()
            .Select(SelectLibraryItemDialogViewModel.NormalizePinName)
            .Distinct()];
    }
}
