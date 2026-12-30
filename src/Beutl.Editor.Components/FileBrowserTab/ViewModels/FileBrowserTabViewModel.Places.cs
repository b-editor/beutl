using System.Collections.ObjectModel;
using Avalonia.Threading;
using Beutl.Api;
using Beutl.Editor.Components.FileBrowserTab.Services;
using Beutl.Editor.Components.Helpers;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;
using Icon = FluentIcons.Common.Icon;

namespace Beutl.Editor.Components.FileBrowserTab.ViewModels;

// Where files are looked for on this device: the favorites, the shared media folders, and the usual folders and drives.
public sealed partial class FileBrowserTabViewModel
{
    private ISharedMediaFolderHost? _sharedFolderHost;
    // The usual folders of the user, which only the window can find, with their names.
    private IReadOnlyList<(string Path, string Name, Icon Icon)> _userFolders = [];
    private IReadOnlyList<(string Path, string Name, Icon Icon)> _drives = [];
    private bool _drivesQueued;

    internal ObservableCollection<FileSystemItemViewModel> SharedFolders { get; } = [];

    internal ObservableCollection<MissingSharedFolderViewModel> MissingSharedFolders { get; } = [];

    internal ReactivePropertySlim<bool> HasSharedFolders { get; } = new();

    internal ObservableCollection<FileSystemItemViewModel> Locations { get; } = [];

    private void InitializePlaces()
    {
        _sharedFolderHost = _editorContext.GetService<ISharedMediaFolderHost>();
        _sharedFolderHost?.DownloadsChanged += OnSharedFolderDownloadsChanged;
    }

    private void StopFollowingPlaces() => _sharedFolderHost?.DownloadsChanged -= OnSharedFolderDownloadsChanged;

    private void DisposePlaces()
    {
        FileSystemEnumerator.DisposeAndClear(SharedFolders);
        FileSystemEnumerator.DisposeAndClear(Locations);
        ClearMissingSharedFolders();
    }

    private void ClearMissingSharedFolders()
    {
        foreach (MissingSharedFolderViewModel folder in MissingSharedFolders)
            folder.Show(null);
        MissingSharedFolders.Clear();
    }

    // Raised on the thread of a download that starts or ends.
    private void OnSharedFolderDownloadsChanged(object? sender, EventArgs e)
        => Dispatcher.UIThread.Post(RefreshSharedFolders);

    internal void SetUserFolders(IReadOnlyList<(string Path, string Name, Icon Icon)> folders)
    {
        if (_userFolders.SequenceEqual(folders)) return;

        _userFolders = folders;
        RefreshLocations();
    }

    internal bool IsFixedFavorite(FileSystemItemViewModel item) => FavoriteItems.IndexOf(item) is var index and >= 0 && index < _favoritesManager.FixedCount;

    internal void RefreshPlaces()
    {
        _favoritesManager.RefreshFavoriteItems(preserveExisting: true);
        RefreshSharedFolders();
        RefreshLocations();
    }

    private void RefreshSharedFolders()
    {
        if (_disposed || _sharedFolderHost is not { } host) return;

        SharedMediaFolders folders = host.Current;
        // Those that this computer knows, and those that the project was given on another one.
        Project? project = _editorContext.GetService<Scene>()?.FindHierarchicalParent<Project>();
        (string Name, string Location)[] all =
        [
            .. folders.Locations.Keys.Concat(folders.Remotes.Keys).Concat(project?.ListedSharedMediaFolders.Keys ?? [])
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.CurrentCultureIgnoreCase)
                .Select(name => (name, folders.GetLocation(name))),
        ];
        (string Name, string Location)[] present = [.. all.Where(folder => Directory.Exists(folder.Location))];
        FileSystemEnumerator.RefreshCollection(
            _thumbnails, SharedFolders, present.Select(folder => FileEntry.Place(folder.Location)), includeChildren: false);
        for (int i = 0; i < present.Length; i++)
            SharedFolders[i].Name.Value = FolderNames.OfSharedFolder(present[i].Name, present[i].Location);

        (string Name, string? Remote)[] missing =
        [
            .. all.Except(present).Select(folder => (folder.Name, MissingMediaService.ResolveFolderRemote(project, folders, folder.Name))),
        ];
        if (!missing.SequenceEqual(MissingSharedFolders.Select(folder => (folder.Name, folder.Remote))))
        {
            ClearMissingSharedFolders();
            foreach ((string name, string? remote) in missing)
                MissingSharedFolders.Add(new MissingSharedFolderViewModel(name, remote));
        }

