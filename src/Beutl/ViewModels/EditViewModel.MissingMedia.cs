using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Beutl.Editor;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.MissingMediaTab;
using Beutl.Editor.Components.MissingMediaTab.ViewModels;
using Beutl.Graphics3D.Models;
using Beutl.IO;
using Beutl.Media.Source;
using Beutl.Serialization;
using Beutl.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Reactive.Bindings;

namespace Beutl.ViewModels;

public sealed partial class EditViewModel : IMediaRepairHost
{
    private CancellationTokenSource? _missingMediaNotification;
    private bool _openingMissingMedia;
    private Task _missingMediaScanTask = Task.CompletedTask;
    private bool _missingMediaScanRequested;
    private bool _missingMediaWarningDismissed;
    private readonly MissingMediaService _missingMediaDetector;

    // Fed every change operation of the scene, so a query walks only the elements edited since the last one.
    private readonly MediaReferenceIndex _mediaReferences;
    private readonly EditedElements _unsavedElements;
    private HashSet<(object Source, Uri? Uri)>? _mediaReferenceKeys;
    private readonly HashSet<string> _cloningSharedMediaFolders = new(StringComparer.Ordinal);

    // In-place URI repairs do not produce property-history entries. Retain this
    // flag if saving fails, until an explicit save succeeds.
    public ReactivePropertySlim<bool> HasMediaRepairs { get; } = new();

    internal CancellationToken MediaRepairCancellationToken => _autoSaveCancellation.Token;

    private bool MediaReferencesChanged()
    {
        var current = MissingMediaService.GetReferenceKeys(_mediaReferences.GetReferences());
        if (_mediaReferenceKeys?.SetEquals(current) == true)
            return false;
        _mediaReferenceKeys = current;
        _fingerprintsFlushedForSave = false;
        return true;
    }

    internal void NotifyMissingMedia()
    {
        if (_disposed)
            return;
        _mediaReferenceKeys = MissingMediaService.GetReferenceKeys(_mediaReferences.GetReferences());
        _missingMediaScanRequested = true;
        if (_missingMediaScanTask.IsCompleted)
            _missingMediaScanTask = RecheckMissingMediaAsync();
    }

    // Test seam: tests await the missing-media scan.
    internal Task WaitForMissingMediaAsync() => _missingMediaScanTask;

    private async Task RecheckMissingMediaAsync()
    {
        await Task.Yield();
        try
        {
            do
            {
                _missingMediaScanRequested = false;
                await Task.Delay(200, MediaRepairCancellationToken);
                if (_missingMediaScanRequested)
                    continue;
                IReadOnlyList<MissingMedia> missing = await _missingMediaDetector.FindMissingAsync(
                    Scene,
                    _mediaReferences,
                    MediaRepairCancellationToken,
                    revalidateExisting: false
                );
                if (_disposed)
                    return;
                if (_missingMediaScanRequested)
                    continue;
                missing = await PullMissingSharedMediaFoldersAsync(missing, MediaRepairCancellationToken);
                if (_disposed)
                    return;
                if (_missingMediaScanRequested)
                    continue;
                EditorService.ClosePresentSharedMediaFolderNotices();
                IReadOnlyList<MissingMediaFolder> absentFolders = _missingMediaDetector.FindMissingFolders(
                    Scene,
                    missing
                );
                foreach (MissingMediaFolder folder in absentFolders)
                    ShowSharedMediaFolderNotification(folder);
                int count = missing.Count - absentFolders.Sum(folder => folder.Missing.Count);
                if (count == 0)
                {
                    _missingMediaWarningDismissed = false;
                    DismissMissingMediaNotification();
                }
                else if (_missingMediaNotification == null && !_missingMediaWarningDismissed)
                    ShowMissingMediaNotification(count);
            } while (_missingMediaScanRequested);
        }
        catch (OperationCanceledException) when (MediaRepairCancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not check missing media.");
        }
    }

