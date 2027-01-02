using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.FileBrowserTab.ViewModels;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Services;

namespace Beutl.Editor.Components.FileBrowserTab.Views;

// What clicks and keys do with the files.
public partial class FileBrowserTabView
{
    private void InitializeInput()
    {
        AddHandler(FileEntryControl.AddRequestedEvent, OnAddRequested);
        AddHandler(DoubleTappedEvent, OnEntryDoubleTapped);
        AddHandler(TappedEvent, OnPlaceTapped);
        AddHandler(ContextRequestedEvent, OnFilesContextRequested);
        AddHandler(KeyDownEvent, OnSearchShortcut, RoutingStrategies.Tunnel);
        SearchBox.AddHandler(KeyDownEvent, OnSearchKeyDown, RoutingStrategies.Tunnel);
    }

    // In the page of the places.
    private FileEntryControl? _selectedPlace;
    private bool _isSpaceDown;
    private bool _isEnterDown;

    private static bool IsPlace(FileEntryControl entry) => entry.Classes.Contains("place");

    private static bool IsInColumn(FileEntryControl entry) => entry.Classes.Contains("compact");

    // The files that an action on this one is for: all that are selected when it is one of them.
    private IReadOnlyList<FileSystemItemViewModel> GetTargets(FileSystemItemViewModel item)
        => ViewModel is { } viewModel && viewModel.SelectedItems.Contains(item) ? [.. viewModel.SelectedItems] : [item];

    private async void OnAddRequested(object? sender, RoutedEventArgs e)
    {
        if (e.Source is FileEntryControl { Item: { } item } entry)
        {
            e.Handled = true;
            await AddAsync(GetTargets(item), entry);
        }
    }

    private Task AddAsync(IReadOnlyList<FileSystemItemViewModel> items, Control target)
    {
        if (ViewModel is not { } viewModel) return Task.CompletedTask;

        UsageTelemetry.Current?.Record("tool.command", "FileBrowser", "Add");
        return viewModel.AddAsync(items, target, _captionChooser);
    }

    // Opens a folder, puts a file on the timeline that can go there, and leaves any other file to its app, or all of them
    // where the user wants that.
    private async Task ActivateAsync(FileSystemItemViewModel item, Control target)
    {
        if (ViewModel is not { } viewModel) return;

        if (item.IsMissing.Value)
            await viewModel.RelinkAsync(item);
        else if (item.Entry.Scene != null && !viewModel.AddsOnDoubleClick)
            viewModel.OpenScene(item);
        else if (viewModel.PreviewsOnDoubleClick(item))
            viewModel.Preview(item);
        else if (!item.IsDirectory && viewModel.AddsOnDoubleClick && viewModel.CanAdd(item))
            await AddAsync([item], target);
        else
            viewModel.OpenItem(item);
    }

    private async void OnEntryDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (FilePage.FindEntry(e.Source) is not { Item: { } item } entry
            || (e.Source as Avalonia.Visual)?.FindAncestorOfType<Button>(includeSelf: true) != null)
        {
            return;
        }