        foreach (MissingSharedFolderViewModel folder in MissingSharedFolders)
            folder.Show(host.FindDownload(folder.Name));

        HasSharedFolders.Value = all.Length > 0;
    }

    // Downloads a shared media folder that is missing here, and tells how that ended.
    internal async Task DownloadSharedFolderAsync(MissingSharedFolderViewModel folder, string destination)
    {
        if (_disposed || _sharedFolderHost is not { } host || folder.Remote is not { } remote) return;

        var notifications = _editorContext.GetRequiredService<INotificationService>();
        try
        {
            // A download goes on when the tab closes, as one that the settings start does.
            SharedMediaCloneResult result = await host.CloneAsync(
                folder.Name, remote, destination, _editorContext.GetService<BeutlApiApplication>(), CancellationToken.None);
            switch (result)
            {
                case SharedMediaCloneResult.SignInRequired:
                    notifications.ShowWarning(
                        Strings.SharedMediaFolder, string.Format(MissingMediaStrings.CloneSignInRequired, folder.Name));
                    break;
                case SharedMediaCloneResult.Failed failed:
                    notifications.ShowError(
                        Strings.SharedMediaFolder, string.Format(MissingMediaStrings.CloneFailed, folder.Name, failed.Reason));
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to download the shared media folder {Name}.", folder.Name);
            notifications.ShowError(Strings.SharedMediaFolder, MessageStrings.OperationFailed);
        }

        RefreshSharedFolders();
    }

    internal void SetSharedFolderLocation(MissingSharedFolderViewModel folder, string path)
    {
        try
        {
            _sharedFolderHost?.SetLocation(folder.Name, path);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to set the location of the shared media folder {Name}.", folder.Name);
            _editorContext.GetRequiredService<INotificationService>().ShowError(Strings.SharedMediaFolder, ex.Message);
        }

        RefreshSharedFolders();
    }

    internal ISharedMediaFolderHost? SharedFolderHost => _sharedFolderHost;

    // A drive that is asleep or a network that is gone takes its time to answer, so the drives are read off the UI thread
    // and come after the folders.
    private void RefreshLocations()
    {
        ShowLocations();
        if (_drivesQueued || _disposed) return;

        _drivesQueued = true;
        Task.Run(FindDrives).ContinueWith(
            task => Dispatcher.UIThread.Post(() =>
            {
                _drivesQueued = false;
                _drives = task.IsCompletedSuccessfully ? task.Result : [];
                ShowLocations();
            }),
            TaskScheduler.Default);
    }

    private void ShowLocations()
    {
        if (_disposed) return;

        var places = new List<(string Path, string Name, Icon Icon)>();
        if (!string.IsNullOrEmpty(_projectDirectory) && Directory.Exists(_projectDirectory))
            places.Add((_projectDirectory, Path.GetFileName(Path.TrimEndingDirectorySeparator(_projectDirectory)), Icon.Folder));
        places.AddRange(_userFolders);
        places.AddRange(_drives);

        FileSystemEnumerator.RefreshCollection(
            _thumbnails, Locations, places.Select(place => FileEntry.Place(place.Path)), includeChildren: false);
        for (int i = 0; i < places.Count; i++)
        {
            Locations[i].Name.Value = places[i].Name;
            Locations[i].IconSymbol.Value = places[i].Icon;
        }
    }

    private static IReadOnlyList<(string Path, string Name, Icon Icon)> FindDrives()
    {
        if (OperatingSystem.IsWindows())
        {
            return
            [
                .. DriveInfo.GetDrives().Where(drive => drive.IsReady)
                    .Select(drive => (drive.Name, GetDriveName(drive.VolumeLabel, drive.Name), Icon.HardDrive)),
            ];
        }

        if (OperatingSystem.IsMacOS())
            return [.. MacOSVolumes.Find().Select(volume => (volume.Path, volume.Name, Icon.HardDrive))];

        string user = Environment.UserName;
        string[] roots = [$"/media/{user}", $"/run/media/{user}"];
        return
        [
            .. roots.Where(Directory.Exists).SelectMany(Directory.EnumerateDirectories)
                .Select(path => (path, Path.GetFileName(path), Icon.HardDrive)),
        ];
    }

    private static string GetDriveName(string label, string root)
    {
        string letter = Path.TrimEndingDirectorySeparator(root).TrimEnd('\\');
        return string.IsNullOrWhiteSpace(label) ? letter : $"{label} ({letter})";
    }
}