    private async Task<IReadOnlyList<MissingMedia>> PullMissingSharedMediaFoldersAsync(
        IReadOnlyList<MissingMedia> missing,
        CancellationToken cancellationToken
    )
    {
        if (EditorService.AppServices.GetService<SharedMediaRepositoryService>() is not { } service)
            return missing;
        if (Scene.FindHierarchicalParent<Project>() is not { } project)
            return missing;

        string? projectFolder = project.Uri is { IsFile: true } projectUri
            ? Path.GetDirectoryName(projectUri.LocalPath)
            : null;
        var locations = new List<string>();
        var seen = new HashSet<string>(StringComparer.FromComparison(PathBoundary.Comparison));
        foreach (MissingMedia media in missing)
        {
            if (media.ExpectedUri is not { IsFile: true } expectedUri)
                continue;
            string path = expectedUri.LocalPath;
            if (projectFolder is not null && SharedMediaFolders.IsBelow(projectFolder, path))
                continue;
            if (!project.SharedMediaFolders.TryGetFolder(path, out _, out string? location))
                continue;
            if (!Directory.Exists(location))
                continue;
            // A folder that holds the project is the project's own repository unless the project has one of its own inside
            // it. Only the project's pull changes its own repository, as a push leaves that repository to the project too.
            if (
                projectFolder is not null
                && FilePathComparison.IsSameOrDescendant(location, projectFolder)
                && !HasRepositoryOfItsOwn(location, projectFolder)
            )
                continue;
            if (seen.Add(location))
                locations.Add(location);
        }

        var pulled = new List<string>();
        foreach (string location in locations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await service.PullIfStaleAsync(location, cancellationToken))
                pulled.Add(location);
        }