        e.Handled = true;
        if (!IsPlace(entry) || !item.IsDirectory)
            await ActivateAsync(item, entry);
        else if (!IsInColumn(entry))
            OpenPlace(item);
    }

    private void OnPlaceTapped(object? sender, TappedEventArgs e)
    {
        if (FilePage.FindEntry(e.Source) is not { Item: { } item } entry || !IsPlace(entry)) return;

        e.Handled = true;
        // The column is there to go from one place to another, so one click does it. A page of places works as a folder does.
        if (!IsInColumn(entry))
            SelectPlace(entry);
        else if (item.IsDirectory)
            OpenPlace(item);
    }

    private void SelectPlace(FileEntryControl? entry)
    {
        _selectedPlace?.IsSelected = false;
        _selectedPlace = entry;
        entry?.IsSelected = true;
    }

    private void OpenPlace(FileSystemItemViewModel item)
    {
        SelectPlace(null);
        ViewModel?.ShowLocalFiles();
        ViewModel?.RootPath.Value = item.FullPath;
    }

    private void OnSearchShortcut(object? sender, KeyEventArgs e)
    {
        if (!FilesBar.IsEffectivelyVisible || !PickerListNavigation.IsSearchShortcut(e)) return;

        SearchBox.Focus();
        SearchBox.SelectAll();
        e.Handled = true;
    }

    private void OnSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || string.IsNullOrEmpty(SearchBox.Text)) return;

        ViewModel?.SearchText.Value = string.Empty;
        e.Handled = true;
    }

    protected override async void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || ViewModel is not { } viewModel || !viewModel.ShowLocalBrowser.Value || e.Source is TextBox) return;

        FileEntryControl? entry = FilePage.FindEntry(e.Source) ?? FindTreeEntry(e.Source);
        bool isPlace = entry != null && IsPlace(entry);
        bool command = e.KeyModifiers == (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control);
        bool plain = e.KeyModifiers == KeyModifiers.None;
        switch (e.Key)
        {
            case Key.Enter when plain && entry?.Item is { } item:
                e.Handled = true;
                bool isRepeat = _isEnterDown;
                _isEnterDown = true;
                if (isPlace && item.IsDirectory)
                    OpenPlace(item);
                else if (viewModel.FindPreviewOf(item) is { } shown)
                {
                    // Once for a key that is held down, also when it has opened the preview.
                    if (!isRepeat) await shown.AddAsync();
                }
                else if (viewModel.AddsOnDoubleClick && viewModel.SelectedItems.Count > 1 && viewModel.SelectedItems.Contains(item))
                    await AddAsync(GetTargets(item), entry);
                else
                    await ActivateAsync(item, entry);
                break;
            // Of anything else, the space bar plays the scene.
            case Key.Space when plain && entry?.Item is { } item && viewModel.CanListen(item):
                e.Handled = true;
                // A key that is held down comes again and again.
                if (!_isSpaceDown)
                    viewModel.ToggleListening(item);
                _isSpaceDown = true;
                break;
            case Key.Space when plain && entry?.Item is { } item && viewModel.CanPreview(item):
                e.Handled = true;
                if (!_isSpaceDown)
                    viewModel.PreviewOrToggle(item);
                _isSpaceDown = true;
                break;
            // The focus stays here while a video is previewed.
            case Key.I when plain && entry?.Item is { } item && viewModel.FindPreviewOf(item) is { } preview:
                e.Handled = true;
                preview.MarkStart();
                break;
            case Key.O when plain && entry?.Item is { } item && viewModel.FindPreviewOf(item) is { } preview:
                e.Handled = true;
                preview.MarkEnd();
                break;
            case Key.F5 when plain:
            case Key.R when command:
                e.Handled = true;
                viewModel.Refresh();
                break;
            case Key.F2 when plain && !isPlace && entry?.Item is { CanChange: true } item:
                e.Handled = true;
                StartRename(item, entry);
                break;
            case Key.Delete when plain && !isPlace:
            case Key.Back when command && OperatingSystem.IsMacOS() && !isPlace:
                // Kept from the timeline also when nothing is selected here.
                e.Handled = true;
                await viewModel.DeleteItemsAsync([.. viewModel.SelectedItems.Where(item => item.CanChange)]);
                break;
            case Key.Back when plain:
            case Key.Up when e.KeyModifiers == KeyModifiers.Alt || command && OperatingSystem.IsMacOS():
                e.Handled = true;
                viewModel.NavigateUp();
                break;
            case Key.C when command:
                e.Handled = true;
                await CopyAsync([.. viewModel.SelectedItems.Where(item => item.IsDirectory || item.IsFile)]);
                break;
            case Key.V when command:
                e.Handled = true;
                await PasteAsync();
                break;
            case Key.A when command && Files.IsVisible:
                e.Handled = true;
                Files.SelectAll();
                break;
        }
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (e.Key == Key.Space)
            _isSpaceDown = false;
        else if (e.Key == Key.Enter)
            _isEnterDown = false;
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        _isSpaceDown = false;
        _isEnterDown = false;
    }

    private static FileEntryControl? FindTreeEntry(object? source)
        => source is TreeViewItem item ? item.GetVisualDescendants().OfType<FileEntryControl>().FirstOrDefault() : null;

    // Goes to the clipboard as files, which the timeline, this tab and the file manager of the system take.
    private async Task CopyAsync(IReadOnlyList<FileSystemItemViewModel> items)
    {
        if (items.Count == 0 || TopLevel.GetTopLevel(this) is not { Clipboard: { } clipboard, StorageProvider: { } storage }) return;

        try
        {
            var files = new List<IStorageItem>();
            foreach (FileSystemItemViewModel item in items)
            {
                IStorageItem? file = item.IsDirectory
                    ? await storage.TryGetFolderFromPathAsync(item.FullPath)
                    : await storage.TryGetFileFromPathAsync(item.FullPath);
                if (file != null)
                    files.Add(file);
            }

            if (files.Count > 0)
                await clipboard.SetFilesAsync(files);
        }
        catch (Exception ex)
        {
            await ex.Handle(Notifications);
        }
    }

    private async Task PasteAsync()
    {
        if (ViewModel is not { TargetDirectory: not null } viewModel || TopLevel.GetTopLevel(this)?.Clipboard is not { } clipboard) return;

        try
        {
            if (GetLocalItems(await clipboard.TryGetFilesAsync() ?? []) is { Count: > 0 } files)
            {
                _asksAtPointer = false;
                await viewModel.PasteAsync(files);
            }
        }
        catch (Exception ex)
        {
            await ex.Handle(Notifications);
        }
    }

    private void StartRename(FileSystemItemViewModel item, Control target)
    {
        // The name on disk: a package's directory and the fixed folders show another name.
        var flyout = new RenameFlyout { Text = item.FileName };
        flyout.Confirmed += async (_, newName) =>
        {
            if (!string.IsNullOrWhiteSpace(newName) && ViewModel is { } viewModel)
                await viewModel.RenameItemAsync(item, newName);
        };
        flyout.ShowAt(target, true);
    }
}