        if (pulled.Count == 0)
            return missing;
        IReadOnlyList<MissingMedia> remaining = await _missingMediaDetector.FindMissingAsync(
            Scene,
            _mediaReferences,
            cancellationToken,
            revalidateExisting: false
        );
        ReloadPulledSharedMedia(project, pulled, missing, remaining);
        return remaining;
    }

    // Whether a folder from the project's own up to the shared folder that holds it, the shared folder left out, has a Git
    // repository, which keeps the project's files apart from the shared folder's repository.
    private static bool HasRepositoryOfItsOwn(string location, string projectFolder)
    {
        for (
            string? directory = projectFolder;
            directory is not null
                && FilePathComparison.IsSameOrDescendant(location, directory)
                && !FilePathComparison.AreSameCanonicalPath(location, directory);
            directory = Path.GetDirectoryName(directory)
        )
        {
            string git = Path.Combine(directory, ".git");
            if (Directory.Exists(git) || File.Exists(git))
                return true;
        }

        return false;
    }

    // The sources read their files when the project opened, before the pull brought them, and stay empty until they read
    // them again. As after a clone, the whole project reads again the sources under each folder that brought a missing
    // file, and the frames drawn without them are dropped.
    private void ReloadPulledSharedMedia(
        Project project,
        IReadOnlyList<string> pulledLocations,
        IReadOnlyList<MissingMedia> before,
        IReadOnlyList<MissingMedia> after
    )
    {
        var stillMissing = new HashSet<string>(StringComparer.FromComparison(PathBoundary.Comparison));
        foreach (MissingMedia media in after)
        {
            if (media.ExpectedUri is { IsFile: true } uri)
                stillMissing.Add(uri.LocalPath);
        }

        bool reloaded = false;
        foreach (string location in pulledLocations)
        {
            bool arrived = before.Any(media =>
                media.ExpectedUri is { IsFile: true } uri
                && SharedMediaFolders.IsBelow(location, uri.LocalPath)
                && !stillMissing.Contains(uri.LocalPath)
            );
            if (!arrived)
                continue;

            try
            {
                SharedMediaFolderRelocation.Reload(project, location, HistoryManager);
                reloaded = true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not reload the media pulled into {Location}.", location);
            }
        }

        if (reloaded)
            ((IMediaRepairHost)this).ClearRenderCaches();
    }

    private void ShowMissingMediaNotification(int count)
    {
        _missingMediaNotification = CancellationTokenSource.CreateLinkedTokenSource(MediaRepairCancellationToken);
        var cancellation = _missingMediaNotification;
        this.GetRequiredService<INotificationService>()
            .Show(
                new Beutl.Services.Notification(
                    MissingMediaStrings.Title,
                    string.Format(MissingMediaStrings.NotificationMessage, Scene.Name.Value, count),
                    NotificationType.Warning,
                    Expiration: Timeout.InfiniteTimeSpan,
                    OnClose: () =>
                    {
                        if (cancellation.IsCancellationRequested)
                            return;
                        _missingMediaWarningDismissed = true;
                        DismissMissingMediaNotification();
                    },
                    Actions:
                    [
                        new(
                            MissingMediaStrings.OpenRepairTool,
                            () => _ = ShowMissingMediaAsync(),
                            DismissOnInvoke: false
                        ),
                    ]
                )
                {
                    CancellationToken = _missingMediaNotification.Token,
                }
            );
    }

    private void ShowSharedMediaFolderNotification(MissingMediaFolder folder)
    {
        object owner = Scene.FindHierarchicalParent<Project>() ?? (object)this;
        if (!EditorService.TryOpenSharedMediaFolderNotice(folder.Name, owner, out CancellationToken token))
            return;

        List<NotificationAction> actions = [];
        if (folder.Remote is { } remote)
        {
            var downloadItems = new List<NotificationAction>();
            if (EditorService.AppServices.GetService<SharedMediaFolderService>() is { } sharedMediaFolders)
            {
                IReadOnlyList<string> destinations = sharedMediaFolders.GetDownloadDestinations(folder.Name);
                IReadOnlyList<string> labels = SharedMediaDownloadMenu.FormatDestinations(destinations);
                for (int i = 0; i < destinations.Count; i++)
                {
                    string chosen = destinations[i];
                    downloadItems.Add(
                        new NotificationAction(
                            labels[i],
                            () => _ = CloneSharedMediaFolderAsync(folder.Name, remote, chosen),
                            DismissOnInvoke: false
                        )
                    );
                }
            }

            downloadItems.Add(
                new NotificationAction(
                    Strings.SharedMediaFolder_DownloadElsewhere,
                    () => _ = ChooseDownloadDestinationForFolderAsync(folder.Name, remote),
                    DismissOnInvoke: false
                )
            );
            actions.Add(
                new NotificationAction(MissingMediaStrings.CloneFolder, static () => { }, DismissOnInvoke: false)
                {
                    MenuItems = downloadItems,
                }
            );
        }
        actions.Add(
            new NotificationAction(
                MissingMediaStrings.ChooseFolder,
                () => _ = ChooseSharedMediaFolderAsync(folder.Name),
                DismissOnInvoke: false
            )
        );
        string message = folder.Remote is { } listedRemote
            ? string.Format(
                MissingMediaStrings.SharedMediaFolderMissingWithRemote,
                folder.Name,
                listedRemote,
                folder.ExpectedLocation
            )
            : string.Format(MissingMediaStrings.SharedMediaFolderMissing, folder.Name);
        this.GetRequiredService<INotificationService>()
            .Show(
                new Beutl.Services.Notification(
                    Strings.SharedMediaFolder,
                    message,
                    NotificationType.Warning,
                    Expiration: Timeout.InfiniteTimeSpan,
                    OnClose: () =>
                    {
                        if (token.IsCancellationRequested)
                            return;
                        EditorService.CloseSharedMediaFolderNoticeByUser(folder.Name, owner);
                    },
                    Actions: actions
                )
                {
                    CancellationToken = token,
                }
            );
    }

    // The clone belongs to the project notice and stays when this scene's tab closes, so it reaches the host and API
    // through the app services rather than the editor's own. It also outlives the notice: closing the notice must not
    // stop a clone halfway, nor the reload of the open projects that follows it.
    private async Task CloneSharedMediaFolderAsync(string name, string remote, string destination)
    {
        if (!_cloningSharedMediaFolders.Add(name))
            return;

        INotificationService notifications = this.GetRequiredService<INotificationService>();
        using var cloningNotice = new CancellationTokenSource();
        notifications.Show(
            new Beutl.Services.Notification(
                Strings.SharedMediaFolder,
                string.Format(MissingMediaStrings.CloningFolder, name),
                NotificationType.Information,
                Expiration: Timeout.InfiniteTimeSpan
            )
            {
                CancellationToken = cloningNotice.Token,
            }
        );
        try
        {
            if (EditorService.AppServices.GetService<SharedMediaFolderService>() is not { } host)
            {
                notifications.ShowError(
                    Strings.SharedMediaFolder,
                    string.Format(MissingMediaStrings.CloneFailed, name, Strings.HostedGit_CloneFailed)
                );
                return;
            }

            SharedMediaCloneResult result = await host.CloneAsync(
                name,
                remote,
                destination,
                EditorService.ApiApplication,
                CancellationToken.None
            );
            switch (result)
            {
                case SharedMediaCloneResult.Cloned:
                case SharedMediaCloneResult.FoundExisting:
                    EditorService.ClosePresentSharedMediaFolderNotices();
                    break;
                case SharedMediaCloneResult.Canceled:
                    break;
                case SharedMediaCloneResult.SignInRequired:
                    notifications.ShowError(
                        Strings.SharedMediaFolder,
                        string.Format(MissingMediaStrings.CloneSignInRequired, name)
                    );
                    break;
                case SharedMediaCloneResult.Failed failed:
                    notifications.ShowError(
                        Strings.SharedMediaFolder,
                        string.Format(MissingMediaStrings.CloneFailed, name, failed.Reason)
                    );
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not clone shared media folder {Name}.", name);
            notifications.ShowError(
                Strings.SharedMediaFolder,
                string.Format(MissingMediaStrings.CloneFailed, name, ex.Message)
            );
        }
        finally
        {
            _cloningSharedMediaFolders.Remove(name);
            cloningNotice.Cancel();
        }
    }

    private async Task ChooseDownloadDestinationForFolderAsync(string name, string remote)
    {
        if (((IEditorWindowHost)this).FindWindow()?.StorageProvider is not { } storage)
            return;
        string? defaultRoot = EditorService.AppServices.GetService<SharedMediaFolderService>()?.Current.DefaultRoot;
        IStorageFolder? start = null;
        if (!string.IsNullOrEmpty(defaultRoot) && Directory.Exists(defaultRoot))
        {
            try
            {
                start = await storage.TryGetFolderFromPathAsync(defaultRoot);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not open the default shared media folder root {Path}.", defaultRoot);
            }
        }

        IReadOnlyList<IStorageFolder> folders;
        try
        {
            folders = await storage.OpenFolderPickerAsync(
                new FolderPickerOpenOptions
                {
                    Title = string.Format(Strings.SharedMediaFolder_ChooseDownloadParent, name),
                    AllowMultiple = false,
                    SuggestedStartLocation = start,
                }
            );
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not open the folder picker for shared media folder {Name}.", name);
            return;
        }

        if (
            folders.FirstOrDefault()?.TryGetLocalPath() is not { } picked
            || EditorService.AppServices.GetService<SharedMediaFolderService>() is not { } host
        )
        {
            return;
        }

        string destination;
        try
        {
            destination = await host.ResolvePickedDestinationAsync(name, remote, picked, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not resolve the download destination for shared media folder {Name}.", name);
            return;
        }

        await CloneSharedMediaFolderAsync(name, remote, destination);
    }

    // The notice belongs to the project and stays when this scene's tab closes, so this runs on a closed editor too: its
    // window is then the main window, and the project service moves the media of the editors still open.
    private async Task ChooseSharedMediaFolderAsync(string name)
    {
        if (((IEditorWindowHost)this).FindWindow()?.StorageProvider is not { } storage)
            return;
        IReadOnlyList<IStorageFolder> folders;
        try
        {
            folders = await storage.OpenFolderPickerAsync(
                new FolderPickerOpenOptions { Title = MissingMediaStrings.ChooseFolder, AllowMultiple = false }
            );
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not open the folder picker for shared media folder {Name}.", name);
            return;
        }

        if (
            folders.FirstOrDefault()?.TryGetLocalPath() is { } path
            && EditorService.AppServices.GetService<SharedMediaFolderService>() is { } host
        )
        {
            try
            {
                host.SetLocation(name, path);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not move shared media folder {Name} to {Path}.", name, path);
                return;
            }

            EditorService.ClosePresentSharedMediaFolderNotices();
            NotifyMissingMedia();
        }
    }

    // The warning outlives a switch to another project, whose tabs must not get a second editor for this scene.
    private async Task ShowMissingMediaAsync()
    {
        if (_disposed || !await EditorService.ShowTabItemAsync(Scene))
            return;
        await OpenMissingMediaAsync();
    }

    internal void DismissMissingMediaNotification()
    {
        _missingMediaNotification?.Cancel();
        _missingMediaNotification?.Dispose();
        _missingMediaNotification = null;
    }

    CancellationToken IMediaRepairHost.RepairCancellationToken => MediaRepairCancellationToken;

    bool IMediaRepairHost.HasMediaRepairs
    {
        get => HasMediaRepairs.Value;
        set => HasMediaRepairs.Value = value;
    }

    MissingMediaService IMediaRepairHost.MissingMediaDetector => _missingMediaDetector;

    Task<IReadOnlyList<MissingMedia>> IMediaRepairHost.FindMissingMediaAsync(CancellationToken token) =>
        _missingMediaDetector.FindMissingAsync(Scene, _mediaReferences, token);

    IReadOnlyList<MediaReference> IMediaRepairHost.GetMediaReferencesForRepair() =>
        _mediaReferences.GetReferences(includeSharedReferences: true);

    private IFileSource[] GetMediaSources() =>
        [.. _mediaReferences.GetReferences().Select(reference => reference.Value).OfType<IFileSource>()];

    Task IMediaRepairHost.RefreshMissingMediaAsync() => OpenMissingMediaAsync(refresh: true);

    void IMediaRepairHost.DismissMissingMediaNotification() => DismissMissingMediaNotification();

    IDisposable IMediaRepairHost.SuspendEditor() => EditorService.SuspendEditor(this);

    ValueTask<bool> IMediaRepairHost.SaveRepairsAsync() => SaveInReservedWorkspaceAsync();

    void IMediaRepairHost.ScheduleMediaFingerprints(bool finishSaveSnapshot) =>
        ScheduleMediaFingerprints(finishSaveSnapshot: finishSaveSnapshot);

    void IMediaRepairHost.ReloadBundledFonts() =>
        _bundledFonts.LoadProjectFonts(Scene.FindHierarchicalParent<Project>() ?? new Project { Uri = Scene.Uri });

    void IMediaRepairHost.ClearRenderCaches()
    {
        Renderer.Value.ClearAllCaches();
        FrameCacheManager.Value.Clear();
        Player.QueuePreviewRender();
    }

    internal void OnProjectAssetsRelinked(IEnumerable<CoreObject> savedDocuments)
    {
        if (_disposed)
            return;
        ((IMediaRepairHost)this).ClearRenderCaches();
        // A saved document can include other changed sources. Separately stored
        // documents keep their previous media baseline until they are saved.
        foreach (CoreObject document in savedDocuments)
        {
            CoreSerializer.Visit(document, visit =>
            {
                if (visit.Parent != null && visit.Value is CoreObject { Uri: not null })
                    return CoreSerializationVisitAction.SkipChildren;
                if (MissingMediaService.GetUri(visit.Value) is { IsFile: true } uri)
                    _savedMediaUris.Add(uri.AbsoluteUri);
                return CoreSerializationVisitAction.Continue;
            });
        }
        ScheduleMediaFingerprints(force: true);
        NotifyMissingMedia();
    }

    internal async Task OpenMissingMediaAsync(bool refresh = false)
    {
        if (_disposed || _openingMissingMedia)
            return;
        var existing = FindToolTab<MissingMediaViewModel>();
        if (existing != null && !refresh)
        {
            EditorService.ActivateTabItem(Scene);
            OpenToolTab(existing);
            return;
        }
        if (existing?.IsBusy.Value == true)
            return;
        CancellationToken cancellationToken = existing?.CancellationToken ?? MediaRepairCancellationToken;
        _openingMissingMedia = true;
        existing?.SetBusy(true);
        try
        {
            using var suspension = EditorService.SuspendEditor(this);
            await Player.Pause();
            cancellationToken.ThrowIfCancellationRequested();
            if (_disposed)
                return;
            foreach (IFileSource source in GetMediaSources())
            {
                if (source is MediaSource media)
                    media.InvalidateResourceCache();
                else if (source is ModelSource { MeshCount: 0 })
                {
                    try
                    {
                        Uri uri = source.Uri;
                        var loaded = await Task.Run(
                            () =>
                            {
                                var model = new ModelSource();
                                model.ReadFrom(uri);
                                return model;
                            },
                            cancellationToken
                        );
                        cancellationToken.ThrowIfCancellationRequested();
                        if (_disposed)
                            return;
                        using (HistoryManager.SuppressRecording())
                            ResourceRelocationService.RelinkFileSource(source, uri, loaded);
                        _unsavedElements.AddAll();
                    }
                    catch (Exception ex)
                        when (ex
                                is IOException
                                    or UnauthorizedAccessException
                                    or InvalidDataException
                                    or InvalidOperationException
                        )
                    {
                        _logger.LogWarning(ex, "Could not reload restored model {Uri}.", source.Uri);
                    }
                }
            }
            ScheduleMediaFingerprints();
            Renderer.Value.ClearAllCaches();
            FrameCacheManager.Value.Clear();
            Player.QueuePreviewRender();

            var missing = await _missingMediaDetector.FindMissingAsync(Scene, _mediaReferences, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (existing != null)
                existing.RefreshRows(missing);
            else
            {
                existing = new MissingMediaViewModel(this, missing);
                if (!OpenToolTab(existing))
                {
                    existing.Dispose();
                    return;
                }
            }
            EditorService.ActivateTabItem(Scene);
            OpenToolTab(existing);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally
        {
            _openingMissingMedia = false;
            existing?.SetBusy(false);
        }
    }
}
